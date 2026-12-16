# Review, feat/multi-databases (server half), 2026-12-15

**Reviewed by**: Sonnet 5.5 reviewer (author on another model)
**Scope**: about 199 server files under server/src and server/tests, branch vs main (merge base 2ef33c5f)
**Verdict**: Blocked

## Summary
The change adds multiple Postgres databases per project: one schema, one SQL login, one schema document and one migration history each, with a delete core shared by the DELETE endpoints and the approval target. The design is careful. The locks are ordered, names reach SQL only through ID based identifiers, and the db_meta tables sit behind the project wall. One real hole breaks the "an agent never deletes" rule on the server surface. One restore case can truncate data and load nothing.

## Blockers
### 🔴 An agent token can delete a database directly on the server surface, `server/src/Modules/Orvano.Modules.Database/Databases/DatabaseDeleteEndpoints.cs:87`
**Problem**: `database.delete` is mapped on the `server` surface with `.RequiresScope(ApiScopes.DatabaseWrite)` and no refusal for agents. In `AuthStages.cs` (lines 333 and 452) an agent token is refused on a `management` route without an `.AllowsAgents` mark, but on a `server` route it only needs the scope. So `DELETE /v1/databases/{name}?confirm={name}` with an agent token that holds `database.write` runs the delete at once. The spec (AC-8) and AGENTS.md say an agent never reaches `DELETE` and an agent's destructive change always waits for a person's approval. The test `An_agents_delete_waits_for_a_person_and_a_changed_schema_voids_it` only tries the management path (`/v1/db/databases/shop`), so it passes while the server path is open.
**Why it matters**: The whole `database_delete` approval can be skipped by calling the server twin. Every table and row of a database is lost with no person in the loop. Backups are the only recovery.
**Suggested fix**: Make the server delete refuse agent callers (answer `403 auth.forbidden`, as the management twin does), either through a new access mark the stage reads or by checking `tenant.Actor.Type == ActorType.Agent` at the start of `DeleteAsync`. Keep the key path as the spec allows. Add a test that an agent token with `database.write` gets `403` on `DELETE /v1/databases/{name}` and that the database survives.

## Major
### 🟠 Backup fingerprint ignores the database ID, so a delete and recreate of the same name restores nothing but still truncates, `server/src/Modules/Orvano.Modules.Database/Backups/SchemaFingerprint.cs:96` and `ProjectRowsRestore.cs:63`
**Problem**: The fingerprint hashes each database's name and its tables' columns, not its ID or schema name. Schema names are built from the ID (`prj_<s>_<d>`). If `shop` is deleted and made again, the new `shop` has a new ID and a new schema, but the same name. When its tables match the backup, the fingerprint matches. The restore then truncates the new schema's tables and runs `pg_restore --schema=<new schema>`. The dump only holds the old schema, so nothing loads.
**Why it matters**: A restore reports success while the old `shop` rows are not restored, and the current rows were just wiped (the pre restore safety backup is the only way back). That is silent data loss in the one flow people use to recover.
**Suggested fix**: Put the database ID (or schema name) in the fingerprint, so a recreated database no longer matches and the restore refuses with `schema_changed`. Add a test: back up, delete and recreate a database with the same tables, then confirm the restore is refused.

## Minor
### 🟡 A database name ending in a newline passes the app check and fails the database check with a 500, `server/src/Modules/Orvano.Modules.Database/Databases/DatabaseNames.cs:29`
**Problem**: `Grammar()` ends with `$`, which in .NET also matches before a final `\n`. `shop\n` passes `IsName` in `CreateAsync`. The insert then hits `ck_databases_name` (Postgres `$` does not do that) and throws, so the caller gets a 500 and not a `422 invalid_name`. Lookups with `%0A` also treat it as a valid shape. `ChannelName.DatabaseGrammar` already uses `\z`.
**Why it matters**: Wrong status for bad input, and two different grammars for one name.
**Suggested fix**: Use `\z` in `DatabaseNames.Grammar()` and add a unit case for a trailing newline.

### 🟡 A plan can be stored for a database that a concurrent delete just removed, `server/src/Modules/Orvano.Modules.Database/Changes/MigrationEndpoints.cs:246`
**Problem**: `PlanOperationsAsync` resolves the database name before the transaction, then reads the schema row without locking or checking that the database still exists. A delete that commits between the two leaves a `planned` migration row, a `migration.planned` event and an audit row for a database that is gone. Nothing links `db_meta.migrations` to `db_meta.databases` by key.
**Why it matters**: Orphan rows and a misleading event. Apply is safe (the record is found and refused as not found, or the schema is missing), and the trim removes the row at expiry.
**Suggested fix**: In the plan transaction, take `FOR SHARE` on the `db_meta.databases` row (skip it for `default`), or check it exists, so a delete either waits or the plan answers `db.database_not_found`.

