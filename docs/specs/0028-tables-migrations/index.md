# 0028. Tables and migrations: typed operations planned into stored, previewable migrations that run as the project's owner role

**Date**: 2026-12-08
**Status**: Accepted

> Amended 2026-12-08 by [spec 0030](../0030-permission-engine-rls/index.md): *Operations* adds `set_rules` (`table`, `rules` with `read`, `create`, `update`, `delete`; a list left out keeps its value, `[]` empties it; errors `table_not_found`, `needs_read`, `no_change`), *Warnings* adds the `exposes` kind and `breaking` covers lost principals, and each table in the *Schema document* carries `rules` (four lists, empty for a new table). Handed row 29 is done; the foreign key caveat (cascades and relation checks run as the table owner) is documented and handed on to feature 31.

> Amended 2026-12-08 by [spec 0031](../0031-cli-core/index.md): feature 36 builds `db migrate new|up|status` over `orvano/migrations/*.json`, matching a file to an applied migration by `description`. `orvano plan` and `orvano apply` (the diff of `orvano.json`) stay with feature 66.

> Amended 2026-12-08 by [spec 0034](../0034-schema-pages/index.md): handed row 34 is done. The console's Database pages plan, review and apply through these operations, send the plan's `confirm` names as typed, and show the history from `migration.list`.

> Amended 2026-12-08 by [spec 0032](../0032-rows-api/index.md): handed row 31 is done. The Rows API reads `db_meta.schemas` by version on every request, sets `owner_id`, and never writes `id`, `created_at` or `updated_at` from a request.

> Amended 2026-12-08 by [spec 0033](../0033-agent-tokens/index.md): an agent token may plan, read, list, discard and apply migrations (`.AllowsAgents`), but its apply of a `destructive` plan, or of a plan holding `set_rules` when the token lacks `admin`, answers `403` `agent.approval_required` and leaves the plan `planned` for a person to apply. `applied_by` then names the agent token.

> Amended 2026-12-09 by [spec 0037](../0037-table-editor/index.md): `schema.stats` (`GET /v1/db/schema/stats`, viewer, `.AllowsAgents(database.read)`) sits beside `schema.get` and answers every table's estimated row count from Postgres statistics, read on the app login from the catalog like `schema.get`.

> Amended 2026-12-09 by [spec 0036](../0036-typed-models-sdk-queries/index.md): handed row 37 is done: `GET /v1/db/types?lang=ts|dart` (`schema.types`) generates row types from the schema document behind `schema.get`.

