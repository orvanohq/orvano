# Verify: Platform data model & tenancy · spec 0005 · updated 2026-11-29
_Steps derived from spec 0005 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

## UI / manual
- [x] Build the docs site and open `/docs/concepts/ids/` → the prefix table, both error codes and the `parse-id.ts` sample show; axe finds no violation in light or dark → AC-17
- [x] Open `/docs/concepts/project-isolation/` → the page renders and sits under Concepts in the sidebar → AC-17
- [x] Read `deploy/README.md` → it says the second login exists, needs no setting, and how to restore → AC-17

## Commands
- [x] `dotnet test --project server/tests/Orvano.UnitTests` → TypeID vectors, round trip, sort order, zero value and first character above `7` refused, registry of eleven unique prefixes with no `ork`/`ora` → AC-1, AC-2
- [x] `dotnet publish cli/Orvano.Cli -c Release -r <rid>` → succeeds with no trim or AOT warning → AC-4
- [x] Map a test endpoint with a `ProjectId` route parameter; send a `key_` ID → `400` `id.wrong_type` naming both kinds; send `PRJ_…`, a short value and `ork_…` → `400` `id.invalid`, with the value never echoed; send a bad integer → `400` `request.invalid`, never `500` → AC-3
- [x] Start on an empty database → `core` and `projects` exist with `outbox_events`, `audit_events`, `organizations`, `projects`; every name snake_case, every ID column `uuid`, an `__ef_migrations_history` per schema → AC-5
- [x] Inspect `pg_roles` for `<owner>_app` → `LOGIN NOINHERIT`, no superuser, `CREATEROLE`, `CREATEDB`, `REPLICATION` or `BYPASSRLS`; `deploy/compose.yaml`, `deploy/.env.example` and the AppHost unchanged; the architecture test for the `OwnerDataSource` allow list passes → AC-6
- [x] Run the whole integration suite with the fixture's owner (a plain login with `CREATEROLE`) → all green → AC-7
- [x] Start twice on the same database and snapshot roles, memberships and ACLs before and after → identical; start two hosts at once on an empty database → no error, one app login, one migration row → AC-8
- [x] Pause Postgres, then start → `/healthz` `200`, `/readyz` `503`, the provisioner and tenant transaction throw `DatabaseNotReady`; unpause → `/readyz` `200` with no restart → AC-9
- [x] Start with a wrong owner password, a missing database, a conflicting `core.outbox_events`, or the app login given `CREATEDB` → one `Critical` log naming the cause, exit code `1` → AC-9
- [x] Create a project → row, `prj_<id>_owner` and `prj_<id>_api` (no login, no inherit), schema, one `project.created` outbox row and one audit row; make the outbox fail → none of them exist; create `Shop` then `shop` in the same organization → refused, nothing created → AC-10
- [x] In a tenant transaction for project A under either role: read or write B's schema, read `projects.projects` or `core.*`, create in `public` → permission error; A's `api` role cannot create a table, A's `owner` role can → AC-11
- [x] In a tenant transaction check role, `orvano.project_id`, `orvano.claims`, `search_path`, statement timeout and lock timeout; after commit and after rollback, the same pooled connection shows none of them; `pg_sleep` past a shortened rules timeout is cancelled → AC-12
- [x] On a probe table with `EnableProjectWall`: with A set only A's rows show and an insert for B fails; with nothing set reads and writes fail with `OR001`; a single row EF Core `SaveChanges` is walled; the catalog convention query finds no unwalled table and flags a deliberate bad one → AC-13
- [x] Call either writer with no transaction or another connection's transaction → `InvalidOperationException`; roll back → no rows; as the app login `SELECT`, `UPDATE`, `DELETE`, `TRUNCATE` on both tables fail; inside a tenant transaction a direct insert into `core` fails while the writer succeeds and `current_user` is the tenant role afterwards → AC-14
- [x] Drop the app login and the project roles (`REASSIGN OWNED`, `DROP OWNED`, `DROP ROLE`), restart → same attributes, memberships and grants; the project's table is owned by `prj_<id>_owner` again; a tenant transaction reads it → AC-15
- [x] Start with log level `Debug` (Npgsql included) on a database where the password must be set → no log line holds the derived password, the owner password or `SCRAM-SHA-256$`; a second start sends no `ALTER ROLE` and no password; an owner connection string with no password stops startup naming `ConnectionStrings:orvano` → AC-16

## Value sourcing
- [x] Change the owner password and restart → the app login's password follows it (set again with a verifier), and no request login breaks → Ensure app login: Password
- [x] Set `Database:RuntimeRole` → that name is used as the app login and in every project grant → Create project: app login named in the grants
- [x] Vary `Database:Tenant:RulesStatementTimeout`, `BypassStatementTimeout`, `LockTimeout` → `current_setting` in a tenant transaction follows each, per access mode → Begin tenant transaction: timeouts
- [x] Begin with `TenantAccess.Rules` then `TenantAccess.Bypass` → role is `prj_<id>_api` then `prj_<id>_owner` → Begin tenant transaction: role
- [x] Pass `claimsJson` and then `null` → `orvano.claims` is the JSON, then `{}` → Begin tenant transaction: claims
- [x] Set a different actor (`system`, `account`) in `ITenantContext` → `actor_type`, `actor_id`, `actor_name` on the outbox and audit rows follow; reading the actor before it is set throws → Any write: actor
- [x] Set `ProjectId` on the EF Core scope's `ITenantContext` to A, then B → the walled rows seen follow → EF Core transaction: `orvano.project_id`
- [x] Create with name `  Shop  ` → stored, event payload and audit `diff` hold `Shop`, audit `target_id` is the prefixed project ID → Create project: name, payload, diff, target_id
- [x] Compare `created_at`, `updated_at` and both `occurred_at` values for one create → all from one `TimeProvider` read, in UTC → Create project: times

## Acceptance-criteria coverage
- AC-1 … unit tests step · AC-2 … unit tests step · AC-3 … test endpoint step · AC-4 … CLI publish step · AC-5 … empty database step · AC-6 … app login step · AC-7 … plain owner suite step · AC-8 … twice and two hosts step · AC-9 … paused Postgres and fatal steps · AC-10 … create project step · AC-11 … isolation step · AC-12 … tenant settings step · AC-13 … probe wall step · AC-14 … writers step · AC-15 … restore step · AC-16 … Debug logs step · AC-17 … the three docs steps
- Automated today in `server/tests/Orvano.UnitTests`, `Orvano.IntegrationTests` (`TenancyTests`, `ProjectWallTests`, `IdBindingTests`, `DatabaseStartupTests`, `StartupFailureTests`, `DatabaseUnavailableTests`), `Orvano.ArchitectureTests` and `website/tests/docs.spec.ts`
