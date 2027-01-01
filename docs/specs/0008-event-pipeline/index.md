# 0008. Event pipeline: a relay into an ordered log, a bookmark per consumer, a leased job queue and a cron scheduler

**Date**: 2026-11-30
**Status**: Accepted

> Amended 2026-12-02 by [spec 0014](../0014-audit-log/index.md): `core.audit_events` joins the wall test's exempt list (admins read the audit log across projects), guarded by `AuditTableAllowListTests`; the exempt list is the four pipeline tables, the data keys and the audit log.

> Amended 2026-12-08 by [spec 0032](../0032-rows-api/index.md): the envelope's `actor.type` gains `anonymous` (with `id` `null`), for a guest's row write; the `core.outbox_events`, `core.events` and `core.dead_events` checks allow it.

> Amended 2026-12-10 by [spec 0042](../0042-realtime-connection-events/index.md): realtime is the first outside reader of `IEventLog` and holds no bookmark (the handed row is done). `IEventLog` gains `ReadWindowAsync(after, upTo, types)`, a position window filtered by type so events no reader wants are never parsed, and `GetTailAsync`, the lowest position still in the log, for the trim check.

> Amended 2026-12-10 by [spec 0046](../0046-realtime-resume/index.md): `IEventLog` gains `ReadProjectWindowAsync(project, after, upTo, types, limit)`, one project's events of the wanted types in position order, at most `limit` rows, for a realtime resume. It is a range scan on the primary key filtered by project (no new index), bounded by `Realtime:ResumeMaxScan`. The two minute resume window of the design spec is now a setting (`Realtime:ResumeWindow`), far below the 24 hour retention.

> Amended 2026-12-31: *Errors in a loop* (under *The scheduler*) says what an error outside a handler does: no single error ends a consumer, the relay, the job runner, its heartbeat or the scheduler for good or in silence. A failed event counts its try from the bookmark as it is when the failure is recorded, so two instances that fail on one event count two tries.

## Summary

This spec builds the one pipeline that carries every event and every piece of background work in Orvano. A small relay moves committed outbox rows into an ordered log, each consumer (webhooks, function triggers, email, realtime) follows that log with its own bookmark, and slow or outside work runs as jobs in a queue with leases (a time limited claim on a job), retries and a dead state. A scheduler adds jobs from cron lines. For building, this means six new tables and two database functions in `core`, four background services in the `orvano` process, one new package (Cronos, a cron parser), and two new fields on the delivered event (`resource` and `actor`).

## Requirements

**User stories**:
- As a contributor building webhooks, function triggers, email or realtime, I want one way to receive events and one way to run background work with retries, so that I only write my handler.
- As a self hoster, I want events and background work to survive a restart or a crash with nothing lost, so that a webhook or an email is never dropped in silence.
- As a self hoster on a 2 vCPU server, I want the queue tables to stay small by themselves, so that I never clean them by hand.
- As an app developer receiving an event, I want it to say what it is about and who caused it, so that I can route it without a second lookup.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: A job added with `IJobQueue.EnqueueAsync` and a schedule changed with `IScheduler` commit or roll back with the caller's transaction, exactly like an outbox event. Both refuse to work without the caller's open transaction on the same connection. Both mark the request's `Idempotency-Key` committed, like the outbox writer. After a dry run (spec 0006) none of the three exist and no signal was pulsed, and Postgres refuses to commit a transaction that added a job or changed a schedule during a dry run.
- **AC-2**: Every committed row of `core.outbox_events` is moved into `core.events` exactly once and deleted from the outbox in the same transaction. Positions start at 1 and rise by 1 with no gaps. Two events written in one transaction keep their write order. An event whose transaction commits late (it was still open while an event written after it was already moved) gets a later position, and a reader that reads "everything after position N" never skips it.
- **AC-3**: A delivered event has `id`, `type`, `resource`, `organization_id`, `project_id`, `actor` (`type` and `id`), `occurred_at` and `payload`. `actor.id` is the prefixed ID that fits the actor type (`acc_`, `usr_`, `key_` or `agt_`) and is `null` for `system`. An `EventDefinition` may declare a resource noun (such as `table`); the outbox writer then requires a resource name, and refuses one for a definition without the noun. `EventTopic.Of("db.row.created", "posts")` gives `db.posts.created`, and with no resource the topic is the type. `contract/events.yaml` shows the new envelope, and each event entry carries `resource`.
- **AC-4**: A consumer registered with `AddEventConsumer` receives every event of its types, in position order, at least once. The handler's database work and the move of the bookmark commit together: when the handler throws, none of its work stays and the same events come again. A consumer registered for the first time starts at the head of the log and gets no older events.
- **AC-5**: A consumer whose handler fails, or is slow, does not delay any other consumer.
- **AC-6**: After a batch fails, its events are handled one at a time. An event whose handler fails `Events:ConsumerMaxAttempts` times (default 5, with waits of 1, 5, 25 and 125 seconds between tries) is parked: a full copy with the error goes into `core.dead_events`, an error is logged, and the consumer goes on with the next event. `IPipelineAdmin.ReplayDeadEventAsync` runs the handler for a parked event again and removes the row when it succeeds.
- **AC-7**: With the worker running and three consumers registered, every one of them sees an event within 2 seconds of the commit even when every poll interval is set to 1 minute (the in process signal did it), and also when the signals are switched off and the poll interval is 200 milliseconds (the poll did it). This holds for a commit through each of the three commit points.
- **AC-8**: A job of a registered kind runs once it is due. Its handler gets the payload, the job ID, the try number, the job's organization and project, and a scope whose actor is `system`. A job with a later `run_at` waits until then. When it finishes well, its row is deleted. A second job with the same `dedupe_key` is not added (the call returns `null`) while the first is queued or running. A job whose kind has no handler in this process is left in the queue untouched, and a warning is logged once per kind.
- **AC-9**: A job that fails is tried again after a wait of `min(MaxRetryDelay, FirstRetryDelay × BackoffFactor^(n-1))` after its nth failed try, moved by a random factor between 0.8 and 1.2. The default is 8 tries with waits of 5, 20, 80 and 320 seconds, then 900 seconds three times (about 52 minutes in all). After the last try the job is `dead`, with `last_error` and `dead_at` set. A handler that throws `PermanentJobException`, or a payload that cannot be read, makes the job dead at once. `JobRetryException(delay)` sets the wait itself, and on the last try the job is dead all the same. A handler that runs past its timeout (default 5 minutes) is cancelled and counts as a failed try, and its slot is freed even when the handler ignores the cancellation.
- **AC-10**: A job whose worker died is run again. While a job runs, its lease is renewed every third of `Jobs:Lease` (default 60 seconds), so a job longer than the lease is not run twice. When a lease runs out, the job goes back to `queued` with the normal wait and its try stays counted, so a job that kills its worker on every try ends up `dead`. Finishing, failing or renewing a job with a lock token that is no longer current changes nothing, and a run whose token is no longer current is cancelled, also when the same process has claimed the job again.
- **AC-11**: Stop the host with rows still in the outbox, events not yet handled, queued jobs and one running job, then start a new host on the same database: every event reaches every consumer and every job runs. On a clean stop, running jobs get `Jobs:ShutdownGrace` (default 15 seconds) to finish; a job cancelled by the stop goes back to `queued` without losing a try, unless it still ends well within 6 seconds (2027-01-01).
- **AC-12**: One process never runs more than `Jobs:Concurrency` jobs at once (default 8), and never more of one kind than that kind's `MaxConcurrency`. Two workers on one database never run the same job at the same time.
- **AC-13**: A schedule has a 5 field cron line and an IANA time zone (default `UTC`). Within 5 seconds of each due time the scheduler adds one job and moves `next_run_at`, in one transaction. While the schedule's previous job is still queued or running, the run is skipped and counted. After downtime that missed any number of runs, exactly one job is added at startup. A cron line or time zone that cannot be read is refused with an `ArgumentException` that says what is wrong. Schedules declared in code with `AddSchedule` exist after startup with every field as declared, and a code schedule that is no longer declared is removed. A stored schedule whose job kind this process does not know, or whose cron line no longer parses, never delays any other schedule.
- **AC-14**: The job `events.trim` (every 10 minutes) deletes events recorded more than `Events:Retention` ago (default 24 hours), and never an event after the lowest bookmark of a registered consumer (an event a consumer has not handled yet). When a consumer is further behind than the retention, each run logs an error that names it. The job `pipeline.trim_dead` (hourly) deletes dead jobs and parked events older than `Jobs:DeadRetention` and `Events:DeadRetention` (default 7 days each). `IPipelineAdmin.RetryDeadJobAsync` puts a dead job back to `queued` with its tries reset and its error cleared.
- **AC-15**: The app login can still only insert into `core.outbox_events` (spec 0005 AC-14 holds unchanged). It can only select from `core.events` and `core.event_log_state`, and can run `core.relay_outbox` and `core.trim_events`; `PUBLIC` cannot run them. A project role can reach none of the pipeline tables or functions. The project wall convention test names exactly four exempt tables (`core.events`, `core.dead_events`, `core.jobs`, `core.schedules`), and a source scan test over `server/src` fails when a file names one of the tables `events`, `event_log_state`, `event_cursors`, `dead_events`, `jobs` or `schedules` of the schema `core` outside the allow list under *Security model*.
- **AC-16**: Every setting under `Events`, `Jobs` and `Scheduler` is checked at startup, and a bad value stops the host with an error that names the setting. In contract mode (spec 0007) none of the four services run. A test host can leave them out and drive each step by hand.
- **AC-17**: The meter `Orvano.Pipeline` reports the instruments listed under *Observability*. A parked event and a dead job are each logged once at `Error` with their IDs, kind or consumer, and the error text. No log line or metric carries an event payload or a job payload.
- **AC-18**: The docs page `/docs/concepts/events/` explains the envelope, the topic rule, the order and at least once promises and the retention, with the compiled sample `event-topic.ts`. `contract/` is regenerated. `dotnet publish cli/Orvano.Cli -c Release -r <rid>` still succeeds with no trim or AOT warning, and every existing suite still passes.

