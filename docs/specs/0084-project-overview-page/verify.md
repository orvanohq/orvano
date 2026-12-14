# Verify: Project overview page · spec 0084

These steps run a real `orvano` from this checkout against Postgres 17 with no Compose: `dotnet server/src/Orvano.Host/bin/Debug/net10.0/Orvano.Host.dll` with `ASPNETCORE_URLS=http://127.0.0.1:7684`, `Api__PublicUrl=http://localhost:7684`, a master key, a setup token, fresh `Storage__RootPath`, `Sites__RootPath` and `Functions__SourcePath` folders, an `Executor__BaseUrl` and `Executor__Token` (no executor runs), `Console__RootPath` set to the built `console/out` and `Usage__FlushInterval=00:00:05` so a flush lands within seconds. Claim the instance with `POST /v1/setup/claim`, keep the cookie and the session's `csrf_token`, then create a project and an API key with curl. The console runs from the same host at `/console/`.

## Commands

- [x] Three `GET /v1/db/notes` with the project's key (`client`, answered `404`) and five console `GET /v1/usage` reads, then one flush: `GET /v1/usage` answers `requests` 3, `errors` 0, 24 `hours` with the 3 in the current hour bucket, `users`, `storage` and `measured_at` null and health `healthy` with no issues → AC-1, AC-4, AC-6, AC-8
- [x] `GET /v1/usage?window=7d` → 168 buckets, `requests` 3; `window=30d` → `400 request.validation_failed` naming `window` → AC-6
- [x] At the next 5 minute tick the scheduled `usage.measure` ran: `GET /v1/usage/projects?project_ids=<project>,<unknown prj_>` answers one item, `users_total` 0, `storage_bytes` 0, `measured_at` set; the unknown ID is left out; a repeated ID → `400` naming `project_ids` → AC-5, AC-7
- [x] Console, Projects page: the card shows `Healthy` with a dot, `Requests · 24h` 3, `Users` 0, `Storage` 0 bytes, as in the `Projects` mockup; its name opens the Overview → AC-11, AC-19
- [x] Console, Overview: the project's name as the heading, the ID with Copy, `Healthy`, the `Window` toggle, "Counted up to about just now. Users and storage measured just now.", the five tiles (Requests 3, Errors 0 and 0.0% of requests, Function runs 0, Users 0 with 0 active, Storage 0 bytes and 0 files) and the chart with one bar → AC-11, AC-12, AC-13, AC-18
- [x] Last 7 days: the address gains `window=7d`, the chart shows 8 bars by local day (Mon 7 to Mon 14), hover shows a day's name and both counts → AC-12, AC-13
- [x] Connect your app: the platform note with its Settings, Platforms link (no platform yet), the Flutter, Next.js and TypeScript tabs, the docs' install text and the server address filled in; Connect your AI ends the page → AC-16, AC-17

## Covered by tests, not by hand

- Management requests not counted, a thrown `500` counted as an error, a `429` counted as a request, `/fn` counted: `UsageTests` → AC-1
- Function runs and failures after the committed run row (a timeout counts a failure): `UsageTests` → AC-2. `EventConsumerContext.AfterCommit` runs once per committed batch and never for one that rolled back: `EventConsumerTests` (the trigger consumer counts its refusals through it)
- The key cap and its drop meter, the hour fixed at count time, put back after a failed flush, stale keys leaving the table: `UsageUnitTests` → AC-3, AC-4
- Two flushes adding up, a deleted project's counts dropped and `usage.forget_project`, one project's failing write holding up no other and its counts written whole later: `UsageTests` → AC-4, AC-9
- The measure job with users (total and active by `last_sign_in_at`), storage, a failing and a turned off webhook and a failing verified domain: `UsageTests` → AC-5. A throwing source keeps the last row, and one project's write failing leaves the others measured: `UsageTests` → AC-5
- Health: 200 requests with 12 errors is `attention` with `error_rate`, issue order, the thresholds: `UsageUnitTests`, `UsageTests` → AC-8
- The list's validation (101 IDs, repeats, a malformed or empty value), a viewer may call it, an agent token gets `403`: `UsageTests`, `UsageUnitTests`, `AgentTokenScenarioTests` → AC-7
- The trim: `UsageTests` → AC-9
- Contract, SDKs, CLI, MCP tool, schedules, consumers, grants, meters: the pinned tests, `ContractCases`, `McpConventionTests`, `ReaderTests` → AC-10
- Another project on the open Overview starts from loading, never with the last project's figures; the chart's bars are one tab stop with arrow keys; failing webhooks and domains lines with their links, the Logs links with `service=api&level=error&range=24h` (and `service=functions`), the 7 day link wording, partial days in the hidden table, `Not counted yet`, the empty chart, keeping the figures during a window change, Try again, the quick start tab kept in `localStorage`, the docs install text check, the Projects cards' health, `—`, "Usage unavailable" and one `project_usage.list` call, axe in both themes: `console/tests/overview.spec.ts` → AC-11 to AC-20
- No event or audit row for usage writes: `AuditCoverage` on every test host → AC-21

## Build notes (where the build differs from the spec's text)

- The response records live in the module (`Reading/UsageModels.cs`), as the Logs module's do, not in `Orvano.Wire/Usage/`: no CLI or SDK code reads them by type, and the contract is the same.
- `IUsageCounter.Request` and `FunctionRun` take the time (`DateTimeOffset at`) from the caller, which already read its clock for the log entry or run row, so a count and its row share one hour.
- `Orvano.Infrastructure/Database/WalledRead` is the one walled read the four owners' readers share; `EventConsumerContext.AfterCommit` runs the consumer's counts after its batch commits (AC-2); `QueryParameter` gained `Required`, so `project_ids` is required in the contract.
- `serviceNav.overview` keeps `milestone: "M9"` (every built item keeps its milestone, and the type requires it); `stub` is gone.
- The chart's axis and day texts come from `chartTime` in `src/lib/time.ts`, beside `formatDate`, so no module makes its own date format.
- AC-18's `placeholderData: keepPreviousData` became a placeholder kept only for the same project (the review's major): a project switch that keeps the page mounted must not show the last project's figures.
