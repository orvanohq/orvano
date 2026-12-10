# 0038. Server transactions: one request of ordered row steps, run on the row engine in one tenant transaction and committed once

**Date**: 2026-12-09
**Status**: Accepted

## Summary

This spec adds server transactions: one request, `POST /v1/db/transactions`, that holds a list of row changes (create, create many, update, delete) across any of a project's tables and runs them in order inside one database transaction, so they all happen or none do. A later step can point at a row an earlier step created (an order and its items in one go), and an update or delete can carry a filter the row must still match, which gives a safe "change it only if it is still what I read" (compare and set). Only server credentials reach it: server API keys and agent tokens, never an app user's token or a guest. Every step reuses the Rows API's engine, rules, events and audit rows, so a transaction is exactly the sum of its row calls, committed once.

## Requirements

**User stories**:
- As an app developer with a server key, I want to create an order and its items, move stock, and delete a cart in one call that succeeds or fails as a whole, so that my data never ends half written.
- As an app developer, I want a later step to use the ID of a row an earlier step created, so that I can insert a parent and its children without a round trip.
- As an app developer, I want an update or delete to happen only if the row still matches a filter (`stock.eq.5`), so that two servers changing one row cannot overwrite each other silently.
- As a developer reading an error, I want the problem to name the failing step and its field (`steps[2].data.title`), so that I fix the right step.
- As the person running Orvano, I want app users and guests refused, and every transaction bounded in time and size, so that no client can hold locks or rows for long.
- As a contributor building functions (M4), I want one transaction endpoint a function's key can call, so that functions get atomic writes without their own SQL.

**Acceptance criteria**:
- **AC-1**: `POST /v1/db/transactions` (`transaction.run`, surface `server`, `.RequiresProject()`, `.RequiresScope(ApiScopes.DatabaseWrite)`) with a JSON body `DbTransactionRequest` `{ "steps": [ ... ] }` holding 1 to 100 steps runs the steps in order in one tenant transaction opened once through `ICallerDatabase.BeginAsync`, reads the schema document once (`SchemaCache`, by version, in that transaction) and commits once through `TenantTransaction.CommitAsync`. It answers `200` `DbTransactionResult` `{ "results": [ ... ] }`, one result per step in step order, with `Cache-Control: no-store`.
- **AC-2**: A step is an object with `op` (`create`, `create_many`, `update` or `delete`) and `table`, plus the fields its op takes, and no others:

  | `op` | Required | Optional |
  |---|---|---|
  | `create` | `table`, `data` (an object) | `ref`, `select` |
  | `create_many` | `table`, `rows` (an array of 1 to 1,000 objects) | `select` |
  | `update` | `table`, exactly one of `row_id` (a UUID string) or `row_ref`, `data` (an object with at least one key) | `filter`, `select` |
  | `delete` | `table`, exactly one of `row_id` or `row_ref` | `filter` |

  Each step's write behaves exactly as its Rows API call under spec 0032 (values and types AC-3, defaults and read only columns AC-4, `owner_id` AC-5, merge AC-6, delete AC-7, many rows AC-8, `select` AC-14, relation checks AC-15 except as AC-6 says, refusal mapping AC-16), with every field named under its step (AC-4): `steps[2].data.title`, `steps[1].rows[4].sku`, `steps[3].filter`. An `update` whose `data` is empty answers `required` on `steps[i].data`; `owner_id` in `data` under rules answers `read_only`, as spec 0032. A row that an earlier step created or changed is an ordinary row to every later step.
- **AC-3**: Each result is `DbTransactionStepResult` `{ "op", "table", "row", "rows" }`: `create` answers `row` (the selected fields, or `{"id": "<uuid>"}` when the caller may create but not read the row, spec 0032 AC-4) and `rows: null`; `update` answers `row` (the selected fields; under rules the updated row is always readable, spec 0032) and `rows: null`; `create_many` answers `rows` in input order (each the selected fields or the ID only) and `row: null`; `delete` answers `row: {"id": "<uuid>"}` and `rows: null`.
- **AC-4**: All or nothing: a failure at any point (a refused body, a missing table, a missing or forbidden row, a failed `filter`, a Postgres refusal, the time limit, an aborted request) rolls the whole transaction back, so no row, event or audit row of it persists (the idempotency record follows spec 0006 for a failed request), and the answer is the failing step's problem. A step's problem names the step (steps count from 0):
  - its `detail` starts with `Step <i> (<op> <table>): `, where `<table>` is the step's table name when it passes the name rule, else `a table` (a hostile or long name is never echoed);
  - every `errors` entry has `in: "body"` and a `field` under the step, mapped from what the engine or parser names: a create or update column `F` becomes `steps[i].data.F`; a many row field `rows[j].F` becomes `steps[i].rows[j].F`; `body` becomes `steps[i]`; a relation column named by the relation check or the `23503` map becomes `steps[i].data.F` (or `steps[i].rows[j].F`); a `filter` entry `filter` or `filter[n]` (which the Rows API puts `in: query`) becomes `steps[i].filter` or `steps[i].filter[n]`, and `select` likewise `steps[i].select`;
  - a problem with no entries (such as `db.row_not_found`, `db.unique_violation`, `db.condition_failed`, `db.row_locked`) gets one entry `{ "in": "body", "field": "steps[<i>]", "code": "step_failed", "detail": <the problem's detail> }`.
  A problem about the whole body (such as too many rows) names `steps`. `TransactionErrors` builds the named problem from the engine's `ApiException` (its definition, hint and entries), never by parsing text.
