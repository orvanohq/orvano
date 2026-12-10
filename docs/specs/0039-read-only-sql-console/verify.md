# Verify: Read only SQL console · spec 0039 · updated 2026-12-09

_Steps derived from spec 0039 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): start Postgres and the host with `Console:RootPath` pointing at a fresh `console/out` (or run the AppHost), open the console, claim the instance or sign in as an admin, create a project, and open **Database**. Create a table `posts` (`title` text, `status` enum `draft`, `published`) through the console and insert a few rows. Invite a developer and a viewer and sign in as each in another browser profile when a step asks. Keep a `psql` open as a superuser on the same database to read the catalog.

## The login and its walls

- [x] `SELECT rolname, rolcanlogin, rolinherit, rolconnlimit FROM pg_roles WHERE rolname LIKE 'prj_%_sql'` → one row per project, `t`, `f`, `2`; `pg_auth_members` shows it a member of nothing → AC-1
- [x] `SELECT unnest(setconfig) FROM pg_db_role_setting s JOIN pg_roles r ON r.oid = s.setrole WHERE r.rolname = '<project>_sql'` → every setting AC-1 lists, `default_transaction_read_only=on` among them → AC-1
- [x] `SELECT policyname, cmd, permissive, qual FROM pg_policies WHERE schemaname = '<project>'` → `orvano_console_read`, `SELECT`, `PERMISSIVE`, `true` on every table, also on a table made after the project → AC-2
- [x] As the SQL login with `default_transaction_read_only` switched off (`psql` after `ALTER ROLE … PASSWORD` as a superuser, or the `SqlWallTests` class; the next console run sets its own password again, AC-14. The official Postgres image trusts loopback inside the container, so to see a password checked connect to the container's own address, not `127.0.0.1`): `INSERT`, `TRUNCATE`, `CREATE TABLE`, `SET ROLE prj_…_owner` and a read of another project's table all answer `42501` → AC-3
- [x] Delete a test project → no `pg_roles` row starts with its ID → AC-4
- [x] As a superuser, damage the login (`ALTER ROLE … CONNECTION LIMIT 50`, `GRANT INSERT ON <project>.posts TO <project>_sql`, `DROP POLICY orvano_console_read ON <project>.posts`), restart Orvano → every part is back → AC-5

## Running queries

- [x] As the developer, run `SELECT title, status FROM posts ORDER BY title` → the grid lists the rows, headers show `title text` and `status text` (an enum column is `text` with a `CHECK`), "N rows in M ms" is announced → AC-6, AC-7, AC-21
- [x] Run `SELECT current_setting('transaction_read_only'), current_user` → `on` and `<project>_sql` → AC-7
- [x] Run `SELECT g FROM generate_series(1, 2000) g` with Row limit 1,000 → 1,000 rows and "Showing the first 1000 rows. The query returned more." → AC-8, AC-21
- [x] Run `SELECT repeat('x', 20000)` → a cut value, "Show full value" opens the dialog with 10,000 characters, **Copy** announces "Copied", Escape returns focus → AC-8, AC-21
- [x] Run `DELETE FROM posts`, then `SELECT 1; SELECT 2` → "Only queries can run here" with `DELETE is not a query.` and `Only one statement can run here.` → AC-9, AC-22
- [x] Run `SELECT * FROM posts FOR UPDATE` and `WITH d AS (DELETE FROM posts RETURNING *) SELECT * FROM d` → "Writes are not allowed" (`25006`) and "The query failed" (`0A000`); the rows are all still there → AC-10, AC-22
- [x] Run `SELECT pg_sleep(30)` → after about 10 seconds "The query took too long" (`57014`); `SELECT set_config('statement_timeout', '0', true), pg_sleep(30)` stops the same way → AC-11
- [x] Run `SELECT nope FROM posts` → "The query failed", detail `42703: column "nope" does not exist (at character 8)` → AC-12
- [x] Start `SELECT pg_sleep(8)` in two tabs of the same project, then a third run → "Too many queries are running" → AC-13
- [x] On a fresh project, `SELECT rolpassword IS NULL FROM pg_authid WHERE rolname = '<project>_sql'` → `t`; run one query → now a `SCRAM-SHA-256$` verifier → AC-14
- [x] `POST /v1/db/sql` with `Orvano-Dry-Run: true` → the envelope's `result` has the columns and `rows: []`; no audit row → AC-15
- [x] Send the same request twice with one `Idempotency-Key` → both run, no `Idempotency-Replayed`; `core.idempotency_keys` has no row for it → AC-16

## Access, audit and logs

- [x] As the viewer → the panel has no "SQL console" link; the page shows "Only developers and admins can run SQL in the console." and the network tab shows no `POST /v1/db/sql`; a direct call answers `403` `auth.role_required` → AC-17, AC-23
- [x] With an API key or an agent token → `403`; `/mcp` lists no SQL tool → AC-17
- [x] The audit log page (or `GET /v1/audit_events?action=sql_query.ran` as an admin) shows one `sql_query.ran` per run with the text, the outcome and the SQLSTATE; a dry run and a busy answer add none → AC-18
- [x] The host's log has one "Ran a SQL console query" line per run with the outcome and never the SQL text → AC-19

## Console page

- [x] The editor keeps its text after a reload in the same tab (sessionStorage), `Ctrl+Enter` runs, an empty editor shows "Write a query first." → AC-20
- [x] While running: "Running…", the button disabled, **Stop** ends it with "Query stopped." → AC-21, AC-22
- [x] `pnpm --filter @orvano/console test:e2e tests/database-sql.spec.ts` → the axe scans in light and dark pass → AC-23

## Contract and docs

- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` and `dotnet run --project tools/Orvano.SdkGen -- generate --check` → no diff → AC-24
- [x] The docs build shows `/docs/database/sql-console/` after Permissions in the sidebar, with the `run-sql.ts` sample → AC-24

## Acceptance criteria coverage

AC-1 to AC-5 the login and repair · AC-6 to AC-16 running queries · AC-17 to AC-19 access, audit and logs · AC-20 to AC-23 the console page · AC-24 contract and docs