> Amended 2026-12-09 by [spec 0039](../0039-read-only-sql-console/index.md): `MigrationApplier` calls `ProjectSqlLogin.EnsureTablesAsync` at the end of every apply transaction (the SQL login's `SELECT` grant and read policy on each table), and `sql` joins the reserved table names. Handed row 35 is done.

> Amended 2026-12-12 by [spec 0061](../0061-approval-queue/index.md): the apply request adds an optional `reason` (1 to 500 characters, checked first for any caller), and the migration body adds `pending_approval` (`id`, `status`, `expires_at`), set only in an apply's answer that waits. `confirm` is now checked before an agent waits, so an agent's wrong `confirm` on a drop answers `422` `db.confirmation_required` as a person's would. An agent's apply of a destructive plan, or of a `set_rules` plan without `admin`, answers `200` with the plan still `planned` and `pending_approval` instead of `403` `agent.approval_required`; a person approving it runs the plan through `MigrationApplier` as that person. `migration.applied` and `db_meta.migrations` gain an optional `approval_id`. `migration.apply` drops `agent.approval_required` from its errors and adds `approval.limit_reached`.

> Amended 2026-12-14 by [spec 0075](../0075-config-as-code/index.md): `orvano plan` and `orvano apply` do not diff `orvano.json` against `schema.get`: tables are the migration history in `orvano/migrations/`, and plan and apply run those files as `db migrate up` does. `orvano db pull` writes the applied history the files lack into files, keeping each migration's description. Handoff row 36's rest is done that way.

> Amended 2026-12-31, and 2027-01-01 for the number: a `json` default with a number of more than 1,000 digits, its exponent written out, or one of more than 40,000 characters, four times its limit, with every number written out (`too_large`) (SR-38; a default stored before stays), and any default with half a surrogate pair in a `\u` escape are refused at the plan with `invalid_value`, not at the apply.

## Summary

This spec adds the Database module and its first job: real Postgres tables in each project's own schema, changed only through migrations. You describe a change as a short list of typed operations (create a table, add a column, add an index, drop a column and so on); Orvano checks it against the project's current schema, writes the SQL itself, and stores it as a planned migration with a preview, warnings and the names you must confirm before anything is dropped. Applying the plan runs that SQL in one transaction as the project's `owner` role, so it either all happens or none of it does. Every table gets `id`, `created_at`, `updated_at` and `owner_id` automatically, and row level security (the database filtering rows per caller) on with no rules yet, so the permission engine (feature 29) and the Rows API (feature 31) build straight on top.

## Requirements

**User stories**:
- As a developer on a project, I want to describe a schema change as a few typed operations and see the exact SQL and any danger before it runs, so that I never break my data by surprise.
- As a developer, I want a drop to need me to name what I am dropping, so that a careless click or a confused agent cannot delete a table.
- As a developer, I want each table to come with an `id`, timestamps and an owner column, so that I only describe my own fields.
- As an agent (through the CLI in feature 36 and MCP in feature 39), I want to plan, read the plan by its ID, and apply it, with errors that tell me exactly which operation and field is wrong, so that I can fix my own mistakes.
- As a contributor building the Rows API, the permission engine and the console schema pages, I want one schema document with a version number and one migration history, so that I read the schema from one place and know when it changed.
- As a self hoster, I want schema changes to run only as the project's own role with SQL Orvano wrote, so that no change can reach another project.

**Acceptance criteria**:
- **AC-1**: `POST /v1/db/migrations` with a valid list of operations answers `201` with a migration in status `planned`: a `mig_` ID, the normalized `operations`, the `sql` statements in run order, `warnings`, `confirm` (the names a drop needs), `destructive`, `stale` (false), `base_version` (the schema version it was planned against), `expires_at` (`Database:Migrations:PlanLifetime` after creation, default 24 hours) and `planned_by`. Nothing in the project's schema changes, and no `db_meta.schemas` row is written. One `migration.planned` event and its audit row are written in the same transaction.
- **AC-2**: `POST /v1/db/migrations/{migration_id}/apply` on that plan answers `200` with the migration in status `applied`, `version` set to `base_version + 1`, `applied_at` and `applied_by`. A table it created exists in the schema `prj_<s>`, owned by `prj_<s>_owner`, with `id uuid` primary key defaulting to a time ordered UUIDv7, `created_at` and `updated_at` (`timestamptz`, required, defaulting to the transaction time), `owner_id uuid` (nullable), then the added columns in the order added. An `UPDATE` of a row sets its `updated_at` to the new transaction's time. The schema version becomes `base_version + 1`, and one `migration.applied` event and its audit row are written in the apply's transaction.
- **AC-3**: Every table has row level security enabled (not forced) and no policies. `prj_<s>_api` holds `SELECT, INSERT, UPDATE, DELETE` on it and, with no policies, reads no rows and can insert none; it can still evaluate the `id` default (`orvano_uuid_v7()`). `prj_<s>_owner` reads and writes every row. `prj_<s>_api` still cannot create a table.
- **AC-4**: The nine column types work and map to: `text` → `text`, `integer` → `bigint`, `decimal` → `numeric`, `boolean` → `boolean`, `datetime` → `timestamptz`, `json` → `jsonb`, `enum` → `text` with a check constraint listing the values, `file` → `uuid` with no foreign key (wired to Storage in M4), `relation` → `uuid` with a foreign key to the target table's `id`. A value of each type written and read back as the owner role comes back equal; an enum column refuses a value outside its list; a `required` column refuses `NULL`.
- **AC-5**: Defaults work per type: a text, integer (a JSON integer token), decimal, boolean, enum (one of its `values`) or JSON literal, and for `datetime` either an ISO 8601 time with an offset or `"now"`. A text or JSON default holding quotes, backslashes, `$$`, `;` and non ASCII letters is stored and read back exactly. A JSON default holding `\u0000` is refused. `file` and `relation` columns take no default.
- **AC-6**: Single, composite and unique indexes work: `create_index` with one or more columns (up to 8), `unique: true` on `create_index` or on `add_column`, and `drop_index` by name. Names are generated (`<table>_<columns>_idx`, `_key` when unique, shortened with a hash past 63 characters), and a name that would collide with any table, index or constraint in the schema is refused at plan with `name_conflict`. A unique index refuses a duplicate. Every relation column and `owner_id` get an index of their own automatically, marked `system`, which cannot be dropped alone (a relation column that is also `unique` keeps both).
- **AC-7**: One to many relations work: a relation column names a target table in `references` (an existing one, one created earlier in the same migration, or its own table) and an `on_delete` of `restrict` (default), `cascade` or `set_null`. Deleting a referenced row then refuses, cascades or clears as chosen. `set_null` on a required column is refused. Dropping a table that another table's relation column still points at, at that operation's position, is refused (`referenced`); the referencing column or table must be dropped earlier in the same migration.
- **AC-8**: The remaining operations work: `add_column`, `rename_table` (other tables' `references` follow it), `rename_column`, `alter_column` (change `required`, set or drop the `default`, an enum's `values` or a relation's `on_delete`) and `drop_column`. A rename also renames the generated primary key, indexes and constraints it touches, so a later table or column can reuse the old name. A dropped column takes every index that holds it, and the warning names them.
- **AC-9**: A plan lists `warnings`, each with the operation's position, a `kind` (`destructive`, `breaking`, `may_fail` or `locks`), the `target` and a message. `drop_table` and `drop_column` are `destructive`: the plan sets `destructive: true` and lists each dropped name in `confirm` (`posts`, `posts.title`). Applying without a `confirm` list that matches it exactly (order free, no extras, none missing) answers `422` `db.confirmation_required`, the hint lists the names to send, and nothing runs.
- **AC-10**: A request whose shape is wrong (a name that breaks `^[a-z][a-z0-9_]{0,62}$`, a reserved name, an unknown operation type or column type, a field the operation does not take, a default that does not parse as its type, a duplicate in a list, a missing field) answers `400` `request.validation_failed` with every failure in `errors` at once (up to 100). A well formed list that does not fit the current schema (a table, column or index that exists or does not, a relation target missing, a referenced table dropped, a name conflict, a limit passed) answers `422` `db.migration_invalid` with every failure in `errors` (up to 100), each naming the field (`operations[2].column`) and a code from *Operations*. Nothing is stored.
- **AC-11**: Applying a plan whose `base_version` is no longer the schema's version, or whose statements the planner no longer produces from the locked schema, answers `409` `db.plan_stale` and runs nothing. Two applies racing on plans of the same base: exactly one succeeds and the other gets `db.plan_stale` or `409` `db.apply_in_progress` (with `Retry-After`). Applying an applied migration answers `409` `db.migration_not_planned`; an expired one `409` `db.migration_expired`; one discarded or trimmed meanwhile `404` `db.migration_not_found`. `DELETE /v1/db/migrations/{migration_id}` discards a planned or expired migration (`204`, one `migration.discarded` event and audit row) and answers `409` `db.migration_not_planned` for an applied one.
- **AC-12**: When a statement fails during apply (a unique index over duplicates, `required` on a column holding nulls, an enum change that removes a value in use, a lock or statement timeout, the whole apply passing `Database:Migrations:ApplyTimeout`), the answer is `422` `db.migration_failed` with one entry in `errors`: `field` names the statement (`sql[3]`, its position in `sql`), `code` is the SQLSTATE and `detail` is Postgres's message (a problem carries no extension fields, spec 0006). The whole transaction rolls back: the schema, its version and the migration's status are unchanged, and no event is written. The plan can be applied again or discarded. Any other failure (a lost connection, a failure while recording the result) also rolls back and answers as spec 0006 maps it.
- **AC-13**: `Orvano-Dry-Run: true` on the plan answers spec 0006's dry run envelope (`200`, with `status: 201` and the plan it would store as `result`) and stores nothing. On apply it runs every statement for real (taking the same locks) and rolls back, answering the envelope with the migration as it would look applied as `result` and each statement recorded in the dry run's `effects.sql`, or the same `db.migration_failed` problem a real apply would give. Neither writes an event. `Idempotency-Key` replays the saved answer on all three changes; a migration's rendered SQL is capped at 200,000 characters so its answer fits the stored response limit.
- **AC-14**: `GET /v1/db/schema` answers the project's schema document: `version` (0 before any migration), `updated_at` (`null` at version 0), and every table (by name) with its columns (system columns first, marked `system`) and indexes. `GET /v1/db/tables/{table}` answers one table, or `404` `db.table_not_found` (also for a name that breaks the name rule). `GET /v1/db/migrations` lists migrations newest first, paged as spec 0006 pages, with an optional `status` filter (`planned` means planned and not expired, `applied`, `expired`); `GET /v1/db/migrations/{migration_id}` answers one or `404` `db.migration_not_found`. A planned migration past `expires_at` reads as `expired`; a planned one whose `base_version` differs from the current version reads `stale: true`.
- **AC-15**: All seven operations are tagged `management`, carry `.RequiresProject()` and one role mark: reads `viewer`, changes (plan, apply, discard) `developer`. A viewer sending a change gets `403` `auth.role_required`; an API key or a user token gets `403` `auth.forbidden`. A migration ID from another project answers `404` `db.migration_not_found`.
- **AC-16**: Every SQL statement a migration runs is written by Orvano from validated input: every object is schema qualified (`"prj_<s>"."posts"`), identifiers pass the name rule and are double quoted, literals are rendered by type from the parsed value (numbers and booleans reformatted, text and JSON in single quotes with quotes doubled and cast, under `standard_conforming_strings = on`), and nothing from the request is pasted in otherwise. The SQL that runs is the SQL the planner writes at apply time from the locked schema, never text read back from `db_meta`. DDL runs only through `ITenantDatabase.BeginAsync(project, TenantAccess.Bypass, ...)`, under `prj_<s>_owner`, and only from `MigrationApplier` (an architecture test pins it); the app login runs only the `db_meta` writes, through `RunAsPlatformAsync`.
- **AC-17**: Plan, apply and discard call `IProjectDirectory.HoldAsync` in their transaction first, so a project delete waits for them; on a project already gone they answer `404` `project.not_found` (apply also maps a project whose roles are gone to it). When `project.deleted` arrives, the consumer `db_projects` queues `db.forget_project`, which deletes the project's `db_meta` rows (the schema itself is dropped by the Projects module).
- **AC-18**: The daily job `db.migrations.trim` deletes planned migrations whose `expires_at` passed more than 7 days ago, for every project `IProjectDirectory.ListAsync` gives, in batches, writing no event (a named exception to the outbox rule). Applied migrations are kept for ever.
- **AC-19**: Limits hold: 500 tables per project, 100 columns per table besides the four system ones, 32 indexes per table, 500 operations per migration, 100 values per enum, 200,000 characters of rendered SQL per migration, and a `description` of at most 200 characters. At most 100 open migrations (planned, not expired, not stale) per project: the 101st plan answers `409` `db.limit_reached` (counted before the insert, so two plans at once may pass it by one; best effort).
- **AC-20**: `contract/` gains the seven operations, the three events and the new error codes; `contract export --check` passes and each operation has a contract case; the SDKs are regenerated (`generate --check` passes; the private `@orvano/management` package gains the `migration`, `schema` and `table` services (the generator groups by operation ID), the public SDKs gain nothing). The docs site gains `/docs/database/tables-and-migrations/` with one compiled TypeScript sample that plans and applies a migration. The meter `Orvano.Database` counts plans, applies and their outcomes.

## Decision

**Chosen option**: Option 1: a stored migration plan built from typed operations, with Orvano writing all SQL, run as the project's `owner` role in one tenant transaction, and the project's schema kept as one versioned JSON document in `db_meta`.

A new module, `Orvano.Modules.Database`, owns the `db_meta` schema (the schema document and the migration history), a planner that turns operations into SQL against the current document, and an applier that plans again on the locked document, checks it matches what was reviewed, runs it under the project's `owner` role and records the result through `RunAsPlatformAsync` in the same transaction.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`)

Calls made here (engineer's picks first, then the rest, each with its runner up):
- **Typed operations only** (engineer's pick): Orvano writes every statement, so the plan always knows what is destructive, and the raw SQL rule of spec 0005 is never touched. The raw SQL wall (a login per project) moves to feature 35, the first feature that runs SQL Orvano did not write. Runner up: raw SQL migrations too, which need that wall now and cannot be reliably checked for drops.
- **Stored plan with an ID** (engineer's pick): `plan_migration` and `apply_migration` (MCP), `orvano plan` and `orvano apply` (CLI) and the agent approval queue all hand a plan ID around. Runner up: a stateless plan that apply resends.
- **`owner_id` on every table** (engineer's pick), nullable, with a partial index where it is set. Runner up: opt in per table.
- **No console page** (engineer's pick): features 33 and 34 build the table editor and the schema and migration pages. Runner up: a read only page they would replace.
- **The schema as one JSON document per project** (`db_meta.schemas`, with an integer `version`), changed only by an apply in the same transaction as the DDL. It keeps what Postgres cannot say (that a `text` column is an enum, that a `uuid` is a file or a relation) and gives the Rows API and typed clients one version to cache on. Runner up: read `pg_catalog` on each request, which never drifts but loses the Orvano types and costs a catalog read per call.
- **Flat operations**: one operation object with a `type` and the fields that type takes; a column is created by `create_table` then one `add_column` per column. The SDK generator accepts no polymorphic body (`oneOf` with a discriminator), and a flat shape reads the same in every language. Runner up: a nested `columns` list inside `create_table`, which forces two shapes for one field name.
- **Staleness by version and by statements**: a plan records `base_version`; apply locks the document, refuses any other version, plans again and refuses when the statements differ from the stored ones (a server upgrade between plan and apply), then runs the fresh statements. Runner up: run the stored text, which would run SQL read back from a table on the app login and could disagree with the document it writes.
- **Plan is pure**: planning reads only the document, never the tenant data, so it cannot lock a table. Whether the data allows a change (duplicates under a new unique index) is a `may_fail` warning, and `Orvano-Dry-Run` on apply is the full trial. Runner up: probe the data at plan time, which locks and slows planning on big tables.
- **Only drops are destructive**: `drop_table` and `drop_column` lose data and need `confirm`. Renames and removed enum values are `breaking`; a change that the data may refuse is `may_fail`; any change to a table that existed before the migration is `locks`, once per table. Runner up: confirm every breaking change too, which trains people to confirm without reading.
- **Confirmation by name** (`["posts", "posts.title"]`), so the caller must state what goes; feature 34's "type the name" maps straight onto it. Runner up: a `confirm_destructive: true` flag, which an agent sends without thinking.
- **Integers are `bigint`**; **decimals are plain `numeric`** (exact, no precision setting in v1); **enums are `text` with a check constraint** (a Postgres enum type cannot drop a value); **files are `uuid`** like every ID Orvano stores. Runner up for enums: a native enum type, which is smaller but cannot shrink.
- **UUIDv7 in SQL**: Postgres 17 has no `uuidv7()`, so the first `create_table` of a project creates `orvano_uuid_v7()` in its schema, and `orvano_set_updated_at()` for the trigger (bodies under *Data model*). Runner up: only the Rows API sets `id`, which leaves rows inserted any other way without one.
- **No column type changes in v1**: a type change can lose data in ways no plan can predict; drop and add instead. Recorded as a Deferred item.
- **Plan lifetime** 24 hours by default (`Database:Migrations:PlanLifetime`, 5 minutes to 7 days); expired plans are trimmed 7 days after they expire. Runner up: plans that never expire, which pile up as agents retry.
- **Statements run plainly inside the transaction** (no `CREATE INDEX CONCURRENTLY`, which cannot run in one), under the bypass timeouts of spec 0005 (60 seconds per statement, lock 5 seconds) and a whole apply bound, `Database:Migrations:ApplyTimeout` (default 2 minutes, enforced by cancelling the running statement), so a migration is all or nothing and cannot hold locks for long. Runner up: concurrent index builds, which survive big tables but leave invalid indexes behind on failure.
- **Errors in two layers**: shape errors use the shared `request.validation_failed`; errors against the current schema use `db.migration_invalid` with the same `errors` entry shape, so an agent fixes both the same way. Runner up: one code per failure (`db.table_exists` and so on), which stops at the first failure.
- **Raw Npgsql for `db_meta`**, as the Email module does, because the apply's writes ride inside a tenant transaction's `RunAsPlatformAsync`; the `DbContext` exists only for the baseline migration and grants. Runner up: EF Core for reads, which would need a second connection.
- **Table wide grants to the `api` role** (not column grants): the Rows API is the only writer that obeys rules and it never writes the system columns; column grants would need a grant per added column. Handed to features 29 and 31 with the cascade caveat under *Handed to later specs*. Runner up: column level `INSERT`/`UPDATE` grants that leave `id`, `created_at` and `updated_at` out.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Config as code | Database changes are typed migration operations, planned and applied through the API; `orvano/migrations/` holds them as operation lists with their SQL preview beside, not hand written SQL (spec 0028) |
| `docs/design/spec.md`, Database | Add: every table also has `owner_id`; integers are 64 bit; enums are text with a check; no column type changes in v1; a plan has an ID, expires, and goes stale when the schema moves (spec 0028) |
| Spec 0005, handed row 30, the line "Feature 30 must build the raw SQL wall before any typed SQL runs" and the Follow-up "Feature 30 must design the raw SQL wall ... Do not accept that spec without it" | Amended: feature 30 runs only SQL Orvano writes from validated input (AC-16 here), so the raw SQL rule holds with no new login; the wall moves to feature 35, which must design it before any caller SQL runs. The Follow-up line is reworded to name feature 35. Per table grants with row level security on, and the UUIDv7 default (`orvano_uuid_v7()` in each project schema), are done |
| Spec 0005, prefix registry | Adds `mig` (`MigrationId`, kind "migration", "a migration", owner Database) |
| Spec 0012, `project.deleted` | The Database module joins the modules that forget a project (`db_projects`, `db.forget_project`) |
| Root `AGENTS.md`, outbox exceptions | Spec 0028 adds the trim of expired migration plans (`db.migrations.trim`). For `/sync` |
| `docs/scope/database.md` | Row 30 links this spec; Deferred gains "Column type changes" and "Concurrent index builds"; row 35 gains the raw SQL wall |
| `docs/scope/platform.md`, row 29 | Builds on `db_meta.schemas` and the per table RLS of this spec; table rules become a migration operation there |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Database/` | New module: `DatabaseModule` (`AddDatabaseModule`, `MapDatabaseEndpoints`), `DatabaseOptions`, `DatabaseErrors`, `DatabaseMetrics` (`Orvano.Database`) |
| `.../Schema/` | `SchemaDocument`, `TableModel`, `ColumnModel`, `IndexModel` (the document and its JSON), `SchemaStore` (read under the wall, lock and write the row), `SchemaEndpoints` (`schema.get`, `table.get`) |
| `.../Changes/` (not `Migrations/`, which `.editorconfig` treats as generated code) | `MigrationOperation` (the flat request type), `OperationValidator` (shape), `MigrationPlanner` (operations plus document gives statements, warnings, `confirm`, touched tables and the new document), `SqlText` (quoting, literal rendering, generated names), `MigrationStore`, `MigrationApplier`, the four endpoints, bodies |
| `.../Cleanup/` | `DbProjectsConsumer` (`db_projects`), `ForgetProjectJob` (`db.forget_project`), `TrimMigrationsJob` (`db.migrations.trim`) |
| `.../Persistence/` | `DbMetaDbContext` (schema `db_meta`), `InitialDbMeta` (new baseline with the project walls), `DbMetaSql` (`UseProjectAsync`, parameter helpers) |
| `server/src/Orvano.Wire/Ids/MigrationId.cs`, `Wire/Events/DatabaseEvents.cs` | The `mig` ID; the three event payloads |
| `server/src/Orvano.Host/Program.cs`, `Orvano.Host.csproj`, `Orvano.slnx` | Wire the module after Email |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | `Orvano.Database` in `OrvanoMeters` |
| `server/tests/Orvano.UnitTests/DatabaseUnitTests.cs`, `Orvano.IntegrationTests/Db*Tests.cs` (`DbThreadTests`, `DbOperationTests`, `DbSafetyTests`, `DbAccessTests`) with `Support/DbTestSupport.cs`, `Orvano.ArchitectureTests/DdlAllowListTests.cs` | Planner, SQL text, default and shape tests; the integration classes below; `ContractCases` rows; the test that only `Changes/MigrationApplier.cs` names `TenantAccess.Bypass` among the modules |
| `contract/`, `sdks/` | Regenerated |
| `website/src/content/docs/docs/database/tables-and-migrations.mdx`, `website/samples/typescript/plan-and-apply-migration.ts`, `website/astro.config.mjs`, `website/tests/docs.spec.ts` | The docs page in a new "Database" sidebar group, its sample, the sidebar test |

### Data model

**`db_meta.schemas`** (project wall):

| Column | Type | Notes |
|---|---|---|
| `project_id` | `uuid` | Primary key; no foreign key across schemas |
| `version` | `integer` not null | 0 when made, plus 1 per applied migration |
| `document` | `json` not null | The tables, as in *Schema document* below |
| `updated_at` | `timestamptz` not null | The last apply |

A project has no row until its first apply; reads treat a missing row as version 0 with no tables and `updated_at` `null`. The apply inserts it (`ON CONFLICT DO NOTHING`) before locking it.

**`db_meta.migrations`** (project wall):

| Column | Type | Notes |
|---|---|---|
| `id` | `uuid` | `mig_` on the wire |
| `project_id` | `uuid` not null | Index `(project_id, created_at DESC, id DESC)` for the history |
| `status` | `text` not null | `planned` or `applied` (check). `expired` is never stored; it is a planned row past `expires_at` |
| `description` | `text` null | 1 to 200 characters, from the request |
| `operations` | `json` not null | The normalized operations, kept as the exact text written: `jsonb` would reorder keys and rewrite numbers in a JSON default, so apply would plan different SQL |
| `statements` | `text[]` not null | The SQL, in run order, shown as `sql`; never executed from here |
| `warnings` | `json` not null | The warning list |
| `confirm` | `text[]` not null | Names a drop needs; empty when none. `destructive` is `cardinality(confirm) > 0` |
| `tables` | `text[]` not null | The table names the operations touch (old and new names of a rename), sorted |
| `base_version` | `integer` not null | The schema version it was planned on |
| `version` | `integer` null | Set on apply (`base_version + 1`) |
| `planned_by_type`, `planned_by_id`, `planned_by_name` | `text`, `uuid` null, `text` null | The actor that planned it, as the audit row records it |
| `applied_by_type`, `applied_by_id`, `applied_by_name` | same, null | Set on apply |
| `created_at`, `expires_at`, `updated_at` | `timestamptz` not null | `expires_at` = `created_at` + plan lifetime |
| `applied_at` | `timestamptz` null | Set on apply |

Checks: `status = 'applied'` exactly when `version`, `applied_at` and `applied_by_type` are set; `version` is null or `base_version + 1`. A partial index on `(project_id) WHERE status = 'planned'` serves the open plan count, and one on `(expires_at) WHERE status = 'planned'` the trim.

**Relationships**: none across tables (both keyed by project). Nothing references them.

**Inside each project schema** (made by migrations, owned by `prj_<s>_owner`; every name below schema qualified as `"prj_<s>".`):

```sql
CREATE OR REPLACE FUNCTION "prj_<s>"."orvano_uuid_v7"() RETURNS uuid
LANGUAGE sql VOLATILE PARALLEL SAFE SET search_path = pg_catalog, pg_temp AS $$
  SELECT encode(
    set_bit(set_bit(
      overlay(uuid_send(gen_random_uuid())
              placing substring(int8send((extract(epoch FROM clock_timestamp()) * 1000)::bigint) FROM 3)
              FROM 1 FOR 6),
      52, 1), 53, 1),
    'hex')::uuid
$$;

CREATE OR REPLACE FUNCTION "prj_<s>"."orvano_set_updated_at"() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  NEW.updated_at := now();
  RETURN NEW;
END
$$;
```

- Both are `SECURITY INVOKER` and keep the default `EXECUTE` to `PUBLIC`, so `prj_<s>_api` (which has `USAGE` on the schema) can run them through the default and the trigger. IDs are time ordered by millisecond and random within one millisecond (not strictly monotonic).
- `CREATE TABLE "prj_<s>"."posts" ("id" uuid NOT NULL DEFAULT "prj_<s>"."orvano_uuid_v7"(), "created_at" timestamptz NOT NULL DEFAULT now(), "updated_at" timestamptz NOT NULL DEFAULT now(), "owner_id" uuid, CONSTRAINT "posts_pkey" PRIMARY KEY ("id"))`, then `CREATE TRIGGER "orvano_updated_at" BEFORE UPDATE ON ... FOR EACH ROW EXECUTE FUNCTION "prj_<s>"."orvano_set_updated_at"()`, `CREATE INDEX "posts_owner_id_idx" ON ... ("owner_id") WHERE "owner_id" IS NOT NULL`, `ALTER TABLE ... ENABLE ROW LEVEL SECURITY`, `GRANT SELECT, INSERT, UPDATE, DELETE ON ... TO "prj_<s>_api"`.
- The functions are emitted (with `CREATE OR REPLACE`) by every migration that holds a `create_table`.

### Schema document

Stored in `db_meta.schemas.document` and answered by `GET /v1/db/schema` (with `version` and `updated_at` beside `tables`):

```json
{
  "tables": [
    {
      "name": "posts",
      "columns": [
        { "name": "id", "type": "uuid", "required": true, "default": null, "values": null, "references": null, "on_delete": null, "system": true },
        { "name": "created_at", "type": "datetime", "required": true, "default": "now", "values": null, "references": null, "on_delete": null, "system": true },
        { "name": "updated_at", "type": "datetime", "required": true, "default": "now", "values": null, "references": null, "on_delete": null, "system": true },
        { "name": "owner_id", "type": "uuid", "required": false, "default": null, "values": null, "references": null, "on_delete": null, "system": true },
        { "name": "status", "type": "enum", "required": true, "default": "draft", "values": ["draft", "published"], "references": null, "on_delete": null, "system": false },
        { "name": "author_id", "type": "relation", "required": false, "default": null, "values": null, "references": "authors", "on_delete": "set_null", "system": false }
      ],
      "indexes": [
        { "name": "posts_author_id_idx", "columns": ["author_id"], "unique": false, "system": true },
        { "name": "posts_owner_id_idx", "columns": ["owner_id"], "unique": false, "system": true }
      ]
    }
  ]
}
```

- Tables are sorted by name; columns keep their order (system first); indexes by name.
- `uuid` appears only on system columns; an operation that asks for it is refused.
- A default is stored as JSON of the column's type: a string for `text`, `enum`, `decimal` (its canonical digits) and `datetime` (UTC ISO 8601 with six fraction digits, or `"now"`), a number for `integer`, a boolean, or the JSON value for `json`. `null` means no default; a `json` column cannot default to JSON `null`.

### Operations

A migration body is `{ "description": "add posts", "operations": [ ... ] }`, 1 to 500 operations. Each operation is one flat object: `type` plus the fields its type takes; any other field set (not `null`) is a shape error `invalid` naming it.

| `type` | Fields | SQL (every object schema qualified and quoted) |
|---|---|---|
| `create_table` | `table` | Functions, `CREATE TABLE` with the system columns, trigger, owner index, RLS, grant |
| `rename_table` | `table`, `new_name` | `ALTER TABLE RENAME TO`, then rename its `_pkey`, generated indexes and constraints |
| `drop_table` | `table` | `DROP TABLE` (no `CASCADE`) |
| `add_column` | `table`, `column`, `column_type`, `required` (default false), `default`, `values` (enum), `references` and `on_delete` (relation), `unique` (default false) | `ALTER TABLE ADD COLUMN` (with `NOT NULL` and `DEFAULT`), then the enum check, the foreign key, the relation index, the unique index |
| `rename_column` | `table`, `column`, `new_name` | `ALTER TABLE RENAME COLUMN`, then rename the generated names that hold it |
| `alter_column` | `table`, `column`, at least one of `required`, `default`, `drop_default: true`, `values` (enum), `on_delete` (relation) | In this order: drop the old check or foreign key, `SET`/`DROP DEFAULT`, `SET`/`DROP NOT NULL`, add the new check or foreign key |
| `drop_column` | `table`, `column` | `ALTER TABLE DROP COLUMN` (its indexes go with it) |
| `create_index` | `table`, `columns` (1 to 8), `unique` (default false) | `CREATE [UNIQUE] INDEX` |
| `drop_index` | `table`, `index` (name) | `DROP INDEX` |

`values` are 1 to 100 distinct strings matching `^[A-Za-z0-9_][A-Za-z0-9_ .-]{0,62}$`. `on_delete` is `restrict` (the default on `add_column`), `cascade` or `set_null`. In `alter_column`, a field left `null` is unchanged; `default` and `drop_default` together are a shape error.

Operations are checked and applied in order against a working copy of the document, so a later operation sees an earlier one (create `authors`, add its columns, then create `posts` pointing at it). A table created in the same migration is "new". `db.migration_invalid` entry codes:
- `table_exists`, `table_not_found`, `column_exists`, `column_not_found`, `index_exists` (same columns and uniqueness), `index_not_found`.
- `system_column`: a system column cannot be altered, renamed or dropped; `system_index`: a system index cannot be dropped alone.
- `relation_target_not_found`; `referenced`: at this operation's position, a dropped table is still pointed at by a column of another table.
- `name_conflict`: a table, index, primary key or constraint name (generated or renamed) that already names another object in the schema (tables and indexes share one namespace; constraint names are checked per table).
- `required_set_null`: `on_delete: set_null` on a required column (on add, or when `alter_column` makes a `set_null` relation required).
- `default_not_in_values`: an enum default that is not in `values` (after the operation).
- `not_indexable`: a `json` column in an index.
- `limit_reached`: tables, columns, indexes, enum values or rendered SQL over the limits of AC-19.
- `no_change`: an `alter_column` that changes nothing.
- `invalid`: an `alter_column` field that does not fit the column's type (`values` on a text column, `on_delete` on a non relation).

Shape rules (each a `request.validation_failed` entry with spec 0006's codes plus `reserved_name` and `duplicate`; field paths like `operations[2].default` and `operations[4].values[1]`): names match `^[a-z][a-z0-9_]{0,62}$` (`invalid_format`); table names are not `tables`, `migrations`, `schema`, `transactions`, `types` (the `/v1/db/...` routes of this and later features) and start with neither `orvano_` nor `pg_`; column names are not `id`, `created_at`, `updated_at`, `owner_id` and start with neither `orvano_` nor `pg_` (`reserved_name`); `type`, `column_type` and `on_delete` from their lists (`invalid_value`); duplicate index columns or enum values (`duplicate`); a default that parses as its type (`invalid_value`): an integer is a JSON integer token within 64 bits, a decimal a string matching `^-?[0-9]{1,1000}(\.[0-9]{1,1000})?$`, a datetime `"now"` or an ISO 8601 string with an offset, text at most 1,000 characters with no control character other than tab and newline (`too_long`), JSON at most 10,000 characters serialized and with no `\u0000`; no default on `file` or `relation`; `description` 1 to 200 characters. A list of more than 500 operations is `too_long`. `alter_column`'s `default` is checked against the column's type at plan time, since only the schema knows that type: a mismatch is a `422` `db.migration_invalid` entry `invalid_value`, not a shape error.

### Warnings and confirmation

| Kind | When | Message (shape) |
|---|---|---|
| `destructive` | `drop_table`, `drop_column` | "Drops posts.title, every value in it, and the indexes posts_title_key." Target goes into `confirm` |
| `breaking` | `rename_table`, `rename_column`, enum values removed | "Apps and queries that use posts.title break." |
| `may_fail` | On a table that is not new: `required: true` on an existing column, or a required column added with no default; a unique index; enum values removed; a foreign key added or changed | "Fails if posts holds a row with no title." |
| `locks` | Once per table that is not new and that any operation other than `drop_table` changes | "Blocks reads and writes on posts while the migration runs." |

`confirm` lists `<table>` for a dropped table and `<table>.<column>` for a dropped column (not for columns of a table dropped in the same migration), sorted. A drop of a table or column created earlier in the same migration holds no data, so it gets no `destructive` warning and no `confirm` entry.

### Generated names

`base` is `<table>_<column>[_<column>...]`; the name is `<base>_<suffix>` when that fits in 63 characters, else the first `63 - 10 - len(suffix)` characters of `base`, `_`, the first 8 hex characters of SHA-256 of `base`, `_`, the suffix. Suffixes: `idx` (index), `key` (unique index), `fkey` (foreign key), `enum` (enum check), `pkey` (primary key, base is the table). A rename recomputes every generated name that held the old name and emits `ALTER INDEX ... RENAME TO` or `ALTER TABLE ... RENAME CONSTRAINT` for each that changes, checking each new name for `name_conflict`.

### Flows

**Plan** (`POST /v1/db/migrations`):
1. The validation filter and `OperationValidator` check the shape (AC-10).
2. Open an app login transaction with the project wall; `HoldAsync` (false gives `project.not_found`); read `db_meta.schemas` (or version 0, empty); count open plans (planned, `expires_at > now`, `base_version` equal to the current version) and refuse the 101st with `db.limit_reached`.
3. `MigrationPlanner.Plan(document, operations)` gives statements, warnings, `confirm`, touched tables, or every `db.migration_invalid` entry.
4. Read the clock once; insert the row (`planned`), write `migration.planned` and its audit row; commit through `ChangeCommitter`. In a dry run, build the answer before the commit point; `effects.sql` stays empty.

**Apply** (`POST /v1/db/migrations/{migration_id}/apply`, body `{ "confirm": [...] }`, `confirm` optional when the plan's is empty):
1. Read the migration under the wall: missing `db.migration_not_found`; `applied` `db.migration_not_planned`; past `expires_at` `db.migration_expired`.
2. Compare `confirm` as sets: any difference answers `db.confirmation_required`.
3. `ITenantDatabase.BeginAsync(project, TenantAccess.Bypass, null)`; `ProjectNotProvisionedException` answers `project.not_found`.
4. `RunAsPlatformAsync`: `HoldAsync` (false gives `project.not_found`); insert the schema row if missing; `SELECT version, document ... FOR UPDATE`; `SELECT status, expires_at ... FROM db_meta.migrations WHERE id = $1 FOR UPDATE`. No row gives `db.migration_not_found`; `applied` `db.migration_not_planned`; expired `db.migration_expired`; a version other than `base_version` `db.plan_stale`. A lock timeout (`55P03`) or deadlock (`40P01`) in this step answers `409` `db.apply_in_progress` with `Retry-After: 5`.
5. Plan again on the locked document with the stored operations; statements that differ from the stored ones answer `db.plan_stale`.
6. `SELECT set_config('standard_conforming_strings', 'on', true)`, then each fresh statement in order, under a cancellation bound of `Database:Migrations:ApplyTimeout` for the whole loop; in a dry run each statement is also recorded with `IDryRunContext.RecordSql`. A `PostgresException` (or the bound cancelling one, reported as `57014`) rolls back and answers `db.migration_failed` (AC-12). (Amended 2026-12-31: Postgres's own statement timeout decides; the client waits 5 seconds longer, and a statement it gives up on then is reported as `57014` too.)
7. `RunAsPlatformAsync`: update the schema row (`version + 1`, new document, `updated_at`), the migration (`applied`, `version`, `applied_at`, `applied_by_*`, `updated_at`), write `migration.applied` and its audit row.
8. `TenantTransaction.CommitAsync` (it rolls back in a dry run).

**Discard** (`DELETE /v1/db/migrations/{migration_id}`): an app login transaction under the wall; `HoldAsync`; `SELECT ... FOR UPDATE`; missing `db.migration_not_found`; `applied` `db.migration_not_planned`; delete, write `migration.discarded` and its audit row, commit through `ChangeCommitter`.

**Forget** (`project.deleted`): `db_projects` queues `db.forget_project` with the project ID; the job deletes both tables' rows for it under the wall.

**Trim** (daily at 03:40 UTC, `db.migrations.trim`): for each project from `IProjectDirectory.ListAsync`, under its wall, delete planned rows with `expires_at < now - 7 days`, 1,000 at a time.

### State transitions

Migration: `planned` → `applied` (apply). `planned` → deleted (discard, or trim after expiry). `planned` past `expires_at` reads as `expired` and can only be discarded or trimmed. `planned` with a moved schema reads `stale: true` and can only fail apply with `db.plan_stale`, be discarded, or expire. `applied` is final.

### API surface

All under `/v1/db`, tagged `management`, `.RequiresProject()`, `Orvano-Csrf` on changes for a session, `Idempotency-Key` and `Orvano-Dry-Run` on changes.

| Name | Method and path | Role | Body or query | Success | Errors |
|---|---|---|---|---|---|
| `schema.get` | `GET /schema` | viewer | | `200` `{version, updated_at, tables}` | |
| `table.get` | `GET /tables/{table}` | viewer | | `200` one table | `404` `db.table_not_found` |
| `migration.list` | `GET /migrations` | viewer | `status?`, `limit`, `cursor` | `200` `Page<Migration>`, newest first | `400` `request.validation_failed` |
| `migration.get` | `GET /migrations/{migration_id}` | viewer | | `200` `Migration` | `404` `db.migration_not_found` |
| `migration.plan` | `POST /migrations` | developer | `{description?, operations}` | `201` `Migration` with `Location` | `400` `request.validation_failed`, `422` `db.migration_invalid`, `409` `db.limit_reached`, `404` `project.not_found` |
| `migration.apply` | `POST /migrations/{migration_id}/apply` | developer | `{confirm?}` (the object is required; `{}` when the plan drops nothing) | `200` `Migration` | `404` `db.migration_not_found`, `project.not_found`; `409` `db.migration_not_planned`, `db.migration_expired`, `db.plan_stale`, `db.apply_in_progress`; `422` `db.confirmation_required`, `db.migration_failed` |
| `migration.discard` | `DELETE /migrations/{migration_id}` | developer | | `204` | `404` `db.migration_not_found`, `project.not_found`; `409` `db.migration_not_planned` |

`Migration` body: `id`, `status` (`planned`, `applied`, `expired`), `stale`, `description`, `operations` (each with every field, `null` where unused), `sql`, `warnings` (`{operation, kind, target, message}`), `confirm`, `destructive`, `tables`, `base_version`, `version`, `planned_by` and `applied_by` (`{type, id, name}` as audit events show an actor, spec 0014), `created_at`, `expires_at`, `applied_at`. `migration.list` pages by `(created_at, id)` descending.

### Events

| Type | Payload | Audit `diff` |
|---|---|---|
| `migration.planned` | `migration_id`, `base_version`, `destructive`, `operation_count` | `AuditDiff.Of(null, {id, description, operation_count, destructive})` |
| `migration.applied` | `migration_id`, `version`, `tables` | `AuditDiff.Of({status: planned, version: base_version}, {status: applied, version})` |
| `migration.discarded` | `migration_id` | `AuditDiff.Of({id, status: planned}, null)` |

Audit `target_type` `migration`, `target_id` the `mig_` ID. No `resource` (two part types).

### Error codes

| Code | Status | Meaning |
|---|---|---|
| `db.migration_invalid` | 422 | The operations do not fit the current schema; `errors` lists each |
| `db.migration_not_found` | 404 | No such migration in this project |
| `db.migration_not_planned` | 409 | It was already applied |
| `db.migration_expired` | 409 | Its plan expired; plan again |
| `db.plan_stale` | 409 | The schema (or the planner) changed since it was planned; plan again |
| `db.apply_in_progress` | 409 | Another apply or a project delete holds the schema; retry after `Retry-After` |
| `db.confirmation_required` | 422 | `confirm` must list exactly the plan's `confirm` |
| `db.migration_failed` | 422 | A statement failed; nothing changed; the one `errors` entry (`sql[n]`, the SQLSTATE, the message) says which and why |
| `db.table_not_found` | 404 | No such table |
| `db.limit_reached` | 409 | 100 open plans already; apply or discard one |

Each with a hint and `docs_url` `/docs/database/tables-and-migrations/`.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Plan | Project | `ITenantContext.ProjectId` (from `Orvano-Project`, spec 0012) |
| Plan | `base_version`, current tables | `db_meta.schemas` row, version 0 and empty when missing |
| Plan | `sql`, `warnings`, `confirm`, `tables` | `MigrationPlanner` from the operations and the document |
| Plan | `expires_at` | Clock read once plus `Database:Migrations:PlanLifetime` |
| Plan, apply | `planned_by`, `applied_by` | `ITenantContext.Actor` |
| Apply | Role, timeouts | `TenantAccess.Bypass` (spec 0005: `prj_<s>_owner`, 60 seconds, lock 5 seconds) plus `Database:Migrations:ApplyTimeout` |
| Apply | Statements that run, new document | The planner run on the locked document with the stored operations (refused as stale when the statements differ from the stored ones) |
| Apply | New `version` | Locked `db_meta.schemas.version` plus 1 |
| Apply failure | `errors[0].field` (`sql[n]`), `errors[0].code`, `errors[0].detail` | The index of the running statement; `PostgresException.SqlState` and `MessageText` (never `Detail`) |
| Read | `status` | Stored `status`, or `expired` when `planned` and `expires_at <= now` |
| Read | `stale` | `planned` and `base_version` differs from the current `db_meta.schemas.version` (0 when no row) |
| Read | `destructive` | `cardinality(confirm) > 0` |
| Read | `updated_at` of the schema | The row's `updated_at`, `null` at version 0 |
| Event | `tables` | The stored `tables` |

### Key invariants

- The schema of `prj_<s>` changes only through an applied migration, and every applied migration moves `version` by exactly one in the same transaction as its DDL.
- A migration applies only on the `version` it was planned on, only once, and only when the planner still produces the statements that were reviewed.
- No statement holds text from the request other than validated names and literals rendered by type, and no SQL text read from a table is ever executed.
- DDL runs only as `prj_<s>_owner` and only from `MigrationApplier`; the app login never runs it.
- Every table has the four system columns, row level security on, and the grant to `prj_<s>_api`.

### Security model

- People only: management surface (spec 0013 keeps schema changes away from keys), viewer reads, developer changes, project from the header.
- Tenant isolation: DDL under the project's `owner` role, which cannot reach another schema (spec 0005, AC-11 there). `db_meta` rows sit behind the project wall.
- No raw SQL from callers in this feature, so spec 0005's raw SQL rule holds by construction; feature 35 builds the per project login before running caller SQL.
- Drops need confirmation by name. The agent approval queue (MCP) adds human approval on top later.
- Defaults are data, not secrets; nothing here is redacted. The `db.migration_failed` detail is Postgres's `MessageText`, which can quote a constraint and column name, never row values.

### Configuration required

- `Database:Migrations:PlanLifetime`: how long a plan can be applied (default 24 hours, 5 minutes to 7 days).
- `Database:Migrations:ApplyTimeout`: the bound on one apply's statements together (default 2 minutes, 10 seconds to 10 minutes).

Both `ValidateOnStart`. No new secrets or environment variables in Compose.

### Observability

Meter `Orvano.Database`: `orvano.db.migrations` (counter, tag `outcome`: `planned`, `applied`, `failed`, `stale`, `discarded`, `trimmed`) and `orvano.db.migration.duration` (histogram, seconds, the apply's statements). Logs: one `Information` per apply (project, migration, version, statement count, duration) and one `Warning` per failed apply (project, migration, statement index, SQLSTATE); never the SQL text or defaults.

### Docs site

`/docs/database/tables-and-migrations/`: the system columns, the nine types and their defaults, indexes and relations, the operations, the plan, warnings and confirmation, apply and dry run (a dry run apply takes the same locks as a real one), staleness and expiry, and the error codes. One sample, `website/samples/typescript/plan-and-apply-migration.ts`, compiled in CI: from the console's origin it plans `authors` and `posts` (a relation, an enum, a unique index), prints the SQL and warnings, and applies with the plan's `confirm`.

### Critical test scenarios

- Happy path: plan `authors` and `posts`, apply, then as the owner role insert, update (updated_at moves), read; `GET /v1/db/schema` matches; events and audit rows present. Verifies **AC-1**, **AC-2**, **AC-14**
- Row security: as `prj_<s>_api`, select gives no rows, insert fails on the policy, and `SELECT orvano_uuid_v7()` works; the `api` role cannot create a table. Verifies **AC-3**
- Types and defaults: one column of each type with a default, round trip values, an enum refusal, a `required` refusal, the nasty text and JSON defaults, a `\u0000` JSON default refused. Verifies **AC-4**, **AC-5**, **AC-16**
- Indexes and relations: composite, unique (duplicate refused), generated long names, a name conflict, relation with each `on_delete`, self relation, drop of a referenced table refused and allowed when the reference is dropped first. Verifies **AC-6**, **AC-7**
- Every other operation, including renames that free the old names and move references. Verifies **AC-8**
- Drop without, with wrong, and with exact `confirm`. Verifies **AC-9**
- Shape and schema errors listing every failure. Verifies **AC-10**
- Stale plan, two concurrent applies, applied, expired (manual clock), discarded meanwhile, discard. Verifies **AC-11**
- Failure atomicity: unique index over duplicates fails, schema and version unchanged, no event; apply again after fixing data succeeds. Verifies **AC-12**
- Dry runs (with `effects.sql`) and idempotent replays. Verifies **AC-13**
- Role matrix, key and user token refusals, cross project ID. Verifies **AC-15**
- Delete a project with migrations; the forget job leaves no rows. Plan and apply against a deleted project. Verifies **AC-17**
- Trim with a manual clock. Verifies **AC-18**
- Limits, the open plan count excluding stale and expired plans. Verifies **AC-19**
- Unit: planner and SQL text cases per operation, name generation and conflicts, literal rendering, warnings. Verifies **AC-5**, **AC-6**, **AC-8**, **AC-9**, **AC-16**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| 29. Permission engine | Tables have RLS on and no policies; `owner_id` is on every table with an index; table rules become a new operation kind in this planner, so they show as a migration (feature 34). Foreign key checks and cascades run as the table owner and ignore RLS: a cascade deletes rows the caller's policies would hide, and an insert with a relation reveals whether a hidden parent exists. Decide whether rules may limit that |
| 31. Rows API | Done in spec 0032: reads `db_meta.schemas` (cache by `version`) for columns and types; sets `owner_id` on create; must never write `id`, `created_at`, `updated_at` (the `api` role's grant is table wide, so the Rows API is the guard); the reserved table names keep `/v1/db/{table}` free of collisions |
| 34. Schema pages | Done in spec 0034: the console plans, reads and applies through these operations; "type the name" sends `confirm`; history is `migration.list` with `operations` and `sql` as the diff |
| 35. SQL console | Builds the raw SQL wall of spec 0005 (a login per project) before running caller SQL (done by spec 0039) |
| 36. CLI | Done in spec 0031: `db migrate new\|up\|status` over `orvano/migrations/*.json`, matching a file to an applied migration by `description`. `orvano plan` (it diffs `orvano.json` against `schema.get` into operations, plans, and writes the operations and SQL to `orvano/migrations/`) and `orvano apply` (applies by ID) stay with feature 66 |
| 37. Typed models | Generates row types from `schema.get` |
| 39 and the approval queue | `plan_migration` and `apply_migration` wrap these operations; a destructive plan goes to the approval queue by its ID |
| M4 Storage | Wires the `file` type (`uuid` holding a file ID) |

## Build plan

1. The thread: module skeleton, `MigrationId`, `db_meta` baseline with walls, `create_table` and `add_column` with text columns, plan, apply, `schema.get`, events, audit rows, role marks, wired in the Host; integration test plan then apply then insert as owner, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-14**, **AC-15**, **AC-16**
2. The nine types, defaults and literal rendering, satisfies **AC-4**, **AC-5**, **AC-16**
3. Indexes, generated names and conflicts, relations and the remaining operations, satisfies **AC-6**, **AC-7**, **AC-8**
4. Warnings, `confirm`, shape and schema errors, limits, satisfies **AC-9**, **AC-10**, **AC-19**
5. Staleness, concurrency, failure atomicity, apply bound, discard, expiry, dry runs and reads (`table.get`, `migration.list`, `migration.get`), satisfies **AC-11**, **AC-12**, **AC-13**, **AC-14**
6. Project delete consumer and job, the trim, the architecture test, metrics and logs, satisfies **AC-16**, **AC-17**, **AC-18**, **AC-20**
7. Close: contract export and cases, SDK regeneration, docs page and sample with the sidebar test, amendments to earlier documents, satisfies **AC-20**

## Consequences

**Good**:
- One versioned schema document serves the Rows API, typed clients, the console and agents, and a migration is the only way it changes.
- Plans are reviewable artifacts with IDs, which is what the CLI, MCP and the approval queue need, and what runs is always what was reviewed.
- No caller SQL runs, so the riskiest wall (a login per project) waits for the feature that truly needs it.
- RLS is on and empty from the first table, so nothing is readable through the `api` role until feature 29 says so.

**Bad**:
- Index builds and `NOT NULL` checks lock a table for the whole apply (up to 2 minutes by default), and fail past it; large tables need a later concurrent path. A dry run apply locks the same way.
- No column type changes: a developer drops and adds a column and loses its data, or waits for a later feature.
- A column takes one operation of its own, so a wide new table is a long operation list.
- The document can drift from Postgres if someone edits the schema by hand with a superuser; the next apply then fails with `db.migration_failed` rather than repairing it.
- Planned rows and audit rows grow with every plan an agent makes; the trim bounds the first, not the second. Every other open plan goes stale after an apply and must be planned again.
- Every table carries `owner_id` and its index even when no owner rule is used.

## Follow-up

- [x] Amend `docs/design/spec.md` (Config as code, Database), spec 0005 (handed row 30, the line 498 warning, the raw SQL wall Follow-up, prefix registry) and spec 0012 as in *Where this spec changes earlier documents* (in `/develop`'s close)
- [x] Add "Column type changes" and "Concurrent index builds" to the Database scope's Deferred list, and the raw SQL wall to row 35
- [x] `/sync`: the outbox exception for `db.migrations.trim`, the new module's row in `server/AGENTS.md`
