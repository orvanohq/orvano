# 0065. Tenant logs: rationale

## Context

Orvano writes structured JSON logs to stdout and can export OpenTelemetry (spec.md, Observability). Those are the operator's: they name internal hosts, SQL states, exception text and every project at once. spec.md asks for a separate tenant facing stream "so platform internals never leak", and the console's Logs page ("unified search across API, functions and sites; filter by request id"), the CLI's `orvano logs`, and the MCP tools `get_logs` and `explain_error` all need it. Scope row 59 makes it a decision feature: API requests and function output land in the stream; it can be searched by project, service and request ID; nothing internal leaks.

Functions are the first heavy user. Spec 0062 already captures each call's output into `functions.runs.logs` (`{at, stream, level, message, fields}`, at most 64 KiB a run, the call's secrets, function key and user token blanked) with the run's `request_id`, and left feature 59 to decide whether runs move into the stream or the stream reads them. Every `/v1` request already gets a request ID in stage 2 (spec 0006) and answers problems with a stable `code`; the audit log (spec 0014) records every state change with its actor, but not reads, refusals or durations, and only admins read it.

The forces: this is security critical (Beta tier). Members of a project must see its logs by role and nobody else may; no secret, token, key, cookie, signed link signature or password may reach a line; a search must be bounded in time range, size and rate; retention must be capped and trimmed; and write volume, which grows with every request, must never starve the one Postgres that also serves tenant data, the event pipeline and the job queue. Orvano is self hosted on one box by default (Postgres only, no Valkey or log store in v1), and modules may not read each other's tables.

Not deciding leaves functions with run logs only, the API with no tenant visible request history, and four later features with nothing to build on.

## Options considered

### Option A: a view over existing records

The stream is a read time union: `functions.runs.logs` through a Contracts interface for function output, and a new small request table. No copy of function output.

**Pros**: no duplicated function output; spec 0062's tables stay the only store for runs.

**Cons**: a search pages over two stores in two modules with one cursor, filtered by level and text inside a `jsonb` array per run; every filter has two implementations; the request table still needs its own write path and retention. Feature 58's triggers and later sites add more sources to merge.

### Option B: a Logs module with its own partitioned table, a bounded buffer and one writer (chosen)

Every producer writes typed entries through `ITenantLog`; the module buffers them in memory with per project limits and writes batches; the table is partitioned by day; one search operation reads it.

**Pros**: one store, one index set, one cursor, one redaction point; volume is controlled at the door, before the database; retention is a partition drop; future services (sites) add a builder, not a source.

**Cons**: function output is stored twice; entries can be lost (crash, full buffer, failed flush, limits); a scheduled DDL job; a new module, schema and pinned list entries.

### Option C: an external log store or OpenTelemetry pipeline with a tenant filter

Export tenant tagged logs through OpenTelemetry to Loki or a similar store, filtered by a collector, and query it.

**Pros**: built for log volume and search; no load on Postgres.

**Cons**: a new service every self hoster must run, secure and back up; the filter is configuration, so a missed attribute leaks internals; project isolation and roles must be rebuilt outside Orvano's wall; the stack is Postgres only in v1 (AGENTS.md).

### Option D: write each entry synchronously in the request

Insert the request entry in the request (or in its transaction), like the audit row.

**Pros**: no loss; simple to reason about.

**Cons**: one insert on the hot path of every request, including reads and refusals; a slow database slows every answer; a flood turns into write load directly. This is exactly the starvation the scope forbids.

## Rationale

Option B is the only one that meets the security and volume forces together inside the existing stack. Leaks are prevented by construction rather than by filtering: an entry can only be built from typed values that the caller already saw in the answer (status, code, request ID) or that a member already knows (route templates, operation names, IDs), plus the tenant's own function output; so there is no field that an exception message or an internal host name could ride in. A filter over a general log pipeline (Option C) fails open when someone adds an attribute. The buffer and per project limits put back pressure at the door, so the database sees at most one batch insert a second per process whatever the traffic, and a flood costs dropped entries and a notice instead of latency. Partitioning by day turns the trim into a metadata operation, which matters for a table that grows with every request.

