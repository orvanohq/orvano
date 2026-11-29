# 0005. Rationale: platform data model and tenancy

The build spec is [index.md](index.md). This file holds the reasoning. `/develop` does not need it.

## Context

> ⚠️ Premise note: this topic holds three decisions (the ID scheme, the core data model, the isolation shape). They stay in one spec on purpose: one thin thread tests all three together (make an ID, create a project, prove the wall), and splitting them would leave each one unproven. Two things in the scope row did not survive a close look. "One database role per project" cannot serve both callers that obey permission rules and callers that bypass them without resting the bypass on a setting. And the app's current database login is a superuser, which skips row level security, so the "second wall" in the design spec would have done nothing. This feature also assumes work that has no spec yet: the error pipeline (feature 8), event delivery (feature 10) and sign in (feature 12). Each assumption is listed under *Handed to later specs* in the build spec.

Orvano hosts many projects in one Postgres database. Each project holds an app's users, rows and files, and the product's promise to a self hoster is that one project cannot see another. Coding agents hold tokens scoped to a single project and will run migrations and queries through them, so the wall has to hold against a careless or hostile caller, not only against honest code. Everything built after this feature (ten modules, about ninety features) stores data in the shape decided here, which is why the scope calls it the most expensive thing to redo.

Four forces shape the decision:

- **The stack is locked.** One `orvano` process, PostgreSQL 17, EF Core for platform data, plain Npgsql for tenant SQL under a project role with row level security, and an outbox event in the same transaction as every change (spec 0001). The design spec already fixes the entity list, prefixed sortable IDs, one schema per module and one schema per project.
- **Self hosters run this alone.** The minimum server is 2 vCPU and 4 GB. A new container, a new required secret or a manual repair step after a restore is a real cost. An external managed Postgres, where the admin is not a superuser, must also work.
- **The current login defeats the design.** The bundled Postgres user `orvano` is a superuser. A superuser and a table owner both skip row level security.
- **Order of features.** Features 12 to 15 change state before the event pipeline (10) is finished and before the audit log (16) exists. Your rule says every state change writes its event in the same transaction. Something must exist to write to.

If this is left undecided, each feature picks its own ID format, its own way to scope a query and its own way to reach tenant data, and the first cross project leak is found in production.

## Options considered

### Option 1: Walls inside Postgres

Typed prefixed IDs stored as `uuid`. The app logs in as a plain second login. Each project gets a schema and two roles with no login (`owner` for bypass and migrations, `api` for callers under rules), reached with `SET LOCAL ROLE` for one transaction. Platform tables with a `project_id` carry a row level security policy keyed on a setting that lives for one transaction. Outbox and audit rows are written by shared writers in the caller's transaction.

**Pros**:
- Isolation is enforced by Postgres, so a forgotten filter, or a statement under one project's role that reaches for another, fails closed. (SQL injected on the app login is not stopped by the wall; it relies on every statement being parameterized.)
- Bypass is a different role, not a claim.
- Works with one connection pool and behind a pooler, because every setting is transaction local.
- Roles and grants can be rebuilt from the projects table, so a restore heals itself.

**Cons**:
- The app login can become any project's role, so SQL typed by a person or an agent needs a further wall (handed to feature 30).
- Reads of project scoped platform tables must sit inside a transaction.
- Two roles per project and a startup repair that grows with the number of projects.
- The process still holds the owner password.

### Option 2: Enforce tenancy in the application

Keep the single login. Scope platform queries with EF Core global query filters on `project_id`. Give each project a schema but no roles, and reach it by setting `search_path`.

**Pros**:
- The least code and the least Postgres knowledge needed. No roles, no grants, no startup repair.
- Reads need no transaction.
- Nothing changes about the login.

**Cons**:
- One query that skips the filter (raw SQL, `IgnoreQueryFilters`, a new code path) leaks across projects with nothing to stop it.
- The permission engine cannot compile rules to row level security, because the login bypasses it. That contradicts the locked design.
- Any SQL injection runs as a superuser.

