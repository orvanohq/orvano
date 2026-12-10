# 0038. Server transactions: rationale

## Context

The Rows API (spec 0032) changes one row, or inserts up to 1,000 rows into one table, per request, each in its own transaction. Real app work often spans tables: an order and its items, a transfer between two accounts, a stock count that must go down only if it is still what the server read. Done as separate calls, a crash or a refused call between them leaves data half written, and two servers changing one row overwrite each other silently.

The design spec (`docs/design/spec.md`, Database) puts transactions on the server side only, for server API keys and functions, through `POST /v1/db/transactions`, and keeps client SDKs to single writes and bulk inserts; client side transactions are listed as later. Spec 0028 already reserves the table name `transactions` so the path is free, and spec 0032 built `RowEngine` to take a transaction it is handed, so several writes can share one and commit once.

The forces: every statement must still run under the caller's access from `ICallerDatabase` (spec 0030), every change must keep its event and audit row in the same transaction (the outbox rule), no connection or lock may outlive a request in a pooled server, and the request must be bounded so no caller can hold locks for long. Functions (M4) do not exist yet, so the endpoint must serve server keys now and function keys later without change. The feature is Beta: it touches tenant SQL under row level security, so it needs adversarial tests.

## Options considered

### Option 1: One request of ordered steps on the row engine (chosen)

The body lists 1 to 100 steps (`create`, `create_many`, `update`, `delete`) on any tables. Orvano checks the whole body, opens the caller's transaction, runs each step on `RowEngine`, and commits once. A `create` step can be named and referenced by later steps; updates and deletes can carry a `filter` the row must still match.

**Pros**:
- Nothing survives the request; no transaction IDs, expiry or cleanup.
- Reuses the engine, rules, events, audit rows, errors and dry run of spec 0032 as they are.
- Refs and the guard cover the two needs that make transactions worth having (parent and children, compare and set).

**Cons**:
- No reads whose values feed later steps; no arithmetic updates.
- The order of checks across many steps needs care to stay predictable.

### Option 2: Interactive transactions across requests

`begin` returns a transaction ID; later calls stage or run operations under it; `commit` or `rollback` ends it, with an expiry (the shape Appwrite chose).

**Pros**:
- Reads can feed later writes in application code.
- Familiar from database drivers.

**Cons**:
- Either holds a Postgres transaction and connection open between requests (a pool and lock hazard any slow client can exploit) or stages operations in a store and replays them at commit, which is Option 1 with more state, expiry jobs and a new table.
- Needs its own security story for who may use a transaction ID.

### Option 3: Database functions called by name (RPC)

Developers write Postgres functions in migrations and call them through an RPC endpoint.

**Pros**:
- Any logic, reads and arithmetic included, in one round trip.

**Cons**:
- Runs developer SQL, which spec 0030 rules out until feature 35's separate login and a full design for caller SQL; events and audit rows per row would be lost.
- A new migration operation and a much larger security surface.

### Option 4: Client made IDs instead of refs

Server callers send `id` on create so later steps can use it.

**Pros**:
- No ref syntax.

**Cons**:
- Breaks spec 0032's read only `id` and its ascending UUIDv7 guarantee, and opens ID choice to callers.
- The rule would differ between the Rows API and transactions.

## Rationale

Option 1 keeps every guarantee the Rows API already proves (rules in SQL, one event and audit row per change, problems with hints, dry runs) and adds only what a transaction needs on top: one commit, a way to link steps, and a guard. Because the steps arrive together and run within one request, it has none of Option 2's held state, and none of Option 3's caller SQL. Refs are chosen over Option 4 so `id` stays Orvano's.

The guard reuses spec 0032's filter so there is no new grammar for SDKs or agents to learn, and placing it in the locking statement lets Postgres check it again after a wait, which is what makes it a real compare and set under `READ COMMITTED`. Validating the whole body first follows the bulk insert: one answer lists every mistake, and no SQL runs for a bad body.

Reads, arithmetic updates, an MCP tool, a management twin, a CLI command, a typed builder and event grouping are each useful but separable; they are deferred so this Beta feature stays small enough to test adversarially.

## References

- Spec 0028 (reserved table names), spec 0030 (`ICallerDatabase`, `PermissionRules`), spec 0032 (the row engine and its rules), spec 0033 (agent tokens on `server` endpoints), spec 0035 (MCP tools), spec 0036 (SDK type names).
- PostgreSQL documentation, *Transaction Isolation* (`READ COMMITTED` and the re-check of updated rows) and *Row Security Policies* (`FOR UPDATE` applies update policies).