## Decision

**Chosen option**: Option 1: a relay into an ordered log, a bookmark per consumer, and a leased job queue with a cron scheduler

A single relay moves committed outbox rows into the append only table `core.events` and numbers them; each durable consumer reads that log from its own bookmark and turns events into jobs inside the same transaction; jobs run under a lease with retries and a dead state; a scheduler adds jobs from cron lines.

**Implementation skills**: `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`)

Where this spec and the `postgresql-best-practices` skill differ, this spec wins: the four pipeline tables that carry `project_id` have no row level security, because the worker reads across projects by design.

Your answers, fixed as requirements:

- **Event order**: a relay moves outbox rows into a log and numbers them.
- **Fan out**: one bookmark per consumer. The handler runs in the bookmark's transaction and does database work only.
- **Wakeups**: an in process signal after commit, with a 1 second poll as the safety net.
- **Bad events**: parked after a set number of tries, and the consumer moves on.
- **Job retries**: 8 tries over about an hour by default; each kind can set its own.
- **Done jobs**: deleted.
- **Dead jobs**: kept 7 days, then trimmed.
- **Visibility**: metrics and logs, plus an internal service to retry a dead job or replay a parked event. No API and no console page in this feature.
- **Cron parser**: Cronos.
- **Missed runs**: run once, late.
- **Log keep time**: 24 hours.
- **Actor**: type and prefixed ID in the envelope, no name.
- **Topic name**: an optional `resource` on the outbox row, the log and the envelope.
- **Worker access**: the pipeline tables are exempt from the project wall; the relay and the trim are database functions.
- **Key sweep**: the idempotency sweep of spec 0006 stays as it is.
- **Agent skills for Cronos**: declined.

Calls this spec makes (the runner up is named for each):

- **Positions come from a counter row, not a sequence.** The relay locks the one row of `core.event_log_state`, which also keeps two relays from running at once. Positions have no gaps, so a consumer can read a fixed window. Runner up: a sequence plus an advisory lock, which leaves holes.
- **Jobs run under a lease, and a try is counted when the job is claimed.** A job that kills the process still uses up its tries. Runner up: holding a database transaction open for the whole job, which ties up a connection and bloats tables during a 5 minute build.
- **Every stored "now" comes from `TimeProvider` and is passed in as a parameter.** No statement of the pipeline calls `now()`, so a test with a fake clock controls what is written and compared. Waits (polls, retry delays, the timeout, the heartbeat) run on real timers, because the test clock does not drive timers; tests step the loops with the `...OnceAsync` methods instead of waiting. Runner up: the database clock. The cost: leases compare clocks of different instances, so they are safe only while the clocks differ by less than about two thirds of `Jobs:Lease`.
- **A consumer handler uses the connection it is given, with plain Npgsql.** That is what makes its work atomic with the bookmark. Runner up: free form handlers, which would make every delivery "at least once" for real.
- **A new consumer starts at the head.** Older events predate it. Runner up: start at the oldest kept event.
- **The trim never passes a registered consumer's bookmark.** At least once is the promise; a stuck consumer is loud (an error each run) instead of lossy. Runner up: trim by age only.
- **Cleanup is batched deletes plus per table autovacuum settings.** Runner up: one partition per day, which is the better shape at high volume and is more machinery than a single server needs today.
- **A job of an unknown kind stays queued.** After a downgrade or during an upgrade, the version that knows the kind picks it up. Runner up: dead at once.
- **A dead event carries a full copy of the event**, so it can be replayed after the log has trimmed the original.
- **Schedules store a time zone now**, default `UTC`. Adding it later would mean guessing what old rows meant.
- **No trace context on events or jobs yet, no job cancel call, no fairness between projects.** Each is handed to the feature that first needs it.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0005 | `core.outbox_events` has eight columns | Adds `seq bigint` (identity) and `resource text?` |
| Spec 0005 | `IOutboxWriter.WriteAsync<T>(connection, transaction, definition, organizationId, projectId, payload, occurredAt, ct)` | Gains `string? resource` after `projectId` |
| Spec 0005 | A schema registers insert only tables | It also registers read only tables and the functions the app login may run |
| Spec 0005 | The wall convention test: "Exempt: none yet" | Exempt: `core.events`, `core.dead_events`, `core.jobs`, `core.schedules`, each with its reason |
| Spec 0005 | Prefix registry has eleven prefixes | Adds `job` (`JobId`) and `sch` (`ScheduleId`), owner Infrastructure |
| Spec 0006 | The three commit points commit, or roll back in a dry run | After a real commit they also flush the wake signals. `UseOrvano` always adds a new `CommitSignalInterceptor`; `TenantTransaction` and `ChangeCommitter` take `CommitSignals` |
| Spec 0006 | The dry run backstop trigger is on `core.outbox_events` only | The same trigger is also on `core.jobs` and `core.schedules`; the job queue and the scheduler set `orvano.dry_run` and mark the idempotency key like the outbox writer |
| Spec 0006 | "Feature 10 may move the idempotency sweep onto its scheduler" | It stays a `BackgroundService`: its interval can be 10 seconds, below cron's one minute floor |
| Spec 0007 | `EventEnvelope(Id, Type, OrganizationId, ProjectId, OccurredAt, Payload)` | `EventEnvelope(Id, Type, Resource, OrganizationId, ProjectId, Actor, OccurredAt, Payload)` |
| Spec 0007 | `EventDefinition<T>(type, summary, description, typeInfo)` | Gains an optional `resource` noun; the catalog entry in `events.yaml` gains `resource` |
| Spec 0001 | Feature 10 owes the queue details and a crash and late commit test plan | Settled here (see *Critical test scenarios*) |
| Design spec | "The worker module reads the outbox and fans each event out" | A relay fills an ordered log; each consumer follows it with a bookmark; outside work runs as jobs |
| Design spec | Realtime resumes from "a short buffer (e.g. the last 2 minutes)" | The log keeps 24 hours; feature 50 decides how far back a client may resume |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `Directory.Packages.props`, `Orvano.Infrastructure.csproj` | Adds `Cronos` (current stable, pinned at build time) |
| `server/src/Orvano.Wire/Events/` | `EventEnvelope` (two new fields), `EventActor`, `EventTopic`, `EventDefinition` (the resource noun) |
| `server/src/Orvano.Wire/Ids/JobId.cs`, `ScheduleId.cs`, `OrvanoJsonContext.cs` | The two ID types; the new types join the context |
| `server/src/Orvano.Wire/Contract/EventCatalogDocument.cs` | `EventCatalogEntry` gains `Resource` |
| `server/src/Orvano.Infrastructure/Core/` | `CoreDbContext` gains the new tables (for migrations only); three migrations; `Writers.cs` (the `resource` parameter and the signal mark); `EventCatalog` checks the resource noun |
| `server/src/Orvano.Infrastructure/Events/` | `PipelineSignals`, `CommitSignals`, `OutboxRelayService`, `IEventLog` and `EventLog`, `RecordedEvent`, `IEventConsumer`, `EventConsumerContext`, `EventConsumerService`, `EventsOptions`, the `events.trim` job |
| `server/src/Orvano.Infrastructure/Jobs/` | `JobDefinition<T>`, `JobOptions`, `IJobHandler<T>`, `JobContext<T>`, `IJobQueue` and `JobQueue`, `JobRunnerService`, the two exceptions, `JobsOptions`, the `pipeline.trim_dead` job |
| `server/src/Orvano.Infrastructure/Scheduling/` | `IScheduler` and `Scheduler`, `ScheduleRequest<T>`, `CronSchedule`, `SchedulerService`, `SchedulerOptions` |
| `server/src/Orvano.Infrastructure/Pipeline/` | `AddOrvanoPipeline`, `AddEventConsumer`, `AddJob`, `AddSchedule`, `IPipelineAdmin`, `PipelineMetrics` |
| `server/src/Orvano.Infrastructure/Database/` | `DatabaseSchemaRegistration` and `DatabaseGrants` (read only tables, function grants); `TenantTransaction` and `TenantDatabase` take `CommitSignals`; `OrvanoDbContextOptions.UseOrvano` gains a `CommitSignals` parameter and always adds `CommitSignalInterceptor` |
| `server/src/Orvano.Infrastructure/Events/CommitSignalInterceptor.cs` | New: flushes after a real EF Core commit, clears marks on rollback |
| `server/src/Orvano.Infrastructure/Api/DryRun/DryRunContext.cs` | `ChangeCommitter` takes `CommitSignals` and flushes after a real commit |
| `server/src/Orvano.Infrastructure/Api/Contract/` | `WireSchemaRules` for `EventActor.Id`; the catalog writes `resource` |
| `server/src/Orvano.Host/Program.cs` | Calls `AddOrvanoPipeline`; sets `HostOptions.ShutdownTimeout` |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | Adds the `Orvano.Pipeline` meter |
| `server/src/Modules/Orvano.Modules.Projects/` | The provisioner passes `resource: null` |
| `server/tests/Orvano.IntegrationTests/Support/` | `OrvanoAppFactory` leaves the four services out unless a test asks for them; a test consumer and test jobs |
| `server/tests/` | `OutboxRelayTests`, `EventConsumerTests`, `JobQueueTests`, `JobRunnerTests`, `SchedulerTests`, `PipelineCleanupTests`, `PipelineRestartTests`, `PipelineAccessTests`; unit tests for `EventTopic`, `EventActor`, `CronSchedule` and the retry wait; the wall test's exempt list; `PipelineTableAllowListTests` in the architecture tests |
| `contract/events.yaml`, `contract/openapi.json` | Regenerated |
| `website/src/content/docs/docs/concepts/events.mdx`, `website/samples/typescript/event-topic.ts` | The docs page and its sample |

