# 0065. Tenant logs: a per project log stream in its own `logs` schema, fed through a bounded in memory buffer by the API pipeline and by function runs, partitioned by day, read through one bounded search operation

**Date**: 2026-12-12
**Status**: Accepted

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): AC-5 changes: `log.list` carries `.AllowsAgents(ApiScopes.LogsRead)`, and `log.explain` (`GET /v1/logs/requests/{request_id}`, `logs.request_not_found`) joins it, both as MCP tools (`get_logs`, `explain_error`).

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): the follow up for feature 67 is done. `orvano logs` reads `log.list` oldest first with `--service`, `--level`, `--request-id`, `--function`, `--since`, `--until`, `--search` and `--limit`; `--follow` polls `order=asc` every 2 seconds with a 15 second overlap, deduplicated by `id`, and backs off on `logs.busy`.

> Amended 2026-12-14 by [spec 0071](../0071-unified-logs-page/index.md): the follow up for feature 87 is done. The console's Logs page searches `log.list` with every filter, pages with the cursor, explains one request with `log.explain` and follows live; sites join it by a `logServices` entry once the server writes a `sites` service. It also corrects AC-6's record: an unknown or malformed filter answers `400` `request.validation_failed`, not `422` `validation.failed`.

> Amended 2026-12-31: AC-4 hides more. A quoted value is hidden to its closing quote, a name counts as the end of a longer one too (`DB_PASSWORD`, `x-api-key`), `pwd`, `passphrase`, `secret_key` and `secret_access_key` join the names, and the password in a URL is hidden with an empty user name and up to the last `@` before the path. On a line that is a JSON object, `RunLogShaper` runs the patterns on each value instead of the whole line, so the line stays JSON; a JSON line with half of a surrogate pair in it is plain text.

> Amended 2027-01-01: AC-9 says when a project's counters are forgotten: the minute counters after 10 minutes without an entry, the day count once its UTC day is over. The same day, AC-7 to AC-10 gained the details marked there.

## Summary

This spec gives every project a log stream its members can read: one entry for each API request made in the project (and each `/fn` call), one entry for each line a function printed, and one entry when a function run ends. Entries are built only from a closed set of fields the caller could already see, so Orvano's own logs, exception text, SQL and addresses never reach the stream, and a shared set of credential patterns blanks tokens, keys and passwords in function output. Writes go through a bounded in memory buffer with per project limits and one background writer, so a noisy project or a slow database drops entries (and says so) instead of slowing requests. Members read the stream through one search operation, `GET /v1/logs`, bounded by time range, page size, a statement timeout, a per caller rate and a per process concurrency cap; old days are dropped as whole table partitions.

## Requirements

**User stories**:

- As a project developer, I want to see the requests my app made, with their status, error code and duration, so that I can find what failed and why.
- As a project developer, I want my functions' output in the same stream, joined to the request that called them by request ID, so that I can follow one request end to end.
- As a viewer, I want to read the logs without being able to change anything, so that I can help debug safely.
- As a self hoster, I want log volume capped and trimmed, so that one noisy project cannot fill the disk or slow the database for everyone.
- As a contributor building the functions console (61), the CLI `logs` (67), the MCP `get_logs` and `explain_error` (76) and the unified logs page (87), I want one stream with one search operation, so that each builds on it.

**Acceptance criteria**:

