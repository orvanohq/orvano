# 0064. Event and cron triggers: triggers stored per function, an event consumer that queues one firing per matching event with the body webhooks send, data schedules for cron lines, both run through spec 0062's call path with a function key, and the call depth carried on events so a chain of functions stops

**Date**: 2026-12-12
**Status**: Accepted

> Amended 2026-12-14 by [spec 0075](../0075-config-as-code/index.md): the feature 66 follow-up is done: each function's `triggers` are in `orvano.json`, keyed by kind with events, or cron with time zone.

## Summary

A function can now run by itself: when an event of its project happens (`db.orders.created`, `user.created`, a file upload), or on a cron schedule (`0 9 * * *` in `Europe/Berlin`). Each function holds up to 10 triggers, each an event trigger (a list of the same event patterns webhooks use) or a cron trigger (a 5 field cron line and a time zone). An event trigger gets exactly the event object a webhook gets, for its own project only; a cron trigger gets a small JSON note. Both go through the one call path of spec 0062, so every run gets a short lived function key and leaves a run record with its outcome. To stop functions from feeding on each other's events forever, an event a function writes carries that call's depth, a trigger it fires runs one deeper, and the depth cap of spec 0062 (5) ends the chain; a function's own events never fire its own triggers.

## Requirements

**User stories**:
- As an app developer, I want a function to run when a row is created, a user signs up or a file is uploaded, so that I can react to changes without polling or a webhook server.
- As an app developer, I want a function to run on a schedule in my time zone, so that I can send a daily digest or clean up old rows.
- As an app developer, I want every triggered run recorded with its outcome and logs, also when it could not run, so that I can see why a schedule did nothing.
- As an app developer, I want a function that writes rows on an event not to start an endless chain, so that one bug cannot burn my server.
- As an instance operator, I want cron triggers capped per project and triggered runs to share the job queue fairly, so that one project cannot fill it.
- As an AI agent, I want to list and create triggers through MCP, under the same checks, so that I can wire up the backend I build.
- As a contributor building the functions console (61), tenant logs (59) and config as code (66), I want one trigger model and the same run record, so that each reuses them.

**Acceptance criteria**:

*Triggers*
- **AC-1** (create): `function_trigger.create` (`POST /v1/functions/{function}/triggers`, `management`, `.RequiresProject()`, `.RequiresRole(Developer)`, `.AllowsAgents(FunctionsWrite)`) takes `kind` (`event` or `cron`, required), `events` (event kind only: 1 to 20 patterns), `cron` and `time_zone` (cron kind only: `cron` required, `time_zone` an IANA name, default `UTC`), `description` (optional, at most 200 characters) and `enabled` (optional, default `true`), and answers `201` with the trigger body (AC-4). A field of the other kind, or a missing `events` or `cron`, answers `400` `request.validation_failed` naming it. It writes `function_trigger.created` and its audit row. An unknown function answers `404` `function.not_found`.
- **AC-2** (list, get, update, delete): `function_trigger.list` (`GET /v1/functions/{function}/triggers`, viewer, `.AllowsAgents(FunctionsRead)`, answers `{data: [...]}` oldest first by `created_at` then `id`, not paged: a function holds at most 10), `function_trigger.get` (`GET .../triggers/{trigger}`, viewer), `function_trigger.update` (`PATCH .../triggers/{trigger}`, developer: any of `events` (event kind), `cron` and `time_zone` (cron kind), `description`, `enabled`; `kind` never changes, sending it or a field of the other kind answers `400`) and `function_trigger.delete` (`DELETE .../triggers/{trigger}`, developer, `204`). A field equal to its stored value is no change; with no change the update answers the body and writes nothing; else it writes `function_trigger.updated` with `AuditDiff.Of(before, after)` over `events`, `cron`, `time_zone`, `description`, `enabled`. Delete writes `function_trigger.deleted` and removes the trigger's queued firings and its schedule. An unknown trigger, or one of another function or project, answers `404` `function_trigger.not_found`. Every change supports `Idempotency-Key` and `Orvano-Dry-Run`; a dry run changes no schedule and queues nothing.
- **AC-3** (limits): a function holds at most `Functions:Triggers:MaxPerFunction` triggers (10), a project at most `Functions:Triggers:MaxPerProject` (100) and at most `Functions:Triggers:MaxCronPerProject` cron triggers (20); one more answers `409` `function_trigger.limit_reached` naming the limit. Two creates racing at a limit never both succeed (a transaction advisory lock on `('functions.triggers', project)`).
- **AC-4** (the trigger body): `FunctionTrigger` is `id` (`trg_`), `function` (the function's name), `kind`, `events` (the patterns as sent, in order, or null), `cron` and `time_zone` (or null), `description`, `enabled`, `next_run_at` (cron and enabled only: the next time strictly after now by `CronSchedule`, worked out when read, else null), `dropped_firings` (event firings dropped for backlog since the trigger was made, AC-12), `last_run` (null, or `{id, outcome, started_at}` of the trigger's newest run), `created_at` and `updated_at`.
- **AC-5** (patterns and cron lines): `events` follows the webhook pattern rules of spec 0057 AC-8 with the same deliverable types, through the shared `EventPatternSet` (moved to `Orvano.Infrastructure/Events/`): a bad, repeated or unmatchable pattern, or more than 20, answers `422` `function_trigger.event_pattern_invalid` naming the first bad one. `cron` must parse with `CronSchedule.TryParse` (5 fields, standard Cronos format) and have a next time within 366 days of now, else `422` `function_trigger.cron_invalid` with the parser's reason or "never runs"; a `time_zone` `TimeZoneInfo` cannot find answers `422` `function_trigger.time_zone_invalid`. A cron line runs at most once a minute by construction.
- **AC-6** (who may change triggers): an agent token without the `admin` scope gets `403` `agent.approval_required` before any write on a create and on an update that sets `events`, `cron` or `time_zone` to a new value, because a trigger runs the function with a key that passes table rules and hands it rows the agent's own rules may hide (an event trigger on a function that logs its input would let the agent read those rows in the run's logs). Turning a trigger on or off, its description and delete need only `functions.write`. Viewers get `403` `auth.role_required` on every change; keys and users get `403` `auth.forbidden` (they are `management` operations).