- **AC-5**: The body is checked whole before any row statement runs, in this order, each answering every failure of its kind at once (up to 100 entries) and stopping at the first kind that fails:
  1. Query and JSON: any query parameter answers `400` `request.validation_failed` entry `unknown_field` (`in: query`); then an empty body, not JSON, a repeated key or nesting deeper than spec 0032's `json` limit plus the 6 levels of the transaction wrapper (`MaxJsonDepth + 6`; `RowValues` still decides a too deep `json` value with its own `400`) answers `400` `request.invalid`.
  2. Unknown keys: a key the body or a step does not take, including a known key the step's `op` does not take (`rows` on `update`, `ref` on anything but `create`, `select` on `delete`), answers `400` `request.unknown_field`.
  3. Shape: `steps` missing, not an array, empty (`too_short`) or over 100 (`too_long`); `op` missing or not one of the four; `table` missing or not a string; `data` not an object; `rows` not an array of 1 to 1,000; `row_id` not a UUID (`invalid_value`); neither `row_id` nor `row_ref` (`required` on `steps[i].row_id`) or both (`invalid_value` on `steps[i].row_ref`); `ref` breaking `^[a-z][a-z0-9_]{0,62}$` or naming another step's `ref` again (`invalid_value`); `row_ref` not naming an earlier `create` step on the same `table` (`invalid_value`); `filter` or `select` not a non empty string; more than 1,000 rows in all (`too_long` on `steps`). Each answers `400` `request.validation_failed`.
  4. Tables, in step order: first, before the transaction opens (no connection is taken for a hostile name), the first step whose `table` breaks the name rule or is reserved answers `404` `db.table_not_found`; then, after the transaction opens and the schema is read, the first step whose table does not exist or is closed to a caller under rules (spec 0032 AC-25) answers the same `404` (entry `steps[i].table`, `not_found`); then the first step whose `op` the table's rules can never allow the caller answers `403` `db.permission_denied` (entry `steps[i]`, `step_failed`). Every `404` comes before any `403`, whatever their step order, so a caller learns nothing new from the order.
  5. Contents, across all steps: unknown columns in `filter` or `select` answer `400` `db.column_not_found`; else unknown columns in `data` or `rows` answer `400` `request.unknown_field` (with the closest column in the `hint`); else every remaining failure (filter and select syntax with its position, values, `required`, `read_only`, `{"$ref"}` values under AC-6) answers `400` `request.validation_failed`.