The duplicate copy of function output (Option A's advantage) is the accepted cost. Runs are capped at 64 KiB of logs each, and spec 0062's run detail (`function_run.get`, `get_function_logs`) keeps working untouched. Reading runs through a second store would put two paging implementations behind every filter. A follow up can retire one copy once the functions console (61) shows which reads matter.

Synchronous writes (Option D) were rejected because the audit log already gives the strong guarantee for state changes; the tenant stream is a debugging aid, and losing entries under overload is the right failure, said out loud by notices and metrics.

### Answers to the design questions (asked of myself, from spec.md, the earlier specs and AGENTS.md)

- **What is in the stream?** API request entries, function line entries, run end entries and drop notices (services `api`, `functions`, `logs`). Sites join later as a new service (feature 87 and the sites features). spec.md names API, functions and sites.
- **Which requests?** Those that matched a contract operation or `/fn` and established a project, for every caller, on all three surfaces. Management calls in a project are the project's activity too, and `explain_error` (76) will look up an agent's failed `migration.apply` by request ID. `log.list` is excluded so a follow loop does not feed itself; the outer `/mcp` request is transport, its inner tool calls are logged.
- **What does a request entry hold?** Only method, route template, operation, status, duration, error code, caller type and ID, request ID. No path as sent (spec 0062 keeps no path because webhook functions carry secrets in it; a `/v1` path can hold user chosen keys), no query (signed links, tokens), no header, no body, no IP (personal data the members did not ask to see; the operator has it), no problem `detail` (it can quote input).
- **Runs into the stream, or the stream reads runs?** The stream gets a copy plus one run end entry per run (Option B over Option A). `functions.runs` stays the run detail.
- **Who reads?** Viewer and up, through a `management` operation, matching `function_run.get` (spec 0062, viewers already read function output). Keys never read logs: they are app credentials, not people. Agents wait for feature 76, which owns `get_logs` and picks the scope.
- **Redaction?** Spec 0062's exact value pass stays first (only `FunctionInvoker` knows the opened secrets, the key and the token). A pattern pass, `CredentialPatterns`, runs on everything stored: Orvano's credential prefixes, JWT shaped text, `Bearer` and `Basic` values, URL user info passwords, signature and token query parameters, and sensitive field names. The field names follow webhooks' `LogRedaction` hidden headers (spec 0058). It is shared, and `RunLogShaper` runs it too, so the two copies of function output match.
- **Search bounds?** Time range (24 hours, or the retention with a request ID, which is indexed), page size (200), statement timeout (5 s), per caller rate (60 a minute) and per process concurrency (4). The read only transaction and the timeout keep a broad `q` from holding a connection.
- **Text search?** A literal, case insensitive substring over `message` in the range. A trigram index would make every insert costlier on the hottest table; a scan bounded by range and timeout is enough for a debugging view.
- **Retention?** 7 days by default (1 to 30), matching function runs and webhook delivery logs, by dropping day partitions; storage bounded per project by the daily cap times the retention.
- **Write volume?** A per process buffer (20,000), one writer, batches of up to 1,000 a second, per project minute shares for api (3,000, of which guests 1,000) and functions (3,000), a daily cap (500,000). Separate shares mean a chatty function cannot hide API errors and a guest flood cannot hide keyed traffic. `429` refusals are collapsed into the minute's notice, since they are the cheapest flood.
- **Where does the code live?** A new `Logs` module and `logs` schema (a bounded context with its own model). The request capture lives in Infrastructure's stage 2, which already owns the request ID, and talks to the module only through `ITenantLog` in Contracts; Functions does the same.
- **Outbox?** Writing, dropping and forgetting entries are a named exception: no event and no audit row, as for function runs (spec 0062) and webhook delivery rows (spec 0057). Reading writes no audit row, as for `function_run.get`.
- **Cross process?** Limits and buffers are per process; v1 runs one `orvano` per instance by default. The docs name the multiplication.
- **Product decisions left to the user?** None: spec.md settles that a filtered tenant stream exists, what it covers and who reads it (the console role table). Every remaining choice above is an engineering call.

### Cross check (another model, applied)

A read only pass on another model (Sonnet) checked the draft against the code and Postgres. All fifteen findings were applied:

1. Startup grants list partitions too (`pg_tables`), so every restart would grant full rights on each day's partition, and no `SELECT, INSERT, DELETE` grant kind existed: `DatabaseGrants` skips `relispartition`, and the registration gains `DeleteTables` (AC-12).
2. One bad row could fail a shared batch (U+0000, a lone surrogate, an `at` outside every partition): builders clean text, the writer drops out of range entries, and each project inserts under its own savepoint (AC-8).
3. A multi row insert with 19 parameters a row overflows Postgres' 65,535 parameter limit at large batches: one `unnest` array parameter per column (AC-8).
4. `ProjectResolution` is internal to Projects and guests never set the tenant project: a public `TenantLogProject` feature set on `Found` and by `/fn` is the only project signal (AC-1).
5. The `429` collapse needs the error code at capture: named, `rate_limited` only; pre lookup `/fn` `429`s go only to the meter (AC-9).
6. Status when the exception handler itself throws, and how `499` is detected: named (AC-1).
7. Partition drop details: no transaction for `DETACH CONCURRENTLY`, a statement timeout for its wait, finalizing a pending detach, `DROP TABLE` after, no default partition (AC-10).
8. The cursor's binding and the moving default `until`: an `IKeyedHash` cursor carrying the resolved range; `level` by set membership, not text order (AC-6).
9. Tests that could not be built as written (a paused database fails every request; a timeout below the validated range; holding searches open; prefix reflection over non secret prefixes): a table lock stalls the writer, an `ILogSearchProbe` seam, a `[SecretPrefix]` attribute (critical test scenarios, AC-4).
10. Unsourced values: the actor type table, the credential pattern table, the real signed link parameter (`signature`), cookie and `password=` text (AC-4, feature design).
11. Regex cost on every 8 KiB line: `NonBacktracking` and a pathological input test (AC-4).
12. No global cap and unbounded per project counters: `ProcessPerMinute` and idle eviction (AC-9).
13. `ctid` batching across partitions: batches by `(at, seq)` (AC-11).
14. Guests can write into a known project's stream: kept (it is the app's traffic), bounded by the guest share, tested and documented (AC-9, consequences).
15. Unlogged endpoints without `Orvano-Project`, the Postgres 17 requirement for identity on a partitioned table, and counters that reset on restart: named (AC-1, AC-12, AC-9).

