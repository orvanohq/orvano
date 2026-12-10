# 0030. Permission engine and RLS: table rules in the schema document, compiled into four fixed row level security policies, and one caller runner for every tenant request

**Date**: 2026-12-08
**Status**: Accepted

> Amended 2026-12-08 by [spec 0034](../0034-schema-pages/index.md): handed row 34 is done. The console's Permissions tab reads `rules` from `schema.get`, sends `set_rules` with only the changed actions, and shows the `exposes` and `breaking` warnings in the review.

> Amended 2026-12-08 by [spec 0032](../0032-rows-api/index.md): handed row 31 is done. The row endpoints carry `.AllowsGuests()` and open every statement through `ICallerDatabase`; `owner_id` is the caller on create; relation values are checked under the caller's rules; a new row the caller cannot read answers only its `id`; `23505` and `42501` map to `db.unique_violation` and `db.permission_denied`; a guest's write has the actor `anonymous`. A table closed to the caller answers `404` `db.table_not_found`.

> Amended 2026-12-08 by [spec 0033](../0033-agent-tokens/index.md): handoff row 38 is done: an agent token sets `CallerScopes` (with `admin` when it holds it) and the actor type `agent`, so `ICallerDatabase` runs it under rules or bypass as AC-7 says.

> Amended 2026-12-09 by [spec 0035](../0035-mcp-server-v0/index.md): handed row 39 is done. `set_table_permissions` plans only, through the new `table.plan_rules` (`POST /v1/db/tables/{table}/rules`, one `set_rules` operation); the agent applies the plan with `apply_migration`, which an agent without `admin` may not do for rules.

> Amended 2026-12-09 by [spec 0039](../0039-read-only-sql-console/index.md): handed row 35 is done. Caller SQL runs on the project's own SQL login, a role no claims policy applies to (its one policy is `USING (true)` for reads), never through `ICallerDatabase`; that login is the rule's one exception.

> Amended 2026-12-10 by [spec 0042](../0042-realtime-connection-events/index.md): handed row "Realtime, functions" is done for realtime: `PermissionRules.CanRead` with the connection's `PermissionCaller`. The bypass decision moves into one shared `PermissionCaller.For(...)` that `CallerDatabase` and realtime both call.

> Amended 2026-12-10 by [spec 0043](../0043-storage-permissions-signed-urls/index.md): `PermissionRules.IsClosedTo` and `CanEver` move here from the Rows API's `TableAccess`, which now calls them; storage uses the same two for its buckets, and `PrincipalLists` merges and checks the four lists for both.

## Summary

This spec adds Orvano's permission engine: one small rule language (who may `read`, `create`, `update` and `delete`: `any`, `guests`, `users`, `owner`, `user:<id>`, `label:<label>`) that every service reuses, compiled for tables into Postgres row level security (RLS, the database filtering rows per caller). You set a table's rules with a new migration operation, `set_rules`, so a rule change is planned, previewed with its SQL and warnings, and applied like any other schema change. Every tenant request then runs through one runner that picks the project role and sets the caller's claims (who they are and their labels) for one transaction: app users and guests run under the rules, server keys, project members and agent tokens with the `admin` scope skip them. Tests prove one user can never read or change another user's rows.

## Requirements

**User stories**:
- As an app developer, I want to say "anyone may read posts, signed in users may create them, only the owner may change or delete them" in a few words, so that my data is safe without writing SQL policies.
- As an app developer, I want `label:pro` and `user:<id>` rules that react to a label change at the very next request, so that a refund or a ban takes effect at once.
- As an app user, I want my private rows to stay invisible and untouchable to every other user, so that I can trust the app with my data.
- As a developer or an agent, I want a rule change to show as a migration plan with a warning when it opens a table to everyone, so that I never expose data by surprise.
- As a contributor building the Rows API (31), storage rules (43), functions, realtime, the permissions page (34), agent tokens (38) and the MCP tool `set_table_permissions` (39), I want one rule model, one evaluator and one way to open a tenant transaction for the current caller, so that I never decide access or write claims myself.

