# 0084. Project overview page: per project usage counts in a new Usage module, the Overview page and health on the Projects page

**Date**: 2026-12-14
**Status**: Accepted

## Summary

A project now opens on a real Overview page that says how it is doing and how to connect to it. It shows API requests, server errors and function runs for the last 24 hours or 7 days (hour by hour), the number of users (all of them, and the ones who signed in during the window) and the bytes stored in buckets, a short health line, quick start snippets for Flutter, Next.js and TypeScript filled in with your server's address and project ID, and the Connect your AI card. The Projects page cards gain the same health line and three numbers, as in the `Projects` mockup. The counts come from a new Usage module: the server counts requests and function runs in memory, writes them once a minute into one row per project per hour, and every 5 minutes measures users, storage and failing webhooks and domains into one row per project.

## Requirements

**User stories**:

- As a developer, I want to open a project and see at a glance how much traffic it gets, whether it is failing, how many users it has and how much it stores, so that I notice a problem before my users report it.
- As a developer, I want to jump from an error count straight to those errors in the Logs page, so that a number turns into a cause in one click.
- As a developer starting a new app, I want a copyable snippet for my platform with my server's address and project ID already in it, so that I connect my app in a minute.
- As a member looking at the Projects page, I want each card to say whether the project is healthy and how busy it is, so that I know which project needs me.
- As an agent, I want to read a project's usage and health through MCP, so that I can answer "is my app working" without a person.

**Acceptance criteria**:

Server, counting:

