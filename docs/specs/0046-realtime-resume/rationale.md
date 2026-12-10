# 0046. Resume after reconnect: rationale

## Context

Spec 0042 gave every client one WebSocket that receives row, file and account events, each checked for that subscriber with the same rule evaluator the REST API uses. It kept resume back: a client that drops gets nothing for the time it was away, and its screen is quietly stale until it fetches again. Spec 0042 closes a slow client (`4008`), restarts the stream after a log outage (`4011`), stops every socket on a deploy (`1001`) and ends a socket when its token expires (`4001`), and each of those tells the client to fetch again. On a phone, drops are normal.

The scope row for feature 51 asks for a client that reconnects with its last event id to receive what it missed from a short buffer, about two minutes, and for a longer gap to be reported so the client fetches again. Its tier is Beta in practice: a replay is a second path that delivers events, so any check it skips is a permission leak.

What realtime has to work with:

- **The ordered log.** Every event is in `core.events` with a gapless position, kept 24 hours (spec 0008). Every process reads it; realtime holds no bookmark and reads from the head, and a process with no connections reads no events at all (spec 0042 AC-17).
- **The checks.** Spec 0042's matcher decides each row, file and account event per subscription with `PermissionRules.CanRead`, labels that follow `user.updated` in log order, rules cached per project and reloaded on `migration.applied` and `bucket.*`, and credentials checked once per connection by the owning module's `ICredentialCheck`.
- **Several processes.** Row events need no routing between processes because each reads the shared log; rooms (spec 0044) live in one process's memory. A client that reconnects may land on another process, and after a deploy always does.
- **The rules of the house.** Realtime writes nothing (no table, outbox event or audit row, AGENTS.md), logs no token or payload, and every new value has a named source.

The parent session set hard rules for this feature: a replayed event goes through the same check as a live one with the caller's current credential, labels and rules; a resume never replays events from before a credential ended, from another project or from another caller; nothing is written; no token or payload reaches logs or metrics.

The questions to settle: what the client sends to say where it was, where the missed events come from (and how that works with several processes), how a gap or an unknown position is reported, and what the protocol messages are.

## Options considered

### Where the missed events come from

#### Option A: a ring buffer in each process's memory

The dispatcher keeps the last two minutes of the events it handled; a resume replays from it.

**Pros**:
- No database read on resume; replay is a memory scan.
- Matches the scope's wording ("a short buffer").

**Cons**:
- A process with no connections reads no events (spec 0042 AC-17), so its buffer is empty exactly when a reconnecting client lands on it; changing that makes every idle process read every event.
- Per process: a client that reconnects to another process (after a deploy, always) finds nothing.
- A restart empties it, so the most common reason to reconnect (a deploy) is the one it cannot serve.
- Memory grows with total write volume across all projects, not with subscribers.

#### Option B: read back from `core.events` on demand (chosen)

The cursor names a log position; a resume reads `(P, R]` for the connection's project from the log and runs it through the live matcher.

**Pros**:
- Works on any process and after a restart; the log is already shared and kept 24 hours.
- No memory held between connections, nothing written.
- The same matcher as live delivery, so the checks cannot drift apart.

**Cons**:
- Two database reads per resume; a burst of reconnects after a deploy is a burst of reads, bounded by the per process slots and the scan bound.
- On a very busy instance two minutes of log can exceed the scan bound, and the client fetches instead.

#### Option C: a durable bookmark per connection

Each connection's last delivered position stored in a table, so a reconnect continues from it.

**Pros**:
- Exact; works across processes.

**Cons**:
- A write per delivered event per connection, which the house rules forbid and which would dwarf the work it saves.
- State left behind for sockets that never come back, needing a trim.

### What the client sends

#### Option 1: the `evt_` ID of the last event it got

**Pros**:
- What the scope's wording says; already on every event; no new field.
- `IEventLog.FindPositionAsync` turns it into a position.

**Cons**:
- A quiet subscriber's last event can be an hour old while it missed nothing, so the two minute window either fails quiet channels or has to be measured some other way.
- It says nothing about who held it: any caller can present any event ID, so "never from another caller" and "never from before a credential ended" need a separate mechanism the server cannot build without state.
- It cannot be refreshed while nothing happens.

#### Option 2: a raw log position

**Pros**:
- Simplest to read and compare.

**Cons**:
- Forgeable: a client can ask for any place in the log.
- The log position counts every project's events, so it tells a client of one project how busy every other project is.

#### Option 3: a signed, masked cursor bound to the project and credential (chosen)