### Data model

All tables are in the schema `core`. Runtime code uses plain Npgsql; the EF Core model exists for the migrations. Every ID is a `uuid` made by the app. No pipeline table has a foreign key: the log is trimmed, and a deleted project must never block on the queue.

**`core.outbox_events`** (exists; two columns added)

| Column | Type | Notes |
|---|---|---|
| `seq` | `bigint GENERATED ALWAYS AS IDENTITY` | Write order. Unique index `ix_outbox_events_seq` |
| `resource` | `text` null | Check `ck_outbox_events_resource`: null or `^[a-z0-9_-]{1,63}$` |

**`core.event_log_state`** (one row)

| Column | Type | Notes |
|---|---|---|
| `id` | `boolean` PK, default `true`, check `id` | So there is exactly one row |
| `last_position` | `bigint` not null, default `0` | The highest position given out. The migration inserts the row |

**`core.events`** (the log)

| Column | Type | Notes |
|---|---|---|
| `position` | `bigint` PK | Given by the relay |
| `id` | `uuid` not null | The event ID. Unique index `ux_events_id` |
| `type` | `text` not null | |
| `resource` | `text` null | |
| `organization_id`, `project_id` | `uuid` null | |
| `actor_type` | `text` not null | |
| `actor_id` | `uuid` null | Check `ck_events_actor`, the same as on the outbox |
| `payload` | `jsonb` not null | |
| `occurred_at` | `timestamptz` not null | From the outbox row |
| `recorded_at` | `timestamptz` not null | When the relay moved it |

**`core.event_cursors`** (bookmarks)

| Column | Type | Notes |
|---|---|---|
| `consumer` | `text` PK | The consumer's name, `^[a-z][a-z0-9_]{0,62}$` |
| `position` | `bigint` not null | The last position handled |
| `single_until` | `bigint` null | Handle one event at a time until `position` reaches this |
| `attempts` | `integer` not null, default `0` | Failed tries on the event at `position + 1`, in single mode |
| `next_attempt_at` | `timestamptz` null | Do not try before this |
| `last_error` | `text` null | |
| `updated_at` | `timestamptz` not null | |

**`core.dead_events`** (parked events)

| Column | Type | Notes |
|---|---|---|
| `consumer`, `event_id` | `text`, `uuid` | Together the PK |
| `position`, `type`, `resource`, `organization_id`, `project_id`, `actor_type`, `actor_id`, `payload`, `occurred_at`, `recorded_at` | as in `core.events` | A full copy |
| `error` | `text` not null | |
| `attempts` | `integer` not null | |
| `failed_at` | `timestamptz` not null | Index `ix_dead_events_failed_at` |

**`core.jobs`**

| Column | Type | Notes |
|---|---|---|
| `id` | `uuid` PK | `JobId`, prefix `job` |
| `kind` | `text` not null | The same grammar as an event type, such as `events.trim` |
| `payload` | `jsonb` not null | `{}` when the kind has none. Never a secret |
| `organization_id`, `project_id` | `uuid` null | |
| `state` | `text` not null | Check: `queued`, `running` or `dead` |
| `run_at` | `timestamptz` not null | Not before this |
| `attempts` | `integer` not null, default `0` | Tries started |
| `locked_by` | `uuid` null | The worker's instance ID |
| `lock_token` | `uuid` null | New on every claim |
| `locked_until` | `timestamptz` null | The lease end |
| `dedupe_key` | `text` null | Up to 200 characters |
| `last_error` | `text` null | Up to 2000 characters |
| `created_at` | `timestamptz` not null | |
| `dead_at` | `timestamptz` null | |

Checks: `ck_jobs_lock` (the three lock columns are all set exactly when `state = 'running'`), `ck_jobs_dead` (`dead_at` is set exactly when `state = 'dead'`). Indexes: `ix_jobs_ready (kind, run_at, id) WHERE state = 'queued'`, `ix_jobs_running (locked_until) WHERE state = 'running'`, `ix_jobs_dead (dead_at) WHERE state = 'dead'`, and unique `ux_jobs_dedupe_key (dedupe_key) WHERE dedupe_key IS NOT NULL AND state <> 'dead'`.

**`core.schedules`**

| Column | Type | Notes |
|---|---|---|
| `id` | `uuid` PK | `ScheduleId`, prefix `sch` |
| `name` | `text` not null | 1 to 200 characters. Unique index `ux_schedules_name` |
| `source` | `text` not null | Check: `code` (declared with `AddSchedule`) or `data` (made at runtime) |
| `cron` | `text` not null | 5 fields |
| `time_zone` | `text` not null, default `UTC` | An IANA name |
| `job_kind` | `text` not null | |
| `payload` | `jsonb` not null | |
| `organization_id`, `project_id` | `uuid` null | Copied onto each job |
| `enabled` | `boolean` not null, default `true` | |
| `next_run_at` | `timestamptz` null | Null when disabled or when the cron line has no later time |
| `last_run_at` | `timestamptz` null | |
| `created_at`, `updated_at` | `timestamptz` not null | |

Index: `ix_schedules_due (next_run_at) WHERE enabled AND next_run_at IS NOT NULL`.

**Storage settings**, set in the migrations as starting values:

| Table | Settings |
|---|---|
| `core.outbox_events`, `core.jobs` | `autovacuum_vacuum_scale_factor = 0`, `autovacuum_vacuum_threshold = 1000`, `autovacuum_analyze_scale_factor = 0`, `autovacuum_analyze_threshold = 1000` |
| `core.jobs` | also `fillfactor = 70` |
| `core.event_cursors` | `fillfactor = 50` |
| `core.events` | `autovacuum_vacuum_scale_factor = 0.05` |

**Migrations**, sliced along the build plan: `AddEventPipeline` (the outbox columns, `event_log_state`, `events`, `event_cursors`, `jobs`, `core.relay_outbox`, the storage settings, and the dry run constraint trigger `jobs_dry_run_wall`, `AFTER INSERT` on `core.jobs`, calling the existing `core.refuse_dry_run_commit`), `AddDeadEvents`, `AddSchedules` (with `core.trim_events` and `schedules_dry_run_wall`, `AFTER INSERT OR UPDATE` on `core.schedules`).

**New types in `Orvano.Wire`**:

- `EventActor(ActorType Type, string? Id)` with `static EventActor From(ActorType type, Guid? id)`: `account` gives an `acc_` ID, `user` gives `usr_`, `api_key` gives `key_`, `agent` gives `agt_`, and `system` gives `null`. A missing ID for any other type throws.
- `EventEnvelope(EventId Id, string Type, string? Resource, OrganizationId? OrganizationId, ProjectId? ProjectId, EventActor Actor, DateTimeOffset OccurredAt, JsonElement Payload)`. In the contract every field is required; `resource`, `organization_id`, `project_id` and `actor.id` may be `null`. The schema of `actor.id` is a string with the pattern `^(acc|usr|key|agt)_[0-9a-hjkmnp-tv-z]{26}$`, or `null`.
- `EventTopic.Of(string type, string? resource)`: with no resource it returns the type. With a resource the type must have three parts, and the result is the first part, the resource and the third part, joined by dots. `EventTopic.IsValidResource(string?)` checks `^[a-z0-9_-]{1,63}$`.
- `EventDefinition.Resource` (`string?`): the noun the resource names, such as `table` or `bucket`, `^[a-z][a-z0-9_]*$`. The constructor of `EventDefinition<T>` takes it as an optional last parameter. `EventCatalog` stops startup when a definition with a resource noun has a two part type.
- `JobId` (`job`, kind "job", "a job") and `ScheduleId` (`sch`, kind "schedule", "a schedule"), shaped like every other ID type.

