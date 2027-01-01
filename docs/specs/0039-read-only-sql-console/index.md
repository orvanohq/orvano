# 0039. Read only SQL console: one query at a time on a per project login that can only read, inside a read only transaction with a timeout and caps

**Date**: 2026-12-09
**Status**: Accepted

## Summary

This spec builds the SQL console, a page in the console's Database area where a developer or admin types one query and sees its rows in a grid. The promise is that nothing typed there can change the project's tables, schema or roles, and that promise is kept by Postgres itself, not by the page: every project gets a third database login that holds only `SELECT` on the project's own tables, belongs to no other role, and starts every transaction read only. The query runs on that login inside a read only transaction that Orvano opens, wrapped in a cursor (a server side result pointer that only accepts a query), with a statement timeout, a row cap and a size cap, and the connection is thrown away afterwards. Every run is written to the audit log with its SQL text. This is also the raw SQL wall spec 0005 asked for: SQL text Orvano did not write now has a login of its own that can never become another project's role.

## Requirements

**User stories**:
- As a developer, I want to run a `SELECT` against my project's tables from the console so that I can answer a question about my data without writing an app or opening a database client.
- As an admin, I want to be certain that nothing run in the console can change data, change the schema or reach another project, so that I can let developers use it without review.
- As an admin, I want every console query in the audit log with who ran it and what it ran, so that reads of sensitive rows stay accountable.
- As a self hoster, I want a heavy or endless query to stop on its own, so that one console tab cannot hold the database.

**Acceptance criteria**:

*The login and its walls (the database level guarantee)*

- **AC-1**: Every project has a third role, `prj_<s>_sql`, created without a password in the same transaction as the project's other roles (spec 0005, AC-10) and repaired by the startup repair for every existing project. It has `LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS CONNECTION LIMIT 2` and `VALID UNTIL 'infinity'`. It is a member of no role. The only role that is a member of it is the owner login, and only when the owner login is not a superuser (Postgres 16 and later give a role's non superuser creator `ADMIN OPTION` with `INHERIT FALSE, SET FALSE`); the app login never is. It owns nothing outside large objects it might create (AC-3). It holds exactly: `CONNECT` on Orvano's database, `USAGE` (not `CREATE`) on `prj_<s>`, and `SELECT` on every table in `prj_<s>`; no right on any sequence, no grant of its own on any function in `prj_<s>` (functions keep Postgres's default `EXECUTE` for `PUBLIC`, as for every role; only the owner role can create one), no right on any other schema or `public`, and no `TEMP`/`CREATE` on the database. Its role level settings are `default_transaction_read_only = on`, `search_path = "prj_<s>"`, `statement_timeout = 60s`, `lock_timeout = 3s`, `idle_in_transaction_session_timeout = 60s`, `max_parallel_workers_per_gather = 0`, `work_mem = 16MB`, `hash_mem_multiplier = 1`, and, so values print the same everywhere, `DateStyle = 'ISO, MDY'`, `IntervalStyle = postgres`, `TimeZone = UTC`, `extra_float_digits = 1` and `bytea_output = hex`. A catalog test reads all of this from `pg_roles`, `pg_auth_members`, `pg_db_role_setting`, `pg_class.relowner`, `pg_namespace.nspowner`, `pg_default_acl` and the `has_database_privilege`, `has_schema_privilege`, `has_table_privilege`, `has_sequence_privilege` functions, and the function grants from `aclexplode(proacl)`.
- **AC-2**: Every table in `prj_<s>` carries the policy `orvano_console_read` (`AS PERMISSIVE FOR SELECT TO prj_<s>_sql USING (true)`) and `SELECT` for `prj_<s>_sql`. `ProjectSqlLogin.EnsureTablesAsync` sets both, set based (one catalog query per project finds what is missing or wrong), and is called in two places: by `MigrationApplier` inside every apply's transaction after the plan's statements (so a new table has them when the apply commits; plans and their SQL are unchanged), and by the startup repair. `set_rules` (spec 0030) never drops or changes the policy. So the console reads every row of the project's tables, as members already do through bypass (spec 0030), and no claims policy applies to this role.
- **AC-3**: Connected as `prj_<s>_sql` with the read only defaults switched off (`SET default_transaction_read_only = off`, then `BEGIN READ WRITE`): `INSERT`, `UPDATE`, `DELETE`, `TRUNCATE` and `MERGE` on the project's tables, `SELECT ... FOR UPDATE`, `CREATE TABLE` in `prj_<s>` and in `public`, `CREATE TEMP TABLE`, `CREATE FUNCTION`, `nextval` and `setval` on a sequence in `prj_<s>`, `SET ROLE prj_<s>_owner`, `SET ROLE prj_<s>_api`, `SET ROLE` to the app login, and a `SELECT` from another project's table, from `projects.projects`, from `auth.users` and from `core.audit_events` all fail (SQLSTATE `42501`, or `3F000`/`42P01` where the name is not visible), and the project's rows are unchanged. This proves the privilege wall keeps the project's tables, schema and roles safe even if every other layer were removed. Large objects, `pg_notify`, `set_config` and advisory locks are not covered by privileges; AC-9 shows the read only transaction refuses or discards each.
- **AC-4**: Deleting a project (spec 0012) drops `prj_<s>_sql` with the other two roles in the same owner transaction (`DROP OWNED BY` removes any large object it made); afterwards no role of that project exists.
- **AC-5**: The startup repair restores the exact shape of AC-1 and AC-2, not only what is missing: on a damaged role (an extra membership, `INSERT` or `TRUNCATE` on a table, `USAGE` on a sequence, `CREATE` on the schema, `TEMP` on the database, the policy changed to `USING (false)`, `RESTRICTIVE` or `TO PUBLIC`, the policy dropped, a role setting removed, the role dropped) a restart puts every part back, which the catalog test of AC-1 then confirms. A membership the owner login cannot revoke (granted by a superuser while the owner login is not one) stops the repair with an error that says to revoke it by hand, rather than leaving the wall open.

*Running a query*