- **AC-1** (request entries): every request that matched a named contract operation (an endpoint with an operation name) or the `/fn` route, and for which a project was established, writes one entry with service `api` when its answer is complete (in a `finally`, so an exception, a refusal by a later stage and a client disconnect still write it). A project is established only by a public `TenantLogProject(ProjectId)` request feature (in `Orvano.Infrastructure`): `ProjectIdentifyStage` sets it exactly when its resolution is `Found` (a member, a key in its own project, a guest or anonymous caller on an endpoint that allows them), never on `Missing`, `Malformed`, `NotFound` or `Mismatch`; `FnEndpoint` sets it after `IProjectDirectory.FindAsync` found the project named in its path, and (2027-01-01) `realtime.connect` after it found the project in its `project` parameter, so a socket, or its refusal for a connection limit, writes its entry. The capture reads only that feature, never `ITenantContext.ProjectId`. Nothing else writes request entries: a request refused before the project was established (a malformed or unknown `Orvano-Project`, a refused credential, a project of another organization), an unmatched path, `/healthz`, `/readyz`, `/metrics`, the console files, the outer `/mcp` request (each MCP tool call's inner request is logged as its own operation), and `log.list` itself (so a follow loop does not feed itself). The entry holds: `at` (when the request started), `request_id`, `method`, `route` (the endpoint's route template, such as `/v1/tables/{table}/rows/{id}`, `/fn/{project}/{function}/{**path}`, or `/fn/{project}/{function}` when nothing but a trailing slash follows the function name, never the path as sent), `operation` (the operation name, null for `/fn`), `status` (the response status after `next`; if `next` throws past the exception handler, a `catch` in stage 2 records `500` and `internal` and rethrows; `499` when `RequestAborted` is set and the response has not started), `duration_ms`, `error_code` (the problem `code` when the answer was a problem, else null), `actor_type` and `actor_id` (the caller as the tenant context names it, by the actor type table below; null for a request with no caller), and `level` (`error` for a status of 500 or more, `warn` for 400 to 499, else `info`). Its `message` is built only from those fields: `"<METHOD> <route> <status> in <duration_ms> ms"`, plus `" (<error_code>)"` when there is one. A long lived answer (the realtime socket, a tus append, a download) writes its entry when it ends, with `at` at its start; one that lasted more than a day has `at` at its end (2027-01-01), since the writer takes nothing from before yesterday (**AC-8**), and `duration_ms` still tells when it began. Endpoints that establish no project this way (`file.serve`, the tus routes without `Orvano-Project`, `email_unsubscribe`) are not logged; the docs say so.
- **AC-2** (function entries): when a function run is recorded (spec 0062, AC-11, and every later trigger that records runs through `RunStore`, such as feature 58's event and cron runs), each of its shaped log lines writes one entry with service `functions`: `at` (the line's own `at`, clamped into the run's `[started_at, started_at + duration_ms + 1 s]`), `level`, `stream`, `message`, `fields`, `function_id`, `run_id`, `request_id` (the run's, null when the run has none) and the run's caller as `actor_type` and `actor_id` (the run's `caller_type` mapped by the actor type table: `guest` is `anonymous`). Then one run end entry with service `functions`, `stream` null, `outcome`, `status`, `duration_ms`, level `info` for `ok` and `error` otherwise, and message `"run <run_id> <outcome>"` plus `" with status <status>"` for `ok` and `" after <duration_ms> ms"`; when the run kept fewer lines than it wrote, the run end entry's message adds `" (<logs_dropped> lines dropped)"`. A run that failed to record (spec 0062, AC-11) writes no entries.
- **AC-3** (nothing internal leaks): an entry is made only through the three builders of AC-1, AC-2 and the drop notices of AC-9, each taking typed values; no builder takes an exception, a problem `detail`, a header, a query, a body, a path as sent, an IP address, a host name or an `ILogger` message, and no `ILogger` provider writes to the stream. A request that fails with an exception whose message, inner message and stack hold planted text writes an entry with code `internal` (or the code the exception handler answered) and none of that text; a test plants such values (and a header value, a query, a body, a path segment and a tenant SQL error text) across both surfaces and finds none of them anywhere in `logs.entries`.
- **AC-4** (credentials blanked): before an entry is stored, its `message` and every string inside `fields` pass through `CredentialPatterns` (a new shared type in `Orvano.Infrastructure`), which replaces with `[redacted]`: every credential with an Orvano secret prefix followed by its run of token characters (the table "Credential patterns" below: `ork_`, `ora_`, `orl_`, `orf_`, `orr_`, `orc_`, `ore_`, `whsec_`; each issuer's prefix constant carries a `[SecretPrefix]` attribute, and a reflection test fails when a marked prefix is missing from `CredentialPatterns` or a constant named `Prefix` in a type named `*Secret`, `*Token`, `*Key` or `*Codes` is unmarked and not on the test's short list of non secret prefixes such as `ins_` and `rsm_`), any JSON Web Token shaped text (three base64url segments, the first starting `eyJ`), the value after `Bearer ` or `Basic ` (case insensitive), the value of a `Cookie:` or `Set-Cookie:` header written as text, the value after `password`, `passwd`, `pwd`, `passphrase`, `secret`, `token`, `api_key`, `private_key`, `secret_key` or `secret_access_key` (each `_` may be `-` or missing), or a longer name of letters, digits, `_` and `-` that ends with one, followed by `=` or `:` (case insensitive; a quoted value to its closing quote, an escaped one not counting, also when the quotes of the name and the value are escaped themselves, as in JSON inside a JSON string, else to the next space, quote, `,`, `;`, `&` or `#`), the password in a URL's user info (the user name may be empty; up to the last `@` before the path, query or fragment), and the value of a `signature` (signed file links, spec 0043), `sig`, `token`, `access_token`, `refresh_token`, `apikey`, `api_key` or `key` query parameter in any URL; and in `fields`, the whole value of any member whose name (case insensitive, with `-` and `_` ignored) is or ends with `password`, `passwd`, `pwd`, `passphrase`, `secret`, `token`, `authorization`, `cookie`, `apikey`, `privatekey`, `secretkey`, `secretaccesskey` or `signature`. `RunLogShaper` (spec 0062, AC-13) runs the same `CredentialPatterns` pass after its exact value pass (on each value of a JSON line, on the whole line otherwise), so `functions.runs.logs` and the stream hold the same text. The exact value pass of spec 0062 (opened secrets, the function key, the user token) stays first and is the only one that knows those values. Every pattern is compiled with `RegexOptions.NonBacktracking` (linear time); a test runs the whole set over an 8 KiB pathological line within 50 ms.
- **AC-5** (who reads): `GET /v1/logs` (`log.list`) is a `management` operation with `.RequiresProject()` and `.RequiresRole(ApiRole.Viewer)`: every member with viewer, developer or admin reads every entry of a project of their organization, through a console session or a CLI login. It carries no agent mark (feature 76 adds one with `get_logs`), so an agent token, an API key, a function key and an end user all answer the pipeline's usual refusals. A project ID of another organization answers `404` `project.not_found` as everywhere. Reading writes no event and no audit row.
- **AC-6** (search filters): `log.list` takes `since` and `until` (RFC 3339 times; `until` defaults to now, `since` to one hour before `until`), `service` (`api`, `functions` or `logs`), `level` (the lowest level to answer: `debug`, `info`, `warn` or `error`), `request_id` (a `req_` ID), `function` (a `fnc_` ID), `q` (1 to 200 characters, a case insensitive substring of `message`, with `%`, `_` and `\` matched literally), `order` (`desc`, the default, newest first by `at` then `seq`; or `asc`), `limit` (1 to 200, default 50) and `cursor` (an `IKeyedHash` tagged payload, like `ResumeCursor`, holding the project, the caller, every filter, the resolved `since` and `until`, the order and the last `at` and `seq`; a cursor whose tag fails or whose project, caller or filters differ from the request answers `400` `pagination.cursor_invalid`, and later pages use the cursor's resolved range, so `until`'s default does not move). `level` filters with `level = ANY(<that level and those above>)`, never a text comparison. It answers `Page<LogEntry>` with `next_cursor`. Every filter given narrows the answer (AND); an unknown value answers `422` `validation.failed`.
- **AC-7** (search bounds): `until - since` may be at most `Logs:Search:MaxRange` (24 hours), else `422` `logs.range_too_wide`; with `request_id` the range may span the whole retention (a request ID lookup is indexed), and `since` then defaults to `now - Logs:Retention`. `since` after `until` answers `422` `validation.failed`, and so does a `since` or `until` before 1970 (amended 2027-01-01). The range rule is checked on every page. The query runs in a read only transaction with `statement_timeout` `Logs:Search:Timeout` (5 s); a timeout answers `422` `logs.search_too_broad` with a hint to narrow the range or add a filter. Each caller (actor type and ID) may run `Logs:Search:PerMinute` (60) searches a minute per project, past which `429` `rate_limited` with `Retry-After`. Each process runs at most `Logs:Search:MaxConcurrent` (4) searches at once; past that `503` `logs.busy` with `Retry-After: 1`. An answer holds at most 200 entries of at most 8 KiB of message and 4 KiB of fields each.
- **AC-8** (writing never blocks a request): `ITenantLog.Write` (in `Orvano.Contracts`) never waits, never throws and never opens a connection: it checks the project's limits (AC-9) and puts the entry in one bounded buffer per process (`Logs:Buffer:Capacity`, 20,000 entries). One background writer per process drains it, flushing when it holds `Logs:Writer:BatchSize` (1,000) entries or `Logs:Writer:FlushInterval` (1 s) after the oldest waiting entry, in one transaction with `statement_timeout` 10 s that, per project in the batch, sets the project wall and inserts that project's entries with one `INSERT ... SELECT FROM unnest(...)` statement of one array parameter per column (so the parameter count never grows with the batch). The builders strip U+0000, replace lone surrogates with U+FFFD and cut on a code point boundary, so tenant text cannot fail a statement; the writer drops, as `write_failed`, an entry whose `at` is outside `[start of yesterday, end of the day after tomorrow]` (UTC). Each project's insert runs under its own savepoint: a project whose insert fails with a data or constraint error (SQLSTATE class 22 or 23) loses only its own entries, and the rest of the batch commits. Only one flush runs at a time. A flush that fails as a whole (connection, timeout) drops its batch, counts each entry as `write_failed`, logs project IDs and counts only (never an entry's text), and the writer waits `Logs:Writer:FailureBackoff` (5 s) before the next. A flush that fails after part of its batch was stored counts only the rest. At shutdown the writer ends the flush in flight and flushes what it holds, both within the same 5 s, and counts what it could not store as `write_failed` (amended 2027-01-01). Entries are visible to search after their flush (normally within about a second); a crash loses what the buffer held, which the docs say.
- **AC-9** (limits and drop notices): per project and per process, in a fixed one minute window: at most `Logs:Limits:ApiPerMinute` (3,000) `api` entries, of which at most `Logs:Limits:GuestPerMinute` (1,000) for requests with no caller or a guest caller; at most `Logs:Limits:FunctionsPerMinute` (3,000) `functions` entries; and in a UTC day at most `Logs:Limits:PerDay` (500,000) entries of all services; and across all projects at most `Logs:Limits:ProcessPerMinute` (60,000) entries a minute (reason `process_limit`). A project's window counters are forgotten after 10 minutes without an entry, its day count only once that UTC day is over (amended 2027-01-01), so memory follows the day's active projects; counters live in memory and restart from zero when the process does (the docs say so). The capture itself checks the code: a request answered `429` with `error_code` `rate_limited` (only that code) writes no entry of its own; `/fn` `429`s answered before the project was found count only in the meter, not in any project's notice; the minute's count of them goes into that minute's notice. An entry past a limit, or refused because the buffer is full, is dropped and counted per project and reason. When a minute window closes with drops or collapsed `429`s for a project, the buffer writes one notice entry (service `logs`, level `warn`, past the limits but not past a full buffer) such as `"Dropped 1,250 api entries over this project's limit of 3,000 a minute; 4,000 requests were refused with rate_limited"`, at most one a minute per project; past the daily limit, at most one notice an hour. A notice a full buffer refuses keeps its time and goes in when there is room (amended 2027-01-01).
- **AC-10** (retention): `logs.entries` is range partitioned by day on `at` (UTC). The scheduled job `logs.partitions` (every hour) and a startup step before the writer starts create the partitions for today and the next two days (`IF NOT EXISTS`, under an advisory lock) and drop every partition whose whole day ended more than `Logs:Retention` (7 days, 1 to 30 days) ago. Dropping first finalizes any detach left pending (`pg_inherits.inhdetachpending`, `DETACH PARTITION ... FINALIZE`), then per partition runs `ALTER TABLE logs.entries DETACH PARTITION ... CONCURRENTLY` on a bare owner connection with no transaction (`lock_timeout` 2 s, `statement_timeout` 60 s), then `DROP TABLE`; it touches only relations named `entries_YYYYMMDD` that are (or were pending as) partitions of `logs.entries`; the pending one comes first, because Postgres detaches no other partition of the table until it is finalized (amended 2027-01-01); a lock or timeout failure, or a partition still pending, waits for the next run. There is never a default partition. A failure of the startup step is logged and does not stop startup (the writer's retry covers it). Both run on the owner login (`OwnerDataSource`), the only login that may change the table. An insert that finds no partition (SQLSTATE `23514`) makes the writer ensure the partitions once and retry that flush once. With the defaults one project holds at most about 3.5 million entries.
- **AC-11** (project deleted): when `project.deleted` arrives, the consumer `logs` queues `logs.forget_project`, which deletes the project's entries under its wall in batches of 10,000 rows chosen by their `(at, seq)` keys from the primary key index, one short transaction each, until none are left. Entries written for that project after the job ran (a buffer flushing late) are dropped by retention. No event.
- **AC-12** (data model): the `logs` schema holds one table, `logs.entries`, behind the project wall (row level security on the parent, the `project_wall` policy), created by the baseline migration `InitialLogs` with hand written SQL (EF Core cannot express a partitioned table). The app login holds `SELECT`, `INSERT` and `DELETE` on the parent and nothing on any partition: `DatabaseSchemaRegistration` gains `DeleteTables` (`SELECT, INSERT, DELETE`), and `DatabaseGrants` skips relations with `pg_class.relispartition` when it lists a schema's tables (otherwise every start would grant full rights on each day's partition). A catalog test proves the wall and the grants after a restart, `DatabaseStartupTests` pins both, and `ProjectWallTests` skips partitions, since they are reachable only through the parent. Startup refuses a server older than PostgreSQL 17.
- **AC-13** (observability): a new meter `Orvano.Logs` with `orvano.logs.entries.written` (counter, tag `service`), `orvano.logs.entries.dropped` (counter, tags `service` and `reason`: `api_limit`, `guest_limit`, `functions_limit`, `day_limit`, `process_limit`, `buffer_full`, `write_failed`), `orvano.logs.flush.duration` (histogram, seconds), `orvano.logs.buffer.depth` (observable gauge) and `orvano.logs.searches` (counter, tag `outcome`: `ok`, `too_wide`, `too_broad`, `rate_limited`, `busy`). `orvano` logs about the stream name project IDs, counts, reasons and partition names only.
- **AC-14** (surfaces): operation `log.list` with its problem codes in the contract (`logs.range_too_wide` 422, `logs.search_too_broad` 422, `logs.busy` 503), contract and both SDKs regenerated and checked. The docs site gains `/docs/start/logs/` after `/docs/start/audit-log/` (what is logged and what never is, the redaction and its limits, the search filters and bounds, the limits and drop notices, retention, a request ID lookup with `curl`), the sidebar test is updated, and `deploy/smoke-test.sh` reads the stream after its `/fn` call through Caddy and finds the call's `api` entry and the function's line by `request_id` (polling up to 10 s).

## Decision

**Chosen option**: Option B: a new `Logs` module owning a day partitioned `logs.entries` table, fed only through `ITenantLog` from typed builders (the API pipeline's request entries, the Functions module's run lines and run end entries, the buffer's drop notices), buffered in memory with per project limits and written in batches by one background writer per process, read through one bounded `log.list` operation.

The stream gets its own copy of each function run's lines; `functions.runs.logs` stays as the run detail spec 0062 built, and both pass the same `CredentialPatterns`.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`, for partitioning and the search indexes) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`)

## Rationale

Reasoning, options and the answers to the design questions: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Observability | The tenant facing stream is spec 0065: request, function line and run end entries in Postgres, searched by `log.list`; OpenTelemetry stays the operator's stream |
| Root `AGENTS.md`, the outbox rule | Spec 0065 adds writing, partition dropping and forgetting `logs.entries` rows (no event, no audit row) |
| Spec 0062, AC-13 | `RunLogShaper` also runs `CredentialPatterns` after its exact value pass |
| Spec 0062, follow up for feature 59 | Decided: the stream gets a copy of each run's lines and a run end entry; `functions.runs` stays the run detail |
| Spec 0005 (project wall) catalog check | Partitions of a walled parent are skipped |
| Spec 0003 / `DatabaseGrants` | Partitions get no grant; a new `DeleteTables` grant kind (`SELECT, INSERT, DELETE`) |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Orvano.Contracts/` | `ITenantLog` (`Write(TenantLogEntry)`), `TenantLogEntry` with its three builders (`Request`, `FunctionLine`, `RunEnded`), `TenantLogService`, `TenantLogLevel` |
| `server/src/Orvano.Infrastructure/` | `Api/Requests/` the request entry capture in stage 2 (after `next`, in `finally`), a `ProblemCodeFeature` set by `ProblemWriter`; `Redaction/CredentialPatterns`; a no op `ITenantLog` registered only when no module replaces it (for hosts without the module) |
| `server/src/Modules/Orvano.Modules.Logs/` (new) | `Persistence/` (`LogsDbContext` for the migration only, `InitialLogs`, `LogsSql`), `Writing/` (`TenantLogBuffer` behind `ITenantLog`, `ProjectLogLimits`, `TenantLogWriter`, `EntryRedaction` calling `CredentialPatterns`), `Partitions/` (`LogPartitions`, `PartitionsJob`, the startup step), `Search/` (`LogEndpoints`, `LogQuery`, `LogCursor`, `SearchGate`), `Cleanup/` (`LogsConsumer`, `ForgetProjectJob`), `LogsOptions`, `LogsErrors`, `LogsMetrics`, `LogsModule` |
| `server/src/Modules/Orvano.Modules.Functions/` | `RunLogShaper` runs `CredentialPatterns`; the run record step writes the line and run end entries through `ITenantLog` after the run row commits |
| `server/src/Orvano.Wire/` | `Logs/LogEntry`, `Logs/LogService`, `Logs/LogLevel` |
| `server/src/Orvano.Host/` | references and registers the module (`AddLogsModule`, `MapLogsEndpoints`) |
| `contract/`, `sdks/` | regenerated |
| `website/` | `/docs/start/logs/`, sidebar, sidebar test |
| `deploy/smoke-test.sh` | the stream read after the `/fn` call |
| tests | unit (`CredentialPatterns`, the builders, `ProjectLogLimits`, `LogCursor`, message building), integration (capture through both surfaces and MCP, function lines and redaction, search filters and bounds, limits and notices, partitions and retention, forget, the leak scan, roles), the pinned lists |

