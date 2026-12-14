# Review, feat/project-overview, 2026-12-14

**Reviewed by**: Sonnet 5.5 (author on same family; fresh context)
**Scope**: 99 files, branch vs main (generated files not line reviewed)
**Verdict**: Changes requested

## Summary
Adds the Usage module (in memory counter, additive flusher, measure job, two read endpoints, health rule, cleanup), the supporting infrastructure edits, owner readers, and the console Overview and Projects cards. The server side is careful and matches spec 0084: counting is lock free and bounded, every read and write sets the project wall, SQL is parameterized, the list endpoint carries no agent mark, and the trigger consumer's count runs only after commit. The one real defect is in the console: the usage query keeps the previous project's data while another project loads.

## Major
### 🟠 Overview shows the previous project's figures after a project switch, `console/src/overview/usage.ts:56`
**Problem**: `placeholderData: keepPreviousData` keeps the last result for any key change, and the key includes the project. When the project in the address changes while the Overview stays mounted, the new project's name and ID render above the old project's tiles, chart and health lines until the new read lands (or if it fails, `isError` shows the error only after it resolves). Nothing checks `isPlaceholderData`.
**Why it matters**: wrong project's numbers and issue links (built with the new project ID) under another project's name; spec only wants keep-on-window-change.
**Suggested fix**: make the placeholder a function that keeps the previous data only when the previous query's project (queryKey[1]) equals the current project, otherwise undefined. Add an Playwright case that switches project.

## Minor
### 🟡 One persistent per-project flush failure starves every project behind it, `server/src/Modules/Orvano.Modules.Usage/Counting/UsageFlusher.cs:90`
**Problem**: on the first failing project the loop puts back that project and every later one and returns. Group order is stable, so a project whose write always fails (for example a rolled back or timing out hold) blocks all later projects every interval, growing the buffer until `MaxPendingKeys` drops counts.
**Suggested fix**: put back only the failing project's rows and continue with the rest; stop early only on cancellation or a connection level failure.

### 🟡 Counts can double on cancellation during commit, and other exception types lose counts and stop the host, `UsageFlusher.cs:84,120`
**Problem**: an `OperationCanceledException` thrown from `CommitAsync` (shutdown 5 s cut) may arrive after the server committed, yet the rows are put back (in memory only, so mostly harmless at shutdown, but it also applies to an `ExecuteAsync` cancellation followed by the shutdown flush, which would write them again). Any exception outside the four caught types (for example `ObjectDisposedException`, `ArgumentException`) drops the taken counts and, being thrown from a `BackgroundService`, stops the host by default.
**Suggested fix**: catch `Exception` (non fatal) in the loop body of `ExecuteAsync`, log, and put counts back; treat commit cancellation as unknown and accept at most one duplicate rather than a loss, or note it in docs.

### 🟡 A write failure in one project aborts the whole measure run, `server/src/Modules/Orvano.Modules.Usage/Measuring/MeasureJob.cs:93`
**Problem**: only the four source reads are guarded. Opening the connection, the hold or the upsert throwing for one project fails the job, so projects after it are not measured until the retry, and a persistent failure keeps them stale.
**Suggested fix**: wrap the write in the same per project failure handling (metric `failed`, log, continue); also consider concurrency for large instances since the loop is strictly sequential with four queries per project inside a 5 minute cron.

### 🟡 Lost count window in `UsageBuffer.Take`, `server/src/Modules/Orvano.Modules.Usage/Counting/UsageBuffer.cs:60`
**Problem**: a stale key is removed from the dictionary before its counter is emptied; an `Add` that already fetched that counter and runs after the remove adds to an orphaned counter. Only reachable for a stale hour (a `PutBack` racing the next take), so rare, but the "never loses" claim is not strict.
**Suggested fix**: take the counter first and remove only when the taken counts are empty and the key is stale, or accept and document.

### 🟡 Chart makes every bar a tab stop, `console/src/overview/usage-chart.tsx:96`
**Problem**: 24 focusable `g` elements (up to 8 for 7 days) in one chart add 24 tab stops with `role="img"`; keyboard users must tab through all of them although the hidden table already holds the data.
**Suggested fix**: one tab stop for the chart with arrow key movement (roving tabindex), or drop focusability and rely on the table.

