# Verify: Server transactions · spec 0038 · updated 2026-12-09

_Steps derived from spec 0038 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once: start a real Orvano with `dotnet run --project tools/Orvano.SdkTestServer` (it makes a project with the `notes` table and writes `server_key`, `agent_token` and a CLI login into `.sdk-test-server.json`). Call it with `curl`, sending `Orvano-Project` and `Authorization: Bearer <server_key>` unless a step says otherwise. For the shop steps, first apply a migration with the CLI login that adds `orders` (`total` integer), `order_items` (`order_id` relation to `orders` with cascade, `sku` text unique) and `products` (`sku` text unique, `stock` integer).

## The thread (AC-1, AC-3, AC-4, AC-10)

- [x] `POST /v1/db/transactions` with a `create` on `orders` (`ref: "o"`) and a `create_many` of two `order_items` whose `order_id` is `{"$ref":"o"}` → `200`, `Cache-Control: no-store`, two results in order, the items' `order_id` equal to the order's `id`, all three `created_at` equal → AC-1, AC-3, AC-6, AC-10
- [x] The audit log (`GET /v1/audit_events` as an admin) holds three `db.row.created` rows in step order → AC-10
- [x] The same body with a reused `sku` in the second step → `409` `db.unique_violation`, detail starting `Step 1 (create_many order_items): `, one `steps[1] step_failed` entry (a unique violation names no field of its own); no new order and no new audit rows → AC-4
- [x] `TransactionsThreadTests` (thread, rollback, metrics once per transaction by access and outcome) → AC-1, AC-4, AC-10, AC-14

## Every op, refs, order of checks, limits (AC-2, AC-5, AC-6, AC-9)

- [x] `update` by `row_ref` with `select: "id,total"` answers only those keys; `delete` answers `{"id"}` with `rows: null` → AC-2, AC-3
- [x] A `delete` step with `data` → `400` `request.unknown_field` on `steps[0].data`, hint naming the keys a delete takes → AC-2, AC-5
- [x] `row_ref` to a later step, to another table, and a duplicate `ref` → `400` `request.validation_failed` with every entry at once → AC-5, AC-6
- [x] A missing table after a good one → `404` `db.table_not_found` on `steps[1].table`; a hostile table name (`x"; DROP TABLE notes; --`) is not echoed in `detail` → AC-4, AC-5
- [x] 101 steps, and 1,001 rows across two `create_many` steps → `steps too_long`; a 33 level `json` value → `invalid_value` → AC-9
- [x] `TransactionsStepsTests` and `TransactionBodyUnitTests` (every op, the order of checks with no SQL run, field naming, refs, `null` optional fields, limits) → AC-2 to AC-6, AC-9

## The guard (AC-7)

- [x] Read a product's `stock`, then `update` it with `filter: "stock.eq.<value>"` → `200`; send the same body again → `409` `db.condition_failed`, and an earlier `create` step in that body left no row → AC-7
- [x] `TransactionsGuardTests`: two guarded decrements of one row commit exactly once; a missing row `404`, an owner rule `403`, an open stale row `409` → AC-7

## Bounds (AC-8)

- [x] `TransactionsGuardTests`: a held lock past `Database:Tenant:LockTimeout` → `409` `db.row_locked` for that step; opposite order locking → one deadlock as `db.row_locked`; a run past a 1 second `Database:Transactions:Timeout` → `503` `db.query_timeout` "The transaction passed its time limit of 1 second, so nothing changed.", one warning log, nothing committed, the pool clean; an out of range setting stops startup naming it → AC-8

## Access, dry run, idempotency, routing (AC-11, AC-12, AC-13)

- [x] An agent token with `database.write` and no `admin` runs under the rules (a table no rule opens to it answers `404` `db.table_not_found`); the CLI login → `403` `auth.forbidden`; a user's access token → `403` `auth.forbidden`; no credential → `401` `auth.required`; a key without `database.write` → `403` `auth.scope_required` → AC-11
- [x] `Orvano-Dry-Run: true` → the dry run envelope with every `db.row.*` event in `effects.events`, and nothing written; the same `Idempotency-Key` twice → the second answer has `Idempotency-Replayed: true` and makes no second row → AC-12
- [x] `GET /v1/db/transactions` and `POST /v1/db/transactions/bulk` → `404` `db.table_not_found` as before; `PATCH` and `DELETE` on the bare path → `405` `route.method_not_allowed` as before (the Rows API has them only under `{row_id}`), and under `/transactions/{row_id}` → `404` → AC-13
- [x] `TransactionsAccessTests` and `TransactionsIsolationTests` (the matrix, the issuer role, dry run only tokens, the replay over `MaxStoredBodyBytes`, an agent without `admin` changing no owner row by `row_id`, guard or ref, a hidden parent refused, hostile text in every field) → AC-11, AC-12, AC-13

## Surfaces (AC-14)

- [x] `contract export --check` and `SdkGen generate --check` pass; `ContractCaseTests`, `ContractCatalogTests` (137 codes), `ContractDocumentTests`, `TypeNamesSdkTests` pass → AC-14
- [x] `pnpm --filter orvano test:integration` and `dart test -P integration` each run the two step `notes` transaction with the server key → AC-14
- [x] `/docs/database/transactions/` sits after Rows in the sidebar and shows `samples/typescript/run-transaction.ts`, which `samples:check` compiles; `db.condition_failed` on `/docs/api/errors/` links to it → AC-14
