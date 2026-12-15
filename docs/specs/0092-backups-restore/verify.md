# Verify: Backups and restore · spec 0092

Two kinds of runs back these steps.

- **The console run**: a real `orvano` from this checkout (`dotnet server/src/Orvano.Host/bin/Debug/net10.0/Orvano.Host.dll`) against a Postgres 17 container, with no Compose: a master key file, a setup token, breached password checks off, fresh `Storage__RootPath`, `Sites__RootPath`, `Functions__SourcePath` and `Backups__LocalPath` folders, `Backups__PgToolsPath` set to `tools/pgtools-docker`, `Console__RootPath` set to the built `console/out`, and `Executor__BaseUrl` pointing at a port where nothing listens. `ASPNETCORE_URLS=http://127.0.0.1:7693`, `Api__PublicUrl=http://localhost:7693`. The console is driven in a browser at `http://localhost:7693/console/`.
- **The Compose run**: `deploy/restore-test.sh` in direct mode (macOS), images built from this checkout under the tag `0.3.0-dev.rt1`, an S3 bucket on a local Versity gateway container. It passed in 175 seconds with no retry and left no `orvano-restore-test-*` container, network or volume behind.

Verified 2026-12-15 on `feat/backups-restore`, rebased on `3d016aa7`.

## UI / manual (the console run)

- [x] Claim the instance → the Setup check lands; Database and backups `Passed`: "PostgreSQL 17.12 connected. Nightly backup at 02:00 UTC to <the folder>, kept 7 days. The first backup has not run yet." → AC-19
- [x] Instance settings `#backups` → the Backups section with Schedule `0 2 * * * (UTC), next in 4 hours`, Kept in, Kept for 7 days, Last backup None yet, the off server note → AC-20
- [x] Back up now → "Backup started.", the row `Manual` `Queued`, then `Succeeded` 330 KiB with its expiry in 7 days and "The backup finished: 330 KiB."; Last backup now reads "now, 330 KiB" → AC-6, AC-9, AC-20
- [x] The folder holds `bkp_…/database.dump.orvbk` (starts with `ORVBK1`) and `manifest.json`, both mode `0600`, in a `0700` folder; the manifest holds `wrapped_key` and `master_key_id`, never a key → AC-3, AC-4
- [x] Restore… on the instance row → "Restore the instance", the safety backup note and `sudo orvano server restore --backup bkp_…` to copy, a command the CLI accepts → AC-20, AC-16
- [x] A new project's Backups page (`/console/project/database/backups/`, linked under SQL console in the Tables panel) → "No backups yet", since the instance backup predates the project → AC-21
- [x] Back up now there → "The backup finished: 6.2 KiB." and a `Project` row → AC-10, AC-21
- [x] A second row inserted, then Restore… → "Restore this project's rows", the dry run's "Tables whose rows are replaced: notes", a typed confirm of the project's name; Restore rows → a `Before a restore` row joins the list, and the table holds only the backed up row again → AC-11, AC-13, AC-21
- [x] ⌘K, "backup" → Backups, Back up now and Database backups → AC-22
- [x] `core.audit_events` holds `backup.requested`, `backup.started`, `backup.succeeded`, `db_restore.requested`, `db_restore.started` and `db_restore.succeeded` rows for these steps → AC-6, AC-13
- [x] The host log holds neither the master key, the admin password, the database password, the setup token nor a row's value → AC-26

## Commands (the Compose run)

- [x] Stack A claimed through Caddy; a project with a `notes` table and 3 rows, a user, a secret, a 70,000 byte file, a static site and a node22 function → AC-24
- [x] `server backup` to A's folder, then to the S3 bucket after switching `ORVANO_BACKUP_TARGET`; the manifest in the folder and the objects in the bucket → AC-2, AC-4, AC-14, AC-16
- [x] On A: a row deleted, the dry run, a real restore polled to `succeeded`, the row back and a safety backup listed; after a column is added the restore answers `409` `db_backup.schema_changed` and the rows stay → AC-11, AC-12, AC-13, AC-17
- [x] Stack B, fresh volumes, a new database password and executor token, A's master key: a wrong master key first answers `key_missing` and B stays unclaimed → AC-15
- [x] `server restore --from <A's folder>` on B: no safety backup on a fresh server; A's admin signs in through Caddy, the project and rows read back with A's key, the user is there, the secret is listed without its value, the file has the same SHA-256 and the site answers → AC-15, AC-16, AC-24
- [x] The function answers after its image is rebuilt (`function_build.rebuilt` in the audit log), `instance.restored` is in the audit log, and `backup.get` shows the restored backup → AC-18, AC-24
- [x] `server backups` on B lists A's S3 backup as usable; a second restore from the bucket, on a claimed server now, takes a safety backup and both are listed → AC-4, AC-15, AC-16

## Covered by tests, not by hand

- The nightly schedule, kinds, the run lock, `backup.in_progress`, retention and `backups.trim`, the failed run trim: `BackupEndpointTests`, `BackupRetentionTests`, `SchedulerTests` → AC-1, AC-6, AC-7, AC-9
- The fence: a backup holds it and the Storage, Functions and Sites file deletes wait and retry: `BackupRetentionTests`, `ImageRebuildTests` → AC-5
- A restore in process with rows and files, a changed file refused by the verify, the marker and `--abandon`, and an owner login without `CREATEDB` refused as `privileges` with nothing changed: `BackupRestoreTests` → AC-15. The CLI's handling of `newer_version`, `privileges` and `--into-empty`: `ServerBackupCommandTests` → AC-16. A backup from a newer version is not made for real anywhere, since its manifest is MAC'd under the master key
- Project backup and restore with the safety backup, other projects unaffected, the changed table refusal: `DbBackupTests`, `ProjectRowsRestoreTests` → AC-10 to AC-13
- The `503` `function.rebuilding` and `site.rebuilding` while a rebuild is queued, `source_missing`, the executor image lookup: `ImageRebuildTests`, `ImageLookupTests` → AC-18. In the Compose run the rebuild finished before the first call, so the `503` was not seen there
- The stream format, the wrapped data key and the MAC, a wrong key and a changed byte: `BackupCryptoUnitTests` → AC-3
- Roles, scopes, agents and the contract: `DbBackupTests` (a developer and an agent back up and list, only an admin person restores), `AgentTokenScenarioTests`, `RoleTests`, `ContractDocumentTests`, `McpConventionTests`, `McpToolTests` → AC-9 to AC-11, AC-25
- The CLI commands and their errors: `ServerBackupCommandTests`, `DbBackupTests` (CLI) → AC-16, AC-17. The `cli` mode of `restore-test.sh` (Linux, the real CLI as root) first runs in CI
- The console pages, their states and axe: `backups.spec.ts`, `db-backups.spec.ts`, `instance-settings.spec.ts`, `palette.spec.ts` → AC-20 to AC-22
