# 0094. Multiple databases per project: rationale

## Context

Today a project has exactly one place for its tables: the Postgres schema `prj_<s>` that `ProjectProvisioner` makes with the project (spec 0005), with the project's owner and api roles and, since spec 0039, a read only SQL console login `prj_<s>_sql`. Everything about tables assumes that one schema. `db_meta.schemas` holds one schema document and one version per project, migrations form one history, the Rows API answers at `/v1/db/{table}`, row events are topics `db.<table>.<action>`, realtime channels are `db.<table>`, the MCP tools, `orvano.json`, the console Database area, the SDK query builders and the backups (spec 0092, which already left `projects[].schemas` as a list) all take "the project's tables" to be one set.

People coming from Appwrite expect a project to hold several databases, created and listed from the console or with a server key, and Orvano's own roadmap wants other engines later (a document store, a vector store). The design spec says Orvano is "Postgres at the core: one database engine", so a second engine is not in v1, but the API must not have to break to admit one.

The timing matters. Nothing is released; the public beta (feature 100) is when outside apps start depending on paths, event names and SDK calls. Every surface that names tables has to learn to name a database now, or each later change is a breaking one. The pre v1 rule (one baseline migration per schema, dev databases recreated) makes a structural change cheap today and expensive after the beta.

The forces: tenant isolation and RLS must stay exactly as strong (rules compile to policies on the project's roles, `ICallerDatabase` picks rules or bypass); operating cost must stay flat for self hosters on one server (one Postgres, one pool, one backup); every identifier in tenant SQL must keep coming from typed IDs or the schema document, never from request text; and agents must not gain a new way to destroy data without a person's approval.

## Options considered

### Option 1: a Postgres schema per database, project roles shared, a SQL login per database

Each database is a schema in the one platform database: `prj_<s>` for `default`, `prj_<s>_<d>` for the others. The project's owner and api roles own and use every schema, so RLS, the bypass decision and the role grants are unchanged; each tenant transaction sets `search_path` to the one schema it acts in. Each database gets its own read only SQL console login, so the console can truly read only the chosen database.

**Pros**:
- Nothing new to operate: one Postgres database, one connection pool, one `pg_dump`, one restore path.
- Reuses every mechanism that exists: the role model, RLS, the planner (which already takes a schema), the SQL login, the backup's schema list.
- `default` maps to the existing schema, so no data moves.
- Postgres schemas are a mature, well understood isolation unit for exactly this.

**Cons**:
- Isolation between two databases of one project rests on `search_path` and the schema document rather than on separate roles (the same callers can reach both anyway).
- One more role per database for the SQL console, and up to 20 schemas per project in the catalog.
- The `default` database is a special case in code.

### Option 2: a Postgres database (`CREATE DATABASE`) per Orvano database

Each Orvano database is a real Postgres database on the same server, with its own connection string.

**Pros**:
- The strongest separation Postgres offers; nothing can cross by a qualified name.
- Closest to the word "database" a user reads.

**Cons**:
- A connection pool per database: connections multiply with databases, which a one server self hoster feels first.
- The RLS runtime (`orvano_rls`), the grants, the bootstrap and the backups all assume one database; each would be repeated per database, and the instance backup becomes many dumps.
- Cross database reads Orvano itself needs (the schema document beside the tables, the outbox in the same transaction as a row change) become impossible: a row change and its event could no longer commit together, breaking the outbox rule.

### Option 3: one schema per project with logical databases as table name prefixes

Databases exist only as metadata; tables are stored as `<database>__<table>` in the one project schema.

**Pros**:
- Smallest change to tenant SQL and roles.

**Cons**:
- Table names collide with the prefix scheme and shrink the 63 character limit.
- One migration history and one version per project remain, so databases block each other.
- The SQL console cannot be limited to one database, and backups cannot tell databases apart.

### Option 4: Option 1 plus owner and api roles per database

Like Option 1, but every database also gets its own owner and api roles.

**Pros**:
- Role level separation between databases of one project.

**Cons**:
- Triples the roles per database and every role grant, repair and restore path, for a boundary no caller crosses: keys, agents and members are per project, and the same caller reaches every database of its project.
- The bypass and rules decision (`CallerDatabase`) and the RLS claims would have to pick a role pair per database on every request.

## Rationale

Option 1 fits the forces best. The problem is naming and separation of data inside a project, not a security boundary between callers: every credential Orvano issues (keys, agent tokens, member roles, user tokens) is scoped to a project, so a role per database (Option 4) would guard a door nobody stands behind, at three times the roles. Postgres schemas give exactly the separation the feature needs (own tables, own names, own history) while keeping the outbox rule (a row change and its event commit in one transaction on one database), the RLS runtime and a single backup. Option 2 breaks the outbox rule and multiplies connection pools on the small single server Orvano targets; Option 3 leaves the versions and the SQL console shared, which is most of what people want separated.

The one place where role level separation is cheap and visible is the SQL console, because it runs SQL text Orvano did not write. The user chose a console that reads only the chosen database, so each database gets its own read only login there, and only there.

The engineer's answers fix the surface: paths carry the database as a segment (`/v1/db/{database}/…`) because it shows in URLs, logs, the contract and every generated client as a plain parameter, where a header would hide it; the old paths go because keeping aliases would double every database operation in the contract and the SDKs before v1 for no released user; topics and channels gain a database part so two `posts` tables never mix, at the cost of 4 part patterns; `default` can never be removed, so quick starts and templates can rely on it; names are fixed like bucket names, since a rename would silently break every pattern and subscription; a delete drops everything after a typed name, and an agent's delete waits for a person, as buckets and functions do (spec 0067). Following Appwrite, server keys manage databases (list, create, delete); keys reaching tables and migrations is a separate decision, deferred because it lets a key drop tables.

`type` accepts only `postgres`. It exists now so a later engine is a new allowed value with its own permission layer, backups and realtime feed, not a new API. A vector feature most likely arrives first as a pgvector column type inside a Postgres database, which needs no new engine at all.

Recommended calls made in this spec: the database ID prefix is `dbs` (three letters like every prefix); the default database's ID reuses the project's GUID so it needs no row and no write on project creation (runner up: a row written by a `project.created` consumer, which leaves a window where the default database does not exist, and test hosts run no pipeline); resolution reads once per request with no cache (runner up: an in memory name map, which needs invalidation across processes); the management twins live under `/v1/db/databases` and the server ones at `/v1/databases`, following the users precedent (`/v1/auth/users` and `/v1/users`); migrations of `default` stay at `orvano/migrations/` so existing repos keep working.

## Cross check

A read only review on another model (Sonnet) checked the spec against the code and returned 40 findings. The spec now carries the fixes for these: the full reserved name list and a route overlap test (AC-2); route templates, never names, in metrics and spans (AC-10); the `IsDefaultOf` naming rule, the six schema and role shapes and an anchored catalog lookup (AC-12); one lock order for create, delete, apply and restore, and a schema document row made at create (*Locks and races*, AC-5, AC-7); `3F000` and `40P01` mapped to database answers (AC-7, AC-11); the per database `SchemaCache` and its eviction (AC-13); the multi schema restore and an exact fingerprint encoding, with the manifest at format 2 (AC-21); approvals voided by `database.deleted` through `ai_approvals` (AC-8); `database_id` in row payloads and both database events on the resume crossing list (AC-15, AC-18); the `ISchemaOverview` list shape, the old channel form refused and the inspector filter (AC-18); the project delete order and its hold (AC-20); the repair split between the Projects and Database modules (AC-20); the cursor around `default` (AC-6); and the console, CLI and `apply` answers to a missing database (AC-23, AC-26).

Two findings were weighed and not taken:

- **No key deletes** (findings 29 and 38). The review ranked a key's delete as the spec's main security decision and suggested keys only create. The user decided this one directly (keys manage databases like Appwrite, and may delete with `confirm`), so it stays, documented on the docs page and in the security model as the widest key reach, with backups as the recovery.
- **A stored `default` row** (finding 39). Writing the row in `ProjectProvisioner`'s transaction would remove the derived ID special case, but it would have the Projects module write a `db_meta` table, which the module rules forbid (modules never touch each other's tables), and a `project.created` consumer leaves a window with no default database. The derived default stays; its special cases (listing, cursor, cap count, fingerprint, `created_at`) are each written down in the spec.