### State transitions

**A job**:

```
(enqueue) -> queued
queued  -> running   claimed: attempts + 1, a new lock_token, locked_until = now + Lease
running -> (deleted) the handler finished
running -> queued    the handler failed with tries left: run_at = now + wait
running -> dead      the last try failed, PermanentJobException, or a payload that cannot be read
running -> queued    the lease ran out with tries left: run_at = now + wait
running -> dead      the lease ran out and attempts has reached the kind's MaxAttempts
running -> queued    a clean stop cancelled it: attempts - 1, run_at = now
dead    -> queued    IPipelineAdmin.RetryDeadJobAsync: attempts = 0, run_at = now
dead    -> (deleted) pipeline.trim_dead, after Jobs:DeadRetention
```

**A bookmark**:

```
batch mode   -> batch mode    the window was handled: position = upper
batch mode   -> single mode   the handler threw: single_until = upper, nothing counted, try again at once
single mode  -> single mode   one event handled: position + 1, attempts = 0
single mode  -> single mode   one event failed: attempts + 1, next_attempt_at = now + wait
single mode  -> single mode   attempts reached ConsumerMaxAttempts: park the event, position + 1, attempts = 0
single mode  -> batch mode    position has reached single_until: single_until = null
```

### The relay

`OutboxRelayService` (a `BackgroundService`) waits for `DatabaseReadiness`, then loops: wait for the `Outbox` signal or `Events:PollInterval`, then call `SELECT core.relay_outbox($1, $2)` with `Events:RelayBatchSize` and the current time, again and again while it returns a full batch. When a call moved at least one row it pulses the `Events` signal. A failed call is logged at `Warning` and tried again after the poll interval.

```sql
CREATE FUNCTION core.relay_outbox(p_limit integer, p_now timestamptz) RETURNS integer
  LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE v_base bigint; v_count integer;
BEGIN
  IF NOT EXISTS (SELECT 1 FROM core.outbox_events) THEN
    RETURN 0;  -- idle: no lock, no write
  END IF;
  SELECT last_position INTO v_base FROM core.event_log_state WHERE id FOR UPDATE;
  WITH picked AS (
    SELECT seq FROM core.outbox_events ORDER BY seq LIMIT p_limit
  ), moved AS (
    DELETE FROM core.outbox_events o USING picked p WHERE o.seq = p.seq
    RETURNING o.seq, o.id, o.type, o.resource, o.organization_id, o.project_id, o.actor_type, o.actor_id, o.payload, o.occurred_at
  ), inserted AS (
    INSERT INTO core.events (position, id, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at, recorded_at)
    SELECT v_base + row_number() OVER (ORDER BY seq), id, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at, p_now
    FROM moved
    RETURNING 1
  )
  SELECT count(*) INTO v_count FROM inserted;
  IF v_count > 0 THEN
    UPDATE core.event_log_state SET last_position = v_base + v_count WHERE id;
  END IF;
  RETURN v_count;
END $$;
REVOKE ALL ON FUNCTION core.relay_outbox(integer, timestamptz) FROM PUBLIC;
```