- **AC-1** (requests and errors): every request that the stage 2 capture ties to a project (`TenantLogProject` is set, the same point that writes the tenant log entry, spec 0065) and whose endpoint (the same `matched` endpoint the capture reads: `context.GetEndpoint()`, else the exception handler's endpoint, so a thrown 500 still counts) carries `SurfaceMetadata` `client` or `server`, or the new `UsageCountedMetadata` marker that the Functions module puts on the `/fn` route (spec 0062), adds 1 to that project's `requests` for the current UTC hour, whatever its status (a `429` refusal and a `499` client close included). A request answered with a status of 500 or more also adds 1 to `errors`. `management` requests (the console, the CLI, agents and MCP tool calls) are not counted. `log.list` and `log.explain`, which the log capture skips, are management requests and so are not counted either. A request with no project (a refused credential before project resolution, a `/fn` call to an unknown project, the sites host, OAuth and GitHub routes) is not counted, and neither is a call on a function's custom domain (the `function_domains` branch sets no `TenantLogProject`, spec 0083; its run still counts under AC-2). The count is taken where the capture has resolved the final status, before its `ITenantLog` lookup and its `429` branch (so a host without the Logs module and a rate limited request still count), with `IUsageCounter` resolved through `GetService` (null is a no op). Its hour is the hour at the end of the request, as for the log entry, so a realtime socket counts once, when it closes.
- **AC-2** (function runs): every `functions.runs` row the Functions module records (spec 0062: one per call that reached the executor, and the refusals it records) adds 1 to `function_runs` for the current UTC hour, and 1 to `function_failures` when its `outcome` is anything but `ok` (a refusal such as `secrets_unavailable` or `depth_exceeded` counts as a failure: the call did not run as asked; the docs list the outcomes). The count is taken only after the row is committed: right after the non transactional `RunStore.InsertAsync(database, …)` succeeds (`FunctionCalls.RecordAsync`, `TriggerJobs.RecordRefusalAsync`), and for the refusals `FunctionTriggersConsumer` inserts inside its own transaction, after that transaction commits (the consumer collects them and counts after commit), never inside `RunStore.InsertAsync(connection, transaction, …)`, so a rolled back or retried batch never counts twice.
- **AC-3** (counting never hurts a request): counting goes through `IUsageCounter` (`Orvano.Contracts`), which adds to an in memory table keyed by project and hour and never waits, throws or touches the database: a `ConcurrentDictionary` of key to a counter object whose four fields change only through `Interlocked.Add`, and which the flusher empties with `Interlocked.Exchange(ref field, 0)`. The hour is fixed at count time and never recomputed, so a count at 10:59:59.9 flushed at 11:00:03 lands in the 10:00 row (a row for a past hour is normal). A no op counter is registered by Infrastructure and replaced by the Usage module, as `ITenantLog` is. The table holds at most `Usage:MaxPendingKeys` (default 100,000) project and hour keys; a count for a new key past that is dropped and counted on the `orvano.usage.dropped` meter instrument.
- **AC-4** (flush): every `Usage:FlushInterval` (default 60 seconds) and once at shutdown (at most 5 seconds), the Usage module writes the pending counts into `usage.hours`, one transaction per project (all of its hour keys, usually one, two at an hour boundary) on the app login, opened on the module's own `NpgsqlDataSource` with `set_config('orvano.project_id', …, true)` as the Logs and Webhooks jobs do (never `ITenantDatabase`, which is `MigrationApplier`'s alone): it first calls `IProjectDirectory.HoldAsync` (skipping, and dropping the counts of, a project that no longer exists), then adds the counts with `INSERT ... ON CONFLICT (project_id, hour) DO UPDATE SET requests = hours.requests + excluded.requests, ...`, so several processes and several flushes add up. Counts are taken out of memory before the write (keys whose four counts are all 0 are skipped) and added back with `Interlocked.Add` when the write fails, so a failing database loses nothing; a key put back that is no longer in the table counts as a new key against the cap, so a failed flush never grows memory past it. One flush runs at a time per process (a gate); several processes are safe because the upsert adds. The flusher is a `BackgroundService` whose `StopAsync` runs the last flush with a 5 second token before the host disposes the data source; a request counted after that flush is lost, and a crash loses at most one interval. A project being deleted while its flush runs waits for the hold to end, and `usage.forget_project` runs after it. The counts are approximate by design and the docs say so. That includes a commit whose answer is lost (the connection breaks, or nothing comes back in time): Postgres may have kept the counts and they are added back all the same, so that one interval of one project can count twice. This is meant (2027-01-01): a rare double count is better than losing counts.
- **AC-5** (measure): the code schedule `usage.measure` (`*/5 * * * *`, UTC, registered with `services.AddSchedule` like `functions.trim_runs`; the pipeline's scheduler enqueues one job per tick for the whole instance, and a tick that finds the last run still going is skipped by the job's dedupe key `usage.measure`) runs the job `usage.measure`, which takes one list of every project (`IProjectDirectory.ListAsync`) and, per project, reads through `Orvano.Contracts` interfaces answered by their owners, each one read only query on the owner's own platform table, on the app login with the wall set for that project (all four are platform tables in the module schemas, not tenant SQL), answering zeros for a project with no rows: users (`IUserCounts`, Auth: the total of `auth.users` rows, and those with `last_sign_in_at` in the last 24 hours and the last 7 days), storage (`IStorageTotals`, Storage: the sum of `storage.files.size` and the file count), failing webhooks (`IFailingWebhooks`, Webhooks: endpoints that are enabled with `failing_since` set, or turned off with `disabled_reason = 'failing'`) and failing domains (`IFailingDomains`, Sites: `status = 'verified'` with `failing_since` set). It then holds the project and upserts its one `usage.gauges` row with `measured_at` = the job's clock. A source that fails for one project keeps that project's previous row (logged at warning with the project ID and the source name only) and the walk goes on; a project deleted meanwhile is skipped.

Server, reading:

