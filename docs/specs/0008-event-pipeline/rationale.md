# 0008. Rationale: Event pipeline

The build spec is [index.md](index.md). This file holds the reasoning. `/develop` does not need it.

## Context

The design spec promises "one event pipeline, many consumers": any state change writes an event in the same transaction, and a worker fans it out to realtime, webhooks, function triggers and email. Spec 0001 chose Orvano's own Postgres queue for this and accepted the cost in plain words: the queue's correctness is now Orvano's job. Spec 0005 built the write side (the `core.outbox_events` table and its writer) and spec 0007 built the catalog of event types. Nothing reads the outbox yet. Every feature from M2 onward that sends a webhook, an email or a live update depends on what does.

Spec 0001 handed this feature a list: the table shapes, the lease and its timeout, retries, what happens to work that keeps failing, cron parsing, cleanup, and how the worker wakes up. It also named three hazards.

Forces that shape the answer:

- **IDs are made before commit.** An outbox row gets its ID when it is written, and transactions commit in a different order than they write. A reader that asks for "rows after the last one I saw" can pass a row that commits a moment later, and never see it. Realtime resume reads exactly that way.
- **Two write paths.** Platform changes go through EF Core as the app login. Tenant changes go through raw Npgsql under a project role that has no rights in `core`. The outbox writer already serves both. Whatever is added must not hand tenant roles a way to forge or read events.
- **The app login can only insert into the outbox** (spec 0005, AC-14), and the project wall refuses any read of a table with a `project_id` when no project is set. The worker has to read every project's events.
- **One process, one small server.** The worker shares 2 vCPUs with the API. Queue tables are the busiest tables in the database and bloat fast when rows are updated and deleted all day.
- **Restore is a supported path.** Spec 0005 promises that a backup restored onto a new server works with no repair by hand. Anything that depends on the old server's transaction counter breaks that.
- **Consumers differ.** Realtime wants an ordered stream it can resume. Webhooks need 24 hours of retries per delivery. Function triggers and email need a job that runs once and is retried. They arrive in four different milestones, so the pipeline has to be proven before any of them exists.
- **Nobody is on call.** A self hosted instance may run for weeks unwatched. Work that fails must not block other work, and must not vanish.
- **Tests use a fake clock** (`TimeProvider`), and every earlier spec passes time as a value. A queue that reads the database clock cannot be tested the same way.

Not deciding means the first consumer feature invents its own delivery loop, the next one invents another, and the late commit hazard is found in production by a realtime client that misses a row.

## Options considered

### Option 1: A relay into an ordered log, a bookmark per consumer, and a leased job queue

One relay moves committed outbox rows into an append only table and numbers them. Each consumer follows the log with its own bookmark, and its handler turns events into jobs inside the bookmark's transaction. Jobs are claimed with `SKIP LOCKED` under a lease, retried with a growing wait, and marked dead when they run out of tries.

**Pros**:
- A late commit cannot be skipped: the relay takes whatever is committed, and readers follow numbers the relay gave out in order.
- Consumers are isolated. A broken one holds only its own bookmark.
- Nothing is queued when nobody listens: the handler decides, in the database, whether an event needs a job.
- The outbox stays tiny and insert only; the log is append only and trimmed from one end, which is the cheapest shape for vacuum.
- Realtime gets the ordered, resumable stream it needs from the same table.

**Cons**:
- Each event is written and deleted twice.
- Two retry mechanisms: per event on a bookmark, per job in the queue.
- Three loops and a scheduler to build and test, where a library would bring them.

### Option 2: The relay makes one job per event and consumer

The relay (or a dispatcher behind it) inserts a job for every event and every durable consumer. All handling is a job. Realtime reads the log directly.

**Pros**:
- One retry mechanism and one dead state for everything.
- The simplest thing to explain: every piece of work is a job.

**Cons**:
- A busy table makes two or three jobs per row event even when no webhook and no function listens. To avoid that, the dispatcher has to know who listens, which is the consumer's knowledge, read inside a transaction: Option 1 by another road.
- Order within a consumer is lost, because jobs run side by side.
- The jobs table, already the busiest, takes the full event volume.

### Option 3: Number the rows in place

No second table. The relay stamps a position onto each outbox row, and readers follow it. Rows are deleted later by a trim.

**Pros**:
- One table less, and one write less per event than Option 1.

**Cons**:
- Every event row is updated once, on an indexed column, which leaves a dead row version behind each time. That is the bloat pattern queue tables are known for.
- The app login needs update and select rights on the outbox, which gives up spec 0005's insert only promise.
- The write side and the read side share one table, so its shape can never suit both.