**Acceptance criteria**:
- **AC-1**: A migration accepts the operation `{ "type": "set_rules", "table": "<table>", "rules": { "read": [...], "create": [...], "update": [...], "delete": [...] } }`. Each action is optional: left out or `null` keeps that action's current list, `[]` empties it. Planning answers `201` with the operation normalized (all four actions present, the unchanged ones filled from the current rules) and the policy statements in `sql`; applying it creates the policies of AC-4 and stores the four lists in the table's entry of the schema document. `GET /v1/db/schema` and `GET /v1/db/tables/{table}` answer every table with `rules` (all four lists, `[]` when empty). No new event: the change rides on `migration.planned` and `migration.applied` and their audit rows.
- **AC-2**: A principal is one of `any`, `guests`, `users`, `owner`, `user:<user id>` (a well formed `usr_` ID) or `label:<label>` (spec 0027's label format, `^[a-z0-9][a-z0-9_-]{0,35}$`). A list holds at most 50 principals. Breaking a rule answers `400` `request.validation_failed` with every failure at once, each naming its field: an unknown or malformed principal `invalid_value` (`operations[2].rules.read[1]`), a repeat `duplicate`, more than 50 `too_long`, `rules` missing or with all four actions `null` `required` (`operations[2].rules`), `rules` on another operation type `invalid`. Lists are stored and answered in one order: `any`, `guests`, `users`, `owner`, then `user:` entries sorted, then `label:` entries sorted (ordinal). A `user:` ID is checked for shape only; a user that does not exist (or was deleted) simply never matches.
- **AC-3**: Against the schema, `set_rules` on a table that does not exist (at that operation's position) is `db.migration_invalid` entry `table_not_found`, one that leaves all four lists as they are is `no_change` (no statement is emitted for it, so a table from before this feature with four empty lists never gets a `DROP POLICY`), and final rules where `update` or `delete` is not empty while `read` is empty are `needs_read` on `operations[n].rules.update` or `.delete` (such a rule could never allow anything). It works on a table created earlier in the same migration. `rename_table` keeps a table's rules and policies; `drop_table` removes both. `create_table` starts with four empty lists (nothing is allowed under rules). A schema document stored before this feature, with no `rules`, reads as four empty lists.
- **AC-4**: Every `set_rules` drops and creates the table's four policies from its final lists, so the policies always match the document: `DROP POLICY IF EXISTS` for each of `orvano_read`, `orvano_create`, `orvano_update`, `orvano_delete`, then `CREATE POLICY ... AS PERMISSIVE ... TO "prj_<s>_api"` for each action that is allowed: `orvano_read` `FOR SELECT USING (R)`; `orvano_create` `FOR INSERT WITH CHECK ((C) AND ("owner_id" IS NULL OR "owner_id" = (SELECT orvano_rls.uid())))`; `orvano_update` `FOR UPDATE USING ((U) AND (R)) WITH CHECK (U)`; `orvano_delete` `FOR DELETE USING ((D) AND (R))`; and `CREATE OR REPLACE TRIGGER "orvano_owner_guard" BEFORE UPDATE OF "owner_id"` running `orvano_rls.guard_owner()`. R, C, U and D are the OR of each list's principal expressions (*Compilation*). An action with an empty list gets no policy and is denied. No other policy exists on a table, `FORCE ROW LEVEL SECURITY` is never emitted, and every literal in a policy is rendered from a validated value.
- **AC-5**: Under rules, a principal matches: `any` every caller; `guests` a caller with no app user (a signed out visitor, an agent token without `admin`); `users` any signed in app user; `user:<id>` that user; `label:<label>` a user who holds the label at the time of the request (read with the session, never the token's claim); `owner` a user whose ID equals the row's `owner_id` (a row with no owner matches no one; on create, the new row's `owner_id`, so `create: ["owner"]` lets a signed in user create rows they own). Updating or deleting a row also needs read on it. Under rules `owner_id` is set only on create, only to the caller or to no one, and never changed afterwards: an insert naming anyone else, or an update that changes `owner_id` (refused by the guard trigger with SQLSTATE `42501`), fails and writes nothing.
- **AC-6**: The bootstrap keeps a schema `orvano_rls` (owned by the owner login, `USAGE` granted to `PUBLIC`, `CREATE` for no other role) holding `claims()` (`jsonb`), `uid()` (`uuid`), `labels()` (`text[]`), the raiser `bad_claims()` and the trigger function `guard_owner()`: all `SECURITY INVOKER` with `SET search_path = pg_catalog, pg_temp`, the first three `STABLE` and `PARALLEL SAFE`, reading only `current_setting('orvano.claims', true)` (`''` or unset reads as `{}`). It runs inside the bootstrap's advisory lock, creates `bad_claims()` before `claims()`, and runs `CREATE OR REPLACE` for each at every start, so the bodies follow the code; a schema `orvano_rls` owned by another role stops startup naming it. Claims that are not a JSON object, a `uid` that is not a UUID, or `labels` that are not an array make the statement that reads them fail (never allow). `prj_<s>_api` and `prj_<s>_owner` have no `CREATE` on `orvano_rls` and cannot replace its functions; tenant roles still have no `USAGE` on `auth` or any module schema.
- **AC-7**: `ICallerDatabase.BeginAsync(CancellationToken)` in `Orvano.Infrastructure` opens the request's one tenant transaction for the current caller: user `Rules` with `{"type":"user","uid":"<uuid>","labels":[…]}` (from `IEndUserClaims`); a guest `Rules` with `{"type":"guest"}`; an agent token without `admin` `Rules` with `{"type":"agent"}`; an agent token with `admin`, an API key and a project member `Bypass` with `{"type":"agent"}`, `{"type":"api_key"}` and `{"type":"account"}`. A project member reaches it only from `management` endpoints (a console session may call nothing else, spec 0010), so the endpoint's role mark gates it (viewer reads, developer changes) and its CSRF check applies. The project is the request's resolved project (the caller's, or the header's for a guest). A `system` caller, an unknown actor type, or no resolved project throws (a programming error, `500`), never opens a transaction. `ProjectNotProvisionedException` (a project being deleted) passes through for the caller to answer `404` `project.not_found`. It returns the same `TenantTransaction` (commit rolls back in a dry run) and exposes the resolved `PermissionCaller` for checks made outside SQL.
- **AC-8**: A new access mark `.AllowsGuests()` for `client` endpoints, used with `.RequiresProject()`: a request with no credential runs as a guest (the project from `Orvano-Project`: missing `400` `project.required`, unknown `404` `project.not_found`; the anonymous rate limit, which also bounds probing for project IDs); a request with a bearer credential is identified exactly as on any other endpoint, so a bad, expired or ended token answers `401` and is never downgraded to a guest; the console session cookie is not read at all (as `.IgnoresSession()` does), so a stale cookie never turns a request into a guest. A user's or key's own project is used when the header is left out, and a header naming another project answers `403` `project.mismatch` (spec 0013). The endpoint still carries exactly one scope mark, which applies to keys and agents. `AccessCoverage` and `ScopeCoverage` accept it; the contract shows its security as `[{}, {"bearer": []}]` (no credential or a bearer token).
- **AC-9**: Isolation, end to end over HTTP with real access tokens: in one project, users A and B and a table `notes` with read, update and delete `owner` and create `users`. B lists no row of A's, gets none by ID, updates and deletes none (zero rows), cannot create a row with `owner_id` A (refused, nothing written) and cannot move its own row to A (refused by the guard); A sees exactly its own rows. A guest sees nothing and creates nothing. A's token with another project's `Orvano-Project` answers `403` `project.mismatch` before any SQL runs.
- **AC-10**: Bypass: a server key, a project member and an agent with `admin` read and change every row of a table, with or without rules; an agent without `admin` reads and changes exactly what a guest would. Under rules every statement runs as `prj_<s>_api` with the 15 second statement timeout; under bypass as `prj_<s>_owner` (spec 0005). Only `MigrationApplier` and `ICallerDatabase` call `ITenantDatabase.BeginAsync` outside tests (an architecture test pins it).
- **AC-11**: Labels and users react at once: with read `label:pro`, a user without `pro` reads nothing; after a server key sets `labels: ["pro"]`, the same token's next request reads the rows; after the label is removed, the next request reads nothing again, though the token still says `pro`. A `user:<id>` rule opens rows to that user and no other.
- **AC-12**: `PermissionRules` in `Orvano.Infrastructure/Permissions/` answers `CanRead(caller, owner)`, `CanCreate(caller, newOwner)`, `CanUpdate(caller, oldOwner, newOwner)` and `CanDelete(caller, owner)` exactly as the compiled policies and the guard do: an equivalence test runs at least 2,000 generated cases (random rules, a guest, an agent and users with and without labels, rows with and without an owner, updates that keep and that change `owner_id`) through Postgres and the evaluator, and they agree on every one.
- **AC-13**: Warnings compare each action's normalized set before and after: `exposes` (a new warning kind) for each action whose set gains `any` or `guests` ("Lets anyone, signed out visitors included, read posts."); on a table that is not new, `breaking` for each action that loses a principal unless the new set holds `any` ("Callers matched by users lose update on posts."), and for update and delete when read loses a principal they relied on; and the existing `locks` once per table that is not new. None of them needs `confirm`. The docs say that `users` is as open as sign up is (spec 0027's sign up switch).
- **AC-14**: Dry run, idempotency, staleness, roles and limits work for `set_rules` as for every operation (spec 0028): a dry run apply creates the policies and rolls back; the rendered policy SQL counts toward the 200,000 character cap (`db.migration_invalid` entry `limit_reached` past it); only developers and admins plan and apply.
- **AC-15**: Fail closed: a pooled connection used by a user's transaction shows exactly the guest claims in the next guest transaction, and `orvano.claims` reads `''` after a commit, a rollback, an aborted transaction and a dry run (spec 0005's reset); a principal holding a quote, a semicolon or uppercase letters is refused at shape and never reaches SQL; a text default holding `set_config(` is stored as a literal and never runs; a table with no rules answers nothing to every caller under rules.
- **AC-16**: `contract/` gains `rules` on the migration operation (`TableRulesChange`, four nullable string arrays), `rules` on the table body (`TableRules`, four arrays) and the `[{}, {"bearer": []}]` security shape (a warning's `kind` is a plain string, so `exposes` changes no schema); `contract export --check` passes; the SDKs are regenerated (`generate --check` passes; `@orvano/management` gains the two types, the public SDKs gain nothing). The docs site gains `/docs/database/permissions/` with one compiled TypeScript sample that sets a table's rules. The meter `Orvano.Permissions` counts tenant transactions begun, by access and caller type.

## Decision

**Chosen option**: Option 1: rules stored in the schema document and changed only by a `set_rules` migration operation, compiled into four fixed permissive policies per table that call shared claim functions in `orvano_rls`, with one caller runner (`ICallerDatabase`) deciding access and claims for every tenant request, and one evaluator for services that check rules outside SQL.

**Implementation skills**: `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`)

Calls made here (engineer's picks first, then the rest, each with its runner up):
- **Agent tokens without `admin` match like a guest** (engineer's pick): `any` and `guests`, never a user principal. An agent sees what a signed out visitor sees and signs in as a test user to try user rules. Runner up: only `any`.
- **Opening to everyone is a warning, not a confirmation** (engineer's pick): the `exposes` kind. Runner up: put the table in `confirm`, which trains people to confirm without reading (spec 0028's reasoning).
- **The owner rule is `owner_id` only** (engineer's pick); other columns wait with per row permission lists. Runner up: `owner:<column>`.
- **Project members bypass, gated by their role mark** (engineer's pick), so the table editor (33) shows every row. Runner up: members under rules as guests.
- **Rules live in the schema document** (`db_meta.schemas`, per table) and change only through `set_rules`, so feature 34 shows them as a plan, staleness and history work unchanged, and the Rows API reads columns and rules from one cached version. Runner up: a rules table of its own with direct endpoints, which skips the plan.
- **`set_rules` with merge semantics per action** (`null` keeps, `[]` empties), the same as `alter_column` and spec 0006's `PATCH`; the MCP tool `set_table_permissions` sends one operation. Runner up: always all four lists, which makes a one action change restate the rest.
- **`owner` is a principal**, not a separate switch, so `update: ["owner", "label:admin"]` reads naturally and the evaluator is one OR. Runner up: an owner flag per action beside the list.
- **Four fixed policies per table, dropped and created together** on every `set_rules`. A policy name always means one action, and the SQL never depends on what was there before. Runner up: one policy per principal, which multiplies names and makes "update needs read" hard to express.
- **Update and delete include read** in their `USING`: Postgres already checks read policies when an `UPDATE` or `DELETE` reads columns, but writing it in keeps the rule true for any statement shape and matches the evaluator. Runner up: rely on Postgres alone, which leaves `DELETE FROM t` without a `WHERE` unchecked.
- **Ownership is fixed under rules**: every create policy pins `owner_id` to the caller or nobody, and a guard trigger (`orvano_rls.guard_owner()`, `BEFORE UPDATE OF owner_id`, emitted by every `set_rules`) refuses any change of `owner_id` while row security applies to the caller (`row_security_active(TG_RELID)`), so the owner role (keys, members, `admin` agents) can still move a row. A `WITH CHECK` pin on update cannot work: it would stop a `label:admin` updater from editing someone else's row, since `WITH CHECK` cannot see the old owner. So "a row belongs to its creator or no one" holds for any statement shape, not only the Rows API's. Runner up: leave `owner_id` changes to the Rows API alone, which lets `update: ["users"]` hand rows to other users through any other path.
- **Claim functions in a shared schema `orvano_rls`**, refreshed at every start, instead of `auth.uid()` (tenant roles have no `USAGE` on `auth`) or a copy per project schema (a project's `owner` role could replace its copy, and every project would need an upgrade). Policies call them as `(SELECT orvano_rls.uid())`, which Postgres evaluates once per statement. Not `orvano` as the name: the app login's default `search_path` starts with `"$user"`, which may be `orvano`. Runner up: functions per project schema, as spec 0028 does for `orvano_uuid_v7()`.
- **Claims are only `type`, `uid` and `labels`**: `uid` is a UUID because `owner_id` is one and decoding a `usr_` ID in SQL is slow and fragile; nothing in SQL reads a session ID or the `usr_` text, so they are left out (less to forge or leak). `type` is for people reading claims in a SQL client and for later features; no policy reads it. Runner up: also `sub` and `sid`, which nothing reads.
- **One claims builder, in the runner** (`CallerClaims`), for every caller type. `EndUserClaims.ToClaimsJson()` (spec 0027) is removed; `EndUserClaims` keeps its data. Runner up: extend `ToClaimsJson()`, which leaves guest, agent and key claims elsewhere.
- **`guests` means "no app user"** (`uid() IS NULL`), so a guest, an agent without `admin` and any future caller without a user match it alike. Runner up: matching the claims' `type`, which would need a list of types in every policy.
- **`.AllowsGuests()`, a new access mark**: an anonymous endpoint never reads a token (spec 0016), so a route serving guests and users needs its own mark where a sent bearer credential must be valid; it ignores the console cookie, since a console session never calls `client` endpoints. Runner up: two routes per action, one anonymous and one signed in.
- **An update or delete rule with no read rule is refused** at plan (`needs_read`), since it could never allow anything; a silent no op rule is worse than an error. Runner up: accept it with a warning.
- **Server keys keep the owner role and its 60 second timeout** (spec 0005's table): no new role, no reshaping. Runner up: a third role per project with an allow all policy per table, which needs a provisioner change and an `EnsureAsync` pass.
- **A shared evaluator now**, for realtime, storage and functions, proven equal to the SQL by a generated equivalence test. Runner up: write it with the first service that needs it, without a test against the compiled policies.
- **Foreign keys stay as Postgres runs them** (as the table owner): a cascade deletes children the caller cannot see, and inserting a relation reveals whether a hidden parent exists. Documented, and handed to the Rows API: a relation value is checked readable under the caller's rules, so a hidden parent answers like a missing one. Runner up: forbid `cascade` for tables with rules, which removes a useful feature for a narrow leak.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Permissions | Principals add `owner`; `guests` means no app user (agent tokens without `admin` match it); project members and server keys bypass; update and delete need read; the claim functions are `orvano_rls.uid()`, `orvano_rls.labels()`, not `auth.uid()`; rules change through the `set_rules` migration operation; only `owner_id` is compared with the caller in v1 (spec 0030) |
| `docs/design/spec.md`, Database, Permissions bullet | Rules are stored in the schema document and set by `set_rules`; each request runs through `ICallerDatabase` (spec 0030) |
| Spec 0005, *One project: schema and roles* table | `prj_<s>_owner` also serves project members' row requests; `prj_<s>_api` reads and writes through the four policies of spec 0030 |
| Spec 0005, handed row 29 | Done: claims shape (AC-7 here) and the functions' home (`orvano_rls`, AC-6) |
| Spec 0016, handed row 29 | Done: user callers run as `prj_<s>_api` with `uid` and fresh labels |
| Spec 0027, `EndUserClaims` and handed row 29 | `ToClaimsJson()` removed; claims are built by `CallerClaims` (spec 0030). The handed row is done |
| Spec 0028, *Operations*, *Warnings*, *Schema document*, handed row 29 | Adds `set_rules`, the `exposes` warning kind, `rules` on each table; the handed row is done (FK caveat handed on to 31) |
| Spec 0013, *Scope list* note | The `admin` scope is read by `ICallerDatabase` through `PermissionScopes.Admin` (`"admin"`); feature 38 adds it to agent tokens. It is not in `ApiScopes.All` (a key bypasses anyway) |
| Root `AGENTS.md`, Rules | "Tenant SQL for a request opens through `ICallerDatabase`; only `MigrationApplier` calls `ITenantDatabase` directly." For `/sync` |
| `docs/scope/database.md` | Deferred gains "Rules on other columns" (an owner rule on a column other than `owner_id`) |
| `docs/scope/platform.md`, row 29 | Links this spec |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Orvano.Infrastructure/Permissions/` | `PermissionAction`, `Principal` (parse, normalize, order), `PermissionRules` (four lists, `Allows`), `PermissionCaller`, `PermissionScopes`, `RuleCompiler` (principal and list to SQL, policy statements for a quoted table and role), `CallerClaims` (JSON), `ICallerDatabase` and `CallerDatabase`, `RlsRuntime` (the `orvano_rls` schema and functions, run by the bootstrap), `PermissionsMetrics` |
| `server/src/Orvano.Infrastructure/Database/DatabaseBootstrapService.cs` | Runs `RlsRuntime.EnsureAsync` after the grants step |
| `server/src/Orvano.Infrastructure/Api/Access/` | `GuestMarks.cs` (`.AllowsGuests()`, `AllowsGuestsMetadata`), coverage changes in `AccessMarks.cs` and `ScopeMarks.cs`, the contract shape in `Api/Contract/ContractTransformers.cs` |
| `server/src/Modules/Orvano.Modules.Projects/Resolution/ProjectStages.cs`, `Modules/Orvano.Modules.Auth/Sessions/AuthStages.cs` | A guest on an `.AllowsGuests()` endpoint gets its project from the header and passes `Authorize` |
| `server/src/Modules/Orvano.Modules.Database/` | `set_rules` in `MigrationOperation` (`Rules`), `OperationValidator`, `MigrationPlanner` (statements, warnings, `no_change`), `Schema/SchemaDocument.cs` (`TableModel.Rules`), `SchemaEndpoints` bodies |
| `server/src/Orvano.Contracts/IEndUserClaims.cs` | `ToClaimsJson()` removed |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | `Orvano.Permissions` in `OrvanoMeters` |
| `server/tests/` | `PermissionUnitTests` (principals, compiler, evaluator), `Orvano.IntegrationTests/Permission*Tests.cs` (`PermissionThreadTests`, `PermissionRulesTests`, `PermissionIsolationTests`, `PermissionEquivalenceTests`, `PermissionCallerTests`), probe endpoints `/v1/test/rows/{table}` in `Support/PermissionTestSupport.cs`, `Orvano.ArchitectureTests/TenantAccessAllowListTests.cs` (extends `DdlAllowListTests`) |
| `contract/`, `sdks/` | Regenerated |
| `website/src/content/docs/docs/database/permissions.mdx`, `website/samples/typescript/set-table-rules.ts`, `website/astro.config.mjs`, `website/tests/docs.spec.ts` | Docs page after Tables and migrations in the Database group, its sample, the sidebar test |

### Data model

No new table. Two documents change.

**Schema document** (`db_meta.schemas.document`, spec 0028): each table gains `rules`.

```json
{
  "name": "notes",
  "columns": [ ... ],
  "indexes": [ ... ],
  "rules": {
    "read": ["owner", "label:admin"],
    "create": ["users"],
    "update": ["owner"],
    "delete": ["owner", "label:admin"]
  }
}
```

- Four lists, always present, normalized (AC-2 order). A missing `rules` (a document written before this feature) reads as four empty lists; the next apply writes them.
- Nothing else stores rules; the policies in Postgres are derived from these lists by every `set_rules`.

**Claims** (`orvano.claims`, set for one transaction by `ITenantDatabase.BeginAsync`):

| Caller | Access | Claims |
|---|---|---|
| App user | Rules | `{"type":"user","uid":"0193…","labels":["pro"]}` |
| Guest | Rules | `{"type":"guest"}` |
| Agent token without `admin` | Rules | `{"type":"agent"}` |
| Agent token with `admin` | Bypass | `{"type":"agent"}` |
| API key | Bypass | `{"type":"api_key"}` |
| Project member | Bypass | `{"type":"account"}` |

Claims hold no secret and no email. `uid` is the user ID's UUID (the value `owner_id` holds); `labels` are sorted (spec 0027).

**`orvano_rls` schema** (made by `RlsRuntime.EnsureAsync`, owner login, one transaction, inside the bootstrap's advisory lock so two starting instances never race; if the schema exists and `pg_namespace.nspowner` is not the owner login, startup stops naming it):

```sql
CREATE SCHEMA IF NOT EXISTS orvano_rls;
REVOKE ALL ON SCHEMA orvano_rls FROM PUBLIC;
GRANT USAGE ON SCHEMA orvano_rls TO PUBLIC;

CREATE OR REPLACE FUNCTION orvano_rls.bad_claims() RETURNS jsonb
LANGUAGE plpgsql STABLE SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  RAISE EXCEPTION 'orvano.claims is not a JSON object' USING ERRCODE = '22023';
END
$$;
CREATE OR REPLACE FUNCTION orvano_rls.claims() RETURNS jsonb
LANGUAGE sql STABLE PARALLEL SAFE SET search_path = pg_catalog, pg_temp AS $$
  SELECT CASE WHEN jsonb_typeof(c) = 'object' THEN c ELSE orvano_rls.bad_claims() END
  FROM (SELECT coalesce(nullif(current_setting('orvano.claims', true), ''), '{}')::jsonb AS c) s
$$;
CREATE OR REPLACE FUNCTION orvano_rls.uid() RETURNS uuid
LANGUAGE sql STABLE PARALLEL SAFE SET search_path = pg_catalog, pg_temp AS $$
  SELECT (orvano_rls.claims() ->> 'uid')::uuid
$$;
CREATE OR REPLACE FUNCTION orvano_rls.labels() RETURNS text[]
LANGUAGE sql STABLE PARALLEL SAFE SET search_path = pg_catalog, pg_temp AS $$
  SELECT array(SELECT jsonb_array_elements_text(coalesce(orvano_rls.claims() -> 'labels', '[]'::jsonb)))
$$;
CREATE OR REPLACE FUNCTION orvano_rls.guard_owner() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  IF NEW.owner_id IS DISTINCT FROM OLD.owner_id AND row_security_active(TG_RELID) THEN
    RAISE EXCEPTION 'owner_id cannot change under permission rules' USING ERRCODE = '42501';
  END IF;
  RETURN NEW;
END
$$;
```

- `bad_claims()` is created first, since `claims()` names it. A `labels` value that is not an array fails in `jsonb_array_elements_text`. Every function keeps the default `EXECUTE` for `PUBLIC` and is `SECURITY INVOKER`; nothing else lives in the schema.
- `row_security_active` is true for `prj_<s>_api` (row security applies) and false for `prj_<s>_owner` (the table owner, not forced), so the guard binds exactly the callers under rules.
- `orvano_rls` is not an EF Core schema and has no migration history: it holds only these functions, which the code owns. It is registered nowhere in `DatabaseSchemaRegistry` (no app login grants beyond `PUBLIC`).

### Compilation

Principal expressions (`uid` stands for `(SELECT orvano_rls.uid())`, labels for `(SELECT orvano_rls.labels())`):

| Principal | SQL |
|---|---|
| `any` | `true` |
| `guests` | `(SELECT orvano_rls.uid()) IS NULL` |
| `users` | `(SELECT orvano_rls.uid()) IS NOT NULL` |
| `owner` | `"owner_id" = (SELECT orvano_rls.uid())` |
| `user:usr_…` | `(SELECT orvano_rls.uid()) = '<uuid>'::uuid` |
| `label:pro` | `(SELECT orvano_rls.labels()) @> ARRAY['pro']::text[]` |

- A list compiles to its expressions in stored order, each in parentheses, joined by ` OR `.
- Literals come from parsed values only: the UUID from `UserId.Value` formatted `D`, the label after the format check (which allows no quote); both through spec 0028's `SqlText` literal rendering under `standard_conforming_strings = on`.
- Statements for table `t` in schema `s` (all schema qualified, quoted): four `DROP POLICY IF EXISTS "orvano_<action>" ON "s"."t"`, then for each allowed action a `CREATE POLICY` as in AC-4 in the order read, create, update, delete, then the guard: `CREATE OR REPLACE TRIGGER "orvano_owner_guard" BEFORE UPDATE OF "owner_id" ON "s"."t" FOR EACH ROW EXECUTE FUNCTION orvano_rls.guard_owner()`. A `rename_table` keeps the policies and the trigger; a `drop_table` takes them.
- No statement the planner writes calls a function named by the request: defaults are literals (spec 0028), names are quoted identifiers, and the only functions in policies are the fixed `orvano_rls` ones. A unit test pins that a text default holding `set_config(` renders as a quoted literal.
- `RuleCompiler` takes the quoted table, the quoted role and the owner column's quoted name, so storage (feature 43) can compile the same lists for its own table.

### Evaluator

`PermissionRules` (one row's owner is `Guid?`, `null` for no owner):
- `Matches(list, caller, owner)`: `any` true; `guests` `caller.UserId is null`; `users` not null; `owner` `owner is not null && owner == caller.UserId`; `user:x` `caller.UserId == x`; `label:l` `caller.Labels` contains `l` (ordinal).
- `CanRead(caller, owner)`: `Matches(Read, caller, owner)`.
- `CanCreate(caller, newOwner)`: `Matches(Create, caller, newOwner)` and (`newOwner is null` or `newOwner == caller.UserId`).
- `CanUpdate(caller, oldOwner, newOwner)`: `Matches(Update, caller, oldOwner)` and `Matches(Read, caller, oldOwner)` (the `USING`) and `newOwner == oldOwner` (the guard) and `Matches(Update, caller, newOwner)` (the `WITH CHECK`).
- `CanDelete(caller, owner)`: `Matches(Delete, caller, owner)` and `Matches(Read, caller, owner)`.
- `PermissionCaller` is `(CallerKind Kind, Guid? UserId, IReadOnlyList<string> Labels, bool Bypass)`; a bypass caller is allowed everything. `ICallerDatabase.Caller` gives the request's.
- A statement that also returns rows (`INSERT ... RETURNING`, `UPDATE ... RETURNING`) needs `CanRead` on the new row as well; the evaluator leaves that to the caller, as the Rows API must (handed to 31).

### Caller runner

`ICallerDatabase` (scoped, `Orvano.Infrastructure/Permissions/`):
- `PermissionCaller Caller { get; }`: resolved once per request from `ITenantContext` (actor, project), the `AnonymousProject` feature (guest project), `IEndUserClaims` (user ID, session, labels) and `CallerScopes` (`admin` for an agent).
- `Task<TenantTransaction> BeginAsync(CancellationToken)`: resolves the access and claims (AC-7), calls `ITenantDatabase.BeginAsync`, records the metric. `ProjectNotProvisionedException` passes through (the caller maps it to `project.not_found`).
- A request opens at most what its handler opens; the runner does not cache transactions.

### Guest access mark

- `.AllowsGuests()` adds `AllowsGuestsMetadata`; it does not add `IAllowAnonymous`, so every check keyed on that stays as it is for a signed in endpoint unless listed here. `AccessCoverage`: a `client` endpoint may carry `.AllowsGuests()`, never together with `.AllowAnonymous()`, and only with `.RequiresProject()`. `ScopeCoverage`: an `.AllowsGuests()` endpoint still needs exactly one scope mark.
- Each place that treats anonymous endpoints specially, and what an `.AllowsGuests()` endpoint does there:

| Place | Behaviour |
|---|---|
| Auth cookie `Identify` (`AuthStages`) | Never reads the session cookie, as for `.IgnoresSession()` |
| `UserTokenIdentifyStage`, the key stage | Read and check the bearer credential as on any non anonymous endpoint; a refusal is left as `RejectedCredential` |
| Auth `Authorize` | Answers a `RejectedCredential` first (`401`), then lets a request with no caller through; with a caller, every existing check (surface, scopes) runs |
| `ProjectStages` `Identify` | With no caller, resolves the header's project as for an anonymous endpoint (sets `AnonymousProject`) |
| `ProjectStages` `Authorize` | A guest with no header answers `project.required`, an unknown project `project.not_found`; a caller with its own project keeps it or answers `project.mismatch` |
| Rate limit, idempotency | A guest has no caller, so it counts in the anonymous tier and its idempotent answers are withheld, as for any anonymous request (spec 0006) |
| CORS | Unchanged: the `client` surface already carries the CORS mark |
| CSRF | Not reached: CSRF applies only to session callers, which never reach `client` endpoints |

- No production endpoint uses it in this feature; the probe endpoints do, and feature 31 is its first user.

### Flows

**Plan with `set_rules`**: shape (AC-2) → for the operation, look up the table in the working document (`table_not_found`); merge the given lists over the table's current rules; equal to the current rules `no_change`; compute warnings (AC-13); set the working table's rules; emit the eight or fewer statements. Everything else is spec 0028's plan.

**Apply**: unchanged (spec 0028): the planner runs again on the locked document; the policy statements run as `prj_<s>_owner` (the table owner, who may create policies); the new document with the rules is written in the same transaction.

**A tenant request** (feature 31 and the probes): the pipeline identifies the caller (or none on an `.AllowsGuests()` endpoint), resolves the project, checks the scope; the handler calls `ICallerDatabase.BeginAsync`, runs its parameterized statements, writes its events through `RunAsPlatformAsync`, and commits.

### API surface

No new endpoint. Changed bodies under `/v1/db` (spec 0028), all `management`:

| Name | Change |
|---|---|
| `migration.plan` | An operation may be `set_rules` with `table` and `rules` (`read`, `create`, `update`, `delete`, each a string array or `null`); `400` and `422` as AC-2 and AC-3 |
| `migration.get`, `migration.list`, `migration.apply` | Operations answer `rules` (`null` on other types); warnings may be `exposes` |
| `schema.get`, `table.get` | Each table answers `rules` |

Probe endpoints (test host only, `client`, `.AllowsGuests()`, `.RequiresProject()`): `GET /v1/test/rows/{table}` (`database.read`), `GET /v1/test/rows/{table}/{id}`, `POST` (`database.write`, body `{owner_id?, title}`), `PATCH /{id}` (`{owner_id?, title?}`), `DELETE /{id}`. Each runs one fixed parameterized statement through `ICallerDatabase` and answers the rows or the affected count; a `42501` (policy violation) answers `403` `test.rls_refused`.

### Error codes

None new. `db.migration_invalid` entries gain nothing new (`table_not_found`, `no_change` exist); shape errors use spec 0006's codes plus `duplicate` (spec 0028).

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Plan `set_rules` | Unchanged actions' lists | The table's `rules` in the working document (empty when missing) |
| Plan `set_rules` | Policy SQL | `RuleCompiler` from the merged lists, the project's schema and `api` role names (`ProjectSchema`) |
| Plan `set_rules` | `exposes`, `breaking` | The difference between the table's rules before and after the operation |
| Request | Access (rules or bypass) | `ITenantContext.Actor.Type`, plus `PermissionScopes.Admin` in `CallerScopes` for an agent; no caller is a guest |
| Request | Project | `ITenantContext.ProjectId`, or `AnonymousProject.ProjectId` for a guest |
| Request | `uid`, `labels` | `IEndUserClaims.Current` (`UserId.Value`, `Labels` read with the session, spec 0027) |
| Policy | Caller identity | `orvano_rls.uid()` and `orvano_rls.labels()` over `orvano.claims` |
| Policy | Row owner | The row's `owner_id` (set by the Rows API, feature 31) |
| Evaluator | Same as the policy | `ICallerDatabase.Caller` and the row's `owner_id` |
| Metric | `access`, `caller` tags | The resolved access and `PermissionCaller.Kind` |

### Key invariants

- Under rules, a caller's rows are exactly those the four policies allow, and the policies always equal the table's lists in the schema document.
- No tenant SQL for a request opens except through `ICallerDatabase`; only it and `MigrationApplier` call `ITenantDatabase.BeginAsync`.
- `orvano.claims` is written only by `ITenantDatabase.BeginAsync`, from `CallerClaims`, and every statement in a tenant transaction is written by Orvano (spec 0005); so the claims are trustworthy for the transaction's life. Feature 35, the first to run caller SQL, must keep it so (its own login, no `set_config`).
- A table with no rules is invisible to every caller under rules.
- The SQL and the evaluator agree on every action for every caller and row.
- Every literal in a policy comes from a parsed `UserId` or a format checked label.

### Security model

- Who changes rules: developers and admins, through a migration (spec 0028's role marks); server keys and app users cannot.
- Who skips rules: server keys (their scopes are the only limit, spec 0013), project members (their role marks are the only gate), agent tokens with `admin` (feature 38). Everyone else runs as `prj_<s>_api` under the four policies.
- Labels are read fresh per request (spec 0027), so a removed label or a block (which ends sessions) takes effect at the next request.
- Tenant isolation is unchanged: the role, schema and `search_path` are the project's (spec 0005), so rules only ever narrow what a project's `api` role already reaches.
- Known limits, documented: foreign key checks and cascades run as the table owner (handed to 31: check relation values readable); a unique index or a primary key collision (`23505`) also reveals that a hidden row with that value exists (handed to 31: answer it without naming the hidden row, and the docs say not to put a unique index on values that must stay secret); a create or update with `RETURNING` fails under Postgres when the new row is not readable, and an upsert (`ON CONFLICT DO UPDATE`) needs read and update on the existing row and create on the new one (handed to 31); `user:` IDs are not checked for existence.
- Claims are set only by `ITenantDatabase.BeginAsync`; `RunAsPlatformAsync` switches to the app login, which sees the same setting, so platform SQL never reads `orvano.claims`.
- `exposes` warnings make opening a table visible in every plan, to people and agents.

### Configuration required

None. No new options, secrets or environment variables.

### Observability

Meter `Orvano.Permissions`: `orvano.permissions.transactions` (counter, tags `access`: `rules`, `bypass`; `caller`: `user`, `guest`, `agent`, `api_key`, `account`). No per request log (the claims are not logged). The bootstrap logs one `Information` line when `orvano_rls` is ensured.

### Docs site

`/docs/database/permissions/`: the principals and actions, the owner rule, that update and delete need read, that a created row belongs to its creator or no one, a table with no rules is closed, who bypasses (keys, members, agents with `admin`), agents without `admin` and guests, labels taking effect at the next request, the `exposes` warning, the claims and `orvano_rls` functions (for reading policies in a SQL client), and the known limits (foreign keys, create with `RETURNING`). Sample `website/samples/typescript/set-table-rules.ts`, compiled in CI: from the console's origin it plans `set_rules` on `notes` (read and update and delete `owner`, create `users`, read also `label:admin`), prints the SQL and warnings, and applies it.

### Critical test scenarios

- Thread: plan and apply `set_rules` (read `owner` and `label:admin`), two users through the probes over HTTP, each sees only its own rows, a user holding `admin` sees both; `pg_policies` holds the exact expected text; schema answers `rules`, verifies **AC-1**, **AC-4**, **AC-7**, **AC-9**
- Principal shapes: each valid form, each invalid (quote, uppercase label, `user:` with a key ID, 51 entries, repeat, `rules` on `add_column`, all `null`), the stored order, verifies **AC-2**, **AC-15**
- Schema checks: missing table, `no_change`, new table in the same migration, rename keeps policies (`pg_policies`), drop removes them, old document without `rules`, verifies **AC-3**
- Policy text: `pg_policies` holds exactly the expected names, commands, roles and expressions for a mixed rule set; an empty read removes update and delete policies, verifies **AC-4**
- Semantics matrix: every principal against a guest, an agent, user A, user B with a label, rows owned by A, by B and by no one, all four actions, verifies **AC-5**
- Runtime: `orvano_rls` exists with exactly the five functions, `USAGE` to `PUBLIC`, refreshed after a body change on restart, a foreign owned schema stops startup; `has_schema_privilege(api or owner role, 'orvano_rls', 'CREATE')` is false and `CREATE OR REPLACE FUNCTION orvano_rls.uid()` as `prj_<s>_owner` fails; bad claims (`[]`, `"x"`, a non UUID `uid` against an `owner` rule, `labels` not an array against a `label:` rule) fail the statement; tenant roles cannot use `auth`, verifies **AC-6**
- Caller matrix: each caller type gets its role and claims; a `system` caller and a missing project throw; dry run rolls back, verifies **AC-7**, **AC-10**
- Guest mark: no credential runs as guest, a bad or expired token answers `401`, a missing project `404`, coverage tests refuse a missing scope mark, contract shape, verifies **AC-8**
- Isolation (adversarial): AC-9's list plus B guessing A's IDs, B updating with `owner_id` A, B deleting by a filter that matches A's rows, A's token on another project, verifies **AC-9**, **AC-15**
- Labels and users: add and remove `pro` between two requests with one token; `user:` rule for A only, verifies **AC-11**
- Equivalence: 2,000 generated cases, SQL and evaluator agree, updates that move `owner_id` included, verifies **AC-12**
- Ownership guard: under rules an update of `owner_id` (to another user, to null, from null) is refused with `42501` whatever the update rule; a server key and a member move a row, verifies **AC-5**
- Warnings: gaining `any`, gaining `guests`, losing a principal, new table, verifies **AC-13**
- Dry run and limits: a dry run apply leaves no policy; a viewer is refused; idempotent replay, verifies **AC-14**
- Pool reset: user then guest on one connection; `orvano.claims` reads `''` after commit, rollback, an aborted transaction and a dry run; a `set_config(` text default stays data, verifies **AC-15**
- Architecture: only `MigrationApplier` and `CallerDatabase` name `ITenantDatabase.BeginAsync` outside tests, verifies **AC-10**
- Contract and SDK checks, docs build, verifies **AC-16**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| 31. Rows API | Done in spec 0032: mark endpoints `.AllowsGuests()` and open every statement through `ICallerDatabase`; set `owner_id` to the caller on create (null for a guest) and never accept it from a rules caller (the policies and the guard refuse it anyway; answer a clear problem first); check a relation value is readable under the caller's rules before writing (a hidden parent answers as missing); a create or update whose new row the caller cannot read must not use `RETURNING` (answer without the row, or with the ID only, its call), and any upsert needs read and update on the existing row; answer a unique violation (`23505`) to a rules caller without naming the hidden row; map `42501` to its own problem; decide the actor of a guest's write in events and audit rows |
| 33. Table editor | Members bypass, so the grid shows every row; the viewer and developer role marks gate reads and writes |
| 34. Permissions page | Done in spec 0034: the Permissions tab reads `rules` from `schema.get`, send `set_rules`, show `exposes` and `breaking` warnings; the four lists and the principal grammar are the whole model |
| 35. SQL console | Must not let caller SQL change `orvano.claims` or run as a tenant role that trusts it (its own login per project; done by spec 0039) |
| 38. Agent tokens | Put `admin` (`PermissionScopes.Admin`) in `CallerScopes` for an `admin` token; actor type `agent`; nothing else changes here |
| 39. MCP `set_table_permissions` | Wraps one `set_rules` operation in a plan and apply; `exposes` warnings go back to the agent (done by spec 0035: it plans only, through `table.plan_rules`) |
| 43. Storage rules | Reuse `PermissionRules`, `Principal`, the evaluator and `RuleCompiler` (with its own owner column) for bucket rules |
| Realtime, functions | Check with `ICallerDatabase.Caller` and `PermissionRules.Allows` where no SQL runs |

## Build plan

1. The thread: `Permissions/` model with `owner`, `users` and `label:` only, `orvano_rls` runtime (with the owner guard) in the bootstrap, `set_rules` in validator, planner and document, `CallerClaims` and `ICallerDatabase` for users and keys, the probe endpoints, an integration test where two users see only their own rows, satisfies **AC-1**, **AC-4**, **AC-6**, **AC-7**, **AC-9**
2. Every principal and the full shape rules, normalization, merge semantics, `no_change`, `needs_read`, rename and drop, the ownership guard, old documents, satisfies **AC-2**, **AC-3**, **AC-5**
3. Guests and the caller matrix: `.AllowsGuests()` with its stages and coverage, guest, agent (test identify stage), `admin`, member and bypass paths, fail closed throws, the architecture test, metrics, satisfies **AC-7**, **AC-8**, **AC-10**, **AC-16**
4. The evaluator and the equivalence test; labels and `user:` reacting at the next request, satisfies **AC-11**, **AC-12**
5. Warnings, dry run, limits and the adversarial isolation suite (pool reset, injection shapes, cross project), satisfies **AC-9**, **AC-13**, **AC-14**, **AC-15**
6. Close: contract export and cases, SDK regeneration, the docs page and sample with the sidebar test, amendments to earlier documents, satisfies **AC-16**

## Consequences

**Good**:
- One rule language with one model, one compiler and one evaluator serves tables now and storage, realtime and functions later.
- Rules are reviewable plans with SQL and warnings, the same path the console, CLI and agents already use; history and staleness come for free.
- Every tenant request gets its access decided in one place, so a later service cannot forget the claims or pick the wrong role.
- Isolation is enforced by Postgres itself, so a bug in a later query builder cannot read rows the policies hide.

**Bad**:
- A rule change takes a migration (a plan and an apply), slower than flipping a switch, and leaves other open plans stale.
- Foreign key checks and cascades ignore rules; the Rows API must add its own check for relation values, and cascades still reach hidden rows.
- Server keys run as the owner role, which could run DDL if a future bug let caller text into their SQL; the defence stays "Orvano writes every statement".
- Every policy calls functions that parse the claims JSON; `(SELECT ...)` makes that once per statement, but very hot tables pay a small fixed cost.
- `user:` rules naming deleted users stay in the document until someone changes them.
- A new access mark (`.AllowsGuests()`) adds a third way an endpoint can treat a missing credential.

## Follow-up

- [x] Amend `docs/design/spec.md` (Permissions, Database), specs 0005, 0013, 0016, 0027 and 0028 as in *Where this spec changes earlier documents* (in `/develop`'s close)
- [x] Add "Rules on other columns" to the Database scope's Deferred list
- [x] Cross check (another model) applied: the label expression (`@>`, not `ANY` over a subquery), the ownership guard trigger and the two owner evaluator for updates, the guest mark ignoring the console cookie and its behaviour at every anonymous check, members only on management endpoints, `project.mismatch` and `project.required`, `needs_read`, precise warning rules, the unique index, upsert and `RETURNING` limits, `orvano_rls` ordering, ownership and privileges, claims trimmed to `type`, `uid`, `labels`, pool reset to `''`
- [x] `/sync`: the `ICallerDatabase` rule in root `AGENTS.md`, the `Permissions/` folder and `orvano_rls` in `server/AGENTS.md`
