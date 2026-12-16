# Scope: Database

Typed, Postgres native tables with an automatic REST API, migrations and a table editor. Part of the [Orvano scope](index.md). The permission engine these features run under is feature 29 in [Platform core](platform.md).

## M3 (Phase 1: Foundation)

### 30. Tables & migrations · done
Tables are real Postgres tables, and every schema change is a migration you can preview before it runs.
**Done when:** a table lives in the project schema with automatic `id`, `created_at` and `updated_at`; the 9 column types (the file type is wired up in M4), single, composite and unique indexes, and one to many relations work; every schema change has a plan (SQL preview, destructive change warning) and an apply; a drop needs explicit confirmation.
Spec [0028](../specs/0028-tables-migrations/index.md) · code in `server/src/Modules/Orvano.Modules.Database/`
- [x] Design it (spec): `/architect tables & migrations`
- [x] Build it: `/develop tables & migrations`
  - [x] The thread: `db_meta`, `create_table` and text columns, plan, apply and `schema.get` under the owner role (AC-1 to AC-3, AC-14 to AC-16)
  - [x] Types, defaults, indexes, relations and every operation (AC-4 to AC-8)
  - [x] Warnings, `confirm`, both error layers and limits (AC-9, AC-10, AC-19)
  - [x] Staleness, failure atomicity, dry runs, discard and the reads (AC-11 to AC-14)
  - [x] Close: project delete, trim, metrics, contract and SDKs, docs, amendments (AC-17, AC-18, AC-20)
- [x] Verify it: `/check verify tables & migrations`