### Option 4: A transaction ID watermark, no relay

Each outbox row stores the ID of the transaction that wrote it. Readers only read rows whose transaction ID is below the oldest transaction still running, so nothing can commit behind them.

**Pros**:
- The fewest writes: one insert and one delete per event, and no relay at all.
- No single writer to serialize on.

**Cons**:
- One long transaction anywhere in the database stalls every consumer until it ends.
- Transaction IDs start over on a new server. After a restore, stored IDs can be ahead of the new counter, and events are then held back or skipped. That breaks a path spec 0005 promises.
- A position made of two values (transaction ID and row ID) is awkward to hand to a realtime client as "the last event I saw".

## Rationale

The late commit hazard and the restore promise decide the first question. Option 4 is the leanest but fails the restore force outright, and it turns any long transaction into an outage of delivery. Option 3 fixes order but pays for it with an update on every row of the busiest table and with the insert only promise. Option 1 pays one extra insert and delete per event and gets a tiny outbox, an append only log, positions that survive a restore, and a log table whose shape belongs to this feature, which is what spec 0005 expected when it wrote that feature 10 keeps "delivery, retries, ordering and cleanup in its own tables".

Between Options 1 and 2, the deciding force is that consumers differ. Realtime needs order, and only a log gives it. Webhooks and function triggers need to know, per project, whether anyone listens, and that knowledge lives in their own tables. A bookmark per consumer lets each one answer inside its own transaction and queue only the work that is real. Option 2's single mechanism is attractive, and it is why the handler rule is strict: a consumer does database work only, so its failures are rare and its retry logic stays small, while everything slow or outside the process is a job with the full retry policy.

On the small server, the shape of the tables matters as much as the algorithm: done jobs are deleted, the outbox is emptied within a second, and the log is trimmed from its old end in batches. That is also why partitions are the runner up and not the choice. They are the better tool at high volume, and they bring partition upkeep that a single server does not need yet. The metrics say when that changes.

The in process signal follows from "one process": it costs nothing in the database, where `NOTIFY` takes a global lock at every commit that sends one, and in Orvano nearly every write would. The 1 second poll makes the signal an optimization and not a dependency, which is also what keeps the design correct with several instances later.

Parking over blocking follows from "nobody is on call". A blocked consumer on an unwatched server means every later webhook waits for a human. A parked event is one skipped delivery that is recorded in full and can be replayed.

The engineer chose the recommended option on every question, so there is no preference to weigh against the design.

### Smaller calls

| Call | Pick | Runner up | Why |
|---|---|---|---|
| Where positions come from | A counter row the relay locks | A sequence and an advisory lock | No gaps, so a consumer reads a fixed window, and the same lock keeps relays in line |
| How a job is held | A lease with a heartbeat | An open transaction for the whole job | A 5 minute job must not hold a connection and a transaction; a lease also survives a pooler |
| When a try is counted | At claim | At failure | A job that kills the process would otherwise loop forever |
| The clock | `TimeProvider`, passed in | `now()` in SQL | Tests control time; the repo already works this way |
| Consumer tries | 5, with waits of 1, 5, 25 and 125 seconds | Use the job policy | A handler only fails on a bug or a database fault; a long wait would only delay everything behind it |
| A new consumer | Starts at the head | Starts at the oldest kept event | Events from before the feature existed were never meant for it |
| Trim against a lagging consumer | Never pass its bookmark | Trim by age only | Silent loss is worse than a loud, growing log |
| Unknown job kind | Stays queued | Dead at once | An upgrade or a downgrade should not kill work the other version knows |
| Dead events | Carry a full copy | Point at the log | The log trims after 24 hours; a dead event is kept 7 days |
| Schedule time zone | Stored now, default `UTC` | Add when function triggers ask | Old rows would have no zone to fall back on |
| Cron parser | Cronos | NCrontab | Time zones and daylight saving shifts are handled by the library |
| The idempotency sweep | Left alone | Interval schedules in the scheduler | Its 10 second floor is below cron's one minute, and a missed sweep costs nothing |
| Worker access | Exempt tables, two functions | Functions for every step | The strictest shape makes every queue tweak a migration, and it does not stop SQL injection on the app login either (spec 0005 says so) |
| Trace context on events and jobs | Not yet | Add columns now | Feature 97 owns tracing export and can add nullable columns then |
| Fairness between projects | Not yet | A cap per project and kind | No consumer exists to measure; webhooks is the first that needs it |
