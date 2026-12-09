# 0032. Rows API: rationale

## Context

Feature 30 (spec 0028) gave each project real Postgres tables, changed only through migrations, with a versioned schema document in `db_meta.schemas`. Feature 29 (spec 0030) added table rules compiled into row level security (the database filtering rows per caller) and one caller runner, `ICallerDatabase`, that opens a tenant transaction with the right role and claims for whoever is calling. Nothing yet lets an app read or write those rows: today only test probes touch them.

The design spec promises an automatic REST API per table with filters, sort, `select` with one level of relation expansion, cursor pagination and a total count, all turned into parameterized SQL through a small typed grammar, never string concatenation. This is the first feature that turns caller input into SQL at scale, so it carries the Beta tier: a bug here is a data leak or an injection, across every Orvano app.

Several later features lean on it. Server transactions (32) need to run several row writes in one transaction. The table editor (33) needs members to read every row. Typed SDK queries (37) need a query string the chained style can build. The MCP tools `query_rows` and `insert_rows` (39) need the same checks and hints without going over HTTP. Realtime (49, 50), webhooks and function triggers need row change events.

The forces: spec 0006's conventions (`Page<T>` for every list and nothing else, merge `PATCH`, unknown body fields refused with a hint, dry runs and idempotency on every change), the SDK generator's limits (no array query parameters, no free form object bodies yet), the outbox and audit rules (every change writes an event and an audit row in its transaction), spec 0030's handed limits (`RETURNING` fails when the new row is not readable, foreign key checks run as the owner, unique violations leak existence), and the fact that console sessions and CLI logins may call only `management` endpoints.

## Options considered

### Option 1: one generic row engine behind generic endpoints, with management twins

Seven `client` endpoints with a `{table}` path parameter (`row.list`, `row.count`, `row.get`, `row.create`, `row.create_many`, `row.update`, `row.delete`) and seven `management` twins, all calling one `RowEngine` in the Database module. The engine parses `filter`, `sort` and `select` into a typed query, checks it against the cached schema document, writes parameterized SQL with keyset paging, and runs on a transaction the caller hands it.

**Pros**:
- One engine for apps, keys, the console, the CLI, server transactions and MCP; one place to secure.
- A static contract the SDK generator already understands (plus one map type), so both SDKs regenerate.
- Postgres row level security applies to every statement, including expansions.

**Cons**:
- Rows are free form in the contract until feature 37 adds typed models.
- Two parsers and a SQL builder to write and keep secure.
- 14 operations in the contract.

### Option 2: per table endpoints generated into the contract

Each applied migration regenerates OpenAPI paths per table (`/v1/db/posts`) with typed schemas, served from a per project contract.

**Pros**:
- Fully typed rows in the contract and in tools that read OpenAPI.
- Each table's filters can be described as real query parameters.

**Cons**:
- The committed contract (spec 0007) is one document for every instance; per project paths cannot live in it, so the SDKs could not be generated from it.
- A schema change would change the API description at run time, which no SDK, CLI or MCP tool here is built to follow.
- Typing already has a home: feature 37 generates row types from the live schema.

### Option 3: PostgREST style query parameters, one per column

`GET /v1/db/posts?status=eq.published&views=gt.10`, as PostgREST does, with the same engine underneath.

**Pros**:
- Familiar to people who know PostgREST or Supabase.
- Each condition is its own parameter, so no list quoting inside a value.

**Cons**:
- Column parameters cannot be described in a static contract, so the SDKs cannot generate them.
- A column named `limit`, `cursor`, `select` or `sort` collides with the reserved parameters.
- The cursor fingerprint and idempotency hash must then treat every unknown parameter as part of the query.

### Option 4: a query endpoint that takes a JSON body

`POST /v1/db/{table}/query` with `{ "filter": {...}, "sort": [...], "select": [...] }`.

**Pros**:
- Nested `AND` and `OR` and typed values come for free with JSON.
- No string grammar to parse.

**Cons**:
- A read becomes a `POST`: not cacheable, not linkable, and caught by the idempotency stage unless excepted.
- The design spec's `GET /v1/db/{table}?filter=` shape and the chained SDK style (37) both expect query strings.
- Nested filter objects need a polymorphic schema the generator refuses.

## Rationale

Option 1 is the only option that fits a committed, static contract (spec 0007) while keeping every caller on one engine. The contract describes a table generically and the schema document, read by version inside each request's transaction, makes it concrete. Postgres row level security does the security work on every statement, including expansions (a lateral join under the caller's role). So the code that turns caller input into SQL only has to keep identifiers out of request text and values in parameters. Both are enforceable by construction and by tests. Option 2 is attractive for typing, but feature 37 already owns typed rows and a per project contract breaks the SDK pipeline. Options 3 and 4 move away from the query string shape that the design spec, the SDK generator's limits and the chained SDK style all point to.

The grammar choice (`col.op.value` joined by AND, with double quoting) follows the engineer's pick and the generator's refusal of array query parameters: one string parameter, which the chained style builds easily and a URL shows readably. OR groups are deferred, not designed out: `or(...)` can be added later without changing anything that parses today.

The engineer chose full rows in events, column names only in audit diffs, and management twins with CLI commands now. Full rows let realtime check rules with the evaluator on `owner_id` and push without a second read. Events are short lived (24 hours), while the audit log is append only for at least 90 days, so values stay out of the audit log. The twins cost little on one engine. They let the table editor (33) build only UI, and give the CLI a row command a CLI login can actually call.

The remaining calls follow the handed constraints of spec 0030. `RETURNING` is avoided on create, and the event row is built in .NET and pinned equal to a bypass read. Update locks and reads first, to tell `404` from `403` without leaking. Relation values are checked under the caller's rules. Unique violations name columns only. The count is a separate endpoint so that `Page<T>` stays uniform. Batch writers keep a 1,000 row insert to a handful of round trips.

## Cross check

A read only cross check on another model (2026-12-08) found 48 items; every recommended fix was applied. The load bearing ones:
- Cursors could not carry `NULL` or boolean keys and were capped at 1,024 characters, so `PageRequest` is widened and takes a per call limit.
- The paging promise "every row exactly once, even under inserts" cannot hold for keyset paging; it now says which rows a walk is guaranteed to return.
- Guests could tell a closed table from a missing one and read column names from hints; closed tables now look missing (AC-25).
- Several Postgres errors (`23503` on insert, `23502`, `23514`, the `22` class, `55P03`, deadlocks) would have been `500`s; all are mapped, with a new `db.row_locked`.
- Building the created row in .NET would drift from Postgres (decimal scale, `jsonb` key order, time zones); one table free statement now asks Postgres for the canonical forms.
- A Dart `Row` clashes with Flutter's `Row` widget, so the schemas are named `DbRow` and friends.
- The body walk, query parameter rules, `select` semantics, the order of checks, index friendly keyset SQL, bulk ID order and the twin parity test were each pinned.