### 31. Rows API · done · Beta
The automatic REST API for each table. It turns caller input into SQL, so it gets the stricter tier.
**Done when:** each table has endpoints for list, get, create, update, delete and bulk insert; filters (`eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `in`, `contains`, `is_null`), sort, `select` with relation expansion one level deep, cursor pagination and an optional total count work; every query is parameterized and runs under RLS; `owner_id` is set on create.
Spec [0032](../specs/0032-rows-api/index.md) · code in `server/src/Modules/Orvano.Modules.Database/Rows/` and `cli/Orvano.Cli/Commands/Db/RowsCommand.cs`
- [x] Design it (spec): `/architect rows api`
- [x] Build it: `/develop rows api`
  - [x] The thread: schema cache, list and create under rules, `owner_id`, closed tables, events with the anonymous actor, the map type (AC-1, AC-4, AC-5, AC-17, AC-18, AC-20, AC-25)
  - [x] Every column type, get, update, delete, the error map and relation checks (AC-2, AC-3, AC-6, AC-7, AC-15, AC-16)
  - [x] Filters, sort, keyset cursors, count, `select` with expansions and bulk insert (AC-8 to AC-14, AC-22)
  - [x] Management twins, routing, dry run, idempotency, the adversarial suite and metrics (AC-19, AC-21, AC-25)
  - [x] Close: CLI `db rows`, contract and SDKs, docs, amendments (AC-23, AC-24)
- [x] Verify it: `/check verify rows api`
- [x] Test it: `/test rows api`

### 32. Server transactions · done · Beta
Several writes that succeed or fail together, for server keys and functions only.
**Done when:** `POST /v1/db/transactions` runs several writes atomically; a failed step rolls back all of them; client tokens are refused.
Spec [0038](../specs/0038-server-transactions/index.md) · code in `server/src/Modules/Orvano.Modules.Database/Transactions/`
- [x] Design it (spec): `/architect server transactions`
- [x] Build it: `/develop server transactions`
  - [x] The thread: `transaction.run` with create steps, made IDs, the shared front, one commit and the step naming (AC-1, AC-3, AC-4, AC-10)
  - [x] Every op, refs, the order of checks and the limits (AC-2, AC-5, AC-6, AC-9)
  - [x] The `filter` guard and `db.condition_failed` (AC-7)
  - [x] Bounds and access: the time limit, locks, the access matrix, dry run, idempotency, routing, isolation, metrics (AC-8, AC-11 to AC-13)
  - [x] Close: contract and SDKs, SDK integration tests, docs, amendments (AC-14)
- [x] Verify it: `/check verify server transactions`
- [x] Test it: `/test server transactions`

### 33. Table editor · done
The spreadsheet style page for browsing and editing rows, the console's most used screen.
**Done when:** the console shows the table list and a row grid with filter, sort, paging, insert, edit and delete, matching the `TableEditor` mockup; relation and enum cells render properly; empty and error states show.
Hand over from spec 0034: the Rows tab goes first in `databaseTabs` (`src/shell/nav.ts`); the landing with `?table=` becomes the grid; table links in the panel point at Rows instead of Schema; row counts join the panel (no endpoint gives them before the Rows API).
Hand over from spec 0032: the grid reads and writes through the management twins under `/v1/db/tables/{table}/rows` (list, count, get, create, bulk, update, delete; members bypass rules, viewers read, developers change), `select` with expansions for relation cells, and `row.count` for the counts.
Spec [0037](../specs/0037-table-editor/index.md) · code in `console/src/database/rows/` and `server/src/Modules/Orvano.Modules.Database/Schema/`
- [x] Design it (spec): `/architect table editor`
- [x] Build it: `/develop table editor`
  - [x] The thread: the Rows tab first on the landing route, the grid, paging and the count (AC-1, AC-4, AC-7)
  - [x] Cells, relation chips and enum badges; filter and sort chips in the address (AC-5, AC-6, AC-8, AC-9)
  - [x] The row sheet: view, insert, edit, every input, the relation picker, errors, delete (AC-10 to AC-16)
  - [x] `schema.stats` and the panel's estimated counts (AC-2, AC-3)
  - [x] States, roles, accessibility and close: docs, contract and SDKs, amendments (AC-17 to AC-20)
- [x] Verify it: `/check verify table editor`

### 34. Schema, permissions & migrations pages · done
The console tabs for changing a table's shape and rules, with every change shown as a migration first.
**Done when:** the console can add and change columns, indexes and table rules, each shown as a migration plan before it applies; the migration history lists every migration with its diff; a destructive change asks the person to type the name.
Spec [0034](../specs/0034-schema-pages/index.md) · code in `console/src/database/`
- [x] Design it (spec): `/architect schema, permissions & migrations pages`
- [x] Build it: `/develop schema, permissions & migrations pages`
  - [x] The thread: the Database area, the Schema tab and Add column planned, reviewed and applied (AC-1 to AC-3, AC-9, AC-12)
  - [x] Columns, tables and indexes: every type and default, edit, drop with typed names, Test run, errors (AC-4 to AC-7, AC-10 to AC-13)
  - [x] The Permissions tab (AC-8)
  - [x] The Migrations page and sheet (AC-14, AC-15)
  - [x] Roles, accessibility, docs and close (AC-16 to AC-18)
- [x] Verify it: `/check verify schema, permissions & migrations pages`

### 35. Read only SQL console · done · Beta
A place to run queries against a project without any risk of changing data.
**Done when:** a member can run `SELECT` statements in a read only transaction with a statement timeout; anything that writes is refused; results show in a grid. It builds the raw SQL wall of spec 0005 (a login per project) first, handed here by spec 0028.
Spec [0039](../specs/0039-read-only-sql-console/index.md) · code in `server/src/Modules/Orvano.Modules.Database/Sql/`, `server/src/Orvano.Infrastructure/Database/ProjectSqlLogin.cs` and `console/src/database/sql/`
- [x] Design it (spec): `/architect read only sql console`
- [x] Build it: `/develop read only sql console`
  - [x] The thread: the SQL login, its grants and policy, a `SELECT` through the cursor in a read only transaction, `sql_query.run`, the audit row (AC-1, AC-2, AC-4, AC-6, AC-7, AC-14, AC-18)
  - [x] The walls and their attack tests: repair, the privilege wall, text checks, every escape, the error map (AC-3, AC-5, AC-9, AC-10, AC-12)
  - [x] Bounds: timeouts, caps, gates, dry run, the ignored key, logging and metrics, access (AC-8, AC-11, AC-13, AC-15 to AC-17, AC-19)
  - [x] The console page (AC-20 to AC-23)
  - [x] Close: SdkGen, the reserved name, docs and sample, amendments (AC-24)
- [x] Verify it: `/check verify read only sql console`
- [x] Test it: `/test read only sql console`

### 37. Typed models & SDK queries · done
Generated row types and the chained query style in the SDKs, so app code is typed end to end.
**Done when:** `orvano types --lang dart|ts` writes row types from the live schema; the TypeScript and Dart SDKs offer the chained query style from the spec (`db.from('posts').select(...).eq(...)`), fully typed; the samples compile in CI.
Spec [0036](../specs/0036-typed-models-sdk-queries/index.md)
- [x] Design it (spec): `/architect typed models & sdk queries`
- [x] Build it: `/develop typed models & sdk queries`
  - [x] The thread: the TypeScript writer, `schema.types`, `ISchemaTypes`, `orvano types`, and a typed `db.from()` on the SDK test server (AC-1, AC-7 to AC-9, AC-11)
  - [x] Every kind, the naming rules, escaping, determinism and the goldens (AC-2 to AC-4, AC-6)
  - [x] The full TypeScript builder with select narrowing (AC-9 to AC-11, AC-14)
  - [x] The Dart writer and both Dart builders (AC-5, AC-6, AC-12 to AC-14)
  - [x] Entry points, samples and close: Next.js and Flutter notes, docs, contract, amendments (AC-15 to AC-17)
- [x] Verify it: `/check verify typed models & sdk queries`

## M9 (Phase 3: Launch)

### 104. Multiple databases · Beta · done
A project can hold several databases next to the default one, each named and typed, so apps can split their data and other engines can arrive later without breaking the API. It lands before the public beta because the database paths must settle before outside apps depend on them.
**Done when:** a member, a server key or an agent creates, lists and deletes databases in a project (each its own Postgres schema with its own tables, rules and SQL console login, `type: postgres` only for now); every project has a `default` database holding today's tables; every database surface (schema and migrations, rows, transactions, the SQL console, typed models, file columns, realtime, events, webhooks and triggers, MCP tools, `orvano.json`, the console, SDKs, CLI and backups) names its database; deleting a database is guarded, and an agent's delete waits for a person's approval.
Spec [0094](../specs/0094-multiple-databases/index.md)
- [x] Design it (spec): `/architect multiple databases`
- [x] Build it: `/develop multiple databases`
  - [x] The thread: `DatabaseId`, schema names, `db_meta.databases`, resolution, per database tenant transactions and paths, create, one row in `analytics` end to end (AC-1 to AC-3, AC-5, AC-10 to AC-13)
  - [x] The resource: list, get, cap, delete with confirm, `request_delete` and its approval, both twins' access (AC-4, AC-6 to AC-9, AC-28)
  - [x] Per database depth, events and realtime: SQL logins, repair, project delete, two part resources, 4 part patterns, channels (AC-14 to AC-20)
  - [x] Backups, MCP, contract, SDKs, CLI and config as code (AC-21 to AC-25)
  - [x] Console, docs, samples, skills, templates and the pinned lists (AC-26, AC-27)
- [x] Verify it: `/check verify multiple databases` ([verify.md](../specs/0094-multiple-databases/verify.md))
- [x] Test it: `/test multiple databases`

## Deferred
- **Per row permission lists**: rules stored on each row
- **Aggregations**: counts, sums and groups through the API
- **Many to many helpers**: beyond a plain join table
- **Vector and full text search**: similarity and text queries
- **Client side transactions**: several writes from an app in one go
- **Read replicas**: extra databases for reads
- **Branching**: a copy of a database per branch
- **Column type changes**: changing a column's type in place (spec 0028 drops and adds instead)
- **Rules on other columns**: an owner rule on a column other than `owner_id` (spec 0030)
- **Concurrent index builds**: building an index on a big table without blocking writes (spec 0028 builds inside the migration's transaction)
- **OR filters**: conditions joined by OR, not only AND (spec 0032)
- **Reverse relation expansion**: expanding the rows that point at a row (spec 0032)
- **Filters on JSON paths and expanded relations**: conditions inside a `json` column or on a related row (spec 0032)
- **Sort by an expanded column**: ordering by a related row's field (spec 0032)
- **Upsert**: insert or update in one call (spec 0032)
- **Optimistic concurrency**: `If-Match` on row updates and deletes (spec 0032)
- **Events for cascaded changes**: events for rows a cascade deletes or nulls (spec 0032)
- **A per project limit on concurrent row requests**: so one project cannot take every connection (spec 0032)
- **Inline cell editing in the grid**: changing a value in place instead of in the row sheet (spec 0037)
- **CSV import and export**: loading and saving a table's rows as a file from the console (spec 0037)
- **View rows as an app user**: the grid under a chosen user's rules instead of a member's bypass (spec 0037)
- **Saved grid views and column choices**: named filters, hidden, reordered or resized columns (spec 0037)
- **A bulk delete endpoint**: deleting many rows in one request (spec 0037)
- **C# types**: `orvano types --lang cs` (spec 0036)
- **Partial selects into typed Dart rows**: typed Dart rows are full rows; a partial select uses the map builder (spec 0036)
- **Read steps and arithmetic updates in transactions**: `get` and `list` steps and `stock - 1` style changes (spec 0038)
- **Transactions as an MCP tool**: a `run_transaction` tool for agents (spec 0038)
- **A management twin and CLI command for transactions**: members and `orvano db transaction` (spec 0038)
- **A typed transaction builder in the SDKs**: steps built from generated row types (spec 0038)
- **Grouping a transaction's events**: consumers telling which `db.row.*` events were one transaction (spec 0038)
- **SQL from the CLI and MCP**: `orvano db sql` and an MCP tool on the console's SQL login (spec 0039)
- **`EXPLAIN` in the SQL console**: query plans in the console (spec 0039)
- **Saved queries and history**: in the SQL console (spec 0039)
- **Export results as CSV**: from the SQL console (spec 0039)
