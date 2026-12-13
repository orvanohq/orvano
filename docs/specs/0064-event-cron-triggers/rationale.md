# 0064. Rationale: event and cron triggers

## Context

`docs/design/spec.md` (Functions, locked) lists four triggers: HTTP, events from the catalog (`db.orders.created`, `auth.user.created`), cron schedules and direct calls. Spec 0062 built HTTP and direct calls over one call path, `FunctionCalls`, which checks the caller, issues a short lived function key, runs the call through `FunctionInvoker` and records a run with captured logs. It handed this feature one line: run through `FunctionCalls` with triggers `event` and `cron`, each with its own function key, and record runs the same way.

The platform already has the parts a trigger needs. Spec 0008 gives an ordered event log with a bookmark per consumer, a leased job queue and a cron scheduler that accepts schedules made at runtime (`IScheduler`, `source = 'data'`). Spec 0057 decided which events a project may see outside the server (`DeliverableEvents`, a reviewed payload per type), how a pattern matches a type or topic (`EventPattern`), and the one body a server key sees (`EventBodies.ServerBody`).

The risks are the ones the scope row names for the Beta tier: a trigger must see only its own project's events, run with a scoped short lived key, never loop without bound on its own events, keep cron validated and capped, record every run, and leak no secret. The rest is plumbing that must not invent a second path for any of those.

This spec is linked to scope row 58 (`docs/scope/functions.md`), M5, Beta. Feature 59 (tenant logs) is built at the same time and reads the run record; this spec keeps the run's log shape and adds columns only.

## Options considered

### Option A: triggers as fields on the function

`event_patterns` and `cron` columns on `functions.functions`, set by `PATCH /v1/functions/{function}`.

**Pros**: no new table or endpoints; config as code reads it with the function.

**Cons**: one schedule per function (a daily and an hourly job need two functions); no per trigger on and off, description, last run or backlog counter; the agent rule would land on a general update; the function's audit diff mixes code and triggers.

### Option B: triggers as their own rows, a consumer with stored firings, data schedules, the call path as a system caller, and the depth carried on events (chosen)

`functions.triggers` rows (event or cron), a consumer that stores one firing per matching event and queues a job, one data schedule per cron trigger, both firing through `FunctionCalls`; loops bounded by stamping each event a function key writes with its run and depth.

**Pros**: several triggers per function, each with its own state; the webhook rules are shared code; the job queue gives retries, leases and limits; the depth bound reuses a cap developers already meet.

**Cons**: a core schema change for the chain stamp; two new tables.

### Option C: like B, but the event body in the job payload instead of a firing table

**Pros**: one table fewer.

**Cons**: up to 256 KiB per row in the hottest table (`core.jobs`, fill factor 70), event data in a table spec 0008 says holds no sensitive payload, no exactly once per (trigger, event) key, and no cheap pending count for the backlog cap.

### Option D: like B, but loops bounded by a rate breaker instead of the depth stamp

Count firings caused by function written events per trigger and turn the trigger off past a rate.

**Pros**: no core change.

**Cons**: a slow loop below the rate never ends; a function that bulk writes many rows trips it falsely; the bound is a guess, not a rule a developer can reason about.

## Rationale

Option B keeps every security decision where spec 0062 put it. A triggered call is just another caller of `FunctionCalls` (type `system`), so it gets the same function key, depth, redaction and run record; nothing about secrets or keys is new. Event visibility is not re-decided: moving `DeliverableEvents`, `EventPattern` and `EventPatternSet` into `Orvano.Infrastructure/Events/` (where `EventBodies` already moved for the same reason in spec 0057) means webhooks and triggers can never disagree on what a project may see.

The firing table copies the webhook message pattern that already works: exactly once per (trigger, event) under the consumer's transaction, a cheap pending count for the backlog cap, and the body kept out of `core.jobs`. Cron needs nothing new: the scheduler already skips a run while the previous job lives and turns missed runs into one.

The loop bound is the one real design choice. Without knowing which call wrote an event, any bound is a heuristic (Option D). The tenant context already knows the function key, and the outbox writer already reads the tenant context, so stamping the key's run and depth on the event is two nullable columns and a copy in the relay. It gives an exact rule (chains end at `Calls:MaxDepth`, the same cap direct calls have), exact tracing (`parent_run_id` across an event hop) and leaves every outward shape unchanged. Self events are excluded on top, because the common bug (an update handler that updates its own row) would otherwise spend the whole depth on every change.

### Interview answers (recorded from the design documents, as the brief allows)