## References

**Project sources**:

- `docs/design/spec.md`, Observability, Console (Logs page), MCP tools (`get_logs`, `explain_error`), CLI (`orvano logs`)
- Spec 0006 (API pipeline, request IDs, problems), spec 0008 (outbox, jobs, schedules), spec 0014 (audit log), spec 0050 (the inspector, an operator view), spec 0057 and 0058 (delivery logs, `LogRedaction`), spec 0062 (runs, `RunLogShaper`, the hand over to 59)
- `AGENTS.md` and `server/AGENTS.md` (the project wall, module rules, the outbox exceptions)

**Practices & standards**:

- Bounded buffers with load shedding for telemetry writes
- Time range partitioning for append only log tables, retention by partition drop
- Keyset pagination

## Build notes

Choices made while building, inside what the spec decided:

- **The platform's own codes.** The spec text names `422` `validation.failed` and `429` `rate_limited`; the platform's codes are `400` `request.validation_failed` (`PlatformErrors.ValidationFailed`) and `429` `rate_limit.exceeded` (`PlatformErrors.RateLimitExceeded`), so `log.list` answers those, the capture collapses `rate_limit.exceeded` (AC-9), and the docs page names them.
- **`LogEntry` lives in the Logs module**, as an internal wire record with `[FreeFormObject]` `fields`, like `FunctionRun` (spec 0062), not in `Orvano.Wire/Logs`: nothing outside `orvano` reads it, and the SDK generator takes it from the contract.
- **The cursor.** `log.list` uses the shared `PageRequest` cursor (which already fingerprints the query, so another filter answers `pagination.cursor_invalid`) and adds a keyed hash tag key (`logs.cursor`) over the project, the caller, the resolved range and the last `at` and `seq`, which binds it to the project and the caller as AC-6 asks.
- **Partitions from yesterday.** The startup step and the hourly job keep yesterday's partition too (yesterday through today plus two), so an entry buffered across midnight, or with a line clamped just before it, always has a partition; the writer accepts `at` in `[yesterday, today + 3)` and drops anything else as `write_failed`.
- **The `request_id` range.** With `request_id`, a range may span `Logs:Retention` plus one day, the most a partition can hold before it is dropped, and `since` defaults to `now - Logs:Retention`.
- **The entry ID** is the row's `seq` as text: unique in the stream and stable, never a time.
- **Guest calls on `/fn`.** A guest call sets no tenant context, so `TenantLogProject` carries a `Guest` flag from `FnEndpoint` and the entry names `anonymous`, as the actor type table says.
- **Group root routes** (`MapGet("")` under a group) render as `/v1/api_keys/`; the capture trims the trailing slash so `route` reads as the contract's path.
- **A `token=` value stops at `#`**, so a URL fragment after a secret query parameter survives the pass.