Why this is safe: the function reads whatever is committed and never asks for "rows after the last one", so a late commit is simply picked up by a later call. The row lock on `event_log_state` makes relays run one after another (under READ COMMITTED a relay that waited on the lock reads the committed `last_position`, and its next statement sees the first relay's deletes), so positions become visible in order and a reader never sees position 12 before 11 exists. `row_number()` orders by the `seq` the delete returned, which keeps the write order of one transaction.

**The order promise**, as the docs state it: the log is one total order. Events of one transaction keep their write order. Two changes to the same row appear in the order they happened, as long as each transaction writes its event after the change it describes. That last part is a rule for every writer, and it is already how the provisioner works.

### The log reader

`IEventLog` (registered as a singleton, each call uses its own connection):

- `GetHeadAsync(ct)` returns `last_position`.
- `ReadAsync(long afterPosition, int limit, ct)` returns up to `limit` `RecordedEvent(long Position, DateTimeOffset RecordedAt, EventEnvelope Event)` in position order.
- `FindPositionAsync(EventId id, ct)` returns the position of an event, or `null` when it is unknown or already trimmed.
- `WaitForNewAsync(TimeSpan timeout, ct)` returns when the `Events` signal fires or the timeout passes.

The consumer service uses the same row mapping. Realtime (feature 49) is the first outside user.

### Consumers

A module declares a consumer and registers it with `services.AddEventConsumer<TConsumer>()`:

```csharp
public interface IEventConsumer
{
    string Name { get; }                                   // stable, such as "webhooks"
    IReadOnlyCollection<EventDefinition>? Types { get; }   // null means every type
    Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken);
}
```

`EventConsumerContext` carries `Connection`, `Transaction` and `UseProjectAsync(ProjectId projectId, ct)`, which sets `orvano.project_id` for the statements that follow, so the handler can read and write its module's walled tables one project at a time. Rules for a handler: use only the given connection and transaction, with plain Npgsql; do database work only (usually `IJobQueue.EnqueueAsync`); never call outside the process. Startup stops when two consumers share a name or a name breaks the grammar.

`EventConsumerService` waits for `DatabaseReadiness`, then for each registered consumer:

1. **Ensure the bookmark** (once, at start): `INSERT ... (consumer, last_position) ON CONFLICT (consumer) DO NOTHING`, so two instances starting together agree. When the row exists and its position is below the oldest kept event minus 1, move it to that event's position minus 1; when the log is empty and the position is below `last_position`, move it to `last_position`. Either way log a `Warning` with the number of events skipped (this happens only when a consumer was removed from the code for longer than the retention).
2. **Run one loop per consumer**, each in its own task with its own DI scope per round, whose tenant context is `Actor.System` with no organization and no project:
   1. Open a transaction. `SELECT ... FROM core.event_cursors WHERE consumer = $1 FOR UPDATE SKIP LOCKED`. No row means another instance holds it: wait a poll interval.
   2. When `next_attempt_at` is in the future, release and wait until then.
   3. Read the head. The window is `(position, upper]` with `upper = LEAST(head, position + size)`, where `size` is 1 in single mode and `Events:ConsumerBatchSize` otherwise. An empty window: release and wait for the `Events` signal or the poll interval.
   4. Read the events of the window whose type is in `Types` (`position > $1 AND position <= $2 AND ($3 IS NULL OR type = ANY($3))`, in position order).
   5. When there are any, call `HandleAsync`.
   6. Update the bookmark as the *State transitions* say, commit, flush the scope's signals.
   7. When the handler throws: roll back, then in a new transaction lock and read the bookmark again and apply the failure transition to what it holds now (another instance may have failed on the same event in between). Parking inserts the `core.dead_events` row and moves the bookmark in that same transaction. The wait before try `n + 1` is `5^(n-1)` seconds.

A failure to reach the database is not a handler failure: nothing is counted, and the loop tries again after the poll interval. The rule: an `NpgsqlException` whose `IsTransient` is true, or a connection that is no longer `Open` after the throw, is a database failure; every other exception is a handler failure and is counted.

### Wake signals

- `IPipelineSignals` (singleton, implemented by `PipelineSignals`) holds four signals: `Outbox`, `Events`, `Jobs` and `Schedules`. Each is a **broadcast**: it keeps a generation number that `Pulse()` raises. A waiter calls `WaitAsync(seenGeneration, timeout, ct)`, which returns at once when the generation is already above the one it saw, and otherwise when the next pulse comes or the timeout passes; it returns the new generation. So one pulse wakes every waiter (every consumer loop and every `IEventLog.WaitForNewAsync` caller), and a pulse that arrives while a loop is busy is not lost. `Outbox`, `Jobs` and `Schedules` have one waiter each, and work the same way.
- `CommitSignals` (scoped) collects marks during a transaction: the outbox writer marks `Outbox`, `IJobQueue.EnqueueAsync` marks `Jobs` when the job is due now, `IScheduler` marks `Schedules`. None of them marks during a dry run. `Flush()` pulses what was marked and clears the marks; `Clear()` drops them.
- The three shared commit points of spec 0006 call `Flush()` after a real commit, never after a dry run rollback: `TenantTransaction.CommitAsync` (its constructor takes `CommitSignals` beside `IDryRunContext`; `RollbackAsync` calls `Clear()`), `ChangeCommitter.CommitAsync`, and the new `CommitSignalInterceptor(CommitSignals, IDryRunContext?)`. `UseOrvano` always adds that interceptor (it gains a `CommitSignals` parameter, resolved in `AddOrvanoDbContext`). It overrides `TransactionCommitted` and `TransactionCommittedAsync` and flushes only when the dry run is not active, because EF Core still calls them after `DryRunCommitInterceptor` suppressed the commit; it overrides `TransactionRolledBack` and `TransactionRolledBackAsync` to call `Clear()`. The worker loops flush their own scope after each commit.
- A commit that misses the flush costs at most one poll interval, never an event.
- `Events:SignalsEnabled` does not exist. Tests replace `IPipelineSignals` with a recording one whose pulses do nothing, which also lets a test assert that a dry run pulsed nothing.

### The job queue

A module declares a kind and registers it with `services.AddJob<TPayload, THandler>(definition)`:

```csharp
public sealed class JobDefinition<T>(string kind, JsonTypeInfo<T> typeInfo, JobOptions? options = null);

public sealed record JobOptions
{
    public int MaxAttempts { get; init; } = 8;
    public TimeSpan FirstRetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    public double BackoffFactor { get; init; } = 4;
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
    public int? MaxConcurrency { get; init; }
}

public interface IJobHandler<T>
{
    Task HandleAsync(JobContext<T> job, CancellationToken cancellationToken);
}
```

`JobContext<T>` carries `Id`, `Payload`, `Attempt` (1 for the first try), `OrganizationId`, `ProjectId` and `CreatedAt`. Startup stops when two definitions share a kind, a kind breaks the event type grammar, or an option is out of range (`MaxAttempts` 1 to 100, delays and timeout above zero, `BackoffFactor` 1 to 10, `MaxConcurrency` 1 or more).

`IJobQueue.EnqueueAsync<T>(connection, transaction, JobDefinition<T> definition, T payload, EnqueueOptions? options, ct)` returns the new `JobId`, or `null` when `DedupeKey` already belongs to a queued or running job. `EnqueueOptions` carries `RunAt`, `DedupeKey`, `OrganizationId` and `ProjectId`. It throws `InvalidOperationException` without the caller's open transaction or for a definition that was not registered. Inside a tenant transaction, call it through `RunAsPlatformAsync`, like the outbox writer. It serializes the payload and calls the internal `EnqueueRawAsync(connection, transaction, string kind, string payloadJson, EnqueueOptions? options, ct)`, which the scheduler also uses with a schedule row's kind and raw payload. The raw call:

1. In a dry run, runs `SELECT set_config('orvano.dry_run', 'on', true)` first, like the outbox writer, so the backstop trigger refuses a stray commit.
2. Inserts:

```sql
INSERT INTO core.jobs (id, kind, payload, organization_id, project_id, state, run_at, attempts, dedupe_key, created_at)
VALUES ($1, $2, $3, $4, $5, 'queued', $6, 0, $7, $8)
ON CONFLICT (dedupe_key) WHERE dedupe_key IS NOT NULL AND state <> 'dead' DO NOTHING
RETURNING id;
```

   The `WHERE` after the conflict target repeats the index predicate, which Postgres needs to pick the partial unique index. No row returned means `null`.
3. Calls `IdempotencyClaim.MarkCommittedAsync(connection, transaction)`, so a handler whose only change is a job still marks its `Idempotency-Key`.
4. Marks `Jobs` on `CommitSignals` when the job is due now and no dry run is active.

`JobRunnerService` waits for `DatabaseReadiness`. Its instance ID is one `Guid.CreateVersion7()` made at process start. Each round (on the `Jobs` signal, when a running job ends, or after `Jobs:PollInterval`):

1. **Reap**: in one transaction, select up to 100 jobs with `state = 'running' AND locked_until < $now` `FOR UPDATE SKIP LOCKED` and move each as the *State transitions* say. A kind this process does not know goes back to `queued` with `run_at = now` and `attempts` unchanged. The error text is "The worker stopped while this job was running."
2. **Claim**: when there is room, one statement claims jobs. `room` for a kind is its `MaxConcurrency` minus what this process runs of it (or the free total when it has no cap); kinds with no room and unknown kinds are left out.

```sql
WITH picked AS (
  SELECT j.id
  FROM unnest($1::text[], $2::integer[]) AS k(kind, room)
  CROSS JOIN LATERAL (
    SELECT id, run_at FROM core.jobs
    WHERE state = 'queued' AND kind = k.kind AND run_at <= $3
    ORDER BY run_at, id LIMIT k.room
    FOR UPDATE SKIP LOCKED
  ) j
  ORDER BY j.run_at, j.id
  LIMIT $4
)
UPDATE core.jobs j
SET state = 'running', attempts = j.attempts + 1, locked_by = $5, lock_token = gen_random_uuid(), locked_until = $3 + $6
FROM picked WHERE j.id = picked.id
RETURNING j.id, j.kind, j.payload, j.organization_id, j.project_id, j.attempts, j.lock_token, j.created_at;
```

   `/develop` may reshape this statement as long as it keeps `SKIP LOCKED`, the room per kind, the total limit and the order by `run_at` then `id`.

3. **Run** each claimed job in its own task and DI scope. The in memory set of running jobs is keyed by `lock_token`, not by job ID. The tenant context is `Actor.System` with the job's organization and project. The cancellation token ends at the kind's `Timeout`, at a lost lease, or at shutdown. When the timeout passes and the handler has not returned 5 seconds later, the runner stops waiting for it: it records the failed try, frees the slot, and logs a `Warning` that the handler ignored its cancellation.
4. **Finish**: success deletes the row (`WHERE id = $1 AND lock_token = $2`). A failure updates it with the same condition. No row changed means the lease was taken over: log a `Warning` and do nothing else. When the run ended because the host is stopping, the task writes nothing; the clean stop below handles it.
5. **Heartbeat**, every third of `Jobs:Lease`: one statement renews by pairs, `UPDATE core.jobs j SET locked_until = $now + $lease FROM unnest($ids::uuid[], $tokens::uuid[]) AS r(id, token) WHERE j.id = r.id AND j.lock_token = r.token AND j.state = 'running' RETURNING j.lock_token`. A running entry whose token is not returned has lost its lease: cancel its token. This holds even when this same process has claimed that job again under a new token.

`last_error` is the exception's full type name, a colon and its message, cut to 2000 characters, with U+FFFD for a NUL or half a surrogate pair, which Postgres cannot store (2027-01-01). A timeout writes "The job ran longer than its timeout of {timeout}." Stack traces go to the log, not the table.

**Clean stop**: stop claiming, wait up to `Jobs:ShutdownGrace` for running jobs, cancel the rest, wait up to 6 seconds for those to end (2027-01-01: a handler may still write what it already did, such as an email the server took, and a job that ends well in that time is done), and put the others back (`state = 'queued'`, `attempts - 1`, `run_at = now`, lock columns null) with one statement on a fresh connection that matches each job by `(id, lock_token)`. A job that finished or failed normally inside the grace keeps that outcome. `Program.cs` sets `HostOptions.ShutdownTimeout` to the grace plus 10 seconds. The Compose file already gives `orvano` 30 seconds.

### The scheduler

`CronSchedule.TryParse(string cron, string timeZone, out CronSchedule? schedule, out string? error)` reads a 5 field cron line with Cronos (`CronExpression.Parse`, standard format) and finds the zone with `TimeZoneInfo.FindSystemTimeZoneById` (the `orvano` image is the `chiseled-extra` kind, which ships time zone data). `Next(DateTimeOffset after)` returns the next time strictly after `after`, in UTC, or `null`. Cronos decides what happens at a daylight saving shift: a skipped local time runs at the next valid moment, and a repeated one runs once.

`IScheduler`:

- `UpsertAsync<T>(connection, transaction, ScheduleRequest<T> request, ct)` returns the `ScheduleId`. `ScheduleRequest<T>` carries `Name`, `Cron`, `TimeZone` (default `UTC`), `Job` (a registered `JobDefinition<T>`), `Payload`, `OrganizationId`, `ProjectId` and `Enabled` (default `true`). A new row gets `source = 'data'`. On a change of `cron`, `time_zone` or `enabled`, `next_run_at` is worked out again from now. It throws `ArgumentException` with the parser's error text for a bad cron line or zone. Like the job queue, it sets `orvano.dry_run` first during a dry run, marks the idempotency claim, and marks `Schedules` only outside a dry run. It refuses a row whose `source` is `code`.
- `DeleteAsync(connection, transaction, string name, ct)` returns whether a row was deleted.

`services.AddSchedule<T>(name, cron, definition, payload, timeZone = "UTC")` declares a code schedule. A bad cron line stops startup.

`SchedulerService` waits for `DatabaseReadiness`. At start, in one transaction, it upserts every declared schedule with `source = 'code'` (`INSERT ... ON CONFLICT (name) DO UPDATE`; the code owns every field, so a declared schedule is always enabled and `next_run_at` is worked out again when `cron` or `time_zone` changed) and deletes `source = 'code'` rows whose name is no longer declared. Then every `Scheduler:PollInterval` (or on the `Schedules` signal), in one transaction:

1. Select up to 100 rows with `enabled AND next_run_at <= $now AND job_kind = ANY($known)`, where `$known` holds the kinds registered in this process, ordered by `next_run_at`, `FOR UPDATE SKIP LOCKED`.
2. For each: enqueue a job of `job_kind` with the row's payload, organization and project, and the dedupe key `schedule:<id as uuid>`. Then set `last_run_at = now` and `next_run_at = Next(now)`. Because the next time is worked out from now, any number of missed runs become one.
3. Commit and flush. A `null` from the enqueue means the previous job is still live: count it as skipped.

A row whose `job_kind` is not registered in this process is never selected, so it cannot hold up others; the gauge query (see *Observability*) reports it. A row whose cron line or zone no longer parses gets `next_run_at = null` in the same transaction and is logged at `Error` once, with its name; `UpsertAsync` with a valid line brings it back.

### Errors in a loop

An error outside a handler (Postgres refusing a write for a while because it only reads, a canceled statement, a bug) never ends a loop:

- **Inside a round**: the loop logs it, counts nothing, waits and goes on. The relay, the job runner, its heartbeat and gauge loops and the scheduler log a `Warning` and wait their usual interval. A consumer logs an `Error` and waits `Events:PollInterval`, then twice as long after each further error up to 30 seconds (or the poll interval when that is longer), and the next good round starts the wait over; so an error that lasts floods neither the log nor the database, though every consumer has a loop of its own.
- **Anything that still ends one of the four services**: `PipelineHost` watches each of them, logs an `Error` with the service's name and starts that service again after 1 second, then 2, 4 and so on up to 30. It does not stop the host: a stuck worker must not take the API down (*Observability*).

### Cleanup

```sql
CREATE FUNCTION core.trim_events(p_before timestamptz, p_consumers text[], p_limit integer) RETURNS integer
  LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog AS $$
  WITH gone AS (
    DELETE FROM core.events e
    USING (SELECT position FROM core.events ORDER BY position LIMIT p_limit) old
    WHERE e.position = old.position
      AND e.recorded_at < p_before
      AND e.position <= COALESCE((SELECT min(position) FROM core.event_cursors WHERE consumer = ANY(p_consumers)), 9223372036854775807)
    RETURNING 1
  )
  SELECT count(*)::integer FROM gone;
$$;
REVOKE ALL ON FUNCTION core.trim_events(timestamptz, text[], integer) FROM PUBLIC;
```

- **`events.trim`** (kind and schedule name; cron `*/10 * * * *`; `MaxConcurrency` 1): calls the function with `now - Events:Retention`, the names of the registered consumers and 5000, again while it returns 5000, at most 200 times per run. Then, for each registered consumer whose next event was recorded before the cutoff, it logs an `Error`: the consumer's name, how many events it is behind, and that the log is not trimmed past it.
- **`pipeline.trim_dead`** (cron `17 * * * *`; `MaxConcurrency` 1): deletes dead jobs with `dead_at` before `now - Jobs:DeadRetention` and parked events with `failed_at` before `now - Events:DeadRetention`, in batches of 1000.

`IPipelineAdmin` (for a later operations feature; nothing maps it to HTTP yet):

- `RetryDeadJobAsync(JobId id, ct)` sets `state = 'queued'`, `attempts = 0`, `run_at = now`, and clears `dead_at` and `last_error`. It returns `true` when a dead job went back to `queued`. It returns `false` when the job is not dead, or when a live job already holds its dedupe key (it catches SQLSTATE `23505` on `ux_jobs_dedupe_key`).
- `ReplayDeadEventAsync(string consumer, EventId id, ct)` runs that consumer's handler for the parked event in one transaction and deletes the `core.dead_events` row in it. It returns `false` when there is no such row, and lets the handler's exception through when it fails again.

### API surface

No HTTP endpoint. The surface is what a module calls in process:

| Surface | Project | Key inputs | Key outputs | Key errors |
|---|---|---|---|---|
| `IOutboxWriter.WriteAsync<T>` | Infrastructure | connection, transaction, definition, organization, project, `resource`, payload, time | one outbox row | `ArgumentException` when `resource` does not match the definition or breaks the grammar |
| `AddEventConsumer<T>()`, `IEventConsumer` | Infrastructure | a name, types, a handler | events in order, at least once | startup failure on a bad or repeated name |
| `IEventLog` | Infrastructure | a position or an event ID | events, the head, a position | none |
| `AddJob<T, THandler>(definition)`, `IJobHandler<T>` | Infrastructure | a kind, a payload type, options | the handler is run | startup failure on a bad or repeated kind |
| `IJobQueue.EnqueueAsync<T>` | Infrastructure | connection, transaction, definition, payload, options | `JobId` or `null` | `InvalidOperationException` (no transaction, kind not registered) |
| `PermanentJobException`, `JobRetryException(delay)` | Infrastructure | thrown by a handler | dead at once; a chosen wait | none |
| `AddSchedule<T>(...)`, `IScheduler` | Infrastructure | name, cron, time zone, job, payload | `ScheduleId`; a deleted flag | `ArgumentException` (cron or zone) |
| `CronSchedule.TryParse` | Infrastructure | cron, time zone | a schedule or an error text | none |
| `IPipelineAdmin` | Infrastructure | a job ID; a consumer and an event ID | a flag | the handler's exception on a failed replay |
| `EventTopic.Of`, `EventActor.From` | Wire | type and resource; actor type and ID | the topic; the actor | `ArgumentException` |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Write an event | `seq` | The identity column |
| Write an event | `resource` | The caller's parameter, checked against `definition.Resource` and the grammar |
| Relay | `position` | `event_log_state.last_position` plus `row_number()` over `seq` |
| Relay | `recorded_at` | `TimeProvider.GetUtcNow()`, read once per call and passed as `p_now` |
| Relay | The batch size | `Events:RelayBatchSize` |
| Deliver | `actor.id` | `EventActor.From(actor_type, actor_id)`: the prefix of the ID type that fits the actor type |
| Deliver | The window's `upper` | `LEAST(last_position, position + size)` |
| Deliver | The first bookmark of a new consumer | `event_log_state.last_position` at its first start |
| Deliver | The wait after a failed try | `5^(attempts - 1)` seconds, from the bookmark's `attempts` |
| Deliver | The handler's scope | `Actor.System`, no organization, no project; the handler sets a project with `UseProjectAsync` |
| Park | The copy of the event | The row read from `core.events` in that round |
| Park | `error` | The exception's full type name, a colon and its message, cut to 2000 characters |
| Enqueue | `id` | `JobId.New()` |
| Enqueue | `run_at`, `created_at` | `EnqueueOptions.RunAt` or now; now from `TimeProvider` |
| Enqueue | `organization_id`, `project_id`, `dedupe_key` | `EnqueueOptions` |
| Enqueue | `payload` | `JsonSerializer.Serialize(payload, definition.TypeInfo)` |
| Claim | `locked_by` | The runner's instance ID, one `Guid.CreateVersion7()` per process |
| Claim | `lock_token` | `gen_random_uuid()` per row |
| Claim | `locked_until` | Now plus `Jobs:Lease` |
| Claim | The room per kind and in total | `JobOptions.MaxConcurrency` and `Jobs:Concurrency`, minus what this process is running |
| Run a job | The handler's scope | `Actor.System` with the job row's organization and project; no request ID, no client IP |
| Fail a job | The wait | `min(MaxRetryDelay, FirstRetryDelay × BackoffFactor^(attempts - 1))` times a factor from `Random.Shared` between 0.8 and 1.2; or the delay of a `JobRetryException` |
| Fail a job | `MaxAttempts` and the other limits | The kind's `JobOptions` in the running process, read when the job fails (not stored on the row) |
| Fire a schedule | `next_run_at` | `CronSchedule.Next(now)` in the row's `time_zone` |
| Fire a schedule | The job's kind, payload, organization, project | The schedule row |
| Fire a schedule | The dedupe key | `schedule:` plus the schedule's `id` as a UUID |
| Fire a schedule | Which rows may fire | `job_kind` in the kinds registered in this process |
| Warn about an unknown kind | The kinds | `SELECT DISTINCT kind FROM core.jobs WHERE state = 'queued' AND kind <> ALL($known)`, in the 15 second gauge query; each kind warned once per process |
| Heartbeat and lease loss | Which runs are renewed | The `(id, lock_token)` pairs of this process's running set |
| Consumer failure kind | Database failure or handler failure | `NpgsqlException.IsTransient`, or the connection's state after the throw |
| Fire a schedule | Lateness (a metric) | Now minus the `next_run_at` that was due |
| Trim | The cutoff | Now minus `Events:Retention` |
| Trim | The floor | The lowest `position` among the registered consumers' bookmarks |
| Trim dead rows | The cutoffs | Now minus `Jobs:DeadRetention` and `Events:DeadRetention` |

### Key invariants

- A row leaves the outbox only in the transaction that puts it into the log.
- Positions rise by 1 and become visible in order. `event_log_state.last_position` equals the highest position ever given.
- A bookmark moves only in a transaction that also holds the handler's work for the events it passes, or parks the event it passes.
- An event is deleted from the log only when it is older than the retention and every registered consumer has passed it.
- A job is `running` exactly when its three lock columns are set, and only the holder of the current `lock_token` can finish or fail it.
- A try is counted when the job is claimed, not when it ends.
- At most one queued or running job exists per `dedupe_key`.
- A schedule's job and its new `next_run_at` commit together.
- No statement of the pipeline reads the database clock.
- No payload of an event or a job holds a secret.

### Security model

- **The app login**: insert only on `core.outbox_events` (unchanged). Select only on `core.events` and `core.event_log_state`. Full rights on `core.event_cursors`, `core.dead_events`, `core.jobs` and `core.schedules`. Execute on the two functions, which run as the owner; `PUBLIC` has no execute right. The grants are applied at startup step 5 from the schema registration, so a migration still names no role.
- **Project roles** have no rights in `core`, so tenant SQL cannot read, forge or delete an event, a job or a schedule. Code inside a tenant transaction reaches the queue only through `RunAsPlatformAsync`.
- **No project wall on four tables.** `core.events`, `core.dead_events`, `core.jobs` and `core.schedules` carry `project_id` but the worker must read all projects. The wall convention test lists them as exempt with this reason. In return, `PipelineTableAllowListTests` scans the `.cs` files under `server/src` and fails when a file names `core.events`, `core.event_log_state`, `core.event_cursors`, `core.dead_events`, `core.jobs` or `core.schedules` (or the bare table name inside a `core` schema statement) outside this allow list: `Orvano.Infrastructure/Events/`, `Jobs/`, `Scheduling/`, `Pipeline/`, `Core/Migrations/` and `Core/CoreDbContext.cs`. `core.outbox_events` is not scanned, because `Writers.cs` writes it. A later feature that shows these rows to a caller must filter by project in that code and add its own test.
- **What a delivered event reveals**: the actor's type and ID, never a name or an email. Whether realtime shows the actor to other clients is for feature 49 to decide.
- **Errors in tables**: `last_error` and `error` hold an exception type and message. A handler must not put a secret or personal data into an exception message.
- This feature takes no input from a caller and adds no endpoint. No regulated data is in scope.

### Configuration required

No new required setting. All optional, checked with `ValidateOnStart`:

- `Events:PollInterval`: default `00:00:01`. From 100 milliseconds to 1 minute.
- `Events:RelayBatchSize`: default `500`. From 1 to 5000.
- `Events:ConsumerBatchSize`: default `200`. From 1 to 2000.
- `Events:ConsumerMaxAttempts`: default `5`. From 1 to 20.
- `Events:Retention`: default `1.00:00:00`. From 5 minutes to 30 days.
- `Events:DeadRetention`: default `7.00:00:00`. From 1 hour to 90 days.
- `Jobs:Concurrency`: default `8`. From 1 to 64.
- `Jobs:PollInterval`: default `00:00:01`. From 100 milliseconds to 1 minute.
- `Jobs:Lease`: default `00:01:00`. From 10 seconds to 10 minutes.
- `Jobs:ShutdownGrace`: default `00:00:15`. From 0 to 5 minutes. Above 20 seconds, raise `stop_grace_period` in the Compose file as well.
- `Jobs:DeadRetention`: default `7.00:00:00`. From 1 hour to 90 days.
- `Scheduler:PollInterval`: default `00:00:01`. From 100 milliseconds to 1 minute.

One new package: `Cronos`.

### Observability

The meter `Orvano.Pipeline`, added to `Orvano.ServiceDefaults`:

| Instrument | Kind | Tags |
|---|---|---|
| `orvano.events.relayed` | counter | |
| `orvano.events.delivered` | counter | `consumer` |
| `orvano.events.handler_failures` | counter | `consumer` |
| `orvano.events.parked` | counter | `consumer` |
| `orvano.events.consumer_lag` | gauge (head minus bookmark) | `consumer` |
| `orvano.jobs.enqueued` | counter | `kind` |
| `orvano.jobs.finished` | counter | `kind`, `outcome` (`succeeded`, `retried`, `dead`) |
| `orvano.jobs.duration` | histogram, seconds | `kind` |
| `orvano.jobs.ready` | gauge (queued and due) | |
| `orvano.jobs.oldest_ready_age` | gauge, seconds | |
| `orvano.jobs.dead` | gauge | |
| `orvano.schedules.fired` | counter | `outcome` (`enqueued`, `skipped`) |
| `orvano.schedules.lateness` | histogram, seconds | |

The gauges come from one small query every 15 seconds, kept in memory. The same query lists queued kinds this process does not know, and a `Warning` is logged once per such kind. Logs: a handler failure with tries left is a `Warning`; a parked event, a dead job, a consumer behind the retention and a schedule that cannot run are `Error`; a lost lease is a `Warning`. The health endpoints do not change: a stuck worker must not take the API out of the load balancer.

### Test support

`OrvanoAppFactory` removes the four services by default, so existing tests still find their rows in `core.outbox_events`. A test turns the worker on with a factory option, or drives single steps through internal methods in the style of `SweepOnceAsync`: `RelayOnceAsync`, `RunConsumerOnceAsync(name)`, `RunJobsOnceAsync`, `TickSchedulesOnceAsync`. Stored times come from the `ManualClock` the tests already use; it does not drive timers, so a test moves the clock and then calls a step, never waits for a delay to pass. Tests with the real worker on use the system clock. The test consumer `probe_consumer` and the test kinds `probe.work` and `probe.fail` live in the test support.

### Docs site

One page, `website/src/content/docs/docs/concepts/events.mdx`, at `/docs/concepts/events/`: what an event is, the envelope with `resource` and `actor`, the topic rule with two examples, the order promise, "at least once, so make handlers safe to repeat", and that the log keeps 24 hours by default. The sample `website/samples/typescript/event-topic.ts` types the envelope by hand, builds a topic from `type` and `resource`, and is shown through `<Sample>`.

### Critical test scenarios

- The thread: with the worker on, create a project; `probe_consumer` receives `project.created` and enqueues `probe.work`; the handler runs; afterwards the outbox is empty, the log holds one event at position 1 and `core.jobs` is empty. Verifies **AC-2**, **AC-4**, **AC-8**.
- Atomic enqueue: enqueue and roll back, no job; no open transaction, it throws; in a dry run, no job, no schedule and no pulse (through all three commit points, with a recording `IPipelineSignals`); a raw commit of a transaction that enqueued during a dry run is refused with `OR002`; a probe that only enqueues marks its `Idempotency-Key`. Verifies **AC-1**.
- Late commit: transaction A writes an event and stays open; B writes and commits; relay; the consumer handles B; A commits; relay; the consumer handles A. Positions are 1 and 2 with no gap, and neither event is skipped. Verifies **AC-2**.
- Order in one transaction: three events written in one transaction get rising positions in write order, across a batch size of 2. Verifies **AC-2**.
- Envelope: an event with a resource arrives with `resource`, and with `actor.id` as `usr_...` for a user and `null` for the system; a resource on a definition without a noun is refused; `EventTopic` cases; the regenerated `events.yaml` validates the delivered JSON. Verifies **AC-3**.
- Handler rollback: a handler that enqueues a job and then throws leaves no job and no moved bookmark; the next round delivers the same events. A consumer added later starts at the head. Verifies **AC-4**.
- Isolation: one consumer always throws while another receives every event without delay. Verifies **AC-5**.
- Poison: a batch of five where the third always fails. Events one and two are handled once, the third is parked after 5 tries with the clock moved 1, 5, 25 and 125 seconds, four and five are handled; `ReplayDeadEventAsync` succeeds once the handler is fixed and removes the row. Verifies **AC-6**.
- Wakeups: with three consumers and poll intervals of 1 minute, each sees an event within 2 seconds, for a commit through the tenant transaction, through EF Core and through `ChangeCommitter`; with a silent `IPipelineSignals` and a poll of 200 milliseconds, also. Unit: one pulse wakes several waiters, and a pulse before the wait is not lost. Verifies **AC-7**.
- Jobs: a later `run_at` waits; a second enqueue with the same dedupe key returns `null`; a job of a kind nobody registered stays queued. Verifies **AC-8**.
- Retries: `probe.fail` goes through the waits 5, 20, 80, 320, 900, 900, 900 seconds (jitter fixed to 1 in the test) and is dead after the eighth try; `PermanentJobException` and a broken payload are dead at once; `JobRetryException` sets the wait; a handler past its timeout is cancelled and counted. Verifies **AC-9**.
- Crash in the middle of a job: claim a job and never finish it; move the clock past the lease; the next round puts it back with its try counted and a second runner finishes it. A job that never finishes is dead after `MaxAttempts` claims. A heartbeat keeps a long job from being reclaimed. A finish with an old `lock_token` changes nothing. A job reclaimed by the same process under a new token has its old run cancelled at the next heartbeat. Verifies **AC-10**.
- Restart: a real host with the worker on and a handler that blocks; stop the host while rows sit in the outbox, the log and the queue; start a second host on the same database; every event and job completes. A clean stop returns the cancelled job with `attempts` unchanged. Verifies **AC-11**.
- Concurrency: 20 queued jobs with `Jobs:Concurrency` 4 never show more than 4 running; a kind capped at 1 runs one at a time; two runners on one database claim disjoint sets. Verifies **AC-12**.
- Scheduler: a schedule fires once per due minute; while its job is still queued the run is skipped; after the clock jumps 2 hours exactly one job is added; `0 9 * * *` in `Europe/Amsterdam` fires at the right UTC time on both sides of a daylight saving shift; a bad cron line and a bad zone are refused; a removed code schedule is deleted at start; 150 due rows of an unknown kind do not stop a valid schedule behind them from firing; a stored row whose cron line no longer parses gets `next_run_at = null` and one error. Verifies **AC-13**.
- Cleanup: events older than the retention go, events a consumer has not passed stay and an error is logged; dead jobs and parked events older than 7 days go; `RetryDeadJobAsync` requeues. Verifies **AC-14**.
- Access: as the app login, select, update and delete on the outbox fail, insert and delete on `core.events` fail, both functions work; a fresh role with no grants cannot run them; a project role cannot read `core.jobs`. The wall test's exempt list is exactly the four tables, and the source scan catches a planted query. Verifies **AC-15**.
- Settings and modes: each bad value stops startup and names its setting; `contract export` starts no pipeline service. Verifies **AC-16**.
- Metrics and logs: a `MeterListener` sees each instrument after the thread test; the parked event and the dead job each log one error with no payload text. Verifies **AC-17**.
- Docs and builds: the sample compiles, the page builds and passes the docs tests, the contract check is clean, the CLI publishes with no AOT warning. Verifies **AC-18**.

### Handed to later specs

| Feature | What it settles |
|---|---|
| 49 and 50. Realtime | Reads `IEventLog`; resumes with `FindPositionAsync`; how far back a client may resume; whether clients see `actor`; the per subscriber permission check |
| Webhooks | A consumer plus a job kind with a 24 hour policy; the pattern matcher over `EventTopic`, placed in `Infrastructure/Events/` so function triggers share it; fairness between projects |
| 58. Event and cron triggers | A consumer; `IScheduler` for cron lines from users; whether to expose the time zone; a floor on how often a user schedule may run |
| Email | Jobs with `run_at` for scheduled sends; a cancel call on `IJobQueue` if a scheduled send can be withdrawn |
| Database and Storage | Resource names (table and bucket names) must fit `^[a-z0-9_-]{1,63}$`, or widen it here; what a row event's payload carries and how large it may be |
| A later operations feature | A management API and console view for dead jobs and parked events, on `IPipelineAdmin`, filtered by project |
| 97. Metrics and tracing export | Exports the `Orvano.Pipeline` meter; may add trace context columns to events and jobs |
| Scale out (deferred) | Signals are per process, so other instances wake by polling; lower the poll interval or add `LISTEN/NOTIFY` then |

## Build plan

Ordered as a tracer bullet: task 1 is one thin thread from a committed change to a finished job, and tasks 2 to 8 thicken one strand each.

1. The thread: the `AddEventPipeline` migration; read only tables and function grants in the schema registration and `DatabaseGrants`; the wall test's exempt list; `JobId`; `IPipelineSignals` (broadcast), `CommitSignals`, `CommitSignalInterceptor` and the flush at the three commit points; the dry run mark, the trigger and the idempotency mark in the job queue; `OutboxRelayService`; `EventConsumerService` with the happy path; `IJobQueue` and `JobRunnerService` with claim, run and delete; `AddOrvanoPipeline` in the host; the factory switch and the test consumer and kinds; the thread test, satisfies **AC-1**, **AC-2**, **AC-4**, **AC-8**, **AC-16**
2. Order and envelope: the late commit and same transaction tests; `resource` on the writer and `EventDefinition`; `EventTopic`, `EventActor`, the new `EventEnvelope`; `IEventLog`; the catalog change and the regenerated contract, satisfies **AC-2**, **AC-3**
3. Consumers: the type filter and the window; batch to single mode, tries and waits; the `AddDeadEvents` migration, parking and `ReplayDeadEventAsync`; the first bookmark and the jump past trimmed events; the isolation and wakeup tests, satisfies **AC-4**, **AC-5**, **AC-6**, **AC-7**
4. Jobs: retry waits, the two exceptions, the timeout and an ignored cancellation, the dedupe key, unknown kinds and their warning; the heartbeat by token pairs, the reaper and the lock token; the caps per kind and in total; the clean stop and `HostOptions.ShutdownTimeout`; the crash, two runner and restart tests, satisfies **AC-8**, **AC-9**, **AC-10**, **AC-11**, **AC-12**
5. The scheduler: the `Cronos` package; the `AddSchedules` migration with `ScheduleId`; `CronSchedule`, `IScheduler`, `AddSchedule` and `SchedulerService`; missed runs, skipped runs and time zones, satisfies **AC-13**
6. Cleanup: `core.trim_events`; the `events.trim` and `pipeline.trim_dead` kinds and their schedules; the lag error; `RetryDeadJobAsync`, satisfies **AC-14**
7. Hardening and observability: every option with its startup check; the `Orvano.Pipeline` meter and the log lines; the access tests; `PipelineTableAllowListTests`, satisfies **AC-15**, **AC-16**, **AC-17**
8. Docs and close: the events page and `event-topic.ts`; the amendments to specs 0001, 0005, 0006 and 0007 and to the design spec; the contract export, the AOT publish and every suite, satisfies **AC-18**

## Consequences

**Positive**:
- A change and everything it causes (its event, a job, a schedule) commit together, on every write path.
- Realtime, webhooks, function triggers and email each add a consumer or a job kind and write only their handler.
- A late commit cannot be skipped, by construction, and positions with no gaps make that checkable.
- A broken consumer or a dead job is loud and contained. Nothing else waits on it.
- The queue tables stay small: done jobs are deleted, the log is trimmed, the outbox is emptied within a second.
- The outbox stays insert only for the app login, so spec 0005's access promise holds unchanged.

**Negative / tradeoffs**:
- Every event is written twice (outbox, then log) and deleted twice. On a busy table that is real write load on a 2 vCPU server. The settings and metrics above are how you watch it.
- There are two retry mechanisms to understand: tries per event on a bookmark, and tries per job.
- Four tables with `project_id` sit outside the project wall. A source scan guards them, which is weaker than the wall. A later feature that shows these rows to callers must filter by project itself.
- A consumer handler is limited to plain Npgsql on a given connection. That is stricter than module code elsewhere.
- Parking means an event can be skipped for one consumer until someone replays it, and there is no API or page for that yet. Until the operations feature, a parked event is found in the logs and replayed from code.
- A hard crash caused by one event inside a handler (not a thrown exception) is not counted, so it would crash again on restart. Handlers do database work only, which makes this unlikely, but it is not ruled out.
- Delivery to a consumer on another instance waits for the poll, up to a second. That is fine for one process and is a known step for scale out.
- Leases compare the clocks of different instances. With one process this cannot go wrong; with several, their clocks must stay within about two thirds of `Jobs:Lease` (40 seconds by default).
- Tests cannot wait out a delay on the test clock, so the loops expose single steps that tests call directly.
- No fairness between projects: one project that floods the queue delays the others' jobs of the same kind.
- The trim holds events back for a lagging consumer, so a consumer that stays broken makes the log grow. The error log and the lag gauge are the alarm.
- `IOutboxWriter` and `EventEnvelope` change shape. Every caller is in this repo and the compiler finds them.

**Neutral**:
- Cronos is the first package in `Orvano.Infrastructure` that is not from Microsoft or Npgsql.
- Two more ID prefixes, `job` and `sch`.
- The idempotency sweep keeps its own timer, so there are two kinds of timed work: the scheduler for jobs, and that one loop.
- The log keeps 24 hours, far more than the 2 minutes the design spec names for realtime resume.

## Follow-up

- [x] Before adding Cronos, read its licence and current version on nuget.org and pin the stable release. This spec's facts about it come from memory, not a web check. If it cannot be used, `NCrontab` is the runner up and `CronSchedule` hides the difference.
- [x] At build time, confirm that the app login can insert into `core.outbox_events` after `seq` becomes an identity column, with no grant on its sequence. The existing writer tests show it.
- [x] At build time, confirm in the EF Core 10 source that `TransactionCommitted` still runs after `TransactionCommitting` returned `Suppress`. The spec guards against it either way (the interceptor checks the dry run), but the AC-1 test should cover both orders of the two interceptors.
- [x] Amend in place when the matching task lands: spec 0005 (the outbox columns, the writer signature, the grants, the exempt list, the two prefixes), spec 0006 (the commit points flush signals; the sweep stays), spec 0007 (the envelope, the resource noun, the catalog entry), spec 0001 (the handed over row is settled).
- [x] Update `docs/design/spec.md`: the request path sentence about the worker, and the realtime "short buffer" line.
- [x] For `/sync`: add to `server/AGENTS.md` how a module adds a consumer, a job kind and a schedule, the handler rules (given connection, database work only, event after the change), the `resource` parameter, the `...OnceAsync` test steps, and the line `Declined: Cronos skill (a small parser; nothing to gain)`.
- [ ] Watch `orvano.events.consumer_lag` and table sizes during the private alpha. If one busy project makes the log large, daily partitions are the next step.
