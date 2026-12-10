# 0046. Resume after reconnect: a signed cursor on every event, and a replay read back from the log under the caller's checks of now

**Date**: 2026-12-10
**Status**: Accepted

> Amended 2026-12-10 by [spec 0048](../0048-realtime-sdks/index.md): handed row 52 is done as written. Both SDKs keep the latest `cursor`, ping every 20 to 25 seconds, resume every data channel after a drop, subscribe rooms again after `resumed`, drop an event whose ID a channel already delivered (the last 1,000), and tell the app to fetch again with a `resync`.

## Summary

A realtime client that drops its socket (a network blip, a server restart, an expired token it refreshes) can now come back and get the events it missed instead of fetching everything again. Every `event` frame and every `pong` carries a short signed `cursor`; a new connection sends one `resume` message with that cursor and its subscriptions, and the server reads the missed events back from the ordered event log (`core.events`), checks each one exactly like a live event for the caller as it is now, sends them in log order, then says `resumed`. When the gap is longer than about two minutes, or anything the replay cannot cross happened in between (a rules change, a credential ending), the server says so and the client fetches again. For building, this means one new client message and one new server message in `contract/realtime.yaml`, a `cursor` field on `event` and `pong`, a project filtered log read, and no table, no memory buffer and nothing written anywhere.

## Requirements

**User stories**:
- As an app user on a flaky network, I want my chat or list to catch up by itself after a short drop, so that I never see a stale screen that looks live.
- As an app developer, I want one clear answer after a reconnect (caught up, or fetch again), so that my reconnect code has two paths, not a guess.
- As an operator running `orvano` behind Caddy, I want a client to resume on whichever process it lands on, and after a restart, so that a deploy does not make every client fetch everything.
- As a project owner, I want a replay to show nothing the caller could not see now, so that resume is never a way around a revoked session, a removed label or a tightened rule.
- As the builder of feature 52, I want the cursor and the resume exchange fixed in the contract, so that the Dart and TypeScript clients resume on their own.

