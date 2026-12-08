# Verify: Permission engine and RLS · spec 0030 · updated 2026-12-08

_Steps derived from spec 0030 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once: run the stack (`dotnet run --project server/src/Orvano.AppHost`), claim the instance, create a project and keep its ID for the `Orvano-Project` header, and create a table `notes` with a `title text` column through a migration (spec 0028). Calls go with the console session cookie and `Orvano-Csrf` on changes. No product endpoint reads rows yet (the Rows API is feature 31), so the row checks run in SQL: connect to the AppHost's Postgres as the owner login, then `BEGIN; SET LOCAL ROLE "prj_<s>_api"; SELECT set_config('orvano.claims', '<claims>', true);` with the claims a caller would get, and `SET search_path` to the project schema. The same checks run over HTTP with real access tokens in the integration tests named below.

## Commands

- [x] Plan `set_rules` on `notes` with `read ["owner","label:admin"]`, `create ["users"]`, `update ["owner"]`, `delete ["owner"]` → `201`, the operation answered with all four lists, `sql` with four `DROP POLICY IF EXISTS`, four `CREATE POLICY ... TO "prj_…_api"` and `CREATE OR REPLACE TRIGGER "orvano_owner_guard"`; apply → `200`; `GET /v1/db/tables/notes` answers the four lists; `migration.planned` and `migration.applied` with their audit rows, no other event → AC-1, AC-4
- [x] Plan with `create` left out → the answer keeps the current `create`; `delete: []` → empties it; the same lists again → `422` `db.migration_invalid` entry `no_change` → AC-1, AC-3
- [x] A body with `"Any"`, `"label:Pro"`, `"label:a'b"`, `"user:usr_bad"`, a repeat, 51 principals and `rules` on `create_table` → `400` `request.validation_failed` with every entry at once (`operations[0].rules.read[1]` style) → AC-2
- [x] `set_rules` on a missing table → `table_not_found`; `update ["owner"]` with `read []` → `needs_read` on `.rules.update`; `set_rules` on a table created earlier in the same migration works; `rename_table notes memos` keeps the rules and policies; `drop_table` removes both → AC-3
- [x] Lists come back in one order: `["label:b","owner","any","label:a"]` → `["any","owner","label:a","label:b"]` → AC-2
- [x] In Postgres, `pg_policies` for `notes` holds exactly `orvano_read`, `orvano_create`, `orvano_update`, `orvano_delete`, all permissive, to `prj_…_api`; `relforcerowsecurity` is false; the trigger `orvano_owner_guard` exists → AC-4
- [x] As `prj_…_api` with user A's claims: insert a row with `owner_id` A → works; with `owner_id` B → `42501`; with no owner → works under `create ["users"]`; B's claims read none of A's rows and update or delete zero of them; `UPDATE ... SET owner_id = B` on A's own row → `42501` from the guard → AC-5, AC-9 (`PermissionThreadTests`, `PermissionRulesTests`)
- [x] `\dn+ orvano_rls` → owned by the owner login; `\df orvano_rls.*` → `claims`, `uid`, `labels`, `bad_claims`, `guard_owner`, each with `search_path=pg_catalog, pg_temp`; as `prj_…_api`, `CREATE FUNCTION orvano_rls.x()` → `42501`; claims `'[1]'` or a `uid` that is not a UUID → the read fails, never allows → AC-6, AC-15
- [x] Restart `orvano` → the log line "The permission functions in orvano_rls are in place"; change `orvano_rls`'s owner to another role → startup stops naming it; give it back → starts → AC-6
- [x] `dotnet test --project server/tests/Orvano.IntegrationTests -- --filter-class Orvano.IntegrationTests.PermissionCallerTests` → guest, user, agent with and without `admin`, key and member each get the claims and access of AC-7; a guest with no `Orvano-Project` → `400` `project.required`, an unknown one `404`, a bad token `401`, a token with another project `403` `project.mismatch`, a stale console cookie ignored → AC-7, AC-8, AC-10
- [x] `contract/openapi.json`: the probe free contract shows `TableRules`, `TableRulesChange` and `rules` on `MigrationOperation` and `TableModel`; `AccessCoverage` and `ScopeCoverage` accept `.AllowsGuests()` (`RoleCoverageTests`, `ScopeCoverageTests` pass) → AC-8, AC-16
- [x] Read `label:pro` rule: a user without `pro` reads nothing; a server key sets `labels: ["pro"]` → the same token reads the rows on the next request; remove it → nothing again; `user:<id>` opens rows to that user only (`PermissionIsolationTests`) → AC-11
- [x] `PermissionEquivalenceTests` → at least 2,000 cases, evaluator and Postgres agree on every one → AC-12
- [x] A plan giving `read ["any"]` → an `exposes` warning ("Lets anyone, signed out visitors included, read notes."); a plan taking `owner` off `update` → `breaking`; every rule change on an existing table → `locks`; none needs `confirm` → AC-13
- [x] `Orvano-Dry-Run: true` on an apply → the envelope, no policy created; a viewer → `403` `auth.role_required` on plan and apply; rules that push `sql` past 200,000 characters → `limit_reached` → AC-14
- [x] One pooled connection: a user's transaction, then a guest's → the guest sees only guest claims; `current_setting('orvano.claims', true)` reads `''` after a commit, a rollback, an aborted transaction and a dry run; a text default holding `set_config(` stays text; a table with no rules answers nothing under rules → AC-15
- [x] `dotnet test --project server/tests/Orvano.ArchitectureTests -- --filter-class Orvano.ArchitectureTests.TenantAccessAllowListTests` passes → AC-10
- [x] `contract export --check` and `generate --check` → both current; `@orvano/management` has `TableRules` and `TableRulesChange`, the public SDKs are unchanged; the docs build shows `/docs/database/permissions/` after Tables and migrations and `samples/typescript/set-table-rules.ts` compiles; `orvano.permissions.transactions` counts by `access` and `caller` → AC-16

## Value sourcing

- [x] A table's `rules` → the schema document (`TableModel.Rules`), four empty lists when absent
- [x] The policy SQL → `RuleCompiler.Statements` from the merged, normalized lists in `MigrationPlanner`
- [x] `orvano.claims` → `CallerClaims.Of(PermissionCaller)`, built by `CallerDatabase` from `ITenantContext.Actor`, `IEndUserClaims` labels, `CallerScopes` and the endpoint surface
- [x] A user's labels → `IEndUserClaims`, read with the session on every request, never the token's `labels` claim
- [x] Rules or bypass → the caller kind: user, guest and agent without `admin` run as `prj_<s>_api`; key, agent with `admin` and member (management endpoints only) as `prj_<s>_owner`