- **AC-6**: `POST /v1/db/sql` (`management`, operation `sql_query.run`, `.RequiresRole(ApiRole.Developer)`, `.RequiresProject()`, no agent mark, `.IgnoresIdempotencyKey()`) with `{ "sql": "SELECT ...", "max_rows": 500 }` answers `200` with a `DbSqlResult`: `columns` (each `name` as Postgres names it, `?column?` included, duplicates kept, and `type`, the type's name without modifiers from `pg_catalog.format_type(oid, NULL)`, in result order), `rows` (an array per row of strings or `null`, in column order, each value in Postgres's text output form under the settings of AC-1), `row_count` (equal to the length of `rows`), `truncated` (`true` when the query had more rows than were returned, for either cap of AC-8), `values_truncated` (`true` when any value was cut) and `duration_ms` (whole milliseconds, rounded down, of the `FETCH` that runs the query). `sql` is required, 1 to 100,000 UTF-16 code units, and not only white space; `max_rows` is optional, an integer 1 to 1,000, default 500; anything else (a missing, empty, too long or non string `sql`, a `max_rows` out of range or not an integer) answers `400` `request.validation_failed` on the field. The request body limit is the API's own, `Api:MaxJsonBodyBytes` (default 1 MiB).
- **AC-7**: The query runs on a fresh, unpooled connection as `prj_<s>_sql` (never the app login, never through `ICallerDatabase` or `ITenantDatabase`), in a `READ ONLY` transaction (isolation `READ COMMITTED`) whose `statement_timeout` is set to `Database:Sql:StatementTimeout` (default 10 seconds) before the caller's text is sent. The text is sent exactly once, in `DECLARE orvano_sql NO SCROLL CURSOR FOR <text>` with no parameters; the query itself runs in `FETCH FORWARD <max_rows + 1> FROM orvano_sql`, the number built from the validated integer. The connection is closed (never pooled) after every run whatever happened; `ROLLBACK` is sent when the connection is still usable, and closing the connection ends the transaction when it is not. A test reads `transaction_read_only`, `transaction_isolation`, `statement_timeout`, `current_user` and `session_user` from inside the cursor's query.
- **AC-8**: Values are cut to their first 10,000 Unicode code points (a surrogate pair is never split) and set `values_truncated`. Rows stop before the first row whose values (counted as UTF-8 bytes after cutting; names, types and JSON escaping not counted) would take the result past `Database:Sql:MaxResultBytes` (default 4 MiB), which sets `truncated`; when the first row alone is over the cap, `rows` is `[]` and `truncated` is `true`. With more rows than `max_rows`, exactly `max_rows` come back and `truncated` is `true`; with exactly `max_rows`, `truncated` is `false`. When either cap stops the read, the runner reads no more values: Npgsql skips the rest of that `FETCH`'s rows (at most `max_rows + 1`, inside the timeout) as the reader closes, without keeping them, and the connection is then closed. Values are read as a stream, so Orvano's memory for one value stays within the cap: `SELECT repeat('x', 500000000)` answers one cut value without the process growing by the value's size. Types Npgsql cannot map (a project type, `tsvector`, `int4range`, a composite, an array) come back as their text form like any other.
- **AC-9**: The text checks run before any connection opens, in this order, and refuse with `422` `db.sql_not_a_query`: (1) trailing white space, comments and semicolons are removed and must leave something (a line feed or a carriage return ends a `--` comment, as in Postgres); (2) any `;` left anywhere in the text, inside a string or a comment too, refuses with detail `Only one statement can run here.` (Npgsql's own statement splitter is never trusted; `chr(59)` is the way to put a semicolon in a value); (3) the first keyword, read after skipping white space, `--` and `/* */` comments (nested) and opening parentheses as the first run of ASCII letters, upper cased and cut at 30 characters, must be `SELECT`, `WITH`, `VALUES` or `TABLE`, else detail `<KEYWORD> is not a query.`, or `The text holds no query.` when there is no keyword. The text sent to Postgres is the text after step 1. These checks give clear messages; they are not the wall: AC-3 and AC-10 hold with them switched off.
- **AC-10**: Every write or escape that passes AC-9 is refused by Postgres and changes nothing, proven by row counts and the catalog after each try: a data modifying `WITH` (`WITH d AS (DELETE ... RETURNING *) SELECT * FROM d`), `SELECT ... FOR UPDATE` and `FOR SHARE`, `SELECT ... INTO`, `SELECT nextval(...)`, `SELECT lo_create(0)`, `SELECT lo_from_bytea(0, 'x')`, `SELECT query_to_xml('DELETE FROM t', true, true, '')`, `SELECT pg_notify('c', 'x')` (allowed, but never delivered because the transaction never commits; a listener on the app login hears nothing), and `SELECT set_config('default_transaction_read_only', 'off', false)` followed by a second run that writes. A test also sends `SELECT 1; DELETE FROM t`, `SELECT 1; COMMIT; DELETE FROM t` and `SELECT * FROM (SELECT 1) x; DELETE FROM t; --` with the text checks switched off and proves the table unchanged. A refusal with SQLSTATE `25006` answers `422` `db.sql_read_only`; every other refusal answers `422` `db.sql_failed` with its SQLSTATE (for example `0A000` for a data modifying `WITH` in a cursor, `42501` where privileges stop it first). The test pins the SQLSTATE Postgres 17 gives for each.
- **AC-11**: A query still running at the statement timeout is cancelled by Postgres (`57014`) and answers `422` `db.sql_timeout` within the timeout plus 2 seconds; so does one that waits on a lock past 3 seconds (`55P03`), and one ended by `idle_in_transaction_session_timeout` (`25P03`). A query that sets `statement_timeout` to `0` inside itself (`SELECT set_config('statement_timeout', '0', true), pg_sleep(30)`) still stops at the timeout, because Postgres arms the timer when the `FETCH` starts. As a backstop, the connection's `Command Timeout` and a cancellation token both fire at the timeout plus 5 seconds; that cancels the command, closes the connection and also answers `db.sql_timeout`. When the caller goes away (the request is aborted) the query is cancelled, the connection closed, the audit row written with outcome `cancelled`, and no body sent. A session advisory lock taken by a query (`pg_advisory_lock`) is gone after the run, because the connection is closed.
- **AC-12**: Any other Postgres error answers `422` `db.sql_failed` with `detail` `"<SQLSTATE>: <message>"`, plus ` (at character N)` when Postgres gives a position, with `N` counted in the caller's text (in characters as Postgres counts them, Unicode code points) (the length of the `DECLARE` prefix subtracted; left out when the position falls inside the prefix), and `errors` holding one entry `{ "in": "body", "field": "sql", "code": "<SQLSTATE>", "detail": "<message>" }`, as `db.migration_failed` does (spec 0028). `db.sql_read_only` and `db.sql_timeout` carry the same `errors` entry. `hint` is Postgres's hint when it gives one, else the code's hint. The message is Postgres's own; it never holds the login's password or the connection string. Resource errors (`53100`, `53200`, `53400`, `54000`) are `db.sql_failed` like the rest.
- **AC-13**: At most `Database:Sql:MaxConcurrent` (default 4) console queries run at once in the process, and at most 2 for one project (the role's `CONNECTION LIMIT`); a slot is held from the check until the connection is closed. One more answers `429` `db.sql_busy` with `Retry-After: 1` at once, without waiting. Postgres refusing the connection with `53300` (the role's limit, or the server's `max_connections`) answers the same. A shutting down or starting Postgres (`57P01`, `57P02`, `57P03`), a connection exception (`08` class), `28000` (refused by `pg_hba.conf`), and any `NpgsqlException` that is not a `PostgresException` and not a timeout answer `503` `db.sql_unavailable`.
- **AC-14**: The login's password is the lowercase hex of HKDF-SHA256 over the UTF-8 owner password, 32 bytes, with salt `orvano/db/sql-login/v1` and the role name as info, as for the app login (spec 0005). Nothing sets it in advance: when opening the connection fails with SQLSTATE `28P01` (always on the first run, and after a restore or a changed owner password), the server checks on the owner pool that has no logger (`OpenQuietConnectionAsync`) that the role exists, sends `ALTER ROLE ... PASSWORD '<verifier>' VALID UNTIL 'infinity'` with a fresh random salt, and tries once more. Requests repairing at once take turns under a transaction advisory lock per login (`pg_advisory_xact_lock(hashtextextended('orvano.sql_login:<role>', 0))`), which the startup repair takes too, because two `ALTER ROLE` statements on one role at once can fail with `tuple concurrently updated`; each sends a fresh verifier of the same password, so either works. A role that does not exist, or a second failure, answers `503` `db.sql_unavailable`. The password, its verifier and the connection string never appear in a log line, an error or a response, at any log level.
- **AC-15**: With `Orvano-Dry-Run: true` the server runs AC-9, takes a slot, opens the connection and the transaction, sends the `DECLARE`, and describes the `FETCH` without running it (Npgsql `CommandBehavior.SchemaOnly`, which Postgres answers from the cursor's row description). It answers `200` with the columns, `rows` `[]`, `row_count` `0`, `truncated` `false`, `values_truncated` `false`, `duration_ms` `0`, so a dry run checks the query (syntax, names, rights) without running it. It writes no audit row.
- **AC-16**: An `Idempotency-Key` is accepted and ignored, also with `Orvano-Dry-Run`: nothing is stored in `core.idempotency_keys`, a repeat runs the query again, `Idempotency-Replayed` is never sent, and the contract lists neither header for this operation.

*Who may run it, and the record*

- **AC-17**: A viewer gets `403` `auth.role_required`; no session `401` `auth.required`; an API key and an end user token `403` `auth.forbidden`; an agent token `403` (no `.AllowsAgents` mark, spec 0033), and `/mcp` offers no tool for it. A developer and an admin may run it; a CLI login token (spec 0031) acts as its account and may run it at developer or above. `RoleCoverageTests`, `ScopeCoverageTests` and `AgentTokenScenarioTests` pass.
- **AC-18**: Every request that passed validation writes one audit row, except a `429`, a `503` and a dry run (nothing ran): action `sql_query.ran`, target type `project`, target ID the project's ID, the organization and project from `ITenantContext`, the caller as actor as every audit row takes it (spec 0014), `occurred_at` read from `TimeProvider` once when the request's work ends, and a `diff` of `AuditDiff.Of(null, [...])` with `sql` (the text as received, cut to its first 2,000 code points), `sql_truncated` (bool), `outcome` (`ok`, `not_a_query`, `read_only`, `timeout`, `failed` or `cancelled`), `sqlstate` (string or `null`), `row_count` (0 unless `ok`) and `duration_ms` (0 unless the `FETCH` ran). It is written in its own transaction on the app login with `CancellationToken.None` (a client abort does not skip it), after the connection is closed and before the answer is sent. If it cannot be written, the request answers `500` `internal.error` and returns no rows (fail closed). No outbox event is written (a read changes no state); this is a named exception to the outbox rule.
- **AC-19**: Each run logs one `Information` line with the project, the outcome, the SQLSTATE, the row count and the duration, and never the SQL text. The `Orvano.Database` meter gains `orvano.db.sql.runs` (counter, tag `outcome`, the AC-18 outcomes plus `busy` and `unavailable`) and `orvano.db.sql.duration` (histogram, milliseconds). The SQL login's connections are built from an `NpgsqlDataSource` with `NullLoggerFactory`, so Npgsql's `Debug` command log never sees the text or the password.

*The console page*

- **AC-20**: The Database area gains the page `/console/project/database/sql/?project=…` (`databaseNav.sql`, label and title "SQL console"), reached from a "SQL console" link under Migrations in the table panel, shown only to developers and admins (`hasRole(useRole(), "developer")`). The page has the heading "SQL console", one line saying the console runs one read only query (`SELECT`, `WITH`, `VALUES` or `TABLE`) that cannot change data and stops after a few seconds, a labelled monospace `<textarea>` ("Query", spellcheck, autocorrect and autocapitalize off, `maxLength` 100,000; `Tab` moves focus as usual), a "Row limit" select (100, 500, 1,000; default 500), and a "Run query" button. `Ctrl+Enter` (and `⌘+Enter` on macOS) in the editor runs the query, and the helper text under the editor says so. Empty or white space only text shows "Write a query first." under the editor and sends nothing. The editor's text is kept per project in `sessionStorage` (key `orvano.sql.<project>`, written 300 ms after typing stops, read and written in `try`/`catch`; the page works without it). While the role is loading the page shows a loading line, not the viewer note.
- **AC-21**: While a query runs, the button reads "Running…" with a spinner and is disabled, `Ctrl+Enter` does nothing, a "Stop" button aborts the request, and the editor stays editable. On success a polite live region says `12 rows in 34 ms` (`1 row`, `No rows`; `duration_ms`, plain digits), adds `Showing the first 500 rows. The query returned more.` (with the real `row_count`) when `truncated`, and `Some long values were cut at 10,000 characters.` when `values_truncated`. Rows show in a table inside a focusable, labelled scroll region ("Results"): a row number column starting at 1, one column per result column with the name and, under it in muted text, the type, `NULL` in muted italics with visually hidden text "null" for `null`, values in monospace on one line. A value over 200 characters shows its first 200 followed by `…` and a "Show full value" button that opens a dialog with the whole value (as returned, at most 10,000 characters), wrapped and scrollable, with a "Copy" button that announces "Copied" politely; `Escape` closes it and focus returns to the button. A run with no rows shows "The query returned no rows." with the columns still listed. Before any run the result area says "Run a query to see its rows here." Focus stays in the editor after a run. Changing the project clears the result and loads that project's saved text; leaving the page aborts a running request.
- **AC-22**: A refusal shows a `role="alert"` box with a title per code (`db.sql_not_a_query` "Only queries can run here", `db.sql_read_only` "Writes are not allowed", `db.sql_timeout` "The query took too long", `db.sql_failed` "The query failed", `db.sql_busy` "Too many queries are running", `db.sql_unavailable` "The console cannot reach the database", `internal.error` "The query could not be recorded", any other problem "The query could not run", a network failure "The console cannot reach Orvano"), the problem's `detail` in monospace and its `hint`. A `400` shows the field errors under the editor. An error or a stop clears the earlier result; a stop shows "Query stopped." in the live region.
- **AC-23**: A viewer who opens the page sees "Only developers and admins can run SQL in the console." and no editor, the table panel shows them no "SQL console" link, and the page makes no `POST /v1/db/sql` call. The page meets WCAG AA: axe finds nothing in the empty, running, results, truncated, error, full value dialog and viewer states, in light and dark themes, and every control works from the keyboard.

*Close*

- **AC-24**: `contract/` gains `sql_query.run` with `DbSqlRequest`, `DbSqlResult` and `DbSqlColumn`, the six `db.sql_*` error codes, and its contract case; `contract export --check` passes; SdkGen regenerates (`@orvano/management` gains `sql_query.run` with `rows` typed as arrays of `string | null`; no published SDK changes, by the surface wall) and `generate --check` passes. `sql` is added to the reserved table names of spec 0028 (`OperationValidator.ReservedTables`), so `/v1/db/sql` can never be a table's Rows route. The docs site gains `/docs/database/sql-console/` with the sample `samples/typescript/run-sql.ts` (compiled in CI), a sidebar entry after Permissions, and the sidebar test updated. `deploy/README.md` says each project has its own SQL login that logs in with a password (SCRAM), so an external Postgres's `pg_hba.conf` must accept `scram-sha-256` for those roles (a line for `all` users, or on Postgres 16 and later the user pattern `/^prj_.*_sql$/`), and that `log_statement = ddl` or `all` makes Postgres itself log password verifiers and console SQL.

## Decision

**Chosen option**: Option 1: a third, read only login per project, with the cursor wrapper, timeouts and caps on top

Caller SQL runs only as `prj_<s>_sql`, a login that holds `SELECT` and nothing else, inside a read only transaction Orvano opens, wrapped in `DECLARE ... CURSOR FOR`, bounded by a statement timeout, a row cap and a size cap, on a connection that is closed afterwards.

Smaller decisions made here (each with its runner up):

- **Walls, outermost first**: (1) privileges: the login can only `SELECT` in its own schema and is a member of nothing, so even an escaped transaction cannot touch a table, the schema or a role; (2) role level `default_transaction_read_only = on`; (3) the explicit `READ ONLY` transaction, which refuses large object writes, `nextval` and row locks; (4) the cursor wrapper: Postgres's grammar allows only a query inside `DECLARE CURSOR` (no `INSERT`, `COMMIT`, `SET`, `DO`, `COPY`, data modifying `WITH` or `SELECT INTO`); (5) the text checks of AC-9, for clear messages and so that Npgsql's statement splitter never has a second statement to split. Runner up: a SQL parser in .NET deciding what is a read, which can never be complete and would be the only wall.
- **Bypass, not rules**: the policy `USING (true)` for the SQL role, so the console sees what members see in the table editor (spec 0030 gives members bypass). Runner up: run under the `api` role's rules with member claims, which would show members fewer rows than the table editor and would make caller SQL run under a role that trusts `orvano.claims`, which caller SQL can set (spec 0030's handed row forbids that).
- **Grants and policy from the applier, not the planner**: `MigrationApplier` calls `ProjectSqlLogin.EnsureTablesAsync` in the apply transaction, the same code the startup repair runs, like startup grants are derived state (spec 0005). Plans, their stored SQL and the staleness check are untouched. Runner up: two more statements in every `create_table` plan, which makes every plan made before the upgrade stale and splits the logic in two places.
- **One unpooled connection per run**: closing the connection ends every session effect the query could leave (advisory locks, `set_config(..., false)`, prepared statements, cursors) and lets the runner stop reading at a cap without draining. A new `NpgsqlDataSource` (no logger, `Pooling=false`, `Server Compatibility Mode=NoTypeLoading`, so no catalog load) per run. Runner up: a pool per project login, which saves a few milliseconds of SCRAM but needs `DISCARD ALL` to be trusted and keeps idle connections per project.
- **Values as text**: `AllResultTypesAreUnknown` on the `FETCH`, so Postgres sends every value in its text output form and every type works, `bigint` and `numeric` without losing digits. Column types come from one `SELECT pg_catalog.format_type(t, NULL) FROM pg_catalog.unnest($1::oid[]) WITH ORDINALITY ...` over the OIDs of the `FETCH`'s row description, read with a `SchemaOnly` describe before the real `FETCH`, so the query that names them runs before the caller's query can change any setting. Runner up: typed JSON values, which lose precision and fail on types Npgsql does not map; or type modifiers, which Npgsql only exposes through `GetColumnSchema`, which can run catalog queries.
- **`READ COMMITTED`**: one `FETCH` reads one snapshot anyway; `REPEATABLE READ` buys nothing here.
- **Developer and up**: the endpoint is a `POST`, and a viewer may make no `POST` (`AccessCoverage`); beyond that, arbitrary SQL can spend 10 seconds of database time per call, and the console shows rows bypassing rules, which the role model reserves for people who can change things. Runner up: viewers too, as a read.
- **Audit every run, without an event**: an audit row per run with the SQL text (cut at 2,000 code points), fail closed. The sign in failure row (spec 0010) is the precedent for an audit row with no event. Runner up: no audit, as for other reads (spec 0014, AC-7); refused because raw SQL reads around the shape of the API and its text is the only record of what was read.
- **Idempotency key ignored**: the response holds query results (up to 4 MiB of possibly sensitive rows) that must not be stored in `core.idempotency_keys`, and running a read again is safe. This is the third such endpoint after refresh (spec 0016) and the CLI login start and exchange (spec 0031).
- **Dry run describes**: `DECLARE` plus a `SchemaOnly` describe of the `FETCH` checks names, rights and syntax and returns the columns without running the query. Runner up: refuse dry runs, which breaks the rule that every `POST` honours the header.
- **No agents, no CLI command, no MCP tool**: the design spec's MCP tool list has `query_rows`, not SQL, and the CLI list has no SQL command. Both are deferred (scope Deferred list); the login is ready for them.
- **Errors as problems, not a `200` with an error**: the codes are stable for scripts and tests; the SQLSTATE rides in `errors[0].code` as for `db.migration_failed`, the message and position in `detail`, the hint in `hint`. Runner up: a `200` carrying `{ "error": {...} }`, which hides failures from status based tooling.
- **No `transaction_timeout`**: the role settings stay valid on any Postgres the stack allows; the statement timeout, the idle in transaction timeout, the backstop and closing the connection already bound a run.

**Implementation skills**: `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0005 | Each project gets a third role, `prj_<s>_sql`, the only login per project; `ProjectSchema`'s name check accepts `_sql`; the startup repair ensures it; the Follow-up "Feature 35 must design the raw SQL wall before any migration file or console query runs" is done, and the raw SQL rule gains its mechanism: caller SQL runs only on the project's own SQL login, which can become no role. The `OwnerDataSource` allow list gains `Database/ProjectSqlLogin.cs`. |
| Spec 0012 | Deleting a project also drops `prj_<s>_sql`. |
| Spec 0028 | `MigrationApplier` calls `ProjectSqlLogin.EnsureTablesAsync` in every apply transaction; `sql` joins the reserved table names. Handed row 35 is done. |
| Spec 0030 | Handed row 35 is done: caller SQL runs as a role no claims policy applies to, on its own login. The `ICallerDatabase` rule gains its one exception, the SQL console's login (AGENTS.md rule line, through `/sync`). |
| Spec 0006 and root `AGENTS.md` | `sql_query.run` joins refresh and the CLI login start and exchange as an endpoint that accepts and ignores `Idempotency-Key`. The outbox exception list gains the console query's audit row (no event). |
| Spec 0014 | A new audit only action, `sql_query.ran`. |
| `docs/design/spec.md` | Line 169: "read only SQL console (one query on a per project login that can only read, in a read only transaction with a statement timeout, a row cap and an audit row per run, spec 0039)". |
| `docs/scope/database.md` | Row 35 links this spec; Deferred gains "SQL from the CLI and MCP", "`EXPLAIN` in the SQL console", "Saved queries and history" and "Export results as CSV". |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Orvano.Infrastructure/Database/ProjectSchema.cs` | `SqlRole(project)`; the name check accepts `_sql` |
| `server/src/Orvano.Infrastructure/Database/ProjectSqlLogin.cs` (new, on the `OwnerDataSource` allow list) | The password (HKDF) and verifier; the connection string (from `DatabaseLogins`, user and password replaced, `Pooling=false`, `Timeout=5`, `Command Timeout` = statement timeout plus 5 seconds, `Server Compatibility Mode=NoTypeLoading`, `Max Auto Prepare=0`, `Application Name=orvano-sql`); `EnsureRoleAsync(connection, transaction, project)` (AC-1 and AC-5, for the provisioner); `EnsureTablesAsync(connection, transaction, project)` (AC-2 and AC-5, for the provisioner and the applier); `RepairPasswordAsync(project)` on `OpenQuietConnectionAsync` (AC-14); `OpenAsync(project, commandTimeout, cancellationToken)` returning an open connection from a `NpgsqlDataSource` built with `NullLoggerFactory` |
| `server/src/Modules/Orvano.Modules.Projects/Provisioning/ProjectProvisioner.cs` | Create, ensure and delete include the SQL role (AC-1, AC-4, AC-5) |
| `server/src/Modules/Orvano.Modules.Database/Changes/MigrationApplier.cs`, `OperationValidator.cs` | The applier calls `EnsureTablesAsync` (AC-2); `sql` reserved (AC-24) |
| `server/src/Modules/Orvano.Modules.Database/Sql/` (new) | `SqlEndpoints` (`sql_query.run`), the wire types, `SqlText` checks (AC-9), `SqlRunner` (AC-7, AC-8, AC-10 to AC-13, AC-15), `SqlProblems` (the error map), `SqlAudit` (AC-18), `SqlGate` (the process and per project limits) |
| `server/src/Modules/Orvano.Modules.Database/DatabaseOptions.cs`, `DatabaseErrors.cs`, `DatabaseMetrics.cs`, `DatabaseModule.cs` | `Database:Sql:` settings, the six codes, the two instruments, registration |
| `server/tests/Orvano.ArchitectureTests/` | `OwnerDataSourceAllowListTests` gains `ProjectSqlLogin.cs`; new `ProjectSqlLoginAllowListTests`: only `Orvano.Infrastructure/Database/`, the Projects `Provisioning/` folder, the Database module's `Changes/MigrationApplier.cs` and `Sql/` folder may name `ProjectSqlLogin` |
| `server/tests/Orvano.UnitTests/` | The text checks, the position arithmetic, code point cutting |
| `server/tests/Orvano.IntegrationTests/` | `SqlLoginCatalogTests` (AC-1, AC-2, AC-4, AC-5), `SqlWallTests` (AC-3, AC-10), `SqlConsoleTests` (AC-6 to AC-9, AC-11 to AC-13, AC-15, AC-16), `SqlConsoleAccessTests` (AC-17), `SqlConsoleAuditTests` (AC-18, AC-19), `SqlLoginPasswordTests` (AC-14); `ContractCases` gains `sql_query.run` |
| `console/src/database/sql/` (new) | `sql-page.tsx`, `sql-editor.tsx`, `sql-results.tsx`, `value-dialog.tsx`, `sql.ts` (the call through `@orvano/management`, the error titles); `console/src/shell/nav.ts` (`databaseNav.sql`); `console/src/database/table-panel.tsx` (the link); `console/src/app/(console)/project/database/sql/page.tsx` |
| `console/tests/` | `database-sql.spec.ts` (AC-20 to AC-23 against mocked answers), `a11y.spec.ts` (the states), fixtures |
| `contract/`, `sdks/ts/management` | Regenerated (AC-24) |
| `website/src/content/docs/docs/database/sql-console.mdx`, `website/samples/typescript/run-sql.ts`, `website/astro.config.mjs`, `website/tests/docs.spec.ts`, `deploy/README.md` | Docs (AC-24) |

### Data model

No new table and no EF Core migration. Database objects this spec adds per project:

| Object | Shape |
|---|---|
| Role `prj_<s>_sql` | `LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS CONNECTION LIMIT 2 VALID UNTIL 'infinity'`, no password until AC-14 sets one; settings of AC-1 through `ALTER ROLE ... SET` |
| Grants | `CONNECT ON DATABASE "<db>"`, `USAGE ON SCHEMA "prj_<s>"`, and `SELECT` on every table, all to `prj_<s>_sql` |
| Policy per table | `CREATE POLICY "orvano_console_read" ON "prj_<s>"."<t>" AS PERMISSIVE FOR SELECT TO "prj_<s>_sql" USING (true)` |

**`EnsureRoleAsync`** (owner login, inside the provisioner's transaction; `CreateAsync` and `EnsureAsync` both call it):
1. Read the role from `pg_roles`. Missing: `CREATE ROLE` with the full attribute list and no password. Present with any of `SUPERUSER`, `CREATEROLE`, `CREATEDB`, `REPLICATION`, `BYPASSRLS`: stop startup naming the role and attribute (as spec 0005). Otherwise `ALTER ROLE ... LOGIN NOINHERIT CONNECTION LIMIT 2 VALID UNTIL 'infinity'` only when one of those differs. The password is never sent here.
2. Memberships: revoke every row of `pg_auth_members` where the role is `member`, and every row where it is `roleid` and `member` is not the owner login. A revoke Postgres refuses stops startup naming the membership.
3. `ALTER ROLE ... RESET ALL`, then `ALTER ROLE ... SET` each setting of AC-1.
4. `REVOKE CREATE, TEMPORARY ON DATABASE "<db>" FROM` the role, `GRANT CONNECT ON DATABASE`; `REVOKE CREATE ON SCHEMA`, `GRANT USAGE ON SCHEMA`.

**`EnsureTablesAsync`** (inside a transaction running as or able to become `prj_<s>_owner`; the provisioner wraps it in a savepoint with `SET LOCAL lock_timeout = '5s'` and `SET LOCAL ROLE "prj_<s>_owner"`, and on a lock timeout rolls back to the savepoint, logs a `Warning` and leaves the tables for the next start or apply; the applier calls it in its bypass transaction, already the owner role, and lets an error fail the apply):
1. `REVOKE ALL ON ALL TABLES IN SCHEMA`, `ALL SEQUENCES IN SCHEMA` and `ALL FUNCTIONS IN SCHEMA "prj_<s>"` from the role, then `GRANT SELECT ON ALL TABLES IN SCHEMA` to it.
2. One query over `pg_class` (`relkind` `r` or `p`) left joined to `pg_policies` finds tables whose `orvano_console_read` is missing or differs from `cmd = 'SELECT'`, `permissive = 'PERMISSIVE'`, `roles = {prj_<s>_sql}`, `qual = 'true'`; each gets `DROP POLICY IF EXISTS` and `CREATE POLICY`.

**`DeleteAsync`** adds the role to its list, so `DROP OWNED BY` and `DROP ROLE` cover it.

**Wire types** (`Db` prefix, like spec 0032; management only, so no `SdkNames` change):

| Schema | Fields |
|---|---|
| `DbSqlRequest` | `sql` (string, 1 to 100,000), `max_rows` (integer, 1 to 1,000, optional, default 500) |
| `DbSqlResult` | `columns` (`DbSqlColumn[]`), `rows` (array of arrays of string or `null`), `row_count` (integer), `truncated` (bool), `values_truncated` (bool), `duration_ms` (integer) |
| `DbSqlColumn` | `name` (string), `type` (string) |

### Flows

**Run** (`SqlRunner.RunAsync`):
1. Validate the body (AC-6). Run the text checks (AC-9); refused: audit `not_a_query`, answer `422`.
2. Take a slot from `SqlGate` (process and project, no waiting); none free: answer `429` (AC-13).
3. `ProjectSqlLogin.OpenAsync` (`28P01`: repair once, AC-14; `53300`: `429`; AC-13's codes: `503`).
4. One round trip: begin the transaction `READ ONLY` and `SELECT set_config('statement_timeout', $1, true)` with the setting in milliseconds.
5. `DECLARE orvano_sql NO SCROLL CURSOR FOR ` + text. This only plans the query; nothing of it runs yet.
6. `FETCH FORWARD <max_rows + 1> FROM orvano_sql` with `CommandBehavior.SchemaOnly`: the row description only (names, type OIDs). Then the `format_type` query for the OIDs.
7. Dry run: answer the columns (AC-15) after step 9.
8. `FETCH FORWARD <max_rows + 1> FROM orvano_sql` with `AllResultTypesAreUnknown = true` and `CommandBehavior.SequentialAccess`, timed by a `Stopwatch` (only this statement counts in `duration_ms`); read each value as a stream (`GetTextReader`, or `GetChars` in a loop), keeping at most 10,000 code points and discarding the rest; stop at `max_rows` rows or the size cap (AC-8), and when a cap stops the read, close the connection at once instead of reading on.
9. `ROLLBACK` when the connection is still open; then close and dispose the connection and its data source, and free the slot (all in `finally`).
10. Write the audit row (AC-18) unless dry run; then answer.

A linked `CancellationTokenSource` of the request's abort token and `StatementTimeout + 5 s` covers steps 3 to 9; the connection's `Command Timeout` is the same value.

Error map (`SqlProblems`), first match wins:

| Condition | Answer | Audit outcome |
|---|---|---|
| The request was aborted by the caller | No body | `cancelled` |
| `57014`, `55P03`, `25P03`, a `TimeoutException`, or the backstop token fired | `422` `db.sql_timeout` | `timeout` |
| `25006` | `422` `db.sql_read_only` | `read_only` |
| `53300` at connect | `429` `db.sql_busy` | none |
| `28P01` after one repair, `28000`, `57P01`, `57P02`, `57P03`, class `08`, the role missing, any other `NpgsqlException` that is not a `PostgresException` | `503` `db.sql_unavailable` | none |
| Any other `PostgresException` | `422` `db.sql_failed` | `failed` |

### API surface

| Operation | Method and path | Surface and marks | Body | Success | Errors |
|---|---|---|---|---|---|
| `sql_query.run` | `POST /v1/db/sql` | `management`; `.RequiresRole(ApiRole.Developer)`, `.RequiresProject()`, `.IgnoresIdempotencyKey()`; honours `Orvano-Dry-Run` | `DbSqlRequest` | `200` `DbSqlResult` | `400` `request.validation_failed`; `422` `db.sql_not_a_query`, `db.sql_read_only`, `db.sql_timeout`, `db.sql_failed`; `429` `db.sql_busy`; `503` `db.sql_unavailable`; the usual `401`, `403`, `404` `project.not_found` |

Error definitions (`DatabaseErrors`, each with a description and a hint; docs `/docs/database/sql-console/`):

| Code | Status | Hint |
|---|---|---|
| `db.sql_not_a_query` | 422 | Run one query that starts with SELECT, WITH, VALUES or TABLE, without a semicolon inside it. Change data in the table editor or through a migration. |
| `db.sql_read_only` | 422 | The SQL console only reads. Change data in the table editor or through a migration. |
| `db.sql_timeout` | 422 | Add a filter or a LIMIT, or ask for fewer rows. A query that waits on a lock may be behind a running migration. |
| `db.sql_failed` | 422 | Postgres's own hint, else: Check the query and run it again. |
| `db.sql_busy` | 429 | Wait a moment and run the query again. |
| `db.sql_unavailable` | 503 | Try again shortly. If it keeps failing, restart Orvano so it can repair the project's SQL login. |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Run | The project | `ITenantContext` (from `Orvano-Project`, spec 0012) |
| Run | The caller, role, organization | `Identify` and `Authorize` (spec 0011); `ITenantContext` for the audit row |
| Run | The SQL text, the row cap | The body (`sql`, `max_rows`, default 500) |
| Run | The login name | `ProjectSchema.SqlRole(project)` |
| Run | The login password | HKDF over `DatabaseLogins.OwnerPassword`, salt `orvano/db/sql-login/v1`, info the role name |
| Run | Host, port, database, TLS settings | The owner connection string through `DatabaseLogins` (user and password replaced) |
| Run | The statement timeout | `Database:Sql:StatementTimeout` |
| Run | The backstop and `Command Timeout` | Statement timeout plus 5 seconds (constant `SqlRunner.Backstop`) |
| Run | The connect timeout | 5 seconds (constant) |
| Run | The size cap | `Database:Sql:MaxResultBytes` |
| Run | The concurrency limits | `Database:Sql:MaxConcurrent` (process), 2 (project, equal to `CONNECTION LIMIT`) |
| Run | `Retry-After` | 1 second (constant) |
| Run | The value cut | 10,000 code points (constant `SqlRunner.MaxValueChars`) |
| Run | The audit text cut | 2,000 code points (constant `SqlAudit.MaxSqlChars`) |
| Run | `columns[].name` | The `FETCH`'s row description |
| Run | `columns[].type` | `pg_catalog.format_type(oid, NULL)` over the row description's OIDs (step 6) |
| Run | `rows` | Postgres's text output of each value under the role settings of AC-1 |
| Run | `truncated`, `values_truncated`, `row_count` | Counted while reading (AC-8) |
| Run | `duration_ms` | A `Stopwatch` around the `FETCH` of step 8, rounded down; 0 on a dry run |
| Run | Error `detail`, `hint`, `errors` | `PostgresException.SqlState`, `MessageText`, `Hint`, `Position` minus the prefix length |
| Audit | `occurred_at` | `TimeProvider` read once when the request's work ends |
| Console | The row limit choices and default | Fixed in the page (100, 500, 1,000; 500) |
| Console | Whether to show the editor and the panel link | `hasRole(useRole(), "developer")` |
| Console | The editor's text | `sessionStorage` key `orvano.sql.<project>` |
| Console | Error titles | Fixed per code in `sql.ts` (AC-22) |

### Key invariants

- Caller SQL runs only on a `prj_<s>_sql` connection; never on the app login, the owner login or a tenant transaction. Only the files in `ProjectSqlLoginAllowListTests` may name `ProjectSqlLogin`.
- `prj_<s>_sql` is a member of no role and holds no right beyond AC-1 and AC-2; the startup repair restores that shape every start (AC-5).
- Every console connection is closed after one run; nothing of a run survives it except an uncommitted nothing.
- The caller's text is sent in exactly one statement, the `DECLARE`, and holds no `;`; every other statement on that connection is Orvano's, parameterized, or built from validated integers.
- The SQL text is never logged by Orvano; it is stored only in the audit row, cut at 2,000 code points.
- Migrations and project deletion take locks with a lock timeout (the tenant transaction's 5 seconds, spec 0005; `Projects:DeleteLockTimeout`), so a console query holding `ACCESS SHARE` for up to 10 seconds makes them answer `db.apply_in_progress` or busy rather than queue forever. The console does not hold the project (`IProjectDirectory.HoldAsync`): a delete during a run waits for its lock timeout, and a run whose role was dropped under it ends with its connection.

### Security model

- **Who**: developers and admins of the organization, on the `management` surface only (AC-17). In v1 members belong to the one organization and reach every project, so a console caller already may read every project's rows through the table editor.
- **What it can read**: every row of its own project's tables (bypass, like the table editor), plus what Postgres lets every role read: the catalog (names of other projects' schemas, tables, columns and roles; other projects' rule expressions in `pg_policies`; the source of Orvano's SQL functions; role settings in `pg_db_role_setting`), statistics (`pg_stat_user_tables`, `pg_class.reltuples`, `pg_database_size`, `pg_stat_activity`'s user and application names and states of other sessions, never their query text), and `version()`. These are accepted leaks for v1 because every console caller may already open every project; they become gaps the day membership is per project (Follow-up). The project schema's functions (`orvano_uuid_v7`, `orvano_set_updated_at`) are callable but plain (not `SECURITY DEFINER`, pinned `search_path`). SQL run from inside a query (`query_to_xml`) runs under the same login and transaction.
- **What it cannot do**: write to a table, change the schema, create objects, use sequences, reach another schema's rows, become another role, write a large object, deliver a notification, or keep anything after the run (AC-3, AC-10, AC-11).
- **Denial of service**: a query can use up to the statement timeout of database time and I/O, and memory within `work_mem` per sort or hash node (no parallel workers), but a determined member can still use much memory (`repeat`, many nodes) and temp disk (`temp_file_limit` needs a superuser to set). It can take any advisory lock, including keys Orvano uses (setup, CLI logins, agent tokens, settings, the startup lock), for up to the timeout. Bounded by the timeout, 2 connections per project and 4 per process; members are trusted people, and every run is audited. Self hosters should give Postgres a memory limit.
- **Raw SQL rule (spec 0005)**: holds by construction: the only login that runs caller text can become no role, and the app login is not a member of it.
- **Secrets**: the password is derived, never stored, never logged by Orvano; Postgres sees only the verifier, sent only through the owner pool that has no logger (AC-14). Postgres's own `log_statement = ddl` would log the verifier and `log_min_error_statement` logs failing console SQL; that is the self hoster's server log (AC-24's README note).

### Configuration required

`Database:Sql:` on `DatabaseModuleOptions`, checked at startup (`ValidateOnStart`):
- `StatementTimeout`: a `TimeSpan`, 1 to 60 seconds, default 10 seconds (the role's own 60 second cap stays above it).
- `MaxConcurrent`: 1 to 64, default 4.
- `MaxResultBytes`: 64 KiB to 16 MiB, default 4 MiB.

No Compose variable; no new secret (the password derives from the owner password).

### Observability

One `Information` log line per run (AC-19); the counter and histogram on `Orvano.Database`; the audit row.

### Docs site

`/docs/database/sql-console/`: what the console is for, the read only guarantee and how it is kept (the login, the transaction, the cursor), the limits (one query with no semicolon inside, 10 seconds by default, 1,000 rows, 10,000 characters per value, 4 MiB), how values print (text, ISO dates, UTC), who may use it, the audit row, that a long console query can make a migration wait and answer `db.apply_in_progress`, and the sample `run-sql.ts` (a browser script on the console's own address, like `plan-and-apply-migration.ts`, that posts a query with the CSRF header and prints the rows or the problem).

### Critical test scenarios

- Happy path: create a table with rows through a migration, run `SELECT` as a developer, get columns, text values, counts and an audit row, verifies **AC-2**, **AC-6**, **AC-7**, **AC-18**
- Catalog: the role's attributes, memberships (the owner login's admin row only when it is not a superuser), settings, rights and ownership; delete drops it, verifies **AC-1**, **AC-2**, **AC-4**
- Repair: damage each part listed in AC-5, run the repair, read the catalog again, verifies **AC-5**
- The privilege wall with read only switched off, verifies **AC-3**
- Text checks and every escape and write of AC-10 (with the checks on, and the multi statement ones with them off), row counts and catalog unchanged, verifies **AC-9**, **AC-10**
- Timeouts: `pg_sleep` past the timeout, the timeout reset inside the query, a lock wait behind an open `ACCESS EXCLUSIVE`, an aborted request, an advisory lock gone after the run, verifies **AC-11**
- Caps: 1,001 rows with `max_rows` 1,000 and exactly 1,000; a 20,000 character value and one with a surrogate pair at the cut; a 500 MB value; a result over a small `MaxResultBytes` and a first row over it; odd types, verifies **AC-8**
- Errors: unknown table with a position on line 3, a syntax error, a hint, verifies **AC-12**
- Busy and unavailable: `MaxConcurrent` 1 with two parallel slow queries; two slow queries in one project then a third, verifies **AC-13**
- Password: the first run sets it; change it by hand, then run, which repairs and succeeds; no log line holds the password or verifier at `Debug`, verifies **AC-14**, **AC-19**
- Dry run and idempotency: columns, no rows, no audit row; a key stores nothing, verifies **AC-15**, **AC-16**
- Auth: viewer, no session, key, user token, agent token, CLI token, verifies **AC-17**
- Console: every state of AC-20 to AC-23 against mocked answers, with axe, verifies **AC-20**, **AC-21**, **AC-22**, **AC-23**

### Handed to later specs

| Feature | What |
|---|---|
| CLI and MCP (Deferred) | `orvano db sql` and an MCP tool can call `sql_query.run`; an agent tool needs its own scope and a decision on approval |
| Per project membership (future) | The catalog and statistics leaks of the security model become gaps; revoking catalog reads from `prj_<s>_sql` is not possible without a superuser, so it needs a design then |
| Views or materialized views (future) | `EnsureTablesAsync` covers tables only; a feature that adds views must decide their grants (a view owned by the owner role reads around row level security) |
| Backups (operations) | Dumps carry no roles; the startup repair recreates `prj_<s>_sql` and the first run sets its password |

## Build plan

1. The thread: `ProjectSchema.SqlRole`, `ProjectSqlLogin` (password, connection string, `EnsureRoleAsync`, `EnsureTablesAsync`, `RepairPasswordAsync`, `OpenAsync`), the provisioner's create, ensure and delete, the applier's call, `SqlRunner` running a `SELECT` through the cursor in the read only transaction, `sql_query.run` with its bodies, the audit row, the contract case and export, the catalog and happy path tests, satisfies **AC-1**, **AC-2**, **AC-4**, **AC-6**, **AC-7**, **AC-14**, **AC-18**
2. The walls and their attack tests: repair of a damaged role, the privilege wall with read only off, the text checks, every escape of AC-10, the error map with positions, satisfies **AC-3**, **AC-5**, **AC-9**, **AC-10**, **AC-12**
3. Bounds: the timeout, the backstop and abort cancel, the caps and streamed text values, the gates and connection limit, dry run, the ignored key, logging and metrics, the allow list tests, the access matrix, satisfies **AC-8**, **AC-11**, **AC-13**, **AC-15**, **AC-16**, **AC-17**, **AC-19**
4. The console page: nav entry and panel link, editor and row limit, run, stop, results grid, value dialog, error box, viewer note, `sessionStorage`, Playwright and axe, satisfies **AC-20**, **AC-21**, **AC-22**, **AC-23**
5. Close: SdkGen, the reserved name, the docs page and sample, sidebar test, `deploy/README.md`, the amendments listed above, satisfies **AC-24**

## Consequences

**Positive**:
- Raw SQL is safe by the database's own rules: the login cannot touch a table, the schema or a role beyond `SELECT`, so a bug in Orvano's checks cannot turn the console into a write path.
- The raw SQL wall spec 0005 asked for exists, ready for a CLI command or an MCP tool later.
- Every console read is accountable through the audit log.

**Negative / tradeoffs**:
- One more role per project; the startup repair now also visits each project's SQL role and tables (set based, a few statements per project), and every apply runs a few more statements.
- Each run pays a fresh connection and SCRAM handshake (a few milliseconds) and two extra round trips (the describe and the type names).
- Members can see other projects' object names, rule expressions and statistics through the catalog; accepted only while membership is organization wide.
- A console query can spend up to 10 seconds of database time and take advisory locks Orvano uses; up to 4 can run at once; a busy instance should lower `MaxConcurrent`.
- A `;` inside a string literal is refused; `chr(59)` works around it.
- No `EXPLAIN`, no multi statement scripts, no saved queries in v1.
- A table named `sql` can no longer be created, and an existing one is no longer reachable through the Rows API (before v1.0, so acceptable).

**Neutral**:
- An external Postgres must let the per project SQL logins log in with a password, as it already does for the app login.
- `ALTER ROLE ... SET` and `CREATE POLICY` run in the startup repair as the owner login; `CREATE POLICY` takes a table lock, bounded by the 5 second lock timeout.
- The audit log gains one row per console query, which `Audit:Retention` trims like any other row.

## Follow-up

- [ ] Add "a console query can list other projects' object names, rule expressions and statistics through the catalog" and "a console query can hold Orvano's advisory lock keys for up to the timeout" to the threat model when the security review feature runs, and revisit both if membership ever becomes per project.
- [ ] Deferred on the Database scope: SQL from the CLI and MCP, `EXPLAIN` in the SQL console, saved queries and history, export results as CSV.