- **AC-6**: Refs link steps. A `create` step may carry `ref`. Every created row's ID, for `create` and for each `create_many` row, is made (`Guid.CreateVersion7()`) when the body is checked, and all of them together are sorted so they ascend in step order and input order (as spec 0032's bulk insert sorts its own); `RowEngine.CreateAsync` takes the made IDs and does not sort them again. A later step uses a ref as `row_ref: "<name>"` on `update` or `delete` (checked as shape, AC-5 step 3), or as `{"$ref": "<name>"}` as the whole value of a `relation` column in `data` or in a `rows` object (checked as contents, AC-5 step 5). On a relation column, an object holding the key `$ref` must be exactly `{"$ref": "<string>"}` naming an earlier `create` step whose table is the column's target table; anything else (another key beside it, a value that is not a string, an unknown, same or later step, another target table, naming both tables) answers `invalid_value` on that field. A `create_many` row cannot be referenced. Refs exist nowhere else: in every other column such an object is an ordinary value (a `json` column stores `{"$ref": …}` as written; other types refuse an object as `invalid_type`), and a `filter` string is never searched for refs. A relation value equal to an ID this transaction created (by any earlier `create` or `create_many` step, through a ref or written out) skips spec 0032's readability check, since the caller made that row; the foreign key still holds, so a parent an earlier step deleted answers `422` `db.relation_not_found` through the `23503` map. Every other relation value is checked as spec 0032 AC-15.
- **AC-7**: `filter` on `update` and `delete` takes spec 0032's filter grammar, ops and limits (AC-9, AC-10, AC-22) on the step's table. The row must match it at the moment the step locks it: `update` reads with `SELECT r."owner_id" ... WHERE r."id" = $1 AND <filter> FOR UPDATE` and `delete` runs `DELETE ... WHERE r."id" = $1 AND <filter> RETURNING ...`, so Postgres checks the filter again on the newest version after waiting for another holder of the row (a compare and set under `READ COMMITTED`; the filter reads only the row's own columns). When a guarded statement touches nothing, one more unlocked read `SELECT r."owner_id" ... WHERE r."id" = $1` under the caller's role decides: no row `404` `db.row_not_found`; under bypass `409` `db.condition_failed`; under rules `PermissionRules.CanUpdate(caller, owner, owner)` (or `CanDelete(caller, owner)`) false `403` `db.permission_denied`, true `409`. This answer is best effort under concurrency (a row deleted between the two statements answers `404`); either way nothing commits. A step without `filter` keeps spec 0032's statements and its `SELECT 1` decision exactly.
- **AC-8**: Isolation and bounds: the transaction runs at Postgres's default `READ COMMITTED`, so each statement sees rows committed before it starts plus this transaction's earlier steps. A lock wait past `Database:Tenant:LockTimeout` (5 seconds), a deadlock or a serialization failure answers `409` `db.row_locked`; one statement past its role's statement timeout answers `503` `db.query_timeout` ("The statement passed its time limit"). The whole run, from opening the transaction to the moment before the commit, is bounded by `Database:Transactions:Timeout` (1 second to 2 minutes, default 30 seconds), which wins when it is shorter than a statement or lock timeout. `TransactionRunner` owns that `CancellationTokenSource` (`CancelAfter`, linked to `RequestAborted`) and decides by which token fired, never by the exception's shape: when its own deadline fired (the failure surfaced as `OperationCanceledException` or a `57014`), the answer is `503` `db.query_timeout` with the detail "The transaction passed its time limit of <n> seconds, so nothing changed." and no `RowErrors.Map` call; when `RequestAborted` fired, the exception passes on and nothing is answered; otherwise a `57014` maps as a statement timeout. The rollback runs with `CancellationToken.None`, so the pooled connection returns clean. Right before the commit the runner checks both tokens (past the deadline answers the `503`), then commits with `CancellationToken.None`, so a cancel can never leave a commit whose outcome is unknown.
- **AC-9**: Limits, each a `400` `request.validation_failed` entry under AC-5: 1 to 100 steps; at most 1,000 rows in all (a `create`, `update` or `delete` counts 1, a `create_many` its row count); per step `filter` and `select` within spec 0032 AC-22 (4,096 and 2,048 characters, 20 conditions, 10 expansions); and spec 0006's 1 MiB body. Headers other than spec 0006's (`Idempotency-Key`, `Orvano-Dry-Run`, `Orvano-Project`) change nothing.
- **AC-10**: Each row change writes its `db.row.created`, `db.row.updated` or `db.row.deleted` event and audit row exactly as spec 0032 AC-18, in step order, with the one time `RowContext.Now` the request read from its clock; a rolled back transaction leaves none, and a dry run reports them all in `effects.events`. No new event type. Every row the transaction creates or updates gets Postgres's transaction time `now()` as `created_at` and `updated_at`, so all of them hold the same value, and an `update` of a row created earlier in the same transaction leaves `updated_at` equal to `created_at`. As in spec 0032, rows a `delete` step removes or nulls by `cascade` or `set_null` get no event, even when an earlier step of the same transaction created them.
- **AC-11**: Access: a server API key with `database.write` runs every step bypassing rules (it may set `owner_id`, AC-5 of spec 0032). An agent token reaches it under spec 0033 (it needs `database.write`, its issuer at least a developer, and a dry run only token `Orvano-Dry-Run: true`); with `admin` it bypasses rules, without it runs every step under the rules as `{"type":"agent"}`. A user token answers `403` `auth.forbidden`; no credential answers `401` `auth.required` (no `.AllowsGuests()`); a key or agent token without `database.write` answers `403` `auth.scope_required`; a console session or a CLI login answers `403` `auth.forbidden`. Under rules each step gets the same closed table, impossible write and policy checks as the Rows API, and a user B style probe (an agent without `admin`) can change no row an owner rule keeps from it, through any step, ref or filter. The endpoint is a change to spec 0033's `Authorize` because its method is `POST` (an agent whose issuer is a viewer answers `403` `auth.role_required`), and it carries no `.AllowsGuests()` (that mark lives on the Rows API's client group, which this route is not in). Tests pin each of these answers.
- **AC-12**: `Orvano-Dry-Run: true` runs every step and rolls back, answering spec 0006's envelope (`200`, `no-store`) with the result it would send and every event in `effects.events`; `Idempotency-Key` answers a replay with the saved response without running again. When the answer was larger than `Api:Idempotency:MaxStoredBodyBytes` (spec 0006 AC-14), it was saved without its body and a replay answers `409` `idempotency.response_unavailable` without running again; the docs say to send `select: "id"` on big steps.
- **AC-13**: Routing: only `POST /v1/db/transactions` is `transaction.run`. Other methods on that path and every path below it stay the Rows API's client routes and answer as today (`transactions` is a reserved table name, so `404` `db.table_not_found`; `PATCH` and `DELETE` on the bare path have no Rows API route and answer `405` `route.method_not_allowed`, as before; corrected during `/check verify`). `POST /v1/db/transactions` with a user token now answers `403` `auth.forbidden` and with no credential `401` `auth.required` (it used to answer the Rows API's `404`); it is not a browser route (no CORS headers, as every `server` operation). A test walks `GET`, `PATCH` and `DELETE` on `/v1/db/transactions`, `POST /v1/db/transactions/bulk`, and `POST` with a user token and with none, and pins the answers.
- **AC-14**: `contract/` gains `transaction.run`, the schemas `DbTransactionRequest`, `DbTransactionStep`, `DbTransactionResult` and `DbTransactionStepResult` (with `data` and each `rows` item the `DbRow` map schema), the string enum `DbTransactionOp` (`create`, `create_many`, `update`, `delete`) used by `op` in both the step and the result, the error code `db.condition_failed`, and a contract case; `contract export --check` passes. The SDKs are regenerated (`generate --check` passes): `orvano/server` and `package:orvano/server.dart` gain the `transaction` service; the client entries and `@orvano/management` gain nothing; every new public SDK type name the generator writes (the schemas above, the service and dry run types such as `TransactionServerService`, whatever `TypeNamesSdkTests` finds) joins `TypeNames.SdkNames`. One TypeScript and one Dart integration test run a two step transaction on the SDK test server's `notes` table with its server key. The docs site gains `/docs/database/transactions/` after Rows, with one compiled TypeScript sample. The meter `Orvano.Database` counts transactions and their outcomes.

## Decision

