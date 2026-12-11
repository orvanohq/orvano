# 0050. Realtime console: rationale

The decision record behind [index.md](index.md). `/develop` builds from the index; this file says why.

## Context

Feature 53 (`docs/scope/realtime.md`, M4) asks for "a window into what is flowing right now": a live event inspector and the active connection count on the console's Realtime page, which so far holds only the room rules (spec 0044). The design spec lists both for the console and nothing else.

Realtime has firm rules that shape any window into it. It writes nothing (spec 0042 AC-18), keeps no state shared between processes (each process reads the shared event log and holds its own sockets), never reads a cookie on the socket so a hostile page has no ambient credential to ride (spec 0042), checks every event per subscriber against the same rules as REST, and sends a fixed, minimized shape (no actor, no old owner, a deleted row as its ID). Presence and broadcast live only in the memory of the process that holds the socket, and broadcasts are never stored (spec 0044). A resume reads missed events back from `core.events` by project and position (spec 0046), behind a signed cursor.

The console is a static export that talks to Orvano only through `management` endpoints with the session cookie, the `Orvano-Project` header and a CSRF header on unsafe calls (specs 0003, 0010, 0012). Console accounts are platform members with a role (viewer, developer, admin; spec 0011), not end users, so a table's rules (`users`, `owner`, `label:`) say nothing about them; members bypass rules on every `management` read (spec 0030). `Authorize` refuses every unsafe method from a viewer. The SQL console (spec 0039) set the precedent for a broad, read only operator tool: developer and up, and an audit row with no event for every run.

The forces: the inspector must show nothing an operator's role should not see, and must be written down and audited if it bypasses rules; it must not let a busy project or a forgotten tab load the server; the count must be honest about being per process; and nothing in realtime's delivery path may change for it, since that path is the Beta tier's isolation boundary.

## Options considered

### Option 1: The console on the realtime socket with an inspector ticket

A `management` endpoint mints a short lived ticket for the console session; the console opens `/v1/realtime`, sends the ticket in `auth`, and the socket treats it as a new caller kind (an operator, bypass), subscribing to channels like any client. The count could come over the same socket.

**Pros**:
- Truly live, with the socket's own delivery and backpressure.
- Shows exactly what the socket sends, through the very same path.

**Cons**:
- A fourth credential kind on the socket: an `ICredentialCheck`, parity tests, renew and expiry rules, and a bypass caller reachable from the socket that the Beta suite must prove contained.
- Per process: the console sees only the events its process dispatches, which is every event, but its socket counts against the project's caps and shows up in its own connection count.
- A ticket in the first message is one more secret flowing through the browser.

### Option 2: An audited operator view read from the log by short polls (chosen)

`realtime_inspector.open` (developer, audit row) returns a signed cursor at the log head; the console polls `realtime_inspector.read`, which reads the project's window of `core.events` and builds each event with the socket's bypass body. The count is a `management` read of the answering process's registry.

**Pros**:
- No change to the socket or the dispatcher; reuses the project window read, the body builder and the cursor construction already proven by resume.
- Stateless and process independent: any process can answer any read, and an abandoned inspector costs nothing.
- Every bound is explicit per call (scan, events, bytes, concurrency, lifetime).

**Cons**:
- Up to a second of delay, and several small reads per second on a busy project.
- An extra audited step (open) before reading.

### Option 3: A streaming `management` endpoint (server sent events over fetch)

One long `GET` that streams events as they are dispatched, read with `fetch` and a stream reader because `EventSource` cannot send `Orvano-Project`.

**Pros**:
- Live with one request, no polling.

**Cons**:
- A long lived request through the `/v1` pipeline, which assumes short requests (idempotency, rate limits, timeouts), and through Caddy's buffering.
- The console's transport and the generated SDK have no streaming support, so it needs a hand written path the console rules forbid ("never a bare fetch").
- Ties a request to one process for its life, holding memory per watcher.

### Option 4: A "view as" inspector instead of an operator view

The inspector asks for a caller (a guest or a user) and shows only what that caller would get, through the shared matcher, never bypassing rules.

**Pros**:
- No bypass view at all; a great tool for debugging rules.

**Cons**:
- Does not answer "what is flowing": a guest sees little, and a user sees their slice.
- Needs the user's current labels from Auth through a new contract and more tests; better as a second mode on top of the operator view.

## Rationale

Option 2 keeps the realtime delivery path exactly as the Beta suites of specs 0042, 0044 and 0046 proved it, which matters more than a second of latency in a debugging tool. The log already holds every event realtime sends, ordered and shared by every process, and spec 0046 added the per project window read with a scan bound; reading it behind a signed cursor makes the inspector stateless, bounded per call, and correct behind any number of processes, which a socket or stream tied to one process is not. Building each event with `EventDelivery`'s bypass body means the inspector cannot drift from the socket's shapes or reveal what the socket hides.

The signed cursor is what makes the audit row mean something: log positions are small rising numbers, so without a tag any developer could read back the retained log with no audited start. Binding the cursor to the project and the account, and its session start to an hour, ties every read to one audited open.

The operator view is deliberate: a console member is not in any table rule, members already bypass on `management` reads, and a view filtered by some guessed caller would not show what is flowing. Because it is a continuous feed across every table, bucket and user, it follows the SQL console: developers and admins only, and audited. One audit row per start (fail closed), not per read, records who watched and when without a row a second; the one hour lifetime, bound into the cursor, keeps that row meaningful. Viewers keep the count, which reveals nothing about data.

The count from process memory is what the brief asks for and matches how presence works; realtime has no shared state to count across processes, and writing counts to a table would break the rule that realtime writes nothing. Spec 0044 already routes a project's sockets to one process in multi process setups, so in a correct setup the per process count is the project's count, and the answer says `scope: "process"` so nobody reads it as a cluster total. Presence and broadcast stay out of the inspector because they are never stored and listening to every room would make the console a rule free eavesdropper.

