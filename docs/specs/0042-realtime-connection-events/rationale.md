# 0042. Realtime connection and events: rationale

## Context

Realtime is the first Orvano surface that outlives a request. Every check the REST API makes once per request (who the caller is, whether their session is live, which labels they hold, what a table's rules allow) now has to stay true for a socket that may live for hours, while rows stream past it. A single missed check leaks one user's private rows to another, which is why the scope puts this feature in the Beta tier.

The building blocks already exist. Spec 0008 gives one ordered log of every event, kept 24 hours, with an in process wake signal, and names realtime as its first outside reader. Spec 0032 puts the full row (with `owner_id`) in every `db.row.*` event, so nothing needs to read the row again. Spec 0030 gives a rule evaluator proven equal to the Postgres policies by a 2,000 case test, and hands realtime the job of using it. Spec 0013 hands realtime the job of dropping a key's sockets when the key is revoked or expires. Spec 0041 (feature 42, built in parallel) defines file events with the bucket as the resource and keeps every bucket closed to callers under rules until feature 43.

The forces: browsers cannot set headers on a WebSocket; Caddy's JSON access log records request headers; the target is a 2 vCPU server where one query per event per subscriber is not affordable; v1 has no Valkey (spec 0001), yet the design spec expects several API processes to work later; and features 50 to 53 must extend this without reshaping it.

## Options considered

### Option 1: one dispatcher per process on the ordered log, checks in memory, credentials as a message

Each process reads `core.events` with `IEventLog` from the head, applies credential, label and rule changes in log order, and checks each row event per subscriber with `PermissionRules` on the row's `owner_id`. Clients sign in with an `auth` message checked by the owning module.

**Pros**:
- No SQL per delivery; cost grows with matching subscribers, not with queries.
- Endings and rule changes act at an exact place in the stream.
- Several processes share nothing but the log they already read.
- No token in URLs or headers, and one path for sign in and renewal.

**Cons**:
- Every process reads every event.
- Needs a credential check outside the pipeline, which must stay equal to the identify stages.
- Only rules expressible on `owner_id` and labels can be checked this way (true of every rule in v1).

### Option 2: recheck each event with SQL under the subscriber's claims

For each event and subscriber, open a tenant transaction as that caller and `SELECT` the row by ID, delivering only what RLS returns.

**Pros**:
- Postgres itself decides, for any future rule shape.

**Cons**:
- One transaction per event per subscriber; a room of 200 users turns one message into 200 queries.
- Deleted rows cannot be read back at all, so they would need another rule anyway.
- The row read happens later than the event, so an update in between sends the wrong version.

### Option 3: Postgres logical replication or `LISTEN/NOTIFY` per table

Stream changes from the WAL (or triggers that `NOTIFY`), as some hosted backends do.

**Pros**:
- Sees changes made outside the API, cascades included.

**Cons**:
- A second event path beside the outbox, which spec 0001 chose so every change has one event, one audit row and one order.
- Replication slots need care on a small server (a stuck slot fills the disk); `NOTIFY` payloads are capped at 8,000 bytes.
- Still needs the permission check, now without the full row shape the outbox already gives.

### Option 4: credentials in the upgrade request, identified by the normal pipeline

Put the bearer in a `Sec-WebSocket-Protocol` entry and move it into `Authorization` in a stage, so the regular identify stages run.

**Pros**:
- One identify path at connect time.

**Cons**:
- Caddy's access log records `Sec-WebSocket-Protocol`, so every token lands in logs unless each proxy gets a filter.
- Renewal still needs a check outside the pipeline, so the second path exists anyway.

## Rationale

Option 1 takes what earlier specs already paid for: the ordered log, rows in events and a proven evaluator. Checking in memory keeps a busy chat room affordable on the smallest server, and processing control events on the same thread as row events is what makes "nothing after an ending is sent" true by construction rather than by timing. Option 2 is correct for any rule but costs a query per subscriber per event and cannot handle deletes; Option 3 adds a second event path and operational risk the stack decision avoided. Option 4 was tempting because it reuses the pipeline, but it puts tokens in access logs and still needs the outside check for renewals, so the message path wins and the outside check becomes the one shared method each module's stage also calls.

The join barrier (read the head, register as `checking`, check, then replay what the dispatcher buffered meanwhile) closes the race between the check and the stream in both directions, for the first `auth` and for every renew. Skipping a bookmark keeps realtime from holding back the trim or replaying old events, and leaves resume (51) free to read the log by position. Sending deleted rows as IDs, omitting the actor and refusing filters on types with canonical forms keep what crosses the socket to the minimum a client needs.

### Defaults chosen

| Setting | Default | Why |
|---|---|---|
| `AuthTimeout` | 10 s | Long enough for a slow mobile network, short enough to bound unsigned sockets |
| `MaxConnections` | 10,000 | About what a 2 vCPU process holds with small queues |
| `MaxConnectionsPerCredential` | 20 | Several tabs and devices per user |
| `MaxSubscriptions` | 100 | A busy screen needs a dozen |
| `MaxEventBytes` | 64 KiB | Most rows are far smaller; big ones are fetched |
| `SendQueueBytes` | 4 MiB | Bounds memory for a stalled client |
| `RecheckInterval` | 15 min | A safety net; events do the real work |
| `MaxPendingConnections` | 1,000 | Unsigned sockets cost little but should never crowd out signed in ones |
| `RulesLoadTimeout` | 2 s | One project's migration may not stall the others for long |
| `MaxDispatchOutage` | 30 s | The real bound on revocation while the log is unreadable |

### Cross check

A read only review on another model (2026-12-09) found the first draft's join barrier registered the connection after the check, so a control event dispatched in between was lost, and that renew had the same gap. It also found session timeouts and signing key rotation writing no event the socket followed, rules and bucket loads on the dispatcher with no failure rule, a subscribe that could miss a migration landing during its read, filter matching details (integers above 2^53, `usr_` case, `null` against a missing key, enum values), the account channel showing other sessions' IDs, and a reader that parsed every payload in the log. All were folded into `index.md`: the buffered join barrier, session limits in `expires_at`, `signing_key.superseded`, the project epoch, bounded fail closed loads, exact filter rules, `current` in session events, and `ReadWindowAsync`. One point is accepted rather than fixed: rules after a migration may be up to the dispatcher's lag newer than an event (*Rules freshness, accepted*), since exact rules per position would need the schema document per version.
