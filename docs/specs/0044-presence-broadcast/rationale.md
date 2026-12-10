# 0044. Presence and broadcast: rationale

## Context

Spec 0042 built one WebSocket per client with a small protocol, a dispatcher that reads the ordered event log, and a per subscriber permission check. It kept two channels back: `presence.{room}` and `broadcast.{room}`. The scope row for feature 50 asks for presence with a small state object cleaned up on disconnect, broadcasts that are never stored and are size and rate limited, and room rules set per room prefix that default to signed in users.

These two channels differ from everything spec 0042 delivers. Row, file and account events are written first and read from the log; presence and broadcast are signals clients send to each other, with no row behind them. They must not be written (the scope says "never stored"), so they cannot ride the log that gives spec 0042 its ordering and its fan out between processes. Presence is also state the server must hold and clean up: a member that is never removed is a ghost in someone's room.

Room rules are a new kind of access rule. Table rules live in the database schema document and change only through the `set_rules` migration operation, with an event, an audit row and an agent approval gate. A room has no Postgres object behind it, so whatever holds room rules needs the same guarantees (audited, outboxed, applied at a known place in the log, refused to an agent without `admin`) without being a table policy.

Orvano ships as one `orvano` process behind Caddy (spec 0002). Spec 0042 made row events work across several processes because each one reads the shared log; the design spec planned Valkey pub/sub for several instances, and spec 0001 left Valkey out of v1. Whatever presence and broadcast do with several processes has to be said plainly.

## Options considered

### Where room rules live

#### Option A: the Realtime module's own table and endpoints (chosen)

`realtime.room_rules` keyed by project and prefix, with `room_rule.list`, `get`, `create`, `update` and `delete` as `management` endpoints, each change writing its event and audit row.

**Pros**:
- The Realtime bounded context owns its own word (room) and its storage; no other module changes.
- The event reaches the dispatcher through the log like `migration.applied`, so rules take effect in log order.
- CLI, MCP and console follow the bucket endpoints' pattern exactly.

**Cons**:
- A second way to change access rules beside `set_rules`; the agent `admin` gate has to be repeated here.
- The Realtime module gains a schema, a migration and a project cleanup consumer.

#### Option B: a `set_room_rules` migration operation in the schema document

Room rules as a new key in the Database module's schema document, changed by plan and apply.

**Pros**:
- One place and one flow (plan, warnings, apply) for every rule; agents already go through the approval gate.
- The dispatcher already reloads on `migration.applied`.

**Cons**:
- Puts the Realtime context's language into the Database module, its planner (built around tables, columns and policies), the schema pages, typed models and migration files.
- A room rule change would need a plan and an apply for a change that touches no Postgres object.

#### Option C: a JSON setting on the project

Room rules as a field of the project's settings in the Projects module.

**Pros**:
- No new table.

**Cons**:
- Every rule change rewrites one blob, so concurrent edits clash and diffs are coarse; the Projects module would have to understand principals.

### How rooms work across processes

#### Option 1: rooms per process, with project affinity at the proxy for several processes (chosen)

Each process holds the rooms of its own sockets; the socket URL carries `project`, so a proxy can send a project's sockets to one process (Caddy `lb_policy query project`).

**Pros**:
- Nothing new to run; nothing written; one hop through memory.
- The shipped stack (one process) is correct with no setup.

**Cons**:
- With several processes and no affinity, a room splits silently.
- A restart drops every room.

#### Option 2: a Postgres `LISTEN`/`NOTIFY` backplane

Each process listens on one channel; broadcasts and presence changes are sent as notifications, and each process heartbeats its members so the others can drop a dead process's members.

**Pros**:
- Rooms are whole across processes with no new service.

**Cons**:
- Every cursor move passes through the shared database's single notification queue, which serializes notifying commits and competes with every tenant's queries; payloads are capped at 8,000 bytes.
- Heartbeats, timeouts and roster sync are a distributed protocol to build and test; a missed heartbeat shows ghosts or drops live members.

#### Option 3: write broadcasts and presence changes to the event log

Treat them like row events.

**Pros**:
- Ordering and fan out come for free.

**Cons**:
- Breaks "never stored", fills the log and its 24 hour retention with signals, and puts payloads where the audit and webhook readers can see them.

## Rationale

Room rules go in the Realtime module (Option A) because the rule the project lives by is that a bounded context owns its language and its tables, and nothing about a room needs the migration planner: there is no policy to compile and no data to protect in Postgres. Option A still gives every property the table rules have that matters here: a role mark, an event and an audit row in one transaction, the dispatcher applying the change at its place in the log, and an agent needing `admin`. Reusing `Principal` (its parser, its limit of 50 and its `Matches`) keeps the two kinds of rule reading the same, and gives `owner` a natural room meaning (the caller's ID is in the room name), which is what direct message and inbox rooms need.

Rooms per process (Option 1) is the boring answer that fits the forces: the scope forbids storing broadcasts, which rules out Option 3, and Option 2 would load the one database every tenant shares with high frequency, low value traffic, and adds a heartbeat protocol whose failure modes are ghosts and lost members. The shipped stack is one process, and the socket URL already names the project, so an operator who runs several processes has a one line proxy setting that keeps rooms whole. Saying this plainly in the docs, and pinning it with a two host test, is better than a half working backplane. The scale path stays open: a backplane slots in behind `RoomRegistry` without changing the protocol or the rules.

Checking room access at subscribe and at every rule or label change, rather than per delivery, follows the way spec 0042 already applies label and rule changes in log order, and turns a lost right into a visible `unsubscribed` instead of a socket that silently goes quiet. Refusing one over limit message instead of closing the socket matches how these channels are used: bursts of cursor moves are normal, and spec 0042's inbound window still closes a client that floods everything.

## References

**Project sources**:
- Spec 0042 (the connection, dispatcher, join barrier, close codes, limits, rules cache)
- Spec 0030 (`Principal`, `PermissionRules`, `PermissionCaller`)
- Spec 0033 (agents need `admin` to apply rules)
- Spec 0041 (the bucket endpoints this spec's endpoints follow)
- `AGENTS.md` (bounded contexts own their tables; every state change writes its outbox event and audit row)

**Practices & standards**:
- Presence as server held, per connection state cleaned up on disconnect, with server vouched identity
- Sticky routing by tenant for in memory, connection bound state