### 🟡 No test for the delete refusals and the races the spec calls out, `server/tests/Orvano.IntegrationTests/DatabaseDeleteTests.cs`
**Problem**: `db.database_busy` (lock timeout against an open row write), `db.apply_in_progress` (delete against a running apply) and the approval void on a changed schema are the heart of AC-7 and AC-8, but only the happy delete, the member roles and the agent management path have tests. The create cap race has a test, which is good.
**Why it matters**: The lock order and the NOWAIT path are the riskiest code in the change and are unproven.
**Suggested fix**: Add tests that hold a row transaction or a schema row lock and assert the two refusals and their `Retry-After`, and that nothing changed after.

### 🟡 Backup takes the fingerprint and the schema list in two separate reads, `server/src/Modules/Orvano.Modules.Backups/Engine/BackupRunner.cs:313`
**Problem**: `FingerprintsAsync` computes the fingerprint, then reads the schema list from the catalog in a different connection. A database created or deleted between the two makes the manifest's fingerprint and its schema list disagree.
**Why it matters**: A later restore either refuses with `schema_changed` for a good backup or dumps a schema the fingerprint did not cover. Small window, safe failure.
**Suggested fix**: Read both in one transaction, or take the project's databases lock around the pair.

### 🟡 Database names are probed before any access check, `server/src/Modules/Orvano.Modules.Database/Rows/RowRequests.cs` (ResolveAsync)
**Problem**: The Rows API resolves the database name first, for guests and users too. A guest gets `db.database_not_found` for a name that does not exist and a different answer (table not found or forbidden) for one that does.
**Why it matters**: A caller with no rights can list a project's database names by guessing. The spec orders it this way (AC-11), so this is a note, not a defect.
**Suggested fix**: Accept it and say so in the docs, or answer guests and users with the same `404` for "no such database" and "no such table in it".

## Nits
- ⚪ `Databases/DatabaseDeletion.cs:88`, the catch for lock errors wraps the whole body, so a deadlock from a later statement (the schema drop) is reported as `db.database_busy` with the timeout text. The text is a little off for a deadlock.
- ⚪ `Databases/DatabaseDeleteApprovals.cs:76`, `int.Parse` on the `Retry-After` header text works but a typed value on the outcome would be cleaner.

## Strengths
- Identifier safety is solid: schema and role names come only from IDs, are checked by one regex, reject a database whose ID equals the project's (`SelfSuffixed`), and catalog lookups use an anchored regex, not `LIKE`.
- Each SQL login gets USAGE only on its own schema, and `DropRoleAsync` refuses any name that is not a SQL login shape. The delete drops the login before the schema, in one transaction with the metadata rows, the event and the audit row.
- Lock order is consistent across create, delete, restore and apply (project hold, databases advisory lock, schema row), with NOWAIT for the delete against an apply and a bounded `lock_timeout`.
- The create cap and name check run under the advisory lock, and a test runs two creates at once.
- The db_meta tables take the project wall, and the schema cache is keyed by project and database and dropped when the row is gone.

## Test coverage
The suite covers create, list, get, isolation between projects, per database SQL logins, startup repair, project delete cleanup, the cap race, events and resume, file columns and the agent approval on the management path. The gaps are: an agent on the server delete route (the blocker), the delete busy and apply refusals, a restore after a same name recreate, a trailing newline name, and a plan racing a delete.

## Resolution (2026-12-15, the building session)

- 🔴 Agent delete on the server surface: fixed. `database.delete` refuses an agent caller in the handler with `403` `agent.approval_required` (listed in its errors and the contract); `DatabaseDeleteTests` sends an agent token to `DELETE /v1/databases/shop` and checks the database is still there. AC-8 is amended to say so.
- 🟠 Fingerprint by name only: fixed. `SchemaFingerprint` hashes each database's `dbs_` ID after its name, so a database deleted and made again under its name changes the fingerprint (`ProjectRowsRestoreTests.A_database_made_again_under_its_name_changes_the_fingerprint`). AC-21 is amended.
- 🟡 Trailing newline: fixed. `DatabaseNames` matches `\A...\z`, with a unit test.
- 🟡 Plan for a deleted database: fixed. The plan transaction holds the database row `FOR SHARE` (`DatabaseStore.HoldAsync`), so a delete waits for it or the plan answers `404` `db.database_not_found`; tested in `DatabaseDeleteTests`.
- 🟡 No test for the refusals: added. `DatabaseDeleteTests` holds the database row (busy, `Retry-After: 5`) and the schema row (apply in progress) and checks nothing changed. The approval void on a changed schema was already covered.
- 🟡 Backup reads in two steps: fixed. `BackupRunner` reads the schema list on both sides of the fingerprint and keeps the pair only when they agree, three tries before the run fails.
- 🟡 Guest probing of names: accepted, as the spec orders it (AC-11). The answer is the same `404` for a missing database as for any unknown name.
- Nits: left as they are.