**Chosen option**: Option 1: one request that carries an ordered list of row steps, validated whole, then run step by step on `RowEngine` in one tenant transaction from `ICallerDatabase` and committed once, with refs between steps and a `filter` guard on updates and deletes, on the `server` surface only.

**Implementation skills**: `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`)

Calls made here (each with its runner up):
- **One request, not a transaction held open across requests**: the steps arrive together and run while the request lasts, so no connection, lock or transaction outlives one HTTP call, nothing needs a transaction ID, an expiry or a cleanup job, and the pool stays safe. Runner up: begin, stage and commit calls with a transaction ID (Appwrite's shape), which holds state between requests and needs expiry, a store and its own security rules.
- **Writes only: `create`, `create_many`, `update`, `delete`**, named as their `row.*` operations. A read step adds little when steps cannot use read values, and `select` already answers each changed row. Runner up: `get` and `list` steps, deferred with arithmetic updates.
- **Refs instead of client made IDs**: a `create` step names its row (`ref`), and later steps use `{"$ref": "<name>"}` in a relation column or `row_ref`. Spec 0032 keeps `id` read only and made by Orvano (UUIDv7, ascending), and a ref is checked against the schema (target table) before anything runs. The marker is read only where a UUID is expected (relation columns), so it can never be confused with a stored value; a `json` column keeps it as data. Runner up: let server callers send `id` on create, which breaks spec 0032's read only `id` and its order guarantee.
- **IDs made before the run**: every created row's ID (`create` and each `create_many` row) is made when the body is checked and sorted across the whole transaction, so refs resolve before SQL, IDs ascend in step and input order like a bulk insert's, and the event row needs no `RETURNING`. `RowEngine.CreateAsync` takes optional made IDs.
- **Refs to rows this transaction made skip the readability check** (from the cross check): a caller may create a parent it may not read (create wider than read), and the check exists to hide other people's rows, which a row the caller just made is not. The foreign key still holds. Runner up: keep the check, which would refuse a parent and children for exactly the callers rules restrict.
- **Cancel decided by token, commit never cancelled** (from the cross check): Npgsql surfaces a cancel as `OperationCanceledException` or a `57014`, so the runner tells its own deadline from a client abort and from a statement timeout by which token fired; the commit itself takes no token, so a retry never repeats a transaction that already committed.
- **`filter` guard as the compare and set**: the guard is spec 0032's filter on the step's table, put in the locking statement, so Postgres checks it again after any wait (`READ COMMITTED`'s recheck of the newest row version). It covers optimistic concurrency (`version.eq.3`) and stock style checks (`stock.gte.1`) with no new grammar. Named `filter` (not `if`, which no Dart field may be called), matching the Rows API. Runner up: a separate `check` step, which counts rows without locking and so does not stop a race.
- **Telling `409` from `403` and `404` with the evaluator**: when a guarded statement touches nothing, a plain read under the caller's role finds the row (or not, `404`), and `PermissionRules.CanUpdate(caller, owner, owner)`/`CanDelete(caller, owner)` (proved equal to the policies by spec 0030) decides `403` against `409`; unguarded steps keep spec 0032's `SELECT 1` decision unchanged. A `SELECT ... FOR UPDATE` cannot decide it for deletes, since it applies update policies, not delete ones. Runner up: always `409`, which tells a caller under rules nothing about why.
- **`READ COMMITTED`, not `SERIALIZABLE`**: the tenant transaction's level stays as every other request's; the guard gives the safety apps need, and `SERIALIZABLE` would fail healthy transactions with `40001` that clients must retry. Runner up: `SERIALIZABLE`, stronger but noisier.
- **A whole run time limit** (`Database:Transactions:Timeout`, default 30 seconds), enforced with a linked `CancellationTokenSource` like `Database:Migrations:ApplyTimeout`; Npgsql cancels the running statement. A run of 100 steps would otherwise be bounded only by 100 statement timeouts. Runner up: Postgres 17's `transaction_timeout`, which ends the whole session (a broken pooled connection) rather than the statement.
- **Validate everything first, then run**: like the bulk insert, a bad body answers every failure at once and runs no SQL, in a fixed order of kinds (AC-5), so an agent or a person fixes all steps in one pass. Runner up: fail at the first bad step, which costs a round trip per mistake.
- **The failing step's own problem, with the step named** in the detail and in the `errors` fields (and a `step_failed` entry when the engine gave none): SDKs and agents already read `code` and `errors`, so no new problem field is needed in `Orvano.Wire`. Runner up: a new `step` member on the problem, which changes every SDK's error type.
- **Answer `200` with one result per step**: a transaction can create, change and delete together, so it is not a `201` (no single `Location`). Runner up: `201` with `.WithoutLocation()`, which says "created" for a transaction that only deletes.
- **`server` surface only, no management twin and no CLI command**: the design spec puts transactions on server keys and functions. Agent tokens reach `server` endpoints by spec 0033's rule, with the same checks they get on the Rows API twins (which already let them update and delete). Members change data through the table editor; a twin and `orvano db transaction` are deferred. Runner up: a twin for members, which the console has no screen for.
- **No MCP tool yet**: spec 0035 gave agents `insert_rows` and no update or delete tool on purpose; a `run_transaction` tool is a product decision of its own (deferred).
- **No new event type and no transaction grouping**: each row change keeps its `db.row.*` event, so realtime, webhooks and triggers work unchanged. Consumers cannot yet tell that events came from one transaction (deferred).
- **Limits of 100 steps and 1,000 rows in all**, matching the bulk insert's 1,000 rows, so a transaction is never heavier than the largest Rows API call ten times over in statements.
- **A shared front for both request kinds**: the name check, opening the caller's transaction (with `project.not_found` for a project being deleted), reading the schema, the closed table and impossible write checks and the Postgres error map (called with the failing step's table, and `delete` true for a `delete` step) move out of `RowRequests.RunAsync` into helpers both it and `TransactionRunner` call, so the two paths cannot drift. Only `RowRequests.RunAsync` records `orvano.db.rows.*`; a transaction records only `orvano.db.transactions.*`, so nothing is counted twice. Runner up: copy them into the transaction code.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Database, Transactions bullet | Transactions are one request of ordered `create`, `create_many`, `update` and `delete` steps with refs and a `filter` guard, for server keys and agent tokens (spec 0038) |
| Spec 0006, validation entry codes | Adds `step_failed` (a transaction step that failed without a field of its own) |
| Spec 0032, `json` values | Nest at most 32 levels, not 64: a 64 level value passed the check, then failed the read back, the event payload and the response (each capped at 64 levels with its own wrapper) as a `500`; found while building this spec |
| Spec 0032, handed row 32 | Done: `RowEngine.CreateAsync` takes made IDs; `UpdateAsync` and `DeleteAsync` take a guard filter; the checks `RowRequests.RunAsync` runs are shared with `TransactionRunner` |
| `server/AGENTS.md`, Rows rule | Rows are read and written only through `RowRequests.RunAsync` or `TransactionRunner` |
| `docs/scope/database.md` | Row 32 links this spec; Deferred gains "Read steps and arithmetic updates in transactions", "Transactions as an MCP tool", "A management twin and CLI command for transactions", "A typed transaction builder in the SDKs", "Grouping a transaction's events" |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Database/Transactions/` | `TransactionEndpoints` (`transaction.run`), `TransactionBody` (walks the body into `TransactionStep`s, refs, every check of AC-5 steps 1 to 3 and 5), `TransactionStep` (op, table, made ID, row ID or ref, inputs, filter, selection), `TransactionRunner` (opens, checks tables, runs the steps on `RowEngine` under the time limit, names the failing step, commits), `TransactionErrors` (the step naming), bodies (`DbTransactionRequest`, `DbTransactionStep`, `DbTransactionResult`, `DbTransactionStepResult`) |
| `server/src/Modules/Orvano.Modules.Database/Rows/` | `RowEngine` (made IDs, guard filters, the `409` decision); `RowRequests` (the shared front: open, schema, table checks, Postgres map); `RowBody` (a walk that collects failures across several tables and prefixes) |
| `server/src/Modules/Orvano.Modules.Database/DatabaseOptions.cs`, `DatabaseErrors.cs`, `DatabaseMetrics.cs`, `DatabaseModule.cs` | `Transactions:Timeout`, `db.condition_failed`, the transaction counters, wiring |
| `server/src/Modules/Orvano.Modules.Database/Types/TypeNames.cs` | The new SDK type names in `SdkNames` |
| `server/tests/` | `TransactionBodyTests` (unit: shape, refs, order of checks), `Orvano.IntegrationTests/Transactions*Tests.cs` (`TransactionsThreadTests`, `TransactionsStepsTests`, `TransactionsGuardTests`, `TransactionsAccessTests`, `TransactionsIsolationTests`), `ContractCases` row, the error catalog count |
| `contract/`, `sdks/` | Regenerated; one integration test in `sdks/ts/orvano` and one in `sdks/dart/orvano` |
| `website/src/content/docs/docs/database/transactions.mdx`, `website/samples/typescript/run-transaction.ts`, `website/astro.config.mjs`, `website/tests/docs.spec.ts` | The docs page after Rows, its sample, the sidebar and its test |

### Data model

No new table, column or migration. A transaction reads and writes the project's own tables (spec 0028) and reads `db_meta.schemas`, exactly as the Rows API.

**Wire types** (`Db` prefix, as spec 0032, for Flutter):

| Schema | Fields |
|---|---|
| `DbTransactionRequest` | `steps` (`DbTransactionStep[]`, 1 to 100) |
| `DbTransactionStep` | `op` (`DbTransactionOp`), `table` (string), `ref?` (string), `row_id?` (UUID string), `row_ref?` (string), `data?` (`DbRow`), `rows?` (`DbRow[]`), `filter?` (string), `select?` (string) |
| `DbTransactionOp` | string enum: `create`, `create_many`, `update`, `delete` |
| `DbTransactionResult` | `results` (`DbTransactionStepResult[]`) |
| `DbTransactionStepResult` | `op` (`DbTransactionOp`), `table` (string), `row` (`DbRow` or `null`), `rows` (`DbRow[]` or `null`), both always present |

The request body is walked by hand from the buffered body (like `row.create`), so the contract types describe it and the walk enforces it; `.Accepts<DbTransactionRequest>("application/json")`. The C# property for `ref` is `Ref` (the snake case policy writes `ref`). No contract description or example holds a `$ref` key (only the docs page shows the marker), so no OpenAPI tool reads it as a JSON reference.

**In memory step** (`TransactionStep`): index, op, `RowTable`, made ID (create), row ID (resolved from `row_id` or `row_ref`), `RowInput`s with ref values replaced by IDs, guard `Condition`s, `Selection`.

### Order of work in one request

1. The pipeline identifies the caller, resolves the project, checks the scope (a user, session, CLI login or no credential stops here, AC-11).
2. `TransactionBody` parses and checks AC-5 steps 1 to 3 (no database), makes and sorts every created row's ID, and resolves `row_ref`.
3. The table name and reserved name checks (AC-5 step 4, first part), still with no database.
4. `TransactionRunner` starts the time limit, calls `ICallerDatabase.BeginAsync` (`ProjectNotProvisionedException` answers `404` `project.not_found`), reads the schema version and document once, and builds one `RowContext` (one `Now`).
5. Tables against the schema (AC-5 step 4, rest), then contents (AC-5 step 5): `filter` and `select` parsed and checked, `data` and `rows` walked with one failure collector across steps, `{"$ref"}` values resolved to the made IDs.
6. Each step in order on `RowEngine`: create (with its made ID), create many (with its made IDs), update or delete (with the guard). The engine writes each change's event and audit row; the outbox writer marks the `Idempotency-Key` committed once per transaction (`IdempotencyClaim` skips a second mark).
7. Both tokens checked, then `TenantTransaction.CommitAsync(CancellationToken.None)` (a rollback in a dry run). Any `ApiException`, or `PostgresException` mapped by `RowErrors.Map` with the failing step's table, gets the step named (AC-4); a cancel is decided by token (AC-8); the `await using` disposes the transaction, which rolls back.

### SQL changes in the engine

| Action | Statements |
|---|---|
| Create with made IDs | As spec 0032, with the given IDs in place of new ones (no sorting) |
| Relation check | As spec 0032, leaving out values in the transaction's set of created IDs (AC-6) |
| Update with guard | `SELECT r."owner_id" FROM "s"."t" AS r WHERE r."id" = $1 AND <filter> FOR UPDATE`; none: the `409` decision below; else as spec 0032 |
| Delete with guard | `DELETE FROM "s"."t" AS r WHERE r."id" = $1 AND <filter> RETURNING <all columns>`; none: the `409` decision below |
| The `409` decision | `SELECT r."owner_id" FROM "s"."t" AS r WHERE r."id" = $1` under the caller's role: no row `404`; under bypass `409`; under rules `CanUpdate(caller, owner, owner)`/`CanDelete(caller, owner)` false `403`, true `409` |
| Without guard | Exactly spec 0032 (`filter` absent means no extra condition and no `409`) |

The guard's SQL comes from `RowSql.Where` on parsed conditions: values are parameters, identifiers from the schema document.

### API surface

| Name | Method and path | Surface and marks | Body | Success | Errors |
|---|---|---|---|---|---|
| `transaction.run` | `POST /v1/db/transactions` | `server`, `.RequiresProject()`, `.RequiresScope(ApiScopes.DatabaseWrite)`; accepts `Idempotency-Key` and `Orvano-Dry-Run` | `DbTransactionRequest` | `200` `DbTransactionResult` | `400` `request.invalid`, `request.unknown_field`, `request.validation_failed`, `db.column_not_found`; `403` `db.permission_denied`; `404` `db.table_not_found`, `db.row_not_found`, `project.not_found`; `409` `db.condition_failed`, `db.unique_violation`, `db.row_referenced`, `db.row_locked`, `db.schema_changed`; `422` `db.relation_not_found`; `503` `db.query_timeout` |

Summary: "Run up to 100 row changes on any of the project's tables in one transaction: all of them happen, or none."

### Error codes

| Code | Status | Meaning |
|---|---|---|
| `db.condition_failed` | 409 | The row exists and you may change it, but it no longer matches the step's `filter`; read it again and retry. Hint: "Read the row again, then send the transaction with the values you read in filter." `docs_url` `/docs/database/transactions/` |

Every other code is spec 0032's or the platform's; the transaction adds the step naming (AC-4) and the entry code `step_failed`.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Every request | Project | `ITenantContext.ProjectId` (the key's or agent's project, or `Orvano-Project`) |
| Every request | Access, claims | `ICallerDatabase` (spec 0030): bypass for a key and an agent with `admin`, rules for an agent without |
| Every request | Tables, columns, rules | The schema document for the version read once in the transaction (`SchemaCache`) |
| Every request | Time of every change | `TimeProvider` read once, in the one `RowContext` |
| Every request | Time limit | `Database:Transactions:Timeout` |
| `create` and `create_many` steps | Row IDs | `Guid.CreateVersion7()` made in `TransactionBody` for every created row, sorted across the transaction so they ascend in step and input order, handed to `RowEngine.CreateAsync` |
| Relation check | Which values skip readability | The transaction's set of created IDs (AC-6) |
| `{"$ref"}` value, `row_ref` | The ID it stands for | The named earlier `create` step's made ID |
| Update and delete step | Row ID | `row_id`, or the `row_ref` step's made ID |
| Guard | Conditions | `filter`, parsed by `RowQuery.ParseFilter` and checked by `RowQuery.CheckFilter` on the step's table |
| Guard failed | `404`, `403` or `409` | The plain read of `owner_id` and `PermissionRules.CanUpdate`/`CanDelete` (AC-7) |
| Each result | `row`, `rows` | `RowEngine`'s answer for the step (the selected fields, or the ID only), `{id}` for a delete |
| Each change | Event, audit row, actor | `RowEngine` (spec 0032 AC-18), actor from `ITenantContext.Actor` |
| A failure | Step index, op, table | The step being checked or run when it failed |
| Metrics | `access`, `outcome` | The caller's access; the answered status as spec 0032's outcome tags |

### Key invariants

- A transaction's changes commit together or not at all; a dry run, a failure and an aborted request leave nothing.
- No row statement runs before the whole body passed AC-5 steps 1 to 3, and none runs on a table before every step's table and contents passed.
- Every step runs through `RowEngine` on the one `TenantTransaction` from `ICallerDatabase`; no identifier comes from request text; every value, ref ID and guard value is a parameter.
- Each committed row change has exactly one `db.row.*` event and one audit row, with the request's one time, in step order.
- A ref resolves only to an earlier `create` step's made ID on a matching table; it is never read from a stored value.
- Under rules, a transaction can do nothing its steps could not do one by one through the Rows API.
- No transaction outlives its request: no lock, connection or state remains after the answer.

### Security model

- Who: server API keys with `database.write` (bypass) and agent tokens with `database.write` (bypass with `admin`, rules without), under spec 0033's issuer role and dry run only checks. App users, guests, console sessions and CLI logins are refused at `Authorize` before any database work.
- Injection: table names are checked against the name rule and the schema document; columns, filters and selects go through spec 0032's parsers; refs are names checked against the steps; every value is a parameter. Tests send hostile strings as table names, refs, filters, selects and values.
- Existence: under rules, a closed table answers `404` like a missing one at the first step that names it (before any column name reaches the caller), and a guard failure answers `404` for a row the caller cannot read, so `409` is answered only for a row the caller may read and change. A `filter` guard on a column the caller reads gives no more than a list with the same filter would.
- Resource bounds: 100 steps, 1,000 rows, 1 MiB, per statement timeouts and lock timeout, and the whole run time limit; the `server` rate limit tier (spec 0006) applies. A transaction holds row locks at most for its time limit.
- Logs: as spec 0032, only `SqlState`, `ConstraintName` and `TableName` on a Postgres refusal, never values, filters, refs or parameters; one `Warning` when a transaction passes its time limit (project, step count, the step index, never values), and no `RowErrors.Map` line for that cancel.
- Known gap (documented): the schema document and its rules are read once at the start; a `set_rules` migration that commits during a run changes the policies Postgres applies to later statements but not the evaluator's `403` against `409` decision or the closed table check for this run. Postgres still enforces the new policies on every statement.

### Configuration required

- `Database:Transactions:Timeout` (`DatabaseModuleOptions.Transactions.Timeout`, `ValidateOnStart`): 1 second to 2 minutes, default 30 seconds. No Compose variable (the default suits self hosters).

### Observability

Meter `Orvano.Database` gains `orvano.db.transactions.requests` (counter, tags `access`: `rules`, `bypass`; `outcome`: as `orvano.db.rows.requests`, with `conflict` for `db.condition_failed`), `orvano.db.transactions.duration` (histogram, seconds) and `orvano.db.transactions.steps` (histogram, steps per committed transaction). One `Warning` log per transaction past its time limit (project, step count, failing step index).

### Docs site

`/docs/database/transactions/` (after Rows): when to use a transaction, the request and result shapes, the four ops and the fields each takes, refs (`ref`, `{"$ref"}`, `row_ref`) with the parent and children example, the `filter` guard as compare and set with a stock example and `db.condition_failed`, how a failing step is named, limits and the time limit, `READ COMMITTED` in plain words, who may call it (server keys and agent tokens; never from an app), dry run and `Idempotency-Key` (retry `db.row_locked` and `db.condition_failed` safely; send `select: "id"` on big steps so a replay keeps its body), events and audit rows per row (one `created_at` for the whole transaction; cascades write no events), and the known gap of a rules change during a run. Sample `website/samples/typescript/run-transaction.ts`, compiled in CI: with `orvano/server` and a server key it creates an order with two items through a ref, lowers a product's stock guarded by `stock.eq.<read value>`, and deletes the cart row.

### Critical test scenarios

- Thread: a key creates an `orders` row and two `order_items` through a ref in one transaction; events and audit rows for all three in step order; a second transaction whose last step hits a unique violation leaves the first two steps' rows, events and audit rows absent, verifies **AC-1**, **AC-3**, **AC-4**, **AC-6**, **AC-10**
- Every op: create with `select`, create many, update with `row_ref`, delete; each result shape; spec 0032 values and refusals named under `steps[i]`, verifies **AC-2**, **AC-3**
- Order of checks: one body per kind (bad JSON, unknown step key, `rows` on `update`, shape, a missing table after a good one, a closed table, an impossible write, column not found, unknown column, values) answers that kind with every entry and runs no SQL (a statement counter or a table left empty), verifies **AC-5**
- Field naming: a value error in `data`, in `rows[j]`, a relation miss, a `23503` on a ref'd parent deleted by an earlier step, a filter syntax error and a `select` unknown column each name the right `steps[i]...` field with `in: body`; a no entry problem gets `step_failed`; a hostile table name is not echoed in `detail`, verifies **AC-4**
- Refs: unknown, later, same step, duplicate `ref`, wrong target table, `row_ref` on another table, `{"$ref"}` in a `json` column stored as data, `{"$ref": 1}` and an object with an extra key refused, a self referencing table, IDs ascending across `create` and `create_many` steps, a parent the caller may create but not read accepted as a ref target under rules, verifies **AC-6**
- Guard: matching update and delete; a stale value answers `409` and rolls back earlier steps; two concurrent transactions decrementing one stock row with guards: exactly one commits, the other gets `409`; under rules a hidden row answers `404` and a readable unchangeable row `403`, verifies **AC-7**
- Bounds: a lock held by another transaction past the lock timeout answers `db.row_locked`; two transactions locking two rows in opposite order give one `db.row_locked` (deadlock); a run past a 1 second `Database:Transactions:Timeout` (shorter than the lock timeout, with a lock held by the test) answers `503` with the transaction detail, not `db.row_locked`, rolls back, and the next request on the pool works with clean claims; options validation refuses out of range values, verifies **AC-8**
- Limits: 101 steps, 1,001 rows across steps, a long filter, a query parameter, a `json` value at spec 0032's limit (32 levels) accepted in `data` and `rows` and one level more refused, verifies **AC-5**, **AC-9**
- Access: no credential `401` `auth.required`; user token, session and CLI login `403` `auth.forbidden`; key without `database.write` `403`; agent with and without `admin`, a viewer issuer `403` `auth.role_required`, a dry run only token with and without the header, verifies **AC-11**
- Isolation (adversarial, rules): an agent without `admin` on an owner rule table cannot update or delete another owner's row by `row_id`, by a guard, or by a ref; closed table answers `404` with no hint; hostile strings in every field, verifies **AC-11**
- Dry run returns results and events and leaves nothing; idempotency replays; `AuditCoverage` passes, verifies **AC-10**, **AC-12**
- Routing: other methods and sub paths of `/v1/db/transactions` answer as the Rows API; `POST` with a user token `403`, with none `401`, verifies **AC-13**
- Replay: an answer over `MaxStoredBodyBytes` replays as `409` `idempotency.response_unavailable` without running again, verifies **AC-12**
- Contract case, catalog count, SDK checks, SDK integration tests, docs build and sample, `TypeNamesSdkTests`, verifies **AC-14**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| M4 Functions | A function's runtime key calls `transaction.run` (or `orvano/server`'s `transaction.run`) for atomic writes |
| 49 and 50. Realtime | Transaction changes arrive as ordinary `db.row.*` events in step order; nothing marks them as one transaction yet |

## Build plan

Tracer Bullet: one thin transaction end to end first, then every op and rule, then the bounds and access, then the surfaces.

1. The thread: `transaction.run` with `create` steps only, `TransactionBody` for the envelope and `create`, made IDs in `RowEngine.CreateAsync`, the shared front pulled out of `RowRequests.RunAsync`, `TransactionRunner` with one commit and the step naming, the wire types, an integration test where a key creates two rows and a failing second step rolls back the first, satisfies **AC-1**, **AC-3**, **AC-4**, **AC-10**
2. Every op and the full body walk: `create_many`, `update`, `delete`, `row_id`, refs (`ref`, `{"$ref"}`, `row_ref`), the order of checks across steps, limits, satisfies **AC-2**, **AC-3**, **AC-5**, **AC-6**, **AC-9**
3. The guard: `filter` on update and delete in the engine, the `404`/`403`/`409` decision, `db.condition_failed`, the concurrency tests, satisfies **AC-7**
4. Bounds and access: `Database:Transactions:Timeout` with its validation, the lock and deadlock mapping per step, the access matrix, dry run and idempotency, routing, the adversarial isolation suite, metrics and the time limit log, satisfies **AC-8**, **AC-11**, **AC-12**, **AC-13**
5. Close: contract export and case, error catalog count, SDK regeneration and `TypeNames.SdkNames`, the TypeScript and Dart integration tests, the docs page and sample with the sidebar test, amendments to earlier documents, satisfies **AC-14**

## Consequences

**Good**:
- Server code and, later, functions get atomic multi table writes with one call, with every Rows API rule, event and audit row unchanged.
- The `filter` guard gives a real compare and set without new grammar, so concurrent servers cannot overwrite each other silently.
- Nothing lives between requests: no transaction IDs, expiry jobs or held connections.
- One engine still writes every row, so a fix to the Rows API fixes transactions.

**Bad**:
- No reads inside a transaction and no arithmetic (`stock - 1`): a change based on a value needs a read first and a guard, and a retry on `409`.
- A transaction of 1,000 rows writes 2,000 platform rows (events and audit rows), like a bulk insert.
- Consumers of events cannot tell which events were one transaction.
- The order of checks across steps is more involved than one row call, and the step naming adds a rule every step problem must follow.
- Only server credentials may use it; an app must call its own server (or, later, a function) for atomic writes.

## Follow-up

- [x] Amend `docs/design/spec.md` (Transactions bullet), specs 0006 and 0032 as in *Where this spec changes earlier documents* (in `/develop`'s close)
- [x] Add the five Deferred items to the Database scope
- [x] Cross check (another model) applied: the cancel decided by token and a commit that takes none, the field mapping under `steps[i]`, the `MaxJsonDepth + 6` parse depth, refs to rows this transaction made skipping the readability check, IDs sorted across steps, the three argument `CanUpdate`, `ref` and `$ref` codes pinned, the generated SDK names and the `DbTransactionOp` enum, the table name kept out of a hostile `detail`, the transaction limit winning over statement and lock timeouts, update results always readable, the best effort `409` decision, the replay rule, the issuer and session checks pinned, the routing changes for user tokens and guests, one `created_at` per transaction and cascades without events, metrics never counted twice, name checks before the transaction opens, the rules change gap
- [x] `/sync`: the `Transactions/` folder and the shared front in `server/AGENTS.md`, the `transaction` server service in `sdks/AGENTS.md` if it needs a line