| Question | Answer | Source |
|---|---|---|
| Separate trigger entity or fields on the function? | Separate rows, several per function | Option A's cons; spec.md lists triggers as a console section of their own |
| Which events may fire a trigger? | The webhook deliverable types only, of the trigger's own project | Brief; spec 0057 "Deliverable events" |
| What body does the function get? | The server body webhooks send, built by `EventBodies.ServerBody` | Brief ("same body rules webhooks use"); spec 0057 AC-11 |
| Patterns? | Webhook patterns (AC-8 of 0057), at most 20 per trigger | Spec 0057; 20 because a function has 10 triggers |
| Does the `invoke` rule apply? | No: a trigger is a member's own configuration, like a server key call | Spec 0062 AC-3 (bypass callers) |
| Who may create triggers? | Developer and up; agents with `functions.write`, `admin` to widen | AGENTS.md agent rules; spec 0057 AC-18; spec 0062 AC-1 |
| Caller identity in the run and headers? | `system`, no caller ID, plus `Orvano-Trigger-Id` | Spec 0008 (system actor for jobs); runs need the trigger, added as a column |
| Depth of a triggered call? | Cron 1; event 1, or the writing key's depth plus one | Scope row said depth 1; refined so chains end (brief: no unbounded loop) |
| How are cron lines validated? | `CronSchedule.TryParse`, IANA zone, must run within a year | Spec 0008 "The scheduler" |
| Cron caps? | 20 cron triggers a project, 10 triggers a function, 100 a project | Brief ("capped per project"); sized like webhooks (20 a project) |
| Minimum cron interval? | One minute, by the 5 field grammar | Spec 0008 |
| Overlap? | Skipped while the previous run's job lives | Spec 0008 AC-13 |
| Retries? | Only `busy` and `unavailable`, 4 tries; never the function's own errors | Spec 0062 failures; webhooks retry transport only |
| Delivery promise? | At least once; dedupe by `Orvano-Event-Id` | Spec 0008 AC-4 (consumers at least once), job leases |
| Runs for refusals? | Yes for triggers (`not_deployed`, `secrets_unavailable`, `depth_exceeded`) | Brief ("every run recorded with its outcome") |
| Backlog? | 1,000 queued firings per trigger, then dropped and counted | Spec 0057 AC-27 |
| Job concurrency? | 2 per kind per process | Spec 0008 `Jobs:Concurrency` 8; builds hold 2 |
| Secrets? | Opened only by `FunctionInvoker` at the call, as spec 0060 | AGENTS.md (spec 0060) |
| Console? | Feature 61 | Scope |
| MCP? | List, create, update, delete (delete destructive) | Spec 0060 and 0062 tool pattern; no secret in any answer |
| CLI? | `functions triggers list|add|remove` | Spec 0062 added CLI per feature; 67 completes the set |

No question needed the user: `docs/design/spec.md` settles the product (triggers from the catalog and cron), and the specs above settle every mechanism.

### Build notes

- The consumer handles batches: cache each project's enabled event triggers (with their pending counts) for the batch, as `WebhooksConsumer` does, and build the server body once per event.
- `FunctionCalls` needs a prepare by function ID with no rule check (a trigger fires by ID, and a renamed function keeps its triggers) and a caller with an explicit depth and parent run; the `system` caller has no user token, so redaction covers the key only.
- `RunAsync` already records runs for every outcome that reached the executor; the trigger path records the three refusals itself through `RunStore` with a null deployment.
- The outbox stamp: `TenantContextHolder` gains `SetCallChain`, called by the function key identify stage after `Set`; jobs and consumers never set it, so their events stay unstamped.
- `IScheduler.UpsertAsync` with a dry run is safe (it marks `orvano.dry_run`), so a dry run create runs the same steps and rolls back.

## References

- Spec 0008, event pipeline (consumers, jobs, scheduler)
- Spec 0057, webhook endpoints and signed delivery (deliverable events, patterns, server body, backlog)
- Spec 0060, function deployments and secrets (`FunctionInvoker`, secrets)
- Spec 0062, HTTP triggers and direct calls (`FunctionCalls`, function keys, depth, runs)
- `docs/design/spec.md`, Functions

## Cross check

A read only pass on another model (Sonnet) raised 16 points; the recommended fixes were applied: the organization comes from the envelope (AC-7); depth is checked in the consumer, which records `depth_exceeded` without a firing (AC-11); a per project backlog cap joins the per trigger one, and the loop promise is stated as bounded by depth and backlog (AC-12); `armed_at` stops a widened or re-enabled trigger from firing for older events (AC-7); the refusal record path and per try run IDs are named (AC-14); the delete and disable window, the overlap skip, the dry run `next_run_at`, the schedule payload, run log visibility and `last_run` after a trim are stated. Not taken: an instance wide cron cap (the per project caps and job limits already bound it; a follow up if an operator asks) and holding the trigger row locked across the call (a lock held for minutes would block every member change; the window is part of at least once).
