# Verify: Event pipeline · spec 0008 · updated 2026-11-30

_Steps derived from spec 0008 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

## Commands

- [x] `dotnet test --solution Orvano.slnx` → every suite passes, including the pipeline classes below → AC-1 to AC-17
- [x] `dotnet test --project server/tests/Orvano.IntegrationTests -- --filter-class "*PipelineThreadTests"` → a created project reaches `probe_consumer`, its `probe.work` job runs, then the outbox and `core.jobs` are empty and the log holds position 1 → AC-2, AC-4, AC-8
- [x] `--filter-class "*JobQueueTests"` → rollback leaves no job or schedule; no transaction throws; a dry run through the raw, tenant and EF Core commit points (both interceptor orders) leaves no job, no schedule and no pulse; a raw commit of a dry run is refused with `OR002`; a job or schedule alone marks the `Idempotency-Key` committed → AC-1
- [x] `--filter-class "*OutboxRelayTests"` → three events of one transaction get positions 1, 2, 3 in write order with a batch size of 2; a late commit gets position 2 and is never skipped → AC-2
- [x] `--filter-class "*OutboxRelayTests"` → a `probe.row.created` event about `posts` by a user arrives with `resource: posts`, `actor.id` starting `usr_`, topic `probe.posts.created`; a system event has `actor.id: null`; both validate against the served envelope schema; the writer refuses a resource on a definition without a noun → AC-3
- [x] `--filter-class "*EventConsumerTests"` → a handler that enqueued and then threw leaves no job and no moved bookmark, and the same events come again; a new consumer starts at the head; a filtered consumer sees only its types → AC-4
- [x] `--filter-class "*EventConsumerTests"` → with `probe_second` always failing, the other consumers see all five events → AC-5
- [x] `--filter-class "*EventConsumerTests"` → in a batch of five whose third always fails, 1 and 2 are handled, 3 is parked after waits of 1, 5, 25 and 125 seconds with one `Error` log, 4 and 5 follow; replay fails while the handler fails and succeeds once fixed → AC-6
- [x] `--filter-class "*EventConsumerTests"` → with every poll at 1 minute, three consumers see a commit through each commit point within 2 seconds; with silent signals and a 200 ms poll, too → AC-7
- [x] `--filter-class "*JobQueueTests"` → a later `run_at` waits, a second dedupe key returns `null`, an unknown kind stays queued with one warning → AC-8
- [x] `--filter-class "*JobRunnerTests"` → `probe.fail` waits 5, 20, 80, 320, 900, 900, 900 seconds and is dead after try 8; `PermanentJobException` and a broken payload are dead at once; `JobRetryException(30s)` sets the wait; a timed out try is counted and an ignored cancellation frees its slot within about 6 seconds → AC-9
- [x] `--filter-class "*JobRunnerTests"` → an expired lease puts the job back with its try counted; at `MaxAttempts` it is dead; the heartbeat stops a long job being reaped; an old token's finish changes nothing; a run reclaimed by the same process is cancelled at the next heartbeat → AC-10
- [x] `--filter-class "*PipelineRestartTests"` → a clean stop puts the running job back with `attempts` 0; a job finishing inside the grace keeps its outcome; a new host on the same database finishes every outbox row, log event and job, the running one after its lease → AC-11
- [x] `--filter-class "*JobRunnerTests"` → 23 jobs with `Jobs:Concurrency` 4 never run more than 4 at once; a capped kind runs one at a time; two runners claim disjoint jobs → AC-12
- [x] `--filter-class "*SchedulerTests"` → a minutely schedule fires once per due minute, skips while its job is queued, fires once after 2 hours down; code schedules match their declaration and undeclared ones are removed; `0 9 * * *` in Europe/Amsterdam moves from 08:00 to 07:00 UTC across the spring shift; 150 unknown rows and a broken row hold up nothing, and the broken one logs one error; with the worker on, a due schedule fires within 5 seconds → AC-13
- [x] `--filter-class "*PipelineCleanupTests"` → the trim keeps events a consumer has not passed and logs it at `Error`, then deletes them once it has; dead rows older than 7 days go; `RetryDeadJobAsync` requeues, and refuses a live job or a taken dedupe key → AC-14
- [x] `--filter-class "*PipelineAccessTests"` and `dotnet test --project server/tests/Orvano.ArchitectureTests` → the app login cannot write the log or read the outbox, reads the log and runs both functions; no other role runs them; a project role reaches no pipeline table; the wall test exempts exactly four tables; the source scan catches a planted query → AC-15
- [x] `--filter-class "*PipelineAccessTests"` and `*PipelineThreadTests` → each bad pipeline setting stops startup naming itself; a test host runs no pipeline service → AC-16
- [x] `--filter-class "*PipelineThreadTests"` and `*JobRunnerTests` → a `MeterListener` sees every `Orvano.Pipeline` instrument; a dead job logs one error with no payload text → AC-17
- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` → "The contract is current" → AC-18
- [x] `dotnet publish cli/Orvano.Cli -c Release -r <rid>` → no trim or AOT warning → AC-18
- [x] `pnpm --filter @orvano/website typecheck && pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` → `event-topic.ts` compiles and every page, Events included, passes → AC-18

## Value sourcing

- [x] Relay `position` and `recorded_at`: move the clock, relay, and check `recorded_at` equals the moved clock and positions continue from `last_position` → value rows "Relay"
- [x] Deliver `actor.id`: write one event per actor type (account, user, api_key, agent, system) and check each prefix (`acc_`, `usr_`, `key_`, `agt_`, null) → "Deliver actor.id"
- [x] First bookmark: register a consumer after 3 events and check its bookmark equals `last_position` → "first bookmark of a new consumer"
- [x] Fail a job wait: with jitter on, a failed try's wait falls between 0.8 and 1.2 times the computed delay → "Fail a job, the wait"
- [x] Fire a schedule `next_run_at` in a non UTC zone, on both sides of a daylight saving shift → "Fire a schedule, next_run_at"
- [x] Trim floor: a registered consumer at position 0 keeps every event older than the retention → "Trim, the floor"

## UI / manual

- [x] Open `/docs/concepts/events/` → it explains the envelope with `resource` and `actor`, the topic rule with two examples, the order and at least once promises, the 24 hour retention, and shows `event-topic.ts` → AC-18

## Acceptance-criteria coverage

- AC-1 JobQueueTests · AC-2 PipelineThreadTests, OutboxRelayTests · AC-3 OutboxRelayTests, PipelineUnitTests · AC-4 EventConsumerTests · AC-5 EventConsumerTests · AC-6 EventConsumerTests · AC-7 EventConsumerTests, PipelineUnitTests · AC-8 JobQueueTests, PipelineThreadTests · AC-9 JobRunnerTests · AC-10 JobRunnerTests · AC-11 PipelineRestartTests · AC-12 JobRunnerTests · AC-13 SchedulerTests, PipelineUnitTests · AC-14 PipelineCleanupTests · AC-15 PipelineAccessTests, ProjectWallTests, PipelineTableAllowListTests · AC-16 PipelineAccessTests, PipelineThreadTests · AC-17 PipelineThreadTests, JobRunnerTests · AC-18 contract check, CLI publish, website suites