- **AC-6** (`project_usage.get`): `GET /v1/usage?window=24h|7d` (`management`, `.RequiresProject()`, `.RequiresRole(ApiRole.Viewer)`, `.AllowsAgents()`, the MCP tool `get_project_usage`, not destructive) answers the project's usage for the window (default `24h`; anything else is `400 request.validation_failed` naming `window`): `window`, `since` (the start of the first hour bucket), `until` (the server's now), the four totals, `hours` (every hour bucket of the window oldest first, 24 or 168 of them, zeros included, each with `at` and the four counts), `users` (`total` and `active` for the window, or null before the first measure), `storage` (`bytes` and `files`, or null), `health` (AC-8) and `measured_at` (or null). The window's buckets are `date_trunc('hour', now)` (UTC, `now` from `TimeProvider`) and the 23 (or 167) hours before it; the read selects `hour >= since AND hour <= current hour`; `since` and `until` are RFC 3339 UTC. Counts still in memory (at most one flush interval of each process) are not in the answer. A project that no longer exists answers the project stage's `404 project.not_found`. `users.active` is the count at `measured_at`, not at `until`.
- **AC-7** (`project_usage.list`): `GET /v1/usage/projects?project_ids=prj_…,prj_…` (one comma separated string of 1 to 100 project IDs, because the contract and `Orvano.SdkGen` have no array query parameter yet; `management`, instance level with no `.RequiresProject()`, `.RequiresRole(ApiRole.Viewer)`, no agent mark) answers `data`, one item per listed project that exists, in the order asked: `project_id`, `requests` and `errors` for the 24 hour window, `users_total` and `storage_bytes` (null before the first measure), `health` and `measured_at`. A missing or empty value, a malformed ID, a repeated ID or more than 100 IDs is `400 request.validation_failed` naming `project_ids`; an unknown or deleted project is left out, not an error. It opens one connection and reads the listed projects one after another, one short read only transaction each with the wall set (two statements: the gauge row and the hour sums), which for 100 projects is a few hundred milliseconds at worst; no cache. Members are instance wide (spec 0011: a role is an instance role and every member sees every project), so a viewer may read every listed project and no per project check applies.
- **AC-8** (health): `health` is `{ status, issues }`, computed on read. `issues` lists, in this order and only when it applies (`HealthRule`, one pure class, thresholds from `IOptions<UsageOptions>`, so a change applies at restart): `failing_webhooks` (`count` = the measured count, more than 0), `failing_domains` (likewise), and `error_rate` (`count` = errors and `requests` = requests over the current and the previous hour bucket, when requests are at least `Usage:Health:MinRequests`, default 100, and errors divided by requests is at least `Usage:Health:ErrorRate`, default 0.05). `status` is `healthy` when `issues` is empty, else `attention`. Before the first measure the two measured issues are simply absent; a new project with no rows at all is `healthy` with no issues and `measured_at` null. A recovered webhook or domain leaves the issue up to the next measure (at most 5 minutes).
- **AC-9** (retention and cleanup): the daily schedule `usage.trim` (`23 4 * * *`, UTC) deletes `usage.hours` rows older than `Usage:Retention` (default 30 days, whole days from 8 to 90), one project at a time under its wall with one statement each (at most a day's 24 rows per project per run). The consumer `usage_projects` enqueues `usage.forget_project` on `project.deleted`, which deletes the project's `usage.hours` and `usage.gauges` rows under the deleted project's wall (set with `set_config` as `logs.forget_project` does; it does not call `HoldAsync`, which would answer gone). These writes carry no event: they are a named exception to the outbox rule (AC-21).
- **AC-10** (everywhere else the API is; both operations get `ContractCases` and a line on the docs page, which the operation docs coverage needs): the contract, the generated SDKs (`@orvano/management`) and the CLI (`orvano usage [--window 7d]` for `project_usage.get`; `project_usage.list` has no command, its home in `cli/commands.yaml` says the Projects page uses it) are regenerated; a docs section "The project overview" on a new page `/docs/start/project-overview/` explains the counts, the windows, health and that the numbers are approximate, with a compiling sample `website/samples/typescript/project-usage.ts`.

Console:

- **AC-11** (the page): the Overview rail destination (`serviceNav.overview`, its `stub` and `milestone` removed; the icon stays `Gauge`) opens `/console/project/overview/` for every role, inside `Page width="full"`, with `PageHeader` (the project's name as the `h1`, the ID in mono with a copy button, the `nav.ts` description). A project now opens on Overview: the project card's link and the New project dialog's move after create use `pages.overview.path` (spec 0074 AC-19 sent them to Database only until Overview shipped); the project switcher keeps opening the current area's landing.
- **AC-12** (window and tiles): a `ToggleGroup` labelled `Window` with `Last 24 hours` (default) and `Last 7 days` keeps its choice in the page address as `window=7d` (absent for 24 hours; an unknown value is dropped with the page's notice, as Logs does). Five tiles, each a labelled figure with its number in `tabular-nums`: **Requests** (the total), **Errors** (5xx answers, with the share of requests as a percentage to one decimal when requests are above 0), **Function runs** (the total, and "N failed" when failures are above 0), **Users** (the total, and "N active" for the window, as of `measured_at`), **Storage** (bytes through `formatBytes` from `console/src/storage/sizes.ts`, the console's one 1,024 based format, `2.4 GiB`, and the file count). Numbers use `Intl.NumberFormat` with `notation: "compact"` above 9,999 (`18.2k`) and the full number in the tile's accessible text. A tile whose value is null (not measured yet) shows `Not counted yet` and the line "The first count arrives within 5 minutes."
- **AC-13** (chart): one bar chart "Requests and errors" under the tiles, hand drawn SVG (no chart dependency): one bar per hour for 24 hours, one bar per local date for 7 days (the console sums the hourly buckets by the browser's local date of each bucket's start, so 168 hours give up to 8 bars and the first and last are partial and labelled as such in the hidden table; a daylight saving day sums 23 or 25 hours; the tiles' totals stay the whole window), errors drawn as an overlay from each bar's base (errors are part of requests, never stacked on top), a linear y scale from 0 to the largest bar, colours from the tokens only, x labels every 6th hour for 24 hours and every bar for 7 days, through `formatDate`, and hover or focus on a bar shows its time and both counts. The chart has a text alternative: a visually hidden table with the same rows (time, requests, errors) and a caption naming the window, and the figure's `aria-describedby` names it. With every count 0 the chart shows the empty line "No requests in this window yet."
- **AC-14** (errors link to Logs): when errors are above 0 the Errors tile carries the link "View errors in Logs", built with `filtersQuery` from `console/src/logs/filters.ts` as `service=api`, `level=error`, `range=24h` (spec 0071); in the 7 day window its text is "View the last 24 hours of errors in Logs", because a log search reads at most one day (`Logs:Search:MaxRange`). The Function runs tile's "N failed" links the same way with `service=functions` (its run end entry is level `error` for every outcome but `ok`), with the same 7 day wording. The docs say the Logs page may show fewer entries than the tile counts, because the log stream drops entries past its limits.
- **AC-15** (health): a Health line under the header: `Healthy` with a success dot, or each issue as its own line with a warning dot and a link: `N failing webhooks` to the Webhooks page, `N failing custom domains` to `/docs/sites/custom-domains/` (no console domains page exists yet), `High error rate: X% of N requests in the last two hours` to Logs as in AC-14. The issue words are built once, in `console/src/overview/health.ts`, and the Projects page card uses the same function. Status is never shown by colour alone: the words carry it. Before the first measure it says `Healthy` only if the error rate is fine and adds "Webhooks and domains not checked yet."
- **AC-16** (quick start): a "Connect your app" section with a `SectionNav`-free tab list (Radix `Tabs`, one view of one page) of **Flutter**, **Next.js** and **TypeScript** (Flutter first, the README order), each with: the install text exactly as its docs page gives it (`website/src/content/docs/docs/sdks/flutter.mdx` the `pubspec.yaml` block, `nextjs.mdx` and `typescript.mdx` the `npm install orvano` block (`orvano@next` before 2026-12-31, spec 0029); a Playwright test reads those `.mdx` files, as `console/tests/ai.spec.ts` does for the AI snippets, and fails unless each install string in `snippets.ts` appears verbatim in a fenced block of its page), then a code block filled with the server's address (`server_url` from `mcp_setup.get`, which is `Api:PublicUrl`'s origin with no path, the value the SDKs take as `url` and `endpoint`) and the project's ID: Flutter `OrvanoFlutter.initialize(endpoint: …, project: …)`, Next.js the `.env.local` lines `NEXT_PUBLIC_ORVANO_URL` and `NEXT_PUBLIC_ORVANO_PROJECT`, TypeScript `createClient({ url, project })`; and a "Full guide" link to the page. Every block is a `CopyBlock`. No snippet holds a key or token: the app SDKs take only the address and the project ID. The tab choice is kept in `localStorage["orvano:quickstart"]` (not the address). When the project has no platform (`platform.list` with `{ project }` answers an empty list; a failed read shows no note) the section opens with the note "Add your app as a platform first: browsers and apps reach Orvano only from a registered platform." and a link to Settings, Platforms; while `mcp_setup.get` loads or fails the code blocks show `Loading` or its `LoadError` and the install text stays.
- **AC-17** (Connect your AI): the page ends with `ConnectYourAiCard` from `src/ai/agents/connect-card.tsx`, unchanged.
- **AC-18** (states): the usage read shows `Loading`/skeleton tiles first and `LoadError` with Try again on failure; it reads again every 60 seconds while the tab is visible (TanStack `refetchInterval` with `refetchIntervalInBackground: false`) and when the window changes (the window is part of the query key, with `placeholderData: keepPreviousData` so the tiles do not flash back to skeletons on a toggle). A "Counted up to about <When>" caption names `until` (counts may lag by a minute), and "Users and storage measured <When>" names `measured_at` when set.
- **AC-19** (Projects page): each project card shows, under its ID, the health line (`Healthy` or the first issue's words, plus "and N more" when there are more) and three figures: `Requests · 24h`, `Users`, `Storage`, as in the mockup, formatted as in AC-12, the health words from `health.ts`, with `—` and the accessible text "not counted yet" for a null. The page asks `project_usage.list` once per loaded page of projects (that page's IDs, at most 100, as `project_ids`), keyed by those IDs, `staleTime` 60 seconds. While it loads the figures show a skeleton line; if it fails the cards keep their name, ID and date and show "Usage unavailable" in place of the figures (no Try again per card; the page refetches on focus). The card's link opens Overview (AC-11).
- **AC-20** (accessibility): both pages meet WCAG AA (axe clean in both themes, keyboard reachable tabs, toggle, chart bars and links, visible focus, AA contrast, figures announced as "Requests, last 24 hours: 18,204"), and status is always in words.

Rules:

- **AC-21** (outbox exception): `usage.hours` and `usage.gauges` writes (AC-4, AC-5, AC-9) write no event and no audit row; the root `AGENTS.md` list of named exceptions gains them. They are counts, not state anyone changes.

## Decision

**Chosen option**: Option 2: a Usage module with in memory counters flushed into hourly rows, measured gauges every 5 minutes, and health computed on read.

Requests, errors and function runs are counted where they happen into one row per project per UTC hour in a new `usage` schema; users, storage and failing webhooks and domains are measured every 5 minutes into one row per project; two `management` reads (`project_usage.get`, with an MCP tool, and `project_usage.list`) serve the Overview page and the Projects page cards.

**Implementation skills**: `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) · `postgresql-best-practices` (`.claude/skills/postgresql-best-practices/`) · `dataviz` (the session's chart skill, for the bar chart's colours, marks and text alternative)

## Feature design

**Data model sketch** (schema `usage`, owned by `Orvano.Modules.Usage`, one baseline migration `InitialUsage`, both tables behind the project wall with an index leading on `project_id`):

| Table | Column | Type | Null | Notes |
|---|---|---|---|---|
| `usage.hours` | `project_id` | `uuid` (ProjectId) | no | PK part 1 |
| | `hour` | `timestamptz` | no | PK part 2; a whole UTC hour: the writer truncates, and `CHECK (date_trunc('hour', hour AT TIME ZONE 'UTC') = hour AT TIME ZONE 'UTC')` guards it |
| | `requests` | `bigint` | no | default 0, `>= 0` |
| | `errors` | `bigint` | no | default 0, `>= 0` |
| | `function_runs` | `bigint` | no | default 0, `>= 0` |
| | `function_failures` | `bigint` | no | default 0, `>= 0` |
| `usage.gauges` | `project_id` | `uuid` | no | PK |
| | `users_total` | `bigint` | no | |
| | `users_active_24h` | `bigint` | no | |
| | `users_active_7d` | `bigint` | no | |
| | `storage_bytes` | `bigint` | no | |
| | `storage_files` | `bigint` | no | |
| | `failing_webhooks` | `integer` | no | |
| | `failing_domains` | `integer` | no | |
| | `measured_at` | `timestamptz` | no | |

No foreign key to `projects` (one schema per module); `project.deleted` and the hold in every write keep rows from outliving their project. The PK `(project_id, hour)` is the wall's leading index for `hours`; `gauges` uses its PK. Grants for the app login: `usage.hours:DELETE,INSERT,SELECT,UPDATE`, `usage.gauges:DELETE,INSERT,SELECT,UPDATE`.

**State transitions**: none. A gauge row is replaced whole by each measure; an hour row only grows until the trim deletes it.

**API surface**:

| Operation | Method and path | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `project_usage.get` | `GET /v1/usage` | `Orvano-Project` (req), `window`: `24h`\|`7d` (opt) | `ProjectUsage`: `window`, `since`, `until`, `requests`, `errors`, `function_runs`, `function_failures`, `hours[]` (`at` + the four counts), `users` (`total`, `active`) or null, `storage` (`bytes`, `files`) or null, `health` (`status`, `issues[]` of `kind`, `count`, `requests`), `measured_at` or null | `management`, viewer and up, any live agent token (`.AllowsAgents()`), MCP `get_project_usage` | `400 request.validation_failed`, `400 project.required`, `404 project.not_found`, `403 auth.role_required` |
| `project_usage.list` | `GET /v1/usage/projects` | `project_ids` (req, comma separated, 1 to 100) | `data[]` of `ProjectUsageSummary`: `project_id`, `requests`, `errors`, `users_total` or null, `storage_bytes` or null, `health`, `measured_at` or null | `management`, viewer and up, no agent | `400 request.validation_failed`, `403 auth.role_required` |

Wire records live in `Orvano.Wire/Usage/` with XML docs (`ProjectUsage`, `UsageHour`, `UsageUsers`, `UsageStorage`, `ProjectHealth`, `HealthIssue`, `ProjectUsageSummary`, `ProjectUsageList`); `HealthIssue.Requests` is set only for `error_rate`. Both operations are GETs: no idempotency or dry run applies. No new error code.

Contracts (`server/src/Orvano.Contracts/`, one file each, XML docs):

- `IUsageCounter`: `void Request(ProjectId project, int status)`, `void FunctionRun(ProjectId project, bool failed)`. Infrastructure registers `NoUsageCounter`; the Usage module replaces it.
- `IUserCounts` (Auth): `Task<UserCounts> CountAsync(ProjectId, DateTimeOffset activeSince24h, DateTimeOffset activeSince7d, CancellationToken)`.
- `IStorageTotals` (Storage): `Task<StorageTotals> MeasureAsync(ProjectId, CancellationToken)`.
- `IFailingWebhooks` (Webhooks) and `IFailingDomains` (Sites): `Task<int> CountAsync(ProjectId, CancellationToken)`.

Each owner answers with one walled, read only query on its own tables in its own short transaction.

**Value sourcing**:

| Action | Value produced or displayed | Source |
|---|---|---|
| Count a request | project | `TenantLogProject` feature (set by the project stage or `/fn`) |
| Count a request | counted or not | the matched endpoint's `SurfaceMetadata` (`client`, `server`) or the new `UsageCountedMetadata` marker (`Orvano.Infrastructure/Api/Conventions/`, set with `.CountsAsAppRequest()`) the Functions module puts on the `/fn` route |
| Count a request | error | the final status the capture already computes (a throw is 500, an abort 499) |
| Count a request or run | hour | `TimeProvider` now at the end of the request (or after the run row commits), truncated to the UTC hour |
| Count a run | failed | `outcome != "ok"` of the run row being recorded |
| Measure | users total, active 24h and 7d | `auth.users` count, `last_sign_in_at >= now - 24h` and `>= now - 7d`, `now` from the job's `TimeProvider` |
| Measure | storage bytes, files | `sum(storage.files.size)`, `count(*)` |
| Measure | failing webhooks | `webhooks.endpoints`: `enabled and failing_since is not null` or `not enabled and disabled_reason = 'failing'` |
| Measure | failing domains | `sites.domains`: `status = 'verified' and failing_since is not null` |
| `project_usage.get` | window buckets, `since`, `until` | `window` param (default `24h`) and `TimeProvider` now, buckets from `date_trunc('hour', now)` back |
| `project_usage.get` | totals, `hours[]` | sums and rows of `usage.hours` in the window, missing hours filled with zeros |
| `project_usage.get` | `users.active` | `users_active_24h` or `users_active_7d` by window |
| `project_usage.get`, `.list` | health | AC-8 from `usage.gauges` and the last two `usage.hours` buckets, thresholds from `Usage:Health:*` |
| Overview | project name and ID | `useProject` (`project.get`) |
| Overview | server address in snippets | `server_url` of `mcp_setup.get` (spec 0080) |
| Overview | install text | the docs `.mdx` text, copied into `console/src/overview/snippets.ts` and checked by a test |
| Overview | platform note | `platform.list` (spec 0012) is empty |
| Overview | 7 day bars | `hours[]` summed by the browser's local date |
| Overview | Logs links | `filtersQuery(project, …)` from `console/src/logs/filters.ts` |
| Overview | window | the `window` address parameter |
| Projects cards | figures and health | `project_usage.list` for the loaded page's IDs; the issue words from `console/src/overview/health.ts` |
| Overview and cards | byte text | `formatBytes` in `console/src/storage/sizes.ts` |

**Key invariants**:

- A count is added exactly once per flush that succeeds: it leaves memory before the write and returns only if the write fails.
- An hour row only grows until it is trimmed; the flush adds, never sets.
- No usage row is written for a project that `HoldAsync` says is gone.
- Counting never blocks, throws or opens a connection on the request path.
- Health is never stored; it is computed from the rows on every read with the current thresholds.

**Security model**: both reads are `management`, viewer and up, like the rest of the console's reads; no value is secret (counts only). Roles are instance wide (spec 0011), so every member may see every project's usage. `project_usage.get` is open to any live agent token of the project, capped by its issuer's role, and answers nothing a viewer could not read. `project_usage.list` is instance level, so agents (one project only) cannot call it, and it answers only the IDs asked. Every row sits behind the project wall; the measure and flush run on the app login, never the owner login. No log line carries more than a project ID, a source name and a count.

**Configuration required** (all under `Usage:`, validated at startup with `ValidateOnStart`):

- `Usage:FlushInterval`: how often counts are written, default 60 seconds, from 1 second to 5 minutes.
- `Usage:MaxPendingKeys`: the in memory key cap, default 100,000, from 1,000 to 10,000,000.
- `Usage:Retention`: how long hour rows are kept, default 30 days, whole days from 8 to 90.
- `Usage:Health:ErrorRate`: default 0.05, above 0 and at most 1.
- `Usage:Health:MinRequests`: default 100, from 1.

No new secret or environment variable for self hosters; the Compose file needs no change.

**Critical test scenarios**:

- Idle console: repeated `project_usage.get` and `realtime_stats.get` calls (management) leave `requests` at 0, verifies **AC-1**.
- A `429` client request and one on a host without the Logs module both count, verifies **AC-1**.
- A `FunctionTriggersConsumer` refusal in a batch that rolls back and is retried counts once, verifies **AC-2**.
- Happy path: 3 `client` requests (one answered 500) and 1 `management` request on project A, then a flush: `GET /v1/usage` answers `requests` 3, `errors` 1, and the current hour bucket holds them, verifies **AC-1**, **AC-4**, **AC-6**.
- Two flushes and two counter instances for the same hour add up (6 after 3 and 3), verifies **AC-4**.
- A flush whose transaction fails keeps the counts and the next flush writes them; past the key cap a new key is dropped and the meter counts it, verifies **AC-3**, **AC-4**.
- A project deleted before the flush: no row appears and `usage.forget_project` removes the rest, verifies **AC-4**, **AC-9**.
- A function call that times out adds 1 run and 1 failure, verifies **AC-2**.
- The measure job writes users (one signed in 2 days ago counts in 7d only), storage, one failing and one turned off webhook (2), one failing verified domain; a throwing source keeps the old row, verifies **AC-5**.
- Health: 200 requests with 12 errors in the last two buckets is `attention` with `error_rate`; 99 requests all failing is `healthy`, verifies **AC-8**.
- `window=7d` answers 168 buckets; `window=30d` is `400`, verifies **AC-6**.
- `project_usage.list` with a deleted ID leaves it out; 101 IDs, a repeated ID or an empty `project_ids` is `400`; a viewer may call it, an agent token gets `403`, verifies **AC-7**.
- The trim deletes rows older than the retention and keeps newer ones, verifies **AC-9**.
- Console: the Overview page with a mocked usage answer shows the five tiles, the chart's hidden table, the Logs links with `service=api&level=error&range=24h`, the health lines with their links, the three snippets with the project's ID and the server address, the platform note when none exists, the 7 day toggle in the address, `Not counted yet` with null gauges, and the axe scan passes in both themes, verifies **AC-11** to **AC-18**, **AC-20**.
- Console: each install string in `snippets.ts` appears verbatim in a fenced block of its docs `.mdx`, verifies **AC-16**.
- Console: toggling the window keeps the previous figures until the new answer arrives, and the 7 day chart's hidden table names its partial first and last days, verifies **AC-13**, **AC-18**.
- Console: the Projects page cards show health and the three figures from one `project_usage.list` call, `—` for null, "Usage unavailable" on failure, and the card opens Overview, verifies **AC-11**, **AC-19**.

## Build plan

Tracer Bullet: the thinnest end to end thread first (requests counted, flushed, read and shown), then thicken one strand at a time.

1. Module skeleton: `server/src/Modules/Orvano.Modules.Usage/` (two public entry points, `UsageOptions` with validation, `UsageMetrics` meter `Orvano.Usage` in `OrvanoMeters`), the `usage` schema and `InitialUsage` with both tables, walls, checks and grants; wire it in the Host, the solution and `deploy/orvano.Dockerfile`'s restore list; the module references only Wire, Contracts and Infrastructure (`ReferenceRules`); `DatabaseStartupTests` grants, `TelemetryMeterTests`, `ProjectWallTests` policy count, satisfies **AC-4**, **AC-21**.
2. `IUsageCounter` with the Infrastructure no op, the Usage module's `UsageBuffer` (key cap, drop meter) and `UsageFlusher` (the hosted loop, hold, additive upsert, put back on failure, shutdown flush); the call in `TenantLogCapture` before its `ITenantLog` lookup with the surface rule, and `.CountsAsAppRequest()` on `/fn`, satisfies **AC-1**, **AC-3**, **AC-4**.
3. `project_usage.get` with the window, buckets and zero fill (users, storage and health null or empty until step 5), the Wire records, the MCP tool, contract export, SDK and CLI regeneration (`cli/commands.yaml` homes), `ContractCases`, and the pinned lists (ContractDocumentTests paths, ContractCatalogTests if it counts operations, SdkGen ReaderTests count, McpConventionTests and McpUnitTests, `deploy/smoke-test.sh`'s MCP read tool list, AgentTokenScenarioTests and `AgentCoverage.Check` (get carries `.AllowsAgents()` beside `.RequiresProject()`, the list carries no agent mark), RoleCoverageTests), satisfies **AC-6**, **AC-10**.
4. Console thread: the Overview page replacing the stub (route, `pages.ts`, `nav.ts` icon and `stub` removed), the window toggle, the Requests and Errors tiles with the Logs link, the landing switch to Overview; Playwright happy path, satisfies **AC-11**, **AC-12**, **AC-14**.
5. Function runs: `IUsageCounter.FunctionRun` after each committed run row (the two non transactional inserts, and after commit in `FunctionTriggersConsumer`), the tile and its failed link, satisfies **AC-2**, **AC-12**, **AC-14**.
6. Measure: the four Contracts interfaces and their owners' queries, the `usage.measure` job and schedule, the gauges upsert, `users`, `storage` and `measured_at` in the answer, the tiles' measured states; `SchedulerTests`, satisfies **AC-5**, **AC-6**, **AC-12**, **AC-18**.
7. Health: AC-8's rule in one pure `HealthRule` class (unit tested), in both answers, and the Overview health lines, satisfies **AC-8**, **AC-15**.
8. `project_usage.list` and the Projects page cards, satisfies **AC-7**, **AC-19**.
9. The chart and its hidden table, the 7 day local day grouping, satisfies **AC-13**.
10. Quick start (`console/src/overview/snippets.ts`, the tabs, the platform note, the docs text test) and the Connect your AI card, satisfies **AC-16**, **AC-17**.
11. Retention and cleanup: `usage.trim` and its schedule, the `usage_projects` consumer and `usage.forget_project`; `SchedulerTests`, `EventConsumerTests`, satisfies **AC-9**.
12. States, refetch and the accessibility pass (axe in both themes, keyboard), satisfies **AC-18**, **AC-20**.
13. Docs page `/docs/start/project-overview/` with the sample (docs sidebar test), the console AGENTS lines and fixtures defaults (`GET /v1/usage`, `GET /v1/usage/projects`), the outbox exception line, satisfies **AC-10**, **AC-21**.

## Consequences

- Positive: the console's first page is real and useful; the counts are cheap (one memory add per request, one upsert per project per minute), exact enough for a dashboard, and survive restarts and several processes. The Usage module is the natural home for the quotas the design spec plans (usage roll ups every minute).
- Positive: agents can answer "is my app working" through `get_project_usage` with the same rules as people.
- Negative: counts are approximate: a crash loses up to one flush interval, and the gauges lag by up to 5 minutes. The docs say so.
- Negative: a new module means another set of pinned lists (Dockerfile restore list, grants, schedules, consumers, meters) for every parallel PR to merge.
- Negative: counting excludes management traffic and the sites host, so a project that only serves a static site shows few requests; that is deliberate (AC-1) but must be explained in the docs.
- Negative: the measure job walks every project every 5 minutes; with thousands of projects it needs batching or a longer interval (a follow up, not needed for self hosted sizes).

## Follow-up

- [ ] Count site host requests and site and function source bytes in the usage figures: on the scope's Deferred list ("Site traffic and bytes in project usage").
- [ ] Quotas per plan read from `usage.hours`: on the scope's Deferred list ("Billing and quotas per plan").
- [ ] Link the failing domains issue to the console domains page once feature 85 (Sites console) ships it, instead of the docs.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).
