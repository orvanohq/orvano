# Verify: Multiple databases per project · spec 0094

One run backs these steps: `tools/Orvano.SdkTestServer` from this checkout (Postgres 17, Mailpit, the OIDC stub, the host in Release with `Console__RootPath` set to the built `console/out`), which provisions the project `sdk-tests` with the `notes` table in `default` and in the `analytics` database. The API was called with the server key, a CLI login and the MCP agent token from its file; the console was driven in a browser as a second admin, invited through the API with the link from Mailpit.

Verified 2026-12-15 on `feat/multi-databases`. The first pass found callers still on the paths and channels without a database (the skills eval, both deploy test scripts, the alpha gate, two SDK tests, the console's live event inspector, error hints and examples); they were fixed in `7a671236` and `001e673c`, and the steps below were run again after the fixes.

## API (the server key)

- [x] `GET /v1/databases` lists `default` (`default: true`) and `analytics`, both `postgres`, with their table counts → AC-1, AC-6
- [x] `POST /v1/databases {"name":"shop"}` → `201`, `Location: /v1/databases/shop`; again → `409` `db.database_exists` → AC-5, AC-28
- [x] `type: "mongodb"` → `400` `unsupported_type`; `name: "backups"` → `400` `reserved_name` → AC-2, AC-3
- [x] A row written to `/v1/db/analytics/notes` reads back there and not in `default`; `/v1/db/nope/notes` → `404` `db.database_not_found`; `/v1/db/schema` → `404` → AC-10, AC-11, AC-12, AC-28
- [x] Delete `default` → `409` `db.database_protected`; delete without `confirm` → `422` `db.confirmation_required`; with it → `204` and gone → AC-7
- [x] The audit log holds `database.created` and `database.deleted` rows, target type `database`, for a key and for a member, the delete's `diff` naming the tables it held → AC-5, AC-7, AC-14
- [x] `GET /v1/webhooks/event_types` lists `db.row.created` with resource `database.table` and topic `db.<database>.<table>.created`, and `database.created` and `database.deleted` → AC-15, AC-16
- [x] A webhook dry run takes `db.analytics.notes.created`, `db.analytics.notes.*` and `db.analytics.*.*`, and refuses `db.analytics.*` with `webhook.event_pattern_invalid` → AC-16
- [x] The SQL console on `analytics` and on `default` each reads its own schema (`current_schema()` differs) and still refuses an insert with `db.sql_not_a_query` → AC-12, AC-17

## CLI (a CLI login, the debug build)

- [x] `orvano databases list` prints both databases; `create --name reports` and `get reports` answer it → AC-24
- [x] `db rows list notes --database analytics` shows the analytics row, `default` shows none; `db migrate status --database analytics` reads that database's folder and version; `types --database analytics --lang ts` answers its types → AC-24
- [x] `databases delete reports --confirm nope --yes` → `db.confirmation_required`; `--confirm reports --yes` → `Done.` and gone (the amendment: `--confirm` is the name check, `--yes` skips the question) → AC-7, AC-24
- [x] `db migrate new add_events --database analytics` writes `orvano/migrations/analytics/<stamp>_add_events.json` → AC-23, AC-24

## MCP (the agent token with `admin`)

- [x] `tools/list` holds `list_databases`, `create_database` and `request_database_delete`; `list_databases` and `create_database` work → AC-22
- [x] `request_database_delete` answers `pending_approval`; a person approves the `database_delete` approval and the database is gone → AC-8
- [x] `orvano://databases` and `orvano://databases/analytics/schema` read; `query_rows` without `database` is refused, with it reads that database → AC-22
- [x] `plan_migration`, `apply_migration` and `describe_schema` with `database: "default"` (the alpha gate's calls) apply a column that `default` lists and `analytics` does not → AC-13, AC-22

## Console (a browser, the second admin)

- [x] `/console/project/databases/` lists `default` (marked Default, no Delete) and `analytics` (with Delete) → AC-26
- [x] Create database `console_made` → lands on its empty Database page, with the switcher and the "No tables yet" state → AC-26
- [x] Realtime, Live events: with no filter `db.row.created` shows `db.default.notes` and `db.analytics.notes`; the filter `db.analytics.notes` shows only the analytics row → AC-18, AC-26

## SDKs and suites against the server

- [x] The new case in each SDK, "db.database picks another database, whose rows stay apart (spec 0094)", passes in TypeScript, Dart and C# → AC-25
- [x] C# SDK integration 10 of 10; CLI and config as code integration 3 of 3 → AC-23, AC-24, AC-25
- [x] The sample types tests now call `/v1/db/default/types` and get `200` (they answered `404` before the fix); on this server they compare against tables the other suites made, so they pass only on a fresh server, as CI runs them → AC-25
- [x] The TypeScript realtime case "a server key subscribes with createAdminClient" timed out once in the full suite and passed alone on `db.default.notes` → AC-18
- [x] The skills eval with `--agent golden`: all 12 scenarios pass, the reference app's live updates on `db.default.posts` included → AC-27

## Covered by tests, not by hand

- Names, the type and the startup repair: `DatabasesThreadTests`, `DatabaseNamingTests`, `DatabaseStartupTests`, `DatabaseLifecycleTests` → AC-2, AC-3, AC-20
- The cap, and two creates of one name at once: `DatabaseLimitsAndFilesTests` → AC-4
- Deleting under load and the busy answer: `DatabaseDeleteTests` → AC-7
- Isolation between projects and databases, the old paths and the four codes: `DatabaseIsolationTests`, `ApiStartupTests` → AC-10, AC-28
- Row events, patterns, topics and realtime channels: `DatabaseEventsTests`, `RealtimeIsolationTests`, `WebhookEndpointTests`, and the outbox resources in the `Transactions*Tests` → AC-14 to AC-16, AC-18
- File columns in another database (the plan time bucket check, the write check, the link and the row file delete with its database): `DatabaseLimitsAndFilesTests` → AC-19
- Backups of every database (manifest format 2) and a project restore: `DbBackupTests`, `ProjectRowsRestoreTests`. The test server has no `pg_dump`, so no backup ran by hand → AC-21
- Config as code: `ConfigDatabasesTests` → AC-23
- The console: `console/tests/databases.spec.ts` and the per database tab suites → AC-26
- Docs and samples: `samples:check`, the website lint and `SkillPackTests` → AC-27
