# 0028. Tables and migrations: rationale

## Context

Feature 30 opens the Database strand of M3. Until now a project's schema `prj_<s>` and its two roles exist (spec 0005) but hold nothing: the `owner` role may create tables and the `api` role has no rights at all, waiting for this feature to grant them together with row level security. The design spec locks the shape of a table (automatic `id` as UUIDv7, `created_at`, `updated_at`), nine column types, three kinds of index, one to many relations, and a rule that every schema change is a migration with a plan (an SQL preview with a destructive change warning) and an apply, where a drop needs explicit confirmation and, for agents, a human approval.

Several later features read what this one writes. The permission engine (29) compiles table rules into RLS policies and needs every table to have RLS on and an owner column to match against. The Rows API (31) turns requests into parameterized SQL and must know each column's Orvano type, which Postgres alone cannot say (a `text` column may be an enum; a `uuid` may be a file or a relation). The console schema and migration pages (34), the CLI (36), typed clients (37) and MCP (39) all plan and apply through the same surface, and the agent approval queue hands a plan around by its ID.

Two walls from spec 0005 constrain the design. Tenant SQL runs only through `ITenantDatabase` under the project's own role, never through EF Core. And the raw SQL rule: SQL text that Orvano did not write never runs on the app login, which can become any project's role. Spec 0005 asked feature 30 to design that wall before any migration file runs.

DDL in Postgres is transactional, but many DDL statements take strong locks, `CREATE INDEX CONCURRENTLY` cannot run in a transaction, and Postgres 17 has no built in UUIDv7 function. A failed migration that half applied would leave a schema nobody can reason about.

## Options considered

### Option 1: Stored plans of typed operations, Orvano writes all SQL, a versioned schema document

The caller sends typed operations; the planner checks them against a JSON document of the project's schema and writes the SQL; the plan is stored with an ID, a base version and an expiry; apply locks the document, checks the version, runs the stored SQL as the project's `owner` role, and moves the version, all in one transaction.

**Pros**:
- Destructive changes are known exactly, so confirmation and approvals are reliable.
- No caller SQL, so the raw SQL rule holds without a new login per project.
- One version number tells every reader when the schema changed.
- A plan ID fits the CLI, MCP and the approval queue.

**Cons**:
- The planner is real code: every operation needs its SQL, its warnings and its renames.
- The document can drift from Postgres if someone edits the schema by hand.
- Stored plans need an expiry and a trim, and each plan writes an event and an audit row.

### Option 2: Raw SQL migrations with a parsed preview

Callers send SQL files (as many tools do); Orvano parses them to spot drops, previews them, and runs them as the project's role over a dedicated login.

**Pros**:
- Anything Postgres can do is possible, including type changes and custom functions.
- Familiar to people coming from other migration tools.

**Cons**:
- Needs the per project login (the raw SQL wall) now, a large security piece.
- Spotting destructive SQL reliably means parsing Postgres's full grammar; `DO` blocks and functions defeat it.
- Orvano loses the column types the Rows API needs unless it also parses `CREATE TABLE` back.

### Option 3: Stateless plan, declarative desired state

The caller sends the whole desired schema; Orvano diffs it against Postgres's catalog and either previews or applies the diff in one call, resending the same document to apply.

**Pros**:
- Nothing stored until apply; no expiry or trim.
- A declarative file (`orvano.json`) maps onto it directly.

**Cons**:
- A diff cannot tell a rename from a drop and an add, so renames silently lose data unless hinted.
- No plan ID for approvals; apply may run something other than what was reviewed if the schema moved.
- Every call sends and diffs the whole schema.

## Rationale

Option 1 wins on the forces that matter most here. The design spec's promise is that a drop is always caught and confirmed, and only typed operations make that certain; raw SQL (Option 2) would need a parser that can never be complete, plus the per project login that spec 0005 calls the riskiest wall in the system. Deferring that login to feature 35, the first feature that must run caller SQL, keeps the wall where it can be designed against a real caller.

The plan ID is load bearing for three later surfaces (CLI apply, MCP `apply_migration`, the approval queue), which rules out Option 3's stateless shape; its declarative benefit survives anyway, because the CLI (feature 36) can diff `orvano.json` against `schema.get` into operations, keeping renames explicit. Staleness by version gives the review guarantee Option 3 lacks: what you approved is exactly what runs, or nothing runs.

Keeping the schema as one versioned document rather than reading `pg_catalog` costs a drift risk, but Orvano types (enum, file, relation) are information Postgres does not hold, and the Rows API, typed clients and the console all need a cheap "has it changed" signal. Since only applies change the schema and they update the document in the same transaction as the DDL, drift needs someone with superuser rights editing by hand, and the failure mode is a clean `db.migration_failed`, not corruption.

## Evidence

### How the pieces map onto existing code

- `ITenantDatabase.BeginAsync(project, TenantAccess.Bypass, null)` already gives a transaction under `prj_<s>_owner` with the 60 second and 5 second timeouts; `TenantTransaction.RunAsPlatformAsync` already lets the same transaction write platform rows as the app login (spec 0005). The apply needs no new infrastructure.
- `IProjectDirectory.HoldAsync(connection, transaction, project)` takes the shared project row lock inside any transaction, including inside `RunAsPlatformAsync` (spec 0012).
- The Email module's raw Npgsql pattern (`EmailSql.UseProjectAsync`, `ChangeCommitter`, a forget job on `project.deleted`, a daily trim) is the template for `db_meta` (spec 0017).
- Spec 0013 already says no key scope reaches a `management` endpoint and that schema changes stay with people in the console, the CLI and MCP, which settles the surface.

### Cross check (another model) and what changed

A read only cross check on another model found 24 gaps in the first draft. All were applied: apply plans again on the locked schema and refuses when the statements differ (`db.plan_stale`), a lock timeout answers `db.apply_in_progress`, every object is schema qualified, the UUIDv7 and trigger function bodies are written out, generated names are checked for conflicts across the schema and follow renames, `rename_table` moves other tables' references, `referenced` is judged at the operation's position, enum defaults must be in `values`, JSON defaults refuse `\u0000`, a whole apply bound (`ApplyTimeout`), dry run applies record their SQL, rendered SQL is capped so the idempotent answer fits, `stale` is shown and stale or expired plans do not count against the open plan limit, plan and discard hold the project, the trim walks projects through `IProjectDirectory`, read sources are named, field paths and codes are fixed, FK and cascade RLS caveats are handed to features 29 and 31, non Postgres failures roll back, and spec 0005's raw SQL wall lines are amended to name feature 35. One change of our own: operations are one flat object, because the SDK generator refuses polymorphic bodies.