### 🟡 Day partial detection ignores half hour zones, `console/src/overview/chart.ts:68`
**Problem**: `getHours() !== 0` and `!== 23` mislabel the first and last day in zones with 30 or 45 minute offsets (hour buckets start at :30 or :45 local), so a nearly full day is marked partial or a partial day is not.
**Suggested fix**: compare against the local day boundary (`start` equals the local midnight, last bucket end equals the next local midnight) instead of the hour number.

### 🟡 Missing tests for risky paths, `server/tests/`
**Problem**: the trigger consumer's `AfterCommit` count (a retried batch counts once) and a throwing measure source keeping the old row have no test (verify.md says so). The `EventConsumerContext.AfterCommit` helper and the `PipelineAdmin` replay call have no direct test either.
**Suggested fix**: one integration test that forces a consumer batch rollback and retry and asserts one count; one unit test for `Committed` ordering; one measure test with a throwing owner.

## Nits
- ⚪ `console/src/overview/overview-page.tsx:57`, local `window` shadows the global; name it `range`.
- ⚪ `console/src/overview/health.ts:41`, the `error_rate` link always points to `service=api`, but `/fn` calls also count in `errors`; consider no service filter.
- ⚪ `server/src/Modules/Orvano.Modules.Usage/Reading/UsageEndpoints.cs:88`, `Aggregate((0L, 0L), ...)` allocates a tuple per row; a plain loop reads easier.

## Strengths
- Counting is lock free with an `Interlocked` table, a hard key cap and a drop meter; the hour is fixed at count time and the flusher adds with an upsert, so several flushes and processes sum correctly.
- Every usage read and write goes through a transaction with `set_config('orvano.project_id')`, parameterized SQL only, `HoldAsync` before writes, and the list endpoint has no agent mark while `get` has `.AllowsAgents()` beside `.RequiresProject()`.
- `EventConsumerContext.AfterCommit` is a small, correct hook: it runs after `CommitAsync` succeeds in both the service and the admin replay, and never on rollback.
- The counter sits where the status is final (a thrown 500, 429 and a host without the Logs module all count) and management traffic is excluded by surface.
- Console: one time format through `When`/`chartTime`, chart with a hidden data table, links built with `filtersQuery`, keep-on-window-change UX, stable loading and error states.

## Test coverage
Server: `UsageTests` (14 integration cases: counting rules, flush adds, deleted project, measure, trim, list validation, agent 403) and `UsageUnitTests` (buffer cap, put back, stale keys, health rule) plus the pinned lists cover the main behavior well. Gaps: the trigger consumer AfterCommit path, measure source failure keeping the old row, and a flush where one project fails among several. Console: `overview.spec.ts` covers states, links, window query and axe in both themes; no case switches project while the Overview is open (the major above).

## Outcome (after the review)

- Major, fixed: `useProjectUsageQuery` keeps the previous answer only when it belongs to the same project. A new Playwright case switches to a project the console already knows, so the Overview stays mounted, and it expects the loading state. It fails on the old code at that line.
- Flusher, fixed: when one project's write fails, only that project's counts go back, and the rest are still written. Any failure outside one write is logged, and the loop goes on without stopping the host. The commit itself is never cancelled, so a cancel cannot put back counts that were already written.
- Measure, fixed: a write failure for one project is logged and counted as `failed`, and the run carries on.
- Buffer race, fixed: a stale counter is retired before its counts are taken. A count that lands on it afterward takes itself back out and goes to a live key.
- Chart, fixed: the bars are one tab stop (the newest bar), and the arrow keys, Home and End move between them. Focus still shows the tooltip, as AC-13 asks.
- Partial days, fixed: a day is partial when the hour before its first bucket, or after its last, falls on the same local date. This works for zones with half and quarter hour offsets.
- Tests, added: `UsageTests` covers a failing write for one project (the flush and the measure) and a measure source that throws. `EventConsumerTests` covers `AfterCommit`, which runs once per committed batch and never for one that rolled back.
- Nits: the page's `window` is now `range`. The `error_rate` link keeps `service=api` because spec 0084 AC-14 and AC-15 name it. The `Aggregate` call was left as it is.