*Firing*
- **AC-7** (event matching): a new consumer `function_triggers` reads the deliverable event types (spec 0057, the shared `DeliverableEvents` moved to `Orvano.Infrastructure/Events/`). For each event that carries a `project_id`, every enabled event trigger of that project whose `armed_at` is at or before the event's `occurred_at` (`armed_at <= occurred_at`; `armed_at` is set to now on create, and again on an update that turns the trigger on or changes `events`, so a widened or re-enabled trigger never fires for older events) and whose patterns match gets exactly one firing row and one `functions.fire_event` job, in the consumer's one transaction, the job carrying the envelope's `organization_id` and `project_id` (an event with no organization fires nothing); a unique `(trigger_id, event_id)` key makes a second pass add nothing. Matching uses the triggers as they are when the consumer runs. No trigger of another project, and no trigger at all for an event with no project, ever fires. An event whose actor is a `function` with the same ID as the trigger's function never fires that trigger (a function's own writes never call it again). The `function_trigger.*` events are not deliverable, so trigger changes never fire a trigger.
- **AC-8** (the event call): the job calls the function through `FunctionCalls` with `POST /`, no query, and the body the event's server body: `EventBodies.ServerBody(envelope, Functions:Triggers:MaxEventBodyBytes)` (256 KiB), the very bytes a webhook of the same event gets, `truncated: true` included, built once by the consumer and stored on the firing. Request headers: `Content-Type: application/json`, `Orvano-Trigger: event`, `Orvano-Trigger-Id` (`trg_`), `Orvano-Event-Id` (`evt_`), `Orvano-Event-Type`, and spec 0062's context headers with `Orvano-Caller: system` and no `Orvano-Caller-Id`, user headers or client address.
- **AC-9** (cron): each cron trigger owns one data schedule in `core.schedules` (spec 0008), named `functions.trigger:<trigger uuid>`, job kind `functions.fire_cron`, payload `{trigger_id}`, with the trigger's cron line, time zone, enabled flag, organization and project, written by `IScheduler.UpsertAsync` in the trigger's own transaction on create and every change, and removed by `IScheduler.DeleteAsync` on trigger delete, on function delete (in that transaction) and by `functions.forget_project`. The scheduler adds one job per due time; while the previous run's job is queued or running the next run is skipped (spec 0008, AC-13), so a cron trigger never overlaps itself. The schedule's payload is `{trigger_id}` only. A due time skipped for overlap leaves no run (the scheduler's own skipped counter and log line, spec 0008, record it; the docs say so). The call is `POST /` with body `{"trigger_id", "cron", "time_zone", "fired_at"}` (`fired_at` the job's start), headers `Content-Type: application/json`, `Orvano-Trigger: cron`, `Orvano-Trigger-Id` and the context headers as AC-8. A `functions.fire_cron` job whose trigger no longer exists deletes its schedule and ends.
- **AC-10** (the function key and bypass): a triggered call passes no `invoke` rule (a member configured it, like a server key's call) and gets spec 0062's function key for its own project, run and depth, expiring at the call's start plus the function's timeout plus `KeyGrace`. A cron call has depth 1 and no parent run. An event call has depth 1 when the event's actor is not a function, and otherwise the depth of the function key that wrote the event plus one, with that key's run as `parent_run_id` (AC-11).
- **AC-11** (chains stop): a request made with a function key stamps every outbox event it writes with that key's run and depth (`core.outbox_events`, `core.events` and `core.dead_events` gain `call_run_id` and `call_depth`, both null unless the actor is `function`); the relay and the parking copy keep them, and `RecordedEvent` carries them to consumers. They never leave the server: no realtime frame, webhook body, inspector line or contract field holds them. The consumer works out the firing's depth; one past `Functions:Calls:MaxDepth` (5) gets no firing and no job: the consumer records a run with outcome `depth_exceeded` (deployment null, the would be depth capped at `MaxDepth` + 1, the parent run) in its own transaction and counts it. A key at depth 5 stamps `call_depth` 5, so a trigger it fires would be 6 and is refused. Only the function key identify stage sets `ITenantContext.CallChain`; every other credential, job and consumer leaves it null, so their events are unstamped. So a chain of functions that write each other's events runs at most 5 deep, and a function never fires itself (AC-7). The bound is on depth and, through AC-12, on queued work; a function that fans out writes is limited by the backlog caps, not by the depth alone.
- **AC-12** (backlog): a trigger holds at most `Functions:Triggers:MaxPendingPerTrigger` (1,000) firing rows and a project at most `Functions:Triggers:MaxPendingPerProject` (10,000), counted from `functions.trigger_firings` (rows waiting for a retry included) when the consumer first meets the trigger or project in a batch and kept up to date through the batch; the consumer drops each firing past either cap, adds 1 to the trigger's `dropped_firings` and sets `last_dropped_at` in its own transaction, and counts it, so one project's functions cannot fill the job queue. There is no fairness between projects beyond these caps and the job limits (AC-16).
- **AC-13** (fire time checks): when a firing's job runs it reads the trigger and the function; a trigger or function gone (deleted) ends the job with no run, and a disabled trigger deletes the firing with no run (counted `skipped`). The read takes no lock across the call: a trigger deleted, disabled or narrowed after the read may still see that one call, which is part of the at least once promise; a delete removes the trigger's firing rows, and their queued jobs then end themselves. The trigger is found by ID, so renaming nothing breaks it (functions have no rename). A project being deleted (`IProjectDirectory.HoldAsync` false) ends it the same way. Otherwise it records exactly one run per try that reached the call path (AC-14).
- **AC-14** (every firing recorded): each try writes one `functions.runs` row through spec 0062's path with `trigger` `event` or `cron`, `trigger_id`, `caller_type` `system`, `caller_id` null, `method` `POST`, the depth, the parent run and a new request ID. Beyond spec 0062's outcomes, a triggered try that stops before the executor records `not_deployed` (with `deployment_id` null), `secrets_unavailable` or `depth_exceeded` (with `deployment_id` null), so a schedule that did nothing leaves a reason. These three are written by a new `RunStore` path for refusals (`RecordRefusalAsync`: the run, project, function, deployment or null, parent run, trigger, `trigger_id`, caller `system`, method, depth, request ID, outcome, `duration_ms` 0, `cold_start` false, `started_at` now, logs `[]`, `logs_complete` true). Every try gets its own run ID, request ID and function key; the `Orvano-Event-Id` and the body stay the same across tries. `/fn` and `function.invoke` still record no run for those refusals.
- **AC-15** (retries): a try whose outcome is `busy` or `unavailable` is tried again (`JobRetryException`) after 5, 20 and 80 seconds, at most `Functions:Triggers:MaxAttempts` (4) tries in all, the firing kept between tries; after the last its firing is deleted. Every other outcome, the function's own failures (`timeout`, `crashed`, a `5xx` status) included, ends the firing: triggered runs are at least once, never retried for the function's own errors, and the docs tell functions to dedupe by `Orvano-Event-Id`. A job lost mid call (a lease ran out, a restart) runs again and may call the function twice.
- **AC-16** (job limits): `functions.fire_event` and `functions.fire_cron` each run at most 2 at once per process (`MaxConcurrency`), so with the builds' 2 they hold at most 6 of `Jobs:Concurrency`'s default 8 slots; each job's timeout is the executor's largest call timeout plus one minute.

*Cleanup*
- **AC-17** (cascade and trim): deleting a function removes its triggers and their firings (foreign key cascade) and their schedules (AC-9); its runs go as spec 0062 says. `functions.forget_project` deletes the project's trigger schedules, then its triggers and firings. The existing `functions.trim_runs` job also deletes firings older than `Functions:Triggers:FiringRetention` (24 hours; a firing that old belongs to a job that died). Runs keep `trigger_id` after their trigger is deleted.
- **AC-18** (outbox exceptions): writing and deleting `functions.trigger_firings` rows, and the trigger's `dropped_firings` and `last_dropped_at`, write no event and no audit row; this is a named exception added to `AGENTS.md`. Every member and agent change to a trigger writes its event and audit row.

*Secrets and observability*
- **AC-19** (no leak): no secret value, function key, event body or firing body reaches a log line, `core.events`, `core.audit_events`, `core.jobs` (a fire job's payload is IDs only) or `core.idempotency_keys`; trigger events and audit diffs hold `function`, `kind`, `events`, `cron`, `time_zone`, `description` and `enabled` only. A test plants a secret value and a row value, fires an event and a cron trigger through a fake executor that answers a problem quoting them, and finds neither in those places; the firing table is empty after the runs.
- **AC-20** (metrics and logs): the meter `Orvano.Functions` gains `orvano.functions.trigger_firings` (counter, tags `kind` and `result`: `queued`, `dropped`, `skipped`, `depth_exceeded`, `retried`, `called`); `orvano.functions.calls` counts triggered calls with `trigger` `event` and `cron`. `orvano` logs name project, function, trigger, run, firing and event IDs and outcomes only.

*Surfaces*
- **AC-21**: operations `function_trigger.create|list|get|update|delete`; MCP tools `list_function_triggers`, `create_function_trigger`, `update_function_trigger` and `delete_function_trigger` (destructive); events `function_trigger.created|updated|deleted` (not deliverable); problem codes `function_trigger.not_found`, `function_trigger.limit_reached`, `function_trigger.event_pattern_invalid`, `function_trigger.cron_invalid`, `function_trigger.time_zone_invalid`; ID prefix `trg`; `FunctionRun` gains `trigger_id`, `trigger` values `event` and `cron`, `caller_type` `system`, the three outcomes and a nullable `deployment_id`; contract and SDKs regenerated. The CLI gains `orvano functions triggers list <name>`, `orvano functions triggers add <name> (--event <pattern>... | --cron <line> [--time-zone <zone>]) [--description <text>] [--disabled]` and `orvano functions triggers remove <name> <trigger>`, with spec 0031's rules.
- **AC-22** (docs): the docs site gains `/docs/functions/triggers/` (event triggers and patterns, the body and headers, cron lines and time zones, no overlap, at least once and deduping by `Orvano-Event-Id`, retries, depth and self events, the backlog, the limits, runs and outcomes, the agent rule), linked after `calling-functions`; the sidebar test, `/docs/cli/reference/` and `/docs/functions/calling-functions/` (the new outcomes and caller) are updated.

## Decision

**Chosen option**: Option B: triggers as their own rows in the Functions module; an event consumer that stores one firing per matching event with the shared server body and queues a job; cron lines as data schedules on spec 0008's scheduler; both firing through `FunctionCalls` as a `system` caller with a function key; and the call depth carried on events so chains end at the existing depth cap.

Everything about calling (the key, the run record, the logs, redaction) is already decided once in `FunctionCalls`; this feature only decides when a call starts and what it carries. Event visibility comes from webhooks' rules by sharing their code, not copying it.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`, for the CLI)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0008, data model | `core.outbox_events`, `core.events` and `core.dead_events` gain `call_run_id uuid` and `call_depth smallint`, set together only for actor type `function` (check `ck_*_call`); `core.relay_outbox` and the parking copy keep them; `RecordedEvent` gains `CallRunId` and `CallDepth`. `InitialCore` is regenerated |
| Spec 0057 | `DeliverableEvents`, `EventPattern` and `EventPatternSet` move to `Orvano.Infrastructure/Events/` unchanged in behaviour (the per list maximum and the problem wording become parameters); Webhooks uses them from there |
| Spec 0062, AC-5 | `Orvano-Trigger` gains `event` and `cron`; `Orvano-Caller` gains `system` |
| Spec 0062, AC-7, AC-8 | The function key identify stage also puts the key's run and depth on the tenant context (`ITenantContext.CallChain`), which the outbox writer stamps on events |
| Spec 0062, AC-11, data model | `functions.runs`: `trigger` check gains `event`, `cron`; `caller_type` gains `system`; `outcome` gains `not_deployed`, `secrets_unavailable`, `depth_exceeded` (triggered runs only); `deployment_id` becomes nullable; new `trigger_id uuid` (no FK) and index `(trigger_id, started_at desc, id desc) WHERE trigger_id IS NOT NULL` |
| Spec 0062, `FunctionRun` | gains `trigger_id`; `deployment_id` nullable |
| AGENTS.md | New outbox exception (firings and the dropped counter) |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Orvano.Wire/` | `Ids/TriggerId` (`trg`); events `FunctionTriggerChanged` (`function_trigger.created|updated|deleted`) |
| `server/src/Orvano.Contracts/` | `ITenantContext.CallChain` (`CallChain(Guid RunId, int Depth)?`) |
| `server/src/Orvano.Infrastructure/` | `Events/DeliverableEvents.cs`, `Events/EventPattern.cs` (moved from Webhooks); `Core/Writers.cs` stamps the chain; `Events/EventLog.cs`, `EventConsumerService.cs`, `Pipeline/PipelineAdmin.cs` carry it; `Tenancy/TenantContextHolder` `SetCallChain`; `InitialCore` regenerated |
| `server/src/Modules/Orvano.Modules.Webhooks/` | uses the moved types |
| `server/src/Modules/Orvano.Modules.Functions/` | `Triggers/` (`TriggerEndpoints`, `TriggerStore`, `TriggerModels`, `TriggerRules` (validation, agent rule), `TriggerSchedules`, `FunctionTriggersConsumer`, `FireEventJob`, `FireCronJob`, `TriggerCalls` (the shared fire path)); `Calls/` (`CallCaller.System`, explicit depth and parent, `CallTrigger.Event`, `CallTrigger.Cron`, extra headers); `Runs/` (`trigger_id`, new outcomes); `CallKeys/FunctionKeyIdentifyStage` sets the chain; options, errors, metrics, jobs; delete paths; `InitialFunctions` regenerated |
| `cli/Orvano.Cli/Commands/Functions/` | `triggers list|add|remove` |
| `website/` | `/docs/functions/triggers/`, CLI reference, calling functions, sidebar test |
| tests | unit (`EventPattern` moved tests, trigger validation, cron and zone checks, the agent rule), integration (CRUD, limits and races, consumer matching and isolation, self events, depth chain, backlog, firing jobs with `FakeExecutor`, outcomes and retries, cron through the scheduler, cascade and purge, the leak scan, the core chain columns), contract cases |

### Data model

Schema `functions` (the baseline `InitialFunctions` is regenerated):

| Table | Column | Type | Rules |
|---|---|---|---|
| `triggers` | `id` | `uuid` | PK (`trg_`) |
| | `project_id` | `uuid` | required; behind the project wall |
| | `function_id` | `uuid` | required, FK `functions.id` on delete cascade |
| | `kind` | `text` | required, check `event`, `cron` |
| | `events` | `text[]` | set exactly for `event` (1 to 20) |
| | `cron` | `text` | set exactly for `cron` |
| | `time_zone` | `text` | set exactly for `cron` |
| | `description` | `text` | null or at most 200 characters |
| | `enabled` | `boolean` | required |
| | `armed_at` | `timestamptz` | required; events before it never fire (AC-7) |
| | `dropped_firings` | `bigint` | required, default 0 |
| | `last_dropped_at` | `timestamptz` | null |
| | `created_at`, `updated_at` | `timestamptz` | required |
| `trigger_firings` | `id` | `uuid` | PK (internal, never shown) |
| | `project_id` | `uuid` | required; behind the project wall |
| | `trigger_id` | `uuid` | required, FK `triggers.id` on delete cascade |
| | `event_id` | `uuid` | required; unique with `trigger_id` |
| | `event_type` | `text` | required |
| | `depth` | `smallint` | required, 1 to 10 (never past `Calls:MaxDepth`, itself at most 10) |
| | `parent_run_id` | `uuid` | null |
| | `body` | `text` | required (the server body's UTF-8) |
| | `created_at` | `timestamptz` | required |
| `runs` (changed) | `trigger_id` | `uuid` | null; no FK |
| | `deployment_id` | `uuid` | now nullable (only `not_deployed` and `depth_exceeded` leave it null) |

Indexes: `triggers (function_id, created_at, id)`; `triggers (project_id, kind)`; `trigger_firings (trigger_id)`; `trigger_firings (project_id)`; unique `trigger_firings (trigger_id, event_id)`; `trigger_firings (created_at)`; `runs (trigger_id, started_at desc, id desc) WHERE trigger_id IS NOT NULL`. Both new tables are walled, so `ProjectWallTests` gains two tables.

Schema `core` (`InitialCore` regenerated): `outbox_events`, `events`, `dead_events` gain `call_run_id uuid` and `call_depth smallint`, check `(call_run_id IS NULL) = (call_depth IS NULL) AND (call_depth IS NULL OR (actor_type = 'function' AND call_depth BETWEEN 1 AND 10))`.

### State transitions

A trigger is `enabled` or not, changed only by a member or an agent (AC-2, AC-6). A firing is written by the consumer, lives while its job tries, and is deleted when the job ends (any outcome), when its trigger or function goes, or by the trim. A run is written once per try, as spec 0062.

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/functions/{function}/triggers` | POST | `kind`, `events` or `cron`+`time_zone`, `description`, `enabled` | `201` `FunctionTrigger` | developer; agent `functions.write` (`admin` to create) | `400`, `404` `function.not_found`, `409` `function_trigger.limit_reached`, `422` pattern, cron, zone, `403` `agent.approval_required` |
| `/v1/functions/{function}/triggers` | GET | | `{data: FunctionTrigger[]}` | viewer; agent `functions.read` | `404` `function.not_found` |
| `/v1/functions/{function}/triggers/{trigger}` | GET | | `FunctionTrigger` | viewer; agent `functions.read` | `404` |
| `/v1/functions/{function}/triggers/{trigger}` | PATCH | any of `events`, `cron`, `time_zone`, `description`, `enabled` | `FunctionTrigger` | developer; agent `functions.write` (`admin` for `events`, `cron`, `time_zone`) | `400`, `404`, `422`, `403` |
| `/v1/functions/{function}/triggers/{trigger}` | DELETE | | `204` | developer; agent `functions.write` | `404` |

Event payload `function_trigger.created|updated|deleted`: `project_id`, `function_id`, `function`, `trigger_id`, `kind`, `events`, `cron`, `time_zone`, `enabled`, and `changed` on update.

### Value sourcing

| Action | Value produced / displayed | Source |
|---|---|---|
| Create, update | Project | `ITenantContext` (`Orvano-Project`) |
| Create, update | Function | The `{function}` path name, read in the project |
| Trigger body | `next_run_at` | `CronSchedule.Next(now)` over the stored line and zone, when read |
| Trigger body | `last_run` | The newest `functions.runs` row with this `trigger_id` |
| Trigger body | `dropped_firings` | The trigger row, raised by the consumer |
| Event firing | Which triggers | Enabled event triggers of the event's `project_id` with `armed_at <= occurred_at`, whose patterns match the type or topic |
| Event firing | Organization, project | The envelope's `organization_id` and `project_id`, copied onto the job |
| Event firing | Body | `EventBodies.ServerBody(envelope, MaxEventBodyBytes)`, stored on the firing |
| Event firing | Depth, parent run | `RecordedEvent.CallDepth` + 1 and `CallRunId` when the actor is `function`, else 1 and null |
| Event stamp | `call_run_id`, `call_depth` | `ITenantContext.CallChain`, set by the function key identify stage from the key |
| Cron firing | Due times | `core.schedules` through the scheduler, from the trigger's line and zone |
| Cron firing | `fired_at` | The job's start time |
| Any firing | Run ID, request ID | New `RunId`, new `RequestId` per try |
| Any firing | Organization | The job's organization: the envelope's for events, the schedule's (`ScheduleRequest.OrganizationId`, the project's organization at create) for cron |
| Dry run create or update | `next_run_at` | Worked out locally from the request; the schedule write rolls back |
| Any firing | Function key | Spec 0062: `IKeyedHash`, the run, the depth, the expiry from the function's timeout |
| Any firing | Outcome | `FunctionCalls`' result, or the refusal reason |

### Key invariants

- A trigger fires only for events of its own project, of the deliverable types, with the body webhooks send.
- A triggered call goes only through `FunctionCalls` and only with a function key of its own project and run.
- A function's own events never fire its own triggers, and no event chain of functions runs past `Calls:MaxDepth`.
- A cron trigger never runs twice at once, and a project holds at most 20 cron triggers.
- Each try that reaches the call path leaves one run; no run, event, audit row, job payload or log holds a body, a key or a secret value.
- The chain stamp never leaves the server.
- An agent without `admin` cannot make a trigger fire on anything new or at a new time.

### Security model

- Who sets triggers: members (developer and up) and agents with `functions.write`, with `admin` for anything that widens what fires or when (AC-6). A trigger is a member's standing decision to call their own function, so it passes no `invoke` rule, exactly as a server key's call does.
- What a trigger sees: only its own project's events, only deliverable types, only the server body (spec 0057's reviewed payloads, no session IDs, no links). Another project's events never match: the consumer reads only triggers of the event's own project under the project wall.
- What a triggered run can do: spec 0062's function key (the sixteen scopes on its own project, never `management`), for at most the call's timeout plus the grace.
- Loops: self events never fire; chains end at depth 5 with a recorded `depth_exceeded`; each trigger's backlog is capped; cron triggers never overlap and are capped per project. A residual: an event written later by a job (such as `storage.delete_row_files`) has actor `system`, so the chain starts again at depth 1; each such step needs new data from the function, and the backlog cap still holds. The docs say so.
- Secrets: triggered calls open secrets exactly as any call; nothing new carries them.
- Run logs: a function that logs its input puts event data (rows, user emails) in its run's logs, which viewers and agents with `functions.read` can read (spec 0062). Redaction covers secrets, keys and tokens only; the docs warn that function authors own what they log. This is why widening a trigger needs `admin` for an agent (AC-6).
- `last_run` is one read on a partial index, not paged, and may turn null when spec 0062's run trim removes the trigger's runs.

### Configuration required

`orvano` (`Functions:Triggers:`, `ValidateOnStart`, exit 1 naming the setting):

| Setting | Default | Purpose |
|---|---|---|
| `MaxPerFunction` | `10` | Triggers per function, 1 to 100 |
| `MaxPerProject` | `100` | Triggers per project, 1 to 10,000, at least `MaxPerFunction` |
| `MaxCronPerProject` | `20` | Cron triggers per project, 1 to 1,000, at most `MaxPerProject` |
| `MaxPendingPerTrigger` | `1000` | Queued firings per trigger, 1 to 100,000 |
| `MaxPendingPerProject` | `10000` | Queued firings per project, 1 to 1,000,000, at least `MaxPendingPerTrigger` |
| `MaxEventBodyBytes` | `262144` | The event body a firing sends, 4 KiB to 6 MiB (the executor's cap); the consumer also caps it at `Calls:MaxBodyBytes`, so lowering that setting never stops startup |
| `MaxAttempts` | `4` | Tries for `busy` and `unavailable`, 1 to 20 |
| `FiringRetention` | `1.00:00:00` | Age past which the trim deletes a firing, 1 hour to 7 days |

### Observability

AC-20.

### Critical test scenarios

- Depth in the consumer: a firing past `MaxDepth` records `depth_exceeded` with no firing row or job, verifies **AC-11**.
- Arming: an update that widens `events` or turns a trigger on ignores events that happened before it, verifies **AC-7**.
- Event happy path: an event trigger on `db.orders.created`; a server key inserts a row; the function receives the server body with the trigger headers and a key; a run with `trigger` `event` and `trigger_id` is recorded, verifies **AC-7**, **AC-8**, **AC-10**, **AC-14**.
- Isolation: a matching event in another project, an event with no project, a non deliverable type and a trigger made after the event fire nothing, verifies **AC-7**.
- Cron: a cron trigger creates its schedule; driving the scheduler fires it with the cron body; disabling disables the schedule; delete, function delete and project purge remove it; overlap skipped, verifies **AC-9**, **AC-17**.
- Chains: function A's key writes a row that fires A's trigger (nothing) and B's trigger (depth 2, parent A's run); a chain past depth 5 records `depth_exceeded`; the chain columns never reach a realtime frame or webhook body, verifies **AC-7**, **AC-10**, **AC-11**.
- Backlog: past 1,000 pending firings the counter rises and no job is queued, verifies **AC-12**.
- Fire time: disabled trigger, deleted function, held project, not deployed, secrets unavailable, busy then ok, busy on every try, a `500` answer not retried, verifies **AC-13**, **AC-14**, **AC-15**.
- CRUD and rules: validation of each field and kind, limits with a race, dry run (no schedule), idempotency, viewer and agent refusals, `404`s, events and audit rows, verifies **AC-1** to **AC-6**, **AC-18**.
- Leak scan, verifies **AC-19**; metrics, verifies **AC-20**.

## Build plan

Tracer bullet: one event trigger firing one call through every layer first, then cron, chains and the surfaces.

1. Wire and schema: `TriggerId`, the trigger events, `triggers` and `trigger_firings` and the run changes by regenerating `InitialFunctions`, the options; move `DeliverableEvents` and `EventPattern` to Infrastructure and point Webhooks at them, satisfies **AC-1**, **AC-5**, **AC-14**
2. The tracer: create an event trigger (no agent rule yet), the `function_triggers` consumer, firing rows, `functions.fire_event` calling `FunctionCalls` as `system` with the event body and headers, the run's `trigger_id`; one integration test with `FakeExecutor`, satisfies **AC-1**, **AC-7**, **AC-8**, **AC-10**, **AC-14**
3. Triggers API in full: list, get, update, delete, validation, limits with the lock, the agent rule, events and audit, `last_run` and `next_run_at`, satisfies **AC-2** to **AC-6**, **AC-18**
4. Cron: `TriggerSchedules` on `IScheduler`, `functions.fire_cron`, the cron body, schedule cleanup on every delete path, satisfies **AC-9**, **AC-17**
5. Fire time rules: the read checks, new outcomes with nullable deployment, retries, job limits, backlog and the dropped counter, firing trim, satisfies **AC-12**, **AC-13**, **AC-15**, **AC-16**, **AC-17**
6. Chains: core columns by regenerating `InitialCore`, the relay and parking copy, `RecordedEvent`, `ITenantContext.CallChain` from the key, the outbox stamp, self events, depth refusal, satisfies **AC-7**, **AC-11**
7. Metrics, logs and the leak scan, satisfies **AC-19**, **AC-20**
8. Surfaces: marks, MCP tools, contract, `ContractCases`, SDKs, pinned lists (5 operations, 4 MCP tools, the `trg` prefix, 2 walled tables, 1 consumer, 2 job kinds, the new errors and events), the CLI, satisfies **AC-21**
9. Docs page, CLI reference, calling functions update, sidebar test, satisfies **AC-22**

## Consequences

**Positive**:
- Functions react to data and time without a second server, through the same checked call path, key and run record as every other call.
- Event visibility for functions can never drift from webhooks: one list, one matcher, one body builder.
- Loops between functions end on their own, at a cap a developer already knows from direct calls.
- Every triggered try leaves a run with a reason, even when nothing was called.

**Negative / tradeoffs**:
- A core change: three pipeline tables gain two columns and `InitialCore` is regenerated, so every contributor recreates dev databases.
- Triggered calls hold job slots for as long as the function runs (2 per kind per process); a busy instance raises `Jobs:Concurrency`.
- At least once: a lost job lease can call a function twice; functions dedupe by `Orvano-Event-Id`.
- No ordering between firings of one trigger, and no retry for a function's own failures.
- Firing bodies (event data) sit in Postgres while queued, like webhook messages.
- Runs gain a nullable `deployment_id`, a wire change for readers of `FunctionRun`.

**Neutral**:
- `InitialFunctions` is regenerated.
- The webhook pattern types move but behave the same; their tests move with them.

## Follow-up

- [ ] Feature 59: triggered runs carry `trigger_id`, triggers `event` and `cron`, caller `system`, a nullable `deployment_id` and three new outcomes; the run log shape is unchanged (note left for 59)
- [ ] Feature 61: the triggers section in the console (list with `next_run_at`, `last_run` and `dropped_firings`, add, edit, on and off, delete)
- [x] Feature 66: triggers in config as code (spec 0075)
- [ ] Feature 76: an agent's trigger create or widening update waits for approval (an `IApprovalTarget` kind) instead of `403`
- [ ] Opt in retries for a function's own failures, and ordered firings per trigger, if asked for
- [ ] Carry the chain through jobs a function key queues (such as `storage.delete_row_files`), if a loop through one is ever seen