**Acceptance criteria**:
- **AC-1**: Every `event` frame gains a top level `cursor` (a string `rsm_` plus 55 base64url characters) next to `event`; `pong` gains `cursor` (a string; a `ping` is only read after `auth`); `ready` gains `cursor`, at the connection's join position, so a connection that drops before its first event or ping can still resume. A cursor names a place in the log, the moment the server issued it, the connection's project and its credential (*Cursor*), and holds the place masked: the text shows no log position and no time. The cursor of an `event` frame names that event's place; the cursor of a `pong` names the place up to which the connection has been sent every event of its subscriptions (*Cursor*, "the pong's place"). Clients keep the last cursor they got from any of them. A replay is complete relative to the cursor's place: an entry the client subscribed after that place replays from it too (a few events it may already hold come again).
- **AC-2**: A ready connection that holds no subscription and has not resumed may send once `{"type":"resume","cursor":"<cursor>","subscriptions":[{"id":"…","channel":"…","filter":{…}?}, …]}` with 1 to `Realtime:MaxSubscriptions` entries. Each entry is subscribed exactly as `subscribe` would (spec 0042 AC-3 to AC-5, AC-10, AC-14, the same codes, the `id` rules and the subscription cap) and answered, in list order, with `subscribed` or an `error` carrying its `id`; a `presence.{room}` or `broadcast.{room}` entry answers `realtime.message_invalid` with its `id` and `field` `channel` (rooms are never resumed, AC-11). A `resume` on a connection that holds a subscription or already resumed, a missing or non string `cursor`, a `subscriptions` that is not an array of 1 to `MaxSubscriptions` objects, answers `realtime.message_invalid` (with `field`) and subscribes nothing. After the answers, the server sends the replayed `event` frames in log order, then exactly one `resumed`, then live events.
- **AC-3**: `resumed` is `{"type":"resumed","complete":true,"reason":null,"replayed":<frames>,"cursor":"<cursor>"}` when every event the client missed for the accepted entries was sent (with no accepted entry, `replayed` is 0 and it is still complete once the cursor verifies), or `{"type":"resumed","complete":false,"reason":"<code>","replayed":0,"cursor":"<cursor>"}` when nothing was replayed, with `reason` one of `realtime.resume_invalid`, `realtime.resume_expired`, `realtime.resume_changed`, `realtime.resume_unavailable` (*Protocol*). Either way every accepted entry is a live subscription from then on; after `complete: false` the client fetches again what is on screen. The `cursor` of `resumed` names the read position `R` of the replay (or the connection's cursor floor when `R` could not be read), so a client that fetches after `resumed` holds a cursor at least as new as its fetch.
- **AC-4**: The replay holds exactly the events a live subscription would have received between the cursor's place `P` and `R` (the log head read after every entry was installed): `db.row.*` (with `db.row.left`), `storage.file.*` (with `storage.file.left`) and the `account` events, of the connection's project only, matched to the accepted entries by channel, row ID and filter, built as live frames are (short forms, `truncated`, no actor, the `account` session `current` rule), one frame per event listing every matching entry `id`. Live events after `R` follow `resumed` with no gap and no repeat: a live event with a position at or below `R`, whether it reached the connection while it replayed or after the flush (a dispatcher that lags behind the log), is dropped (the replay sent it, or the check of now refused it); one above `R` is sent after `resumed`, in log order. Control events at or below `R` still apply to the connection.
- **AC-5**: A replayed event passes the same check a live one does (spec 0042 *Permission check*, spec 0043 for files) with the caller as it is now, never as it was when the old socket dropped: the credential this connection's `auth` checked, with the connection's current labels, and the project's table and bucket rules loaded fresh after `R` is read (never a cached copy, which may lag behind the log on this process). A filter only narrows, after the check, as live. When the connection's caller or the project's rules epoch changes between the match and the flush (a control event or a rules change reaching the dispatcher meanwhile), nothing is replayed and the answer is `realtime.resume_changed`.
- **AC-6**: The cursor binds the project and the credential. It verifies only for a connection of the same project whose caller is the same credential: the same session of the same end user, the same server key, the same agent token, or any guest of the project. Anything else (a cursor from another project, another user, another session of the same user, a rolled or other key, another agent token, a guest's cursor on a signed in connection or the reverse, changed text, an unknown version, a master key rotated since) answers `resumed` `complete: false`, `reason` `realtime.resume_invalid`, and replays nothing. Over real sockets: B resuming with a cursor taken from A's stream gets `realtime.resume_invalid` and none of A's events, while its entries still subscribe and then receive only what B may read.
- **AC-7**: A resume never replays across an ending or a rules change. When `(P, R]` holds, for the connection's project, a `migration.applied`, a `bucket.created`, `bucket.updated` or `bucket.deleted`, an event that ends the connection's credential (spec 0042 AC-11 as `ControlEvents` applies it to the caller), any `user.updated` of its own user (a label change would need a `db.row.left` the replay cannot compute, a block ends it), or for an end user any `signing_key.revoked`, the answer is `complete: false` with `realtime.resume_changed` and nothing is replayed. Because the cursor binds the session, key or agent token (AC-6), a credential that ended before this `auth` cannot resume at all.
- **AC-8**: Bounds. A cursor issued more than `Realtime:ResumeWindow` ago (default 2 minutes), one whose place the log no longer holds (trimmed), or one more than `Realtime:ResumeMaxScan` positions (default 100,000) behind `R` answers `realtime.resume_expired`; a replay that would send more than `Realtime:ResumeMaxEvents` frames (default 500), more than half of `Realtime:SendQueueMessages` frames, or more than half of `Realtime:SendQueueBytes` answers `realtime.resume_expired` and sends none of them. A cursor whose place is above `R` (a restored database) or whose issue time is more than one minute ahead of the server clock answers `realtime.resume_invalid`. The tail is read again after the replay read, so a trim that ran meanwhile answers `realtime.resume_expired` too. At most `Realtime:MaxConcurrentResumes` (default 8) replays run at once per process; one that waits longer than `Realtime:ResumeQueueTimeout` (default 5 seconds) for a slot, whose log read fails, or that takes longer than `Realtime:ResumeTimeout` (default 10 seconds) in all answers `realtime.resume_unavailable`. A `resume` counts as one message on the inbound window (spec 0042 AC-15).
- **AC-9**: While a connection replays, the dispatcher keeps delivering to it in order: every `event` and `unsubscribed` frame it would queue for that connection is held with its position, at most `Realtime:SendQueueMessages` frames and `SendQueueBytes` bytes (more closes `4008` `realtime.too_slow`, as a full send queue does). A replay that would not fit in the send queue beside what is already queued and held answers `realtime.resume_expired` and drops the replay (the held frames still go). Control events still apply to the connection as they reach the dispatcher (an ending during a replay closes the connection, and nothing after it is sent). The client's later messages wait until `resumed` is queued, since a connection reads one message at a time.
- **AC-10**: Over real sockets with a real dropped connection (the TCP stream cut, not a clean close), on one process and across two processes on one database: a user subscribed to `db.notes` and `account` drops, rows are created, updated and deleted and an account event happens, and the user reconnects, signs in (with a refreshed token of the same session) and resumes with the last cursor it got; it receives exactly the missed events once, in log order, then `resumed` `complete: true`, then live events. The same works after the server process it was on is stopped and another serves it.
- **AC-11**: Presence and broadcast take no part in resume. Rooms live in process memory and broadcasts are never stored (spec 0044), so a reconnecting client subscribes to its room channels again with `subscribe` after `resumed`, gets a fresh `sync`, and missed broadcasts are gone. No cursor is issued for a room frame.
- **AC-12**: Nothing resume does writes a table, an outbox event, a log event, an audit row or a touch, and no log line or metric holds a cursor, a token, a filter value, a row value or an event payload. The meter `Orvano.Realtime` gains the instruments in *Observability*.
- **AC-13**: `contract/realtime.yaml` gains the client message `resume`, the server message `resumed`, `cursor` on `event` and `pong`, the four `realtime.resume_*` codes (whose descriptions name the resume limits); `resume` leaves the reserved list (which becomes empty); `contract/errors.yaml` gains the four codes. `contract export --check` and `generate --check` pass. No SDK has a realtime client yet, so feature 52 sends the cursor; the scope row of feature 52 says so.
- **AC-14**: The docs site's realtime section gains a Resume page (`/docs/realtime/resume/`): what the cursor is and where it comes from, the `resume` exchange, what `complete: false` means and that the client fetches again, the reasons, the window and limits, that the replay is checked for the caller as it is now, that rooms are not resumed, and that events must be applied idempotently by `event.id`; with a compiled TypeScript sample `realtime-resume.ts` that keeps the last cursor from events and pongs, pings every 20 seconds, reconnects with backoff after a drop, sends `auth` then `resume`, and fetches again on `complete: false`. The `index` page's "no resume until feature 51" gap is replaced by a link to it.

## Decision

**Chosen option**: Option B: read the missed events back from the shared event log on demand, from a signed, masked cursor that binds the project and the credential, and check them for the caller as it is now.

Each process already follows `core.events` and the log keeps 24 hours, so the replay is a bounded, project filtered read of the log between the cursor's place and the head, run through the same matching and permission code as live delivery; nothing is buffered in memory and nothing is written.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`)

Calls made here, each with its runner up:

- **The replay is read from `core.events`, not from a buffer in memory.** Every process reads the same log, so a client resumes on any process and after a restart, which is the reconnect that matters most (a deploy). A process with no connections reads no events (spec 0042 AC-17), so a memory buffer would be empty exactly when a client lands on a fresh process. Runner up: a two minute ring of dispatched events per process, which needs no read but fails across processes and restarts.
- **The client sends a server issued cursor, not the bare `evt_` ID.** An `evt_` ID only names an event, so a quiet subscriber's last one can be an hour old while it missed nothing, and the server cannot tell which caller held it. The cursor rides on every `event` and every `pong`, so a client that pings is never more than a ping old; it is signed (forging one fails), bound to the credential (another caller's cursor or an ended credential's cursor cannot resume) and masked (it never shows the instance wide log position, which would let one project's client count every other project's events). Runner up: `last_event_id` as an `evt_` ID looked up with `FindPositionAsync`, simpler but with all three gaps.
- **The window is measured from when the cursor was issued, two minutes by default.** That is the time since the client last heard from the server, the same as the "disconnected for" window clients expect. The scan bound (`ResumeMaxScan`) and the frame bound (`ResumeMaxEvents`) keep a busy instance's replay cheap whatever the clock says. Runner up: the age of the event at the cursor's place, which punishes quiet channels.
- **The replay is checked for the caller as it is now.** The credential is the one this connection just checked, with its current labels, and the rules are loaded fresh after `R`. Any change to the user's own record in the gap forces a fetch instead, because a label taken away would owe the client `db.row.left` frames that a check of now cannot compute; and a caller or rules change that reaches the dispatcher during the replay forces one too. Runner up: labels and rules as of each event's place, which needs the schema document per version (spec 0042 *Rules freshness*) and would show a revoked caller what it could see then.
- **A rules change, a bucket change or a credential ending inside the gap stops the replay.** The answer is "fetch again", which is always safe; rules and schema change rarely, and replaying across a dropped or renamed table, a changed filter column or a revoked signing key is where subtle leaks and wrong data hide. Runner up: replay across them under the rules of now, which is safe for permissions but can hand a filter a row of an older shape.
- **One `resume` message carries every subscription, and is allowed once, before any subscribe.** The server installs all of them, reads `R` once and replays one stream in log order, so the client gets each missed event once and in order. Runner up: an `after` cursor on each `subscribe`, which replays each subscription on its own and sends the same event twice in different frames, out of order across subscriptions.
- **Live events are held while the replay runs, and the replay boundary is the head read after the installs.** Every event above `R` reaches the dispatcher after the subscriptions are in the index, so it is held and sent after `resumed`; every event at or below `R` is in the replay read. This is spec 0042's join barrier applied to frames. Runner up: stop the dispatcher's delivery to the connection and read until the dispatcher's position, which couples the reader to the dispatcher's timing.
- **A failed resume still subscribes.** The client wanted those subscriptions either way; having them live before it fetches means nothing falls between the fetch and the stream. Runner up: refuse the whole `resume`, which makes every client send its subscriptions twice.
- **Rooms are refused inside `resume`.** A presence `sync` belongs right after its `subscribed` (spec 0044 AC-3); mixed into a replay it would land after `resumed`. Room channels are subscribed after `resumed`. Runner up: accept them and send their `sync` after `resumed`, which breaks spec 0044's ordering promise.
- **No new table, no bookmark, no write.** Realtime stays a reader of the log (spec 0042 AC-18, spec 0044 AC-13). Runner up: per connection bookmarks in a table, which writes on every event and keeps state for sockets that never return.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0042, AC-20, *Security model* "Known limits", *Consequences* | "No resume until feature 51" is done: resume through this spec |
| Spec 0042, *Protocol* | `event` and `pong` gain `cursor`; the reserved client message `resume` is defined and the server message `resumed` added; the reserved list becomes empty |
| Spec 0042, handed row 51 | Done, with one change: the replay uses the caller and rules of now (this spec), not "labels and rules as of each event" |
| Spec 0044, handed row 51 | Done as written: rooms are not resumed |
| Spec 0008, *The log reader* | `IEventLog` gains `ReadProjectWindowAsync(project, after, upTo, types, limit)`, one project's events of the wanted types in position order, at most `limit` rows; the dispatcher's `ReadWindowAsync` is unchanged. It is a range scan on the primary key filtered by project (no new index), bounded by `ResumeMaxScan` |
| `docs/design/spec.md`, Realtime | A dropped client resumes from a cursor within about two minutes, on any process |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Realtime/Resume/` | New: `ResumeCursor` (issue, verify and the credential binding of a caller, *Cursor*), `ResumeGate` (the per process slots) |
| `server/src/Modules/Orvano.Modules.Realtime/Connections/RealtimeConnection.Resume.cs` | New partial: the `resume` message, the hold, the log pass, the flush |
| `server/src/Modules/Orvano.Modules.Realtime/Connections/RealtimeConnection.cs`, `RealtimeConnection.Subscriptions.cs` | `Deliver` and `EndSubscription` hold while replaying; `pong` with its cursor; the per connection binding computed when the caller is set (on `auth` and every renew); subscribe validation shared with resume entries |
| `server/src/Modules/Orvano.Modules.Realtime/Dispatch/EventDelivery.cs` | The per subscription checks move into one matcher both live delivery and the replay call; frames gain the cursor |
| `server/src/Modules/Orvano.Modules.Realtime/Dispatch/RealtimeDispatcher.cs`, `Connections/ConnectionRegistry.cs` | The dispatcher's handled position (`Position`, written after a whole window, `-1` after a reset) is read through the registry by a `pong`; `EventDelivery` becomes a singleton both use |
| `server/src/Modules/Orvano.Modules.Realtime/Protocol/` | `resume` parsing, `ServerFrames.Resumed`, `Event` and `Pong` with a cursor |
| `server/src/Modules/Orvano.Modules.Realtime/RealtimeOptions.cs`, `RealtimeMetrics.cs` | The resume settings and instruments |
| `server/src/Orvano.Wire/Realtime/` | `RealtimeResume`, `RealtimeResumeEntry`, `RealtimeResumed`; `cursor` on `RealtimeEventMessage` and `RealtimePong`; the four codes in `RealtimeErrors`; `RealtimeProtocol` lists them and drops `resume` from the reserved list |
| `server/src/Orvano.Infrastructure/Events/EventLog.cs` | `ReadProjectWindowAsync(project, after, upTo, types, limit)` |
| `server/tests/` | `Orvano.UnitTests/Realtime/ResumeCursorTests.cs`, `Orvano.IntegrationTests/RealtimeResumeTests.cs`, `RealtimeResumeIsolationTests.cs` and `RealtimeResumeEdgeTests.cs`, the drift test and contract cases updated |
| `contract/`, `sdks/` | Regenerated |
| `website/src/content/docs/docs/realtime/resume.mdx`, `website/samples/typescript/realtime-resume.ts`, `website/astro.config.mjs`, `website/tests/docs.spec.ts`, `realtime/index.mdx` | The page, its sample, the sidebar entry and test, the gap line |

### Data model

No table, no migration, no memory buffer. Resume adds to a connection, in memory, for its life:

| Thing | Holds | Owner |
|---|---|---|
| Binding | the bytes the cursor MAC covers for this connection: its project ID and its credential (*Cursor*), recomputed whenever the caller is set | the connection |
| Resume state | `none`, `replaying` or `done`; while `replaying` the held frames (position, bytes, whether it is an `unsubscribed`) with their count and byte total | the connection, under its gate |
| Cursor floor | the highest place this connection has vouched for (the join position, then `R` after a complete resume, then each event cursor); a `pong` cursor is never below it | the connection |
| Dispatched position | the position the dispatcher has fully handled (written after a whole window) | the dispatcher, read through the registry |

### Cursor

A cursor is `rsm_` followed by the unpadded base64url of 41 bytes:

| Bytes | Field |
|---|---|
| 1 | version, `1` |
| 8 | nonce, random per cursor |
| 16 | masked body: the position (8 bytes, big endian) and the issue time (8 bytes, Unix milliseconds, big endian), XOR the first 16 bytes of `IKeyedHash.Compute("realtime.resume.mask", version ‖ nonce)` |
| 16 | tag: the first 16 bytes of `IKeyedHash.Compute("realtime.resume", version ‖ nonce ‖ masked body ‖ binding)` |

The binding is the connection's project ID (16 bytes) followed by the UTF-8 of `guest` for a guest, else `<kind>:<actor id>:<session id or empty>` from the connection's caller (`user`, `api_key` or `agent`, IDs as 32 hex digits), the same fields `SameCallerAs` and the per credential cap use, so no second list of credential kinds exists. Verifying recomputes the tag with this connection's binding and compares it in fixed time (`CryptographicOperations.FixedTimeEquals`), then unmasks: a wrong length, prefix or version, or a tag that does not match, is `realtime.resume_invalid`, so another project, another credential and a forgery look alike. The keyed hash keys come from the master key (spec 0021), so a master key rotation voids every cursor, which only costs a fetch.

Issuing: an `event` frame's cursor names the event's position and the dispatch time; a replayed frame's names its event's position and the replay time; `ready`'s names the join position; `resumed`'s names `R`. The pong's place is the largest of the dispatched position (every event up to it was already queued, ahead of the `pong`), the connection's join position (it receives nothing at or below it) and its cursor floor. The floor only rises: the join position, each queued event's position, then `R` at the flush; held frames at or below `R` are dropped without touching it. A cursor is built for each frame to each connection, since the binding differs; it costs two HMAC-SHA256 computations over under 100 bytes (about a microsecond each), the same order as the per connection frame the dispatcher already writes. Issue times are compared with the clock of the process that reads them, so processes keep their clocks in sync (NTP); the one minute "ahead" tolerance absorbs ordinary skew.

### Protocol

**Client messages (new)**

| `type` | Fields | Answer |
|---|---|---|
| `resume` | `cursor` (string), `subscriptions` (array of 1 to `max_subscriptions` of `{id, channel, filter?}`) | per entry `subscribed` or `error` with `id`, then the replayed `event` frames, then `resumed`; or one `error` (`realtime.message_invalid`) and nothing else |

**Server messages (new and changed)**

| `type` | Fields |
|---|---|
| `event` | as spec 0042, plus `cursor` |
| `pong` | `cursor` (string) |
| `ready` | as spec 0042, plus `cursor` (string, at the join position) |
| `resumed` | `complete` (boolean), `reason` (a code or `null`), `replayed` (integer, frames sent), `cursor` (string) |

`ready.limits` is unchanged; the resume limits are named in the four codes' descriptions in the contract, since a client cannot act on them.

**Resume reasons** (registered `ErrorDefinition`s, so `errors.yaml` lists them; sent as `resumed.reason`, like `unsubscribed.reason` carries `realtime.channel_gone`):

| Code | Status (nearest REST answer) | When |
|---|---|---|
| `realtime.resume_invalid` | 400 | The cursor does not verify for this connection (AC-6), or names a place above `R` or a time over a minute ahead (AC-8) |
| `realtime.resume_expired` | 410 | Older than `ResumeWindow`, trimmed, more than `ResumeMaxScan` positions behind, or more to replay than `ResumeMaxEvents`, or half of `SendQueueMessages` or `SendQueueBytes` (AC-8) |
| `realtime.resume_changed` | 409 | A rules or bucket change, or an ending of the caller's credential, inside the gap (AC-7) |
| `realtime.resume_unavailable` | 503 | No slot within `ResumeQueueTimeout`, a failed log read, or past `ResumeTimeout` (AC-8) |

Every one tells the client the same thing: your subscriptions are live, fetch again what is on screen.

### The resume flow

Run by the connection's reader loop, one message at a time (`RealtimeConnection.Resume.cs`):

1. **Shape**: the connection is ready, holds no subscription and has not resumed; `cursor` is a string of at most 128 characters; `subscriptions` is an array of 1 to `MaxSubscriptions` objects. Anything else: `realtime.message_invalid` with `field` (`type`, `cursor` or `subscriptions`), nothing subscribed, the state stays `none`, and the connection may still `resume` later. Shape refusals are not counted on `orvano.realtime.resumes`.
2. **Verify the tag** (CPU only, *Cursor*) against this connection's binding, and the issue time (over a minute ahead: invalid; older than `ResumeWindow`: expired). The outcome waits until step 5, so the entries install either way.
3. **Hold on**: under the connection's gate, set the state to `replaying` with an empty hold. From now on `Deliver` and `EndSubscription` append their frame and position to the hold instead of the send queue; a hold over `SendQueueMessages` or `SendQueueBytes` closes `4008` `realtime.too_slow` (AC-9).
4. **Install**: for each entry in order, run the subscribe path (spec 0042 step 4: channel, scope, filter, rules at an epoch, the index; spec 0043 for buckets) and queue its `subscribed` or `error` straight to the send queue. A repeated `id` answers `realtime.subscription_exists` as `subscribe` does. A room channel answers `realtime.message_invalid` with `field` `channel`.
5. **Read `R`**: `IEventLog.GetHeadAsync` after the last install. Every event above `R` reaches the dispatcher after the installs and lands in the hold. Then the outcome of step 2, then `P > R` (`resume_invalid`), `GetTailAsync` above `P + 1` or `R − P` over `ResumeMaxScan` (`resume_expired`). Take a `ResumeGate` slot within `ResumeQueueTimeout` (`resume_unavailable`). The rest runs under `ResumeTimeout` and the connection's lifetime.
6. **Rules and caller**: note the project entry's rules epoch and the connection's caller, then load the rules fresh at that epoch (as a subscribe does, `RulesLoadTimeout`); a failure answers `resume_unavailable`. With no accepted entry, skip to step 8 with nothing to replay.
7. **The log pass**: read `(P, R]` for the project, in position order, in pages of `DispatchBatchSize` rows, with `migration.applied`, the three `bucket.*` types, the control event types (`ControlEvents.Types`) and the row, file and account types. A `migration.applied` or `bucket.*` answers `resume_changed`; so does a control event for which `ControlEvents.Apply` on the noted caller returns an ending, any `user.updated` of the caller's own user, or for an end user any `signing_key.revoked`. Every other event runs through the shared matcher over this connection's subscriptions with the noted caller and the loaded rules, and builds its frame with a fresh cursor. Over `ResumeMaxEvents` frames or half of `SendQueueMessages`, or over half of `SendQueueBytes` in all (cursors included), answers `resume_expired` and drops what was built. Then `GetTailAsync` again: above `P + 1` answers `resume_expired` (a trim ran during the read).
8. **Flush**: under the project entry's gate and then the connection's, if it is not closing: when the entry's epoch or the connection's caller is no longer the noted one, the answer becomes `resume_changed`; when the replay would not fit in the send queue beside what is queued and held, `resume_expired`. When complete, queue the replayed frames, then `resumed` (`complete: true`, `replayed`, cursor at `R`), raise the cursor floor to `R`, then the held frames above `R` (and every held `unsubscribed`); when not complete, queue `resumed` (`complete: false`, `reason`, cursor at `R`, or the floor when `R` was not read), then every held frame. Set the state to `done` (a second `resume` answers `realtime.message_invalid`). Release the slot.
9. **Always**: whatever ends the replay (a close, a timeout, a failed read, an exception), the slot is released and the hold is flushed or dropped in a `finally`, so nothing stays held. A connection reads one message at a time, so its `ping`, renew and `unsubscribe` wait for `resumed`, at most `ResumeQueueTimeout` plus `ResumeTimeout` (15 seconds by default); clients allow a late `pong` while they resume.

The flush and the hold share the connection's gate, so no live frame slips between the replay and `resumed`.

### Permission check on replay

The same matcher as live delivery (spec 0042 *Permission check*, steps 1 to 4, and *Storage channel* with spec 0043's `storage.file.left`), with three differences: the position test against the join position is skipped (the range is `(P, R]`); the caller is the one noted in step 6 (AC-5); and the rules are those loaded fresh in step 6. The query filters on the connection's project, and the matcher checks the envelope's project again, so an event of another project is never even matched. Account events match only `account:<user id>` of the connection's own user, as live.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Event frame | `cursor` | `ResumeCursor.Issue(position = the event's, time = TimeProvider now, binding = the connection's)` |
| Pong | `cursor` | The largest of the dispatcher's handled position (read from the registry), the join position and the cursor floor; time now |
| Resume | Project, credential for the binding | The connection's project and its current caller (`KindName`, `ActorId`, `SessionId`) |
| Resume | `P`, issue time | The verified cursor |
| Resume | `R` | `IEventLog.GetHeadAsync`, after the installs |
| Resume | Whether `P` is trimmed | `IEventLog.GetTailAsync` |
| Resume | Boundary and replay events | `IEventLog.ReadProjectWindowAsync(project, P, R, types, DispatchBatchSize)`, paged |
| Resume | Replay caller | The connection's caller when the pass starts (its current labels) |
| Resume | Rules | `ProjectRules.LoadAsync` at the entry's epoch, fresh, after `R` |
| Resume | Frame contents | The log row, through the shared matcher and frame builders |
| Resumed | `replayed`, `cursor` | The count of queued replay frames; `ResumeCursor.Issue(R)`, or the floor when `R` was not read |
| Ready | `cursor` | `ResumeCursor.Issue(join position)` |
| Limits | Every bound and timeout | `RealtimeOptions` (*Configuration*) |

### Key invariants

- A replayed event reaches a connection only if its project is the connection's and the live check, with the caller as it is at the flush and the rules loaded after `R`, passes for one of the connection's subscriptions.
- A cursor works only for the project and the credential it was issued to; nothing in its text gives the log position away.
- No replay crosses a rules change, a bucket change or an ending of the caller's credential.
- Between `subscribed` and `resumed` the client gets only replayed frames, in log order; after `resumed`, only live frames above `R`, in log order. No event is sent twice within one resume, and none in `(P, R]` that the client may read now is missing when `complete` is true.
- Resume writes nothing, holds nothing after the connection closes, and logs no cursor.

### Security model

- **Who may resume**: any ready connection, once, for its own project and its own credential. A guest's cursor works for any guest of the project, which sees what any guest sees.
- **What a replay can show**: only what a live subscription made now could show, for this caller now. A label removed or a rule tightened while the client was away hides the events at once; a revoked session, key or agent token cannot sign in, so cannot resume; a revoked signing key, a block, or a rules change inside the gap forces a fetch.
- **Forgery and reuse**: the tag is a keyed hash under the master key; a client cannot move a cursor's place, extend its time, or carry it to another project or caller. A stolen cursor is useless without the credential it is bound to, and with that credential the thief could read the same rows over REST.
- **Side channels**: the cursor masks the log position and issue time, so a client cannot count other projects' events. The one remaining signal is coarse: a `resume_expired` after a short drop says the instance wrote more than `ResumeMaxScan` events in that time.
- **Cost**: one bounded, project filtered range read on the log's primary key per resume (paged), at most `MaxConcurrentResumes` at once per process, each under `ResumeTimeout`; a client can resume once per connection, and connections are already capped per address and credential.

### Configuration required

`Realtime:` (`RealtimeOptions`, `ValidateOnStart`, ranges in brackets): `ResumeWindow` (2 min, [10 s, 15 min]), `ResumeMaxScan` (100,000, [1,000, 1,000,000]), `ResumeMaxEvents` (500, [1, 10,000]; a replay is also capped at half of `SendQueueMessages`, so a small send queue never stops startup), `MaxConcurrentResumes` (8, [1, 256]), `ResumeQueueTimeout` (5 s, [0 s, 60 s]), `ResumeTimeout` (10 s, [1 s, 60 s]). No secret, no Compose variable. The window must stay well below the event log's retention (24 hours, spec 0008), which it does by its range.

### Observability

Meter `Orvano.Realtime` gains `orvano.realtime.resumes` (counter, tag `outcome`: `complete`, `invalid`, `expired`, `changed`, `unavailable`), `orvano.realtime.events.replayed` (counter of frames) and `orvano.realtime.resume.duration` (histogram, seconds). Log: one `Debug` line per resume with the connection ID, the outcome and the frame count. Never the cursor, a token, a filter value, a row value or a payload.

### Docs site

`/docs/realtime/resume/` in the Realtime sidebar group after Presence and broadcast: the cursor (where it comes from, keep the latest, treat it as opaque), the `resume` exchange with an example, `resumed` and its four reasons with what to do (always: subscriptions are live, fetch again), the window and limits, permissions (checked as the caller is now; a credential change or rules change forces a fetch), rooms (subscribe again after `resumed`), and applying events idempotently by `event.id`. Sample `website/samples/typescript/realtime-resume.ts`, compiled in CI. `index.mdx` replaces "no resume until feature 51" with a link to the page and lists `cursor` on `event` and `pong`.

### Critical test scenarios

- Thread: a user subscribes to `db.notes`, receives an event with a cursor, the TCP stream is cut, rows are created, updated and deleted over REST, a second session starts, the user refreshes its token, reconnects and resumes, and receives the four events in order (three on `db.notes`, one on `account`), then `resumed` `complete: true` with `replayed` 4, then a live event, verifies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-10**
- Pong cursor: a quiet subscriber pings, drops, a row is written, it resumes from the pong's cursor and gets the row; a pong cursor is never below an earlier event cursor on the same connection, verifies **AC-1**
- Boundary: events committed while the entries install and while the replay reads are each sent once, the ones at or below `R` in the replay and the ones above after `resumed`, driven with a test gate in the replay, verifies **AC-4**, **AC-9**
- Isolation (adversarial): B resumes with A's cursor (`resume_invalid`, none of A's events, then only B's live events); a cursor of project X on project Y; a user's cursor on a guest connection and the reverse; the same user's cursor from another session; an agent's cursor on another agent token; a rolled key's cursor on the new key; a cursor with one byte flipped in each of its four parts; a truncated cursor; an `rsm_` cursor of version 2, verifies **AC-6**, **AC-8**
- Caller of now: a label change of the user in the gap answers `resume_changed`; a row of `label:pro` with the label held throughout is replayed; a filter on the resume entry narrows the replay; a key replays everything with `database.read`, and a key without it gets `channel_forbidden` for the entry; a `set_rules` the dispatcher has not reached yet (held behind) still never loosens a replay, since the rules load fresh; a label change reaching the dispatcher between the match and the flush answers `resume_changed`, verifies **AC-5**
- Endings and changes in the gap: the session ends (the cursor cannot resume under a new session: `resume_invalid`), a signing key is revoked and the user refreshes (`resume_changed`), block then unblock (`resume_changed`), `set_rules` in the gap (`resume_changed`), a bucket update in the gap (`resume_changed`), another session of the same user ending (no effect), verifies **AC-6**, **AC-7**
- Bounds: a cursor older than the window (a short window in a test host), past the scan bound, a replay over `ResumeMaxEvents` (nothing replayed, the entries live), a trimmed place, a place above the head, an issue time ahead, all slots taken (`resume_unavailable` after the queue timeout), a hold over the queue caps closes `4008`, a connection closed mid replay releases its slot, a fresh connection resumes from its `ready` cursor, a second `resume`, a `resume` after a `subscribe`, a malformed `resume`, a room entry, verifies **AC-2**, **AC-8**, **AC-9**, **AC-11**
- Endings during a replay: a session end committed while the replay reads closes `4001` and nothing after it is sent, verifies **AC-9**
- Across processes: a cursor from process one resumes on process two on the same database; after process one stops, verifies **AC-10**
- Silence: no table changes in `core` or any module schema; a captured log holds no cursor or token; the instruments report, verifies **AC-12**
- Contract: the new messages, the `cursor` fields, the codes in `realtime.yaml` and `errors.yaml`, the drift test, docs build and sample compile, verifies **AC-13**, **AC-14**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| 52. Realtime in the SDKs | Keep the latest `cursor` from `event` and `pong`; ping every 20 to 25 seconds; on a drop (`1001`, `1006`, `4008`, `4011`, `4029`, and `4001` after a refresh) reconnect with backoff, `auth`, then `resume` with every non room subscription; on `complete: false` tell the app to fetch again; subscribe room channels after `resumed`; drop an event whose `event.id` was already applied |
| 53. Realtime console | `orvano.realtime.resumes` by outcome is worth a tile beside the connection count |

## Build plan

1. The thread: `ResumeCursor` with its unit tests, `cursor` on `event` frames, the `resume` message with entries installed through the subscribe path, the hold, `R`, a replay of `db.row.*` read with `ReadProjectWindowAsync`, the flush and `resumed`, one integration test with a cut socket, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-9**
2. The checks: the shared matcher out of `EventDelivery` (rows, `db.row.left`, files, `storage.file.left`, account), the replay caller and labels, the binding and every `resume_invalid` case, the isolation suite, satisfies **AC-4**, **AC-5**, **AC-6**
3. The boundaries: the boundary events in the pass (rules, buckets, endings, signing keys, own user changes), the epoch and caller check at the flush, the window, tail, scan and frame bounds, the gate and timeouts, the pong cursor and the cursor floor, rooms refused, satisfies **AC-1**, **AC-7**, **AC-8**, **AC-11**
4. Resilience and silence: endings during a replay, two processes on one database, a stopped process, metrics, logs, nothing written, satisfies **AC-9**, **AC-10**, **AC-12**
5. Contract and docs: Wire records, `RealtimeProtocol`, the codes, `realtime.yaml` and the drift test, contract cases, SDK regeneration, the Resume page and its sample, the sidebar test, the scope note for feature 52, satisfies **AC-13**, **AC-14**

## Consequences

**Positive**:
- A short drop, a token refresh or a deploy no longer forces a client to fetch everything; the common reconnect costs one small log read.
- It works on any process and after a restart, with no new infrastructure, no table and no memory buffer.
- The replay can never show more than a live subscription made now would, because it runs the same matcher with the caller and rules of now.
- The client contract has two outcomes only: caught up, or fetch again.

**Negative / tradeoffs**:
- Every event frame grows by about 70 bytes and costs two keyed hashes per connection.
- On a very busy instance a two minute gap can pass `ResumeMaxScan` (counted in instance wide positions) and fall back to a fetch, even for a quiet project.
- Any rules or bucket change, or a signing key revocation, anywhere in the project during the gap forces a fetch, even when it would not have touched this client; so does any change to the user's own record.
- After a deploy every client resumes at once; at most `MaxConcurrentResumes` replays run per process and the rest wait up to `ResumeQueueTimeout`, then fetch. This is accepted degradation (a fetch is always correct); clients reconnect with jitter (the docs say so) and operators can raise the slots.
- A user who signs in again (a new session) cannot resume across that, by design.
- Clients must apply events idempotently: a `pong` cursor can be a little behind the last event already queued, so a few events may come twice across a resume.

**Neutral**:
- `contract/realtime.yaml` gains one message each way and a field on two; the reserved message list is empty.
- Feature 52 builds the reconnect loop; until then only hand written clients use resume.

## Follow-up

- [x] Amend spec 0042 (AC-20 gap, *Protocol*, handed row 51), spec 0044 (handed row 51), spec 0008 (`ReadProjectWindowAsync`) and `docs/design/spec.md` (Realtime) as *Where this spec changes earlier documents* says (in `/develop`'s close)
- [x] Feature 52's scope row: the SDK clients keep the cursor and resume (*Handed to later specs*)
- [x] `/sync`: the resume rule (cursor bound to the credential, replay checked as the caller is now, nothing written) in `server/AGENTS.md` and the realtime line of root `AGENTS.md`