**Pros**:
- On every `event` and every `pong`, so a client that pings always holds a cursor at most a ping old, and the window measures time since the client last heard from the server.
- Bound to the session, key or agent token: another caller's cursor and a cursor from before a credential ended cannot resume, with no state on the server.
- Masked: the text shows neither the position nor the time.
- Forgery fails on the keyed hash; a master key rotation voids every cursor, which only costs a fetch.

**Cons**:
- Two keyed hashes per frame per connection, and about 70 more bytes per frame.
- Opaque to clients, so they cannot reason about it (they do not need to).
- A user who signs in again (a new session) cannot resume across it.

### How the replay meets the live stream

#### Option I: one `resume` message with every subscription, once, before any subscribe (chosen)

**Pros**:
- One replay stream in log order across every subscription; each missed event once.
- One boundary `R` for the whole connection, held with spec 0042's join barrier idea.

**Cons**:
- A larger first message; bounded by `MaxMessageBytes` like any message.
- A client that wants to add a subscription later uses plain `subscribe` (it does not need a replay for a channel it never had).

#### Option II: an `after` cursor on each `subscribe`

**Pros**:
- No new client message.

**Cons**:
- Each subscription replays on its own while earlier ones are already live, so an event matching two subscriptions arrives twice in different frames and out of order across them.
- A boundary per subscription, and a hold per subscription.

### Which caller and rules check a replayed event

#### As of `R`, the moment of the resume (chosen)

The credential just checked, labels with every change up to `R`, rules loaded now, and no replay across a rules change.

**Pros**:
- The parent's hard rule, and the safe direction: a revoked label or tightened rule hides the events at once.
- Needs only what the server already holds.

**Cons**:
- A label granted while away shows events the caller could not read when they happened (it can read the same rows over REST now).

#### As of each event's place

**Pros**:
- What spec 0042's handed row suggested; mirrors exactly what a live socket would have sent.

**Cons**:
- Rules per position need the schema document per version (spec 0042 *Rules freshness*), which nothing stores.
- Shows a caller whose label was taken away while it was offline the events it could see then, which the hard rule forbids.

## Rationale

Option B with cursor option 3 and flow option I meets every force in the context with the least machinery. The log is the one thing every process shares and keeps, so reading it back is what makes resume work across processes and restarts (the reconnects that matter: deploys, `4011`, token refreshes), which a memory buffer cannot do because an idle process reads no events. The scope's "short buffer" is honoured as a window, two minutes by default, measured from when the server last vouched for the client's place, plus scan and frame bounds that keep the read cheap.

The cursor carries the hard rules without server state. Binding it to the session, key or agent token makes "never from another caller" and "never from before a credential ended" a property of the cursor: the connection's credential has just passed its check, so a cursor bound to an ended session or a rolled key cannot verify. Where a credential survives but something in the gap ended a token (a signing key revocation) or changed a caller (a block, a label change), the log pass sees it and stops the replay. Masking the position keeps the instance wide log count away from tenants, a side channel a plain position or ID would open.

Checking the replay as the caller is now, with rules loaded fresh after `R`, follows the parent's rule and spec 0042's own fail closed stance: rules and labels never older than the change that tightened them. Refusing to replay across a rules or bucket change trades a rare extra fetch for never handing a subscriber a row of an older table shape or a bucket that was replaced.

One `resume` message with every subscription gives the client the simplest promise: everything missed once, in order, then `resumed`, then live. The hold during the replay is spec 0042's join barrier applied to frames, so the boundary is exact without coupling the reader to the dispatcher.

Presence and broadcast stay out, as spec 0044 handed down: rooms are memory and broadcasts are never stored, so there is nothing to replay, and a fresh `sync` after `resumed` is the honest state.

## References

No references section: this spec builds on specs 0008, 0021, 0042, 0043 and 0044 and the project's `AGENTS.md`, which it names in place.

## Cross check (2026-12-10)

A read only review on another model found these, all applied: the rules cache can lag the log on a second process, so the replay loads them fresh after `R`; a caller or rules change can reach the dispatcher between the match and the flush, so the flush compares the noted caller and epoch; a label change in the gap would owe `db.row.left` frames, so any change to the user's own record forces a fetch; the replay must fit the send queue beside what is queued and held; a fresh connection had no cursor, so `ready` carries one and `resumed` always does; the two log passes became one paged read; the tag is checked before any database read; cleanup on close, timeout and failure is stated; the binding is derived from the caller's fields with no second list of credential kinds; the tail is read again after the pass. Kept as written: a cursor on every event frame (two keyed hashes per frame are about the cost of the frame itself), the ending checks inside the pass (the dispatcher may not have reached an ending at or below `R` when the flush runs), and the restore case answering `resume_invalid`. Accepted, and stated in *Consequences*: a deploy's herd of resumes waits for slots and some fall back to a fetch.