### Option 3: One database per project

Each project gets its own Postgres database and login. The platform keeps a small control database.

**Pros**:
- The strongest wall Postgres offers. Per project backup, restore and deletion are simple.
- Raw SQL from a tenant is safe by construction.

**Cons**:
- One connection pool per project. On a 4 GB server a few dozen projects exhaust Postgres connections.
- The outbox event can no longer commit in the same transaction as a tenant write, which breaks the core rule of spec 0001.
- Migrating platform tables that hold tenant data becomes a job across many databases.

### Option 4: Option 1 with one role per project

As Option 1, but with the single role the scope row describes. The role owns its tables, row level security is forced on each of them, and bypass for server keys is a check on `orvano.claims` inside every policy.

**Pros**:
- Half the roles, and it matches the scope wording.
- One role name to reason about per project.

**Cons**:
- The role that serves end users can also drop its own tables, so any injection in generated SQL becomes destructive.
- Bypass rests on a setting that any SQL running in the project can change.
- Every table must have `FORCE` set, and one missed table is open to everyone.

## Rationale

The locked design already says tenant SQL runs under a project role with row level security, and that platform tables get a second wall. Option 2 cannot deliver either, and Option 3 breaks the same transaction rule that the whole event pipeline rests on, while costing connections a small server does not have. That leaves the role based shape. Between Option 1 and Option 4 the question is where "bypass" lives. Server keys and migrations must skip permission rules, end users must not, and agent tokens are the product's main safety story. Putting bypass in a second role makes it a fact Postgres enforces. Putting it in a claim makes it a value that code must never get wrong. Two cheap roles per project buy that difference.

The second login follows from one observation: row level security does nothing for a superuser or a table owner. Without a plain login, the second wall is decoration. Deriving its password from the owner password keeps the self hoster's setup unchanged, and it costs nothing in safety, because the process holds the owner password anyway. Making grants and roles derived state, applied at every start, answers the restore problem (a dump of one database carries no roles) without asking a self hoster to run a repair command, and it works on managed Postgres where dumping cluster roles is not possible.

The transaction local setting was chosen over a session setting because it is safe behind any pooler and because a missing project then fails loudly. A silent empty result would look like "not found" and hide the bug. The cost is that reads need a transaction, which is the one habit this design asks contributors to learn.

Smaller calls, with what you chose and why it holds:

- **`uuid` storage, prefix at the edge.** Every table and index in the product pays for the key type for good. Sixteen bytes and time ordered keys keep indexes small and inserts local.
- **Accounts apart from users.** Console people act on the instance, app users belong to one project. One table would put the most privileged and the least privileged identities one missed filter apart.
- **Organizations as a table with one row.** A cloud later needs organizations. A table with one row costs nothing now and saves a breaking migration.
- **Projects owns access, Auth owns identity.** The question asked on every request is "what role does this account have on this project". Keeping members, projects and organizations in one module answers it with one query and no call across modules.
- **Outbox envelope and audit writer in feature 7.** Features 12 to 15 need both before features 10 and 16 arrive. Building the envelope and the writers now means no feature is written without them and nothing is retrofitted.
- **Insert only for the app login on outbox and audit.** Audit rows that the app itself cannot change are stronger than a promise in code, and it costs one grant.
- **`400` with two codes for a bad ID.** An agent can repair its call from `id.wrong_type` and the hint. A `404` would hide the real mistake.
- **Cross check, 2026-11-29.** An independent review on another model found the gaps now fixed in the build spec: role repair on an owner that is not a superuser, a password reset on every start, EF Core single row writes skipping the interceptor, other bad requests turning into `500`, a fatal exit with code `0`, and an overstated claim that the wall stops injected SQL. It also suggested moving the EF Core wall to feature 14; that was kept here, because the scope's "done when" for feature 7 names the second wall.
- **Raw SQL wall handed to feature 30.** The rule is recorded here so it cannot be forgotten, but the mechanism needs a real caller to be designed against, and none exists before migrations do.