### Data model

`logs.entries`, `PARTITION BY RANGE (at)`, one partition a UTC day named `entries_YYYYMMDD`:

| Column | Type | Rules |
|---|---|---|
| `project_id` | `uuid` | required |
| `at` | `timestamptz` | required; partition key |
| `seq` | `bigint` | required, `GENERATED ALWAYS AS IDENTITY`; the tie breaker for order and cursor |
| `service` | `text` | required, check in (`api`, `functions`, `logs`) |
| `level` | `text` | required, check in (`debug`, `info`, `warn`, `error`) |
| `request_id` | `uuid` | nullable |
| `message` | `text` | required, at most 8 KiB (cut on a character boundary with `…` by the builder) |
| `fields` | `jsonb` | nullable, at most 4 KiB as JSON (the builder sets null past it) |
| `method` | `text` | nullable (`api`) |
| `route` | `text` | nullable (`api`) |
| `operation` | `text` | nullable (`api` on `/v1`) |
| `status` | `smallint` | nullable (`api`; a run end entry's `ok` status) |
| `duration_ms` | `integer` | nullable (`api`, run end) |
| `error_code` | `text` | nullable (`api`) |
| `actor_type` | `text` | nullable |
| `actor_id` | `uuid` | nullable |
| `function_id` | `uuid` | nullable (`functions`) |
| `run_id` | `uuid` | nullable (`functions`) |
| `stream` | `text` | nullable, check in (`stdout`, `stderr`) |
| `outcome` | `text` | nullable (run end) |

Keys and indexes: primary key `(project_id, at, seq)` (also the list index); `(project_id, request_id) WHERE request_id IS NOT NULL`; `(project_id, function_id, at) WHERE function_id IS NOT NULL`. Row level security on the parent with `project_wall`. No foreign keys (other modules' tables are never referenced). No updates ever.

### State transitions

None: an entry is written once and leaves by a partition drop or the project's forget job.

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/logs` | GET | `Orvano-Project`; `since`, `until`, `service`, `level`, `request_id`, `function`, `q`, `order`, `limit`, `cursor` | `Page<LogEntry>` | management, viewer and up | `422` `logs.range_too_wide`, `422` `logs.search_too_broad`, `422` `validation.failed`, `400` `pagination.cursor_invalid`, `429` `rate_limited`, `503` `logs.busy`, `404` `project.not_found` |

`LogEntry`: `id` (string, the `seq`), `at`, `service`, `level`, `message`, `request_id` (or null), and the nullable `fields`, `method`, `route`, `operation`, `status`, `duration_ms`, `error_code`, `actor_type`, `actor_id` (the prefixed ID for its type), `function_id`, `run_id`, `stream`, `outcome`. Null members are sent as `null`, so every entry has the same shape.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Request entry | `at` | stage 2's clock when the request entered (`TimeProvider`) |
| | `request_id` | `RequestContextFeature.RequestId` (stage 2) |
| | `method` | `HttpRequest.Method` |
| | `route` | `RouteEndpoint.RoutePattern.RawText` of the matched endpoint |
| | `operation` | the endpoint's `EndpointNameMetadata` (the contract operation name) |
| | `status` | `HttpResponse.StatusCode` after `next` returns (499 when the client went away before an answer started) |
| | `duration_ms` | a stopwatch around `next` |
| | `error_code` | `ProblemCodeFeature`, set by `ProblemWriter` whenever it writes a problem |
| | `actor_type`, `actor_id` | `ITenantContext.Actor` when set, by the actor type table, else null |
| | project | the `TenantLogProject` feature only: set by `ProjectIdentifyStage` on `Found`, and by `FnEndpoint` after `IProjectDirectory.FindAsync` |
| | `level`, `message` | derived from `status`, the fields above |
| Function line entries | `at`, `stream`, `level`, `message`, `fields` | the shaped `FunctionRunLog` lines `RunLogShaper` returned (spec 0062, AC-13) |
| | `function_id`, `run_id`, `request_id`, actor | the `RunToRecord` the run was written from |
| Run end entry | `outcome`, `status`, `duration_ms`, logs dropped | `RunToRecord` |
| Drop notice | counts, limits | `ProjectLogLimits`' window counters and `LogsOptions` |
| Search | project | `Orvano-Project` through `.RequiresProject()` |
| | the caller for the rate | `ITenantContext.Actor` |
| | retention for the default `since` | `Logs:Retention` |
| Partitions | which days | the UTC date from `TimeProvider`, and `Logs:Retention` |

### Actor types

`actor_type` holds the `ActorType` wire name; `actor_id` is stored as the bare `uuid` and answered with the prefix of its type.

| Caller | `actor_type` | `actor_id` answered as |
|---|---|---|
| a member's session or CLI login | `account` | `acc_` |
| an end user | `user` | `usr_` |
| an API key | `api_key` | `key_` (the `ApiKeyId` format) |
| an agent token | `agent` | the agent token ID format |
| a function key | `function` | `fnc_` (the calling function) |
| a guest, or a run's `guest` caller | `anonymous` | null |
| no caller set (an anonymous endpoint) | null | null |

The prefixes are those `OrvanoId` already formats for each ID type; the builder reuses them, never a new mapping.

### Credential patterns

| Issuer | Prefix | Matched as |
|---|---|---|
| API key (`ApiKeySecret`) | `ork_` | prefix then `[A-Za-z0-9_-]{16,}` |
| Agent token (`AgentTokenSecret`) | `ora_` | same |
| CLI login (`CliLoginCodes`) | `orl_` | same |
| Function key (`FunctionKey`) | `orf_` | prefix then `[A-Za-z0-9_.-]{16,}` |
| Refresh token (`RefreshToken`) | `orr_` | prefix then `[A-Za-z0-9_-]{16,}` |
| Account reset (`ResetToken`) | `orc_` | same |
| Email link (`EmailToken`) | `ore_` | same |
| Webhook secret (`WebhookSecret`) | `whsec_` | prefix then `[A-Za-z0-9+/=]{16,}` |
| Access token | none | `eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*` |

/develop checks each issuer's real alphabet and length and tightens the class to it; a unit test generates a real credential from each issuer and asserts it is blanked whole.

### Key invariants

- The stream holds only values built by the three builders and the drop notice; nothing else can reach `logs.entries`.
- No request entry holds a path as sent, a query, a header value, a body, an IP address or exception text.
- Every stored `message` and `fields` string has passed `CredentialPatterns`; a function line has first passed spec 0062's exact value pass.
- `ITenantLog.Write` never blocks, throws or touches the database.
- An entry is readable only through the parent table under the project wall, by members with viewer and up, of that project's organization.
- A search never reads more than its range (or, with `request_id`, the retention), never runs past its timeout, and never runs above the per process cap.
- Each process holds at most `Logs:Buffer:Capacity` entries and runs at most one flush at a time.
- No entry is ever updated; rows leave only by a partition drop or the forget job.

### Security model

- Read: members (viewer, developer, admin) of the project's organization, through `log.list`. No key, agent, function key or end user reads the stream in this spec.
- Write: only `orvano` code through `ITenantLog`; there is no write endpoint.
- Project isolation: the project wall on the parent; the app login has no grant on partitions; the search sets the wall for the requested project only.
- What a viewer sees that it could not see before: route templates, operation names, statuses, error codes, durations and caller IDs of the project's requests, including other members' management calls in that project. Function output was already visible to viewers through `function_run.get`.
- Residuals the docs name: a function can print personal data or a secret Orvano does not know in a shape no pattern matches; caller IDs are opaque IDs but name who called; a guest can use up the guest share of a project's minute (never the share for keys, users and members, never the function share).

### Configuration required

| Setting | Default | Range |
|---|---|---|
| `Logs:Retention` | `7.00:00:00` | 1 to 30 days |
| `Logs:Buffer:Capacity` | `20000` | 1,000 to 1,000,000 |
| `Logs:Writer:BatchSize` | `1000` | 10 to 10,000 |
| `Logs:Writer:FlushInterval` | `00:00:01` | 100 ms to 10 s |
| `Logs:Writer:FailureBackoff` | `00:00:05` | 1 s to 1 min |
| `Logs:Limits:ApiPerMinute` | `3000` | 1 to 1,000,000 |
| `Logs:Limits:GuestPerMinute` | `1000` | 0 to `ApiPerMinute` |
| `Logs:Limits:FunctionsPerMinute` | `3000` | 1 to 1,000,000 |
| `Logs:Limits:PerDay` | `500000` | 1 to 100,000,000 |
| `Logs:Limits:ProcessPerMinute` | `60000` | 1 to 10,000,000 |
| `Logs:Search:MaxRange` | `1.00:00:00` | 1 min to `Retention` |
| `Logs:Search:Timeout` | `00:00:05` | 1 s to 60 s |
| `Logs:Search:PerMinute` | `60` | 1 to 10,000 |
| `Logs:Search:MaxConcurrent` | `4` | 1 to 64 |

All validated at startup (`ValidateOnStart`). No new environment variables in Compose; a self hoster sets them like any other setting.

### Critical test scenarios

- Happy path: a key reads rows, a guest calls a function on `/fn` that prints a JSON line, a member searches by the call's `request_id` and gets the `api` entry, the function line with level and fields, and the run end entry, verifies **AC-1**, **AC-2**, **AC-6**.
- Leak scan: plant an exception message, a header value, a query, a body, a path segment and a tenant SQL error, call both surfaces (also an MCP tool call), and find none of them in `logs.entries`; the 500 entry has the generic code, verifies **AC-3**.
- Redaction: a function prints an `ork_` key, an `orf_` key, a JWT, `Authorization: Bearer x`, a signed link and JSON fields `password` and `Api-Key`; the stream and `functions.runs.logs` show `[redacted]` for each, verifies **AC-4**.
- Prefix coverage: reflection finds every `[SecretPrefix]` constant and every unmarked `Prefix` in a secret like type, `CredentialPatterns` covers each marked one, and the pathological 8 KiB line runs in linear time, verifies **AC-4**.
- Roles: viewer, developer and admin read; a member of another organization gets `404`; a key, an agent token and a user token are refused; nothing in another project is answered, verifies **AC-5**.
- Bounds: a 25 hour range answers `logs.range_too_wide`; a `request_id` over 7 days answers; a search slowed by an internal test seam (`ILogSearchProbe`, registered only by the test host, which adds `pg_sleep` inside the search transaction or holds a search open) past a 1 s `Search:Timeout` answers `logs.search_too_broad`; the 61st search in a minute answers `429`; with four searches held open by the seam a fifth answers `503` `logs.busy`, verifies **AC-7**.
- Cursor: pages in both orders do not repeat or skip; a cursor reused with other filters answers `pagination.cursor_invalid`, verifies **AC-6**.
- Limits: past `ApiPerMinute`, guest share and `FunctionsPerMinute` entries drop with their reasons, one notice a minute names the counts, `429`s write no entries and appear in the notice; a guest knowing only a project ID can fill the guest share and no more, verifies **AC-9**.
- Never blocks: with the writer stalled (the test holds `LOCK TABLE logs.entries IN ACCESS EXCLUSIVE MODE` on the owner login), requests still answer at their usual latency, the buffer fills, `buffer_full` and `write_failed` count, and the writer recovers when the lock is released; a project whose function prints U+0000 and a lone surrogate, sharing a batch with another project, loses nothing of the other project's, verifies **AC-8**.
- Partitions: the job creates three days ahead, drops a day past retention, leaves today, finalizes a detach left pending; an insert for a day with no partition is retried after ensuring; after a restart the app login still has no grant on any partition, verifies **AC-10**, **AC-12**.
- Forget: deleting a project removes its entries and no other project's, verifies **AC-11**.
- Catalog: the wall on the parent, the grants, no grant on partitions, verifies **AC-12**.

## Build plan

Tracer bullet: one request entry through capture, buffer, writer and search first, then each strand thickened.

1. Module skeleton and schema: the `Logs` module, `LogsOptions` with validation, `InitialLogs` (the partitioned parent, indexes, wall, grants) and `LogPartitions` with the startup step; `Orvano.Wire` `LogEntry` types; the catalog test and the `ProjectWallTests` partition skip, satisfies **AC-10**, **AC-12**
2. The tracer: `ITenantLog` and `TenantLogEntry.Request` in Contracts, the stage 2 capture with `ProblemCodeFeature`, `TenantLogBuffer` and `TenantLogWriter`, a minimal `log.list` (project and time range), one integration test from a request to a search, satisfies **AC-1**, **AC-5**, **AC-8**
3. Function entries: the line and run end builders, the Functions run record step, the `/fn` project feature, `CredentialPatterns` in both `RunLogShaper` and the stream, the prefix coverage test, satisfies **AC-2**, **AC-4**
4. Search in full: every filter, `q`, both orders and the bound cursor, the range rule, the timeout, `SearchGate` (per caller rate and per process cap), the errors, satisfies **AC-6**, **AC-7**
5. Limits and notices: `ProjectLogLimits` (the three minute shares and the day), the `429` collapse, the notices, buffer full, write failure and backoff, shutdown flush, the meter, satisfies **AC-8**, **AC-9**, **AC-13**
6. Retention and forget: `logs.partitions` on the owner login, the missing partition retry, the `logs` consumer and `logs.forget_project`, satisfies **AC-10**, **AC-11**
7. The leak scan and the roles matrix, satisfies **AC-3**, **AC-5**
8. Close: contract and SDKs regenerated and checked, the docs page with its `curl` sample and the sidebar test, the smoke test step, the pinned lists (`ContractCatalogTests`, `ContractDocumentTests`, `ApiStartupTests`, `RoleCoverageTests`, `DatabaseStartupTests`, `ProjectWallTests`, `SchedulerTests`, `EventConsumerTests`, `TelemetryMeterTests`, SdkGen `ReaderTests`), the amendments above, satisfies **AC-14**

## Consequences

**Positive**:

- One stream answers "what happened to request X" across the API and functions, which 61, 67, 76 and 87 build on.
- Nothing internal can reach a tenant by construction: entries are typed, built from values the caller already saw, and checked by a leak scan.
- A noisy project, a guest flood, a chatty function or a slow database costs dropped entries and a notice, never request latency or another project's logs.
- Retention is a partition drop: no bulk deletes, no table bloat from the trim.

**Negative / tradeoffs**:

- Function output is stored twice (the run's `logs` and the stream), at most 64 KiB a run in each, until a later spec retires one copy.
- Entries can be lost: on a crash, when the buffer is full, when a flush fails and past the limits. The stream is a debugging aid, not an audit record (the audit log stays that).
- Limits are per process and restart from zero: with several `orvano` processes a project can write that many times the limits.
- An anonymous caller who knows a project ID can write `api` entries into its stream on endpoints that allow guests, up to the guest share; the docs name it.
- No path, query or IP in request entries: a developer sees the route template, not which row, unless the request ID leads them to the function's own output.
- Text search is a scan over the range (no trigram index, to keep writes cheap); a busy project's 24 hour `q` search can time out and must be narrowed.
- A new partition job running DDL on the owner login, which nothing else does on a schedule.

**Neutral**:

- A new module and schema, a new meter, a new scheduled job, a new consumer and job kind; the pinned lists grow.
- A follow tail (67) must read with a small overlap, since entries from different processes flush out of `at` order.

## Follow-up

- [ ] Feature 61: the function's console page reads its logs from `log.list?function=` (handover line in its scope row)
- [x] Feature 67: `orvano logs [--follow] [--service]` over `log.list` with `order=asc` and an overlap window of a few seconds, deduplicated by `id` (handover line in its scope row)
- [ ] Feature 76: `.AllowsAgents(<scope>)` on `log.list` and the MCP tools `get_logs` and `explain_error` (by `request_id`) (handover line in its scope row)
- [x] Feature 87: the unified logs page over `log.list`, sites joining as a new `service` (done by spec 0071)
- [ ] Later: retire one copy of function output (read run logs from the stream, or keep only a pointer), once 61 shows which reads matter
