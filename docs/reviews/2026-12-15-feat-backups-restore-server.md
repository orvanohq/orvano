# Review, feat/backups-restore (server side), 2026-12-15

**Reviewed by**: Sonnet 5.5 (author on another model)
**Scope**: ~142 server, deploy, CI and tools files (10.8k added lines), branch vs origin/main; console, cli, website, sdks and docs left to the other reviewer
**Verdict**: Changes requested

## Summary
Spec 0092 is implemented carefully. The encryption format, key wrapping, manifest MAC, restore ordering (verify, safety backup, recreate, restore, reconcile), the rows restore loader (whitelisted statements, owner role, one transaction) and the endpoint marks are sound, and nothing secret reaches logs, events, audit rows or answers in the paths I read. Two issues should be fixed before merge: a crash window in the instance restore that can drop the database with no safety backup, and an unconditional extra database round trip on every Next.js site request. The rest is minor hardening and test gaps. I did not run the test suite or the build.

## Major

### 🟠 A crash during the safety backup makes the rerun skip it, `server/src/Modules/Orvano.Modules.Backups/Restore/InstanceRestore.cs:61-73`
**Problem**: The marker is written (line 63) before the safety backup runs, with `SafetyBackupId = null`. A rerun reads that marker as non null and takes `marker is null` as false, so it skips `SafetyBackupAsync` and goes straight to `RecreateAsync`. A marker whose safety id is null also means "no claimed instance, none wanted", so the two cases cannot be told apart.
**Why it matters**: The guarantee of AC-15 is that no change is made to a claimed instance before a safety backup exists. A power loss, OOM kill or Ctrl-C during the safety backup (which can take hours) followed by the documented "run the same restore again" drops the live database with no safety copy. This is the one data loss path in the restore.
**Suggested fix**: Record in the marker whether the safety step has finished (for example a `SafetyDone` flag, or write the marker only after the safety backup succeeds, with the claim check repeated on rerun). A rerun with the step unfinished must take the safety backup again. Add a test that kills the run between the marker write and the safety backup end.

### 🟠 Every Next.js site request now opens a database transaction, `server/src/Modules/Orvano.Modules.Sites/Serving/SsrForwarder.cs` (new `RebuildingAsync`)
**Problem**: `RebuildingAsync` opens a connection and a transaction, sets the project wall and runs a `SELECT` for every SSR request, before any forward. `RouteCache` exists so the Sites host branch does no database read per request, and this bypasses it.
**Why it matters**: This is the public, unauthenticated hot path of every Next.js site (assets included, if they pass through the forwarder), for a state that is true only for minutes after a rare restore. It adds about four round trips per request and ties site availability and the pool to Postgres. It also leaves Sites with a new per request database cost the spec never accepted.
**Suggested fix**: Carry `rebuilding` in the cached route (refreshed at the route cache's 5 second interval), or hold an in memory set filled by the rebuild jobs and the restore walk. The 503 can lag by a few seconds.

## Minor

### 🟡 The fingerprints and newest migrations are read outside the dump's snapshot, `Engine/BackupRunner.cs:227-232,242`
`FingerprintsAsync` and `NewestMigrationsAsync` run before `pg_dump` takes its snapshot, and the fence does not stop migrations. A migration applied in between leaves the manifest's fingerprint different from the dumped schema. The effect is a false `schema_changed` refusal on a later project restore (or a COPY that Postgres refuses and rolls back), not corruption. Compute them with `pg_dump --snapshot` on an exported snapshot, or document the window.

### 🟡 Rows restore waits on `TRUNCATE` with no lock timeout, `Orvano.Modules.Database/Backups/ProjectRowsRestore.cs:93,138`
`CommandTimeout = 0` and no `lock_timeout`. A pending `ACCESS EXCLUSIVE` request queues every new query on the project's tables behind it, so a long open writer stalls the whole project's traffic until the job timeout (6 hours default). Tenant timeouts bound the writer in practice, but set `SET LOCAL lock_timeout` (for example 30 seconds) and fail with a stable reason so the admin can retry.

### 🟡 Delete jobs can run out of tries while a backup holds the fence, `Storage/Cleanup/StorageCleanup.cs`, `Functions/Cleanup/FunctionsCleanup.cs`, `Sites/Cleanup/SitesCleanup.cs`
Each retries every 5 minutes through `JobRetryException`, bounded by that job's own `MaxAttempts` (50 for `*.forget_project`, 20 for `sites.delete_files`). A backup of a large instance can outlast 20 tries (100 minutes) and the job is then dead lettered. The sweeps repair orphans later, but a project's rows and folder may stay. Make the fence retry not count against attempts, or raise `MaxAttempts` to cover `Backups:Timeout`.

### 🟡 Exclusive fence is a try lock with no writer preference, `Orvano.Infrastructure/Database/BackupFence.cs`, `BackupRunner.TakeFenceAsync`
`pg_try_advisory_lock` fails while any shared holder exists and is retried every 2 seconds for 10 minutes. A steady stream of overlapping delete jobs can starve the nightly backup into `fence_busy`. Delete jobs hold it briefly, so this is unlikely, but a long `sites.sweep` makes it plausible. Consider a short exclusive wait queue or a pending flag the delete jobs honour.

### 🟡 Ready Next.js source tars are kept without a bound and archived, `Sites/Cleanup/SitesCleanup.cs` (`'ready'` in the kept set)
Every ready deployment (previews included, up to 1,000 per site, 256 MB each) now keeps its source tar until the deployment row is deleted, and the `sites` archive carries all of them. Only production and alias deployments need a rebuild source (AC-18). Keep sources only for deployments a pointer or alias names, or cap the retained count.

### 🟡 Owner login now inherits every project's owner role, `Orvano.Modules.Projects/Provisioning/ProjectProvisioner.cs:333`
`GRANT <owner role> TO CURRENT_USER WITH INHERIT TRUE` lets any code on the owner login read all tenant tables without `SET ROLE`. The allow list limits who uses `OwnerDataSource`, and the spec chose this for a non superuser dump, so it is acceptable, but `ProjectWallTests`/`ProjectSqlLoginAllowListTests`-style tests do not pin it. Add a catalog test that only the owner login holds INHERIT, and that the app login keeps `INHERIT FALSE`.

### 🟡 `pg_dump`/`pg_restore` get no TLS file settings, `Orvano.Infrastructure/Database/PgTools.cs:122-130`
Only `PGSSLMODE` is mapped. A connection string with `Root Certificate`, `SSL Certificate` or `SSL Key` and `VerifyCA`/`VerifyFull` works for the app and fails for the tools. Map them to `PGSSLROOTCERT`, `PGSSLCERT`, `PGSSLKEY` (paths only) or refuse the combination at startup.

### 🟡 Upgrade leaves an unwritable backups folder, `deploy/compose.yaml` (bind mount `${ORVANO_BACKUP_PATH:-/opt/orvano/backups}`)
On an existing install that has not run `orvano server init`, Docker creates the folder root owned, and every nightly run fails `target_unwritable` until someone reads the setup check. The database setup check does report `FolderWritable`, so this is only a surprise on upgrade; mention it in the upgrade note or have the image's start check log it once.

### 🟡 Backup tables carry `project_id` outside the project wall, `Persistence/Migrations/20261215120000_InitialBackups.cs`
`backups.runs`, `run_projects` and `restores` hold `project_id` with no `EnableProjectWall`, which `server/AGENTS.md` requires, and `ProjectWallTests` was edited to allow it. The reason is stated in the migration and in `BackupTablesAllowListTests` limits access to the module's `Persistence` folder, and the run lock needs cross project reads, so I accept it, but it should appear as a named exception in `server/AGENTS.md` next to the pipeline tables.

### 🟡 Test gaps on the riskiest paths
- No test of the crash rerun that the first finding concerns (a marker with an unfinished safety backup); `BackupRestoreTests` covers the marker refusal and abandon only.
- `ArchiveRestore` has no test for a `..` or absolute entry, a symlink or hard link entry, or an entry in an excluded first level folder (the code looks right, it is unproven).
- The fence is tested only for Functions and Sites (`ImageRebuildTests`); the three Storage jobs (`storage.delete_blobs`, `storage.sweep`, `storage.forget_project`) have no fence test although spec "Verification" names `storage.delete_blobs`.
- No test that a project restore never runs while a backup holds the fence, or of the 503 while Sites rebuilds.

## Nits
- ⚪ `Engine/BackupManifest.cs`/`BackupKey.cs:153,176`: the manifest MAC label `orvano/backup/manifest/v1` and the file label `orvano/backup/{name}/v1` collide for a file named `manifest`; file names are fixed so there is no issue today, but prefix the labels (`mac/` and `file/`).
- ⚪ `Targets/LocalTarget.cs:158`: `CheckedName` throws `ArgumentException`, which `Classify` reports as `internal`; throw `BackupTargetException`. `S3Target.Key` has no name check at all (names come from the MAC checked manifest, so this is defence in depth).
- ⚪ `Restore/RestoreMarker.cs:36`: an unreadable marker returns a record with a default `BackupId`; the caller still treats it as "restore under way", which is right, but the default id could print as an all zero ID somewhere. Use null for the unknown case.
- ⚪ `Engine/BackupRunner.cs:129`: the data key is created before the row is marked running; a `StartAsync` failure skips nothing, but create the key after `StartAsync` returns true to keep the key lifetime short.

## Strengths
- The segment format is well built: per file HKDF keys, AAD binding backup ID and file name, a last segment flag in the nonce that catches truncation, constant time MAC compare, plaintext buffers zeroed, and the decrypted dump streams straight into `pg_restore` with no plaintext copy on disk.
- `PgTools` is tight: argument list only, a cleared environment with `PGPASSWORD` only for the child, stderr drained and discarded, and kill on cancel. Error text never reaches an answer or log.
- `ProjectRowsRestore` is a conservative loader: it accepts only `COPY` into a document table of the project's schema (rebuilt from checked identifiers, never the raw line), `setval` limited to the project's schema and a short list of skipped lines, inside one transaction under the schema row lock, with the fingerprint checked again after the lock.
- Verify before change is real (manifest MAC, per file size and SHA-256, key and version checks), the restore is idempotent from the recreate step on, and `ArchiveRestore` checks every entry through `SourcePaths`, refuses links and non regular entries, and re-checks the resolved path against the root.
- Endpoint marks, the agent refusal on restore, the one run lock plus the request lock, events with audit rows in the same transaction, and the S3 bucket guard against `Storage:S3:Bucket` all follow the spec 0092 bullet.

## Test coverage
Covered: the crypto unit tests (tamper, truncate, reorder), an encrypted backup restored in parts, a failing dump cleaning up, a full instance restore of rows and files with the backup rows reconciled, a changed file failing verify with nothing changed, a login without `CREATEDB` refused before any change, the start refusal while a marker exists, the rows restore (exact rows, sequences, fingerprint mismatch, Postgres refusal rolling back with no row value in the message), retention, endpoints, Functions and Sites fences and image rebuilds, and `ImageLookup`. The shell restore test runs a real stack A to stack B restore in CI. Missing: the items listed under "Test gaps" above; the safety backup rerun case is the important one.

## Resolution (the building session, after this review)

- **Marker before the safety backup (major): fixed.** The marker now records `database_changing`, set only after the safety step ends and right before the drop. A rerun skips the safety backup only when the run before reached the database; one that stopped earlier takes it again. An unreadable marker counts as changing. Test: `BackupRestoreTests.A_rerun_takes_the_safety_backup_again_unless_the_run_before_reached_the_database`.
- **`RebuildingAsync` on every request (major): no change.** It runs only inside the `ImageNotFound` catch in `SsrForwarder`, so a site whose image is there never reads the row. The extra read happens only on the failure path, for the minutes a rebuild takes.
- **`TRUNCATE` with no lock timeout: fixed.** `SET LOCAL lock_timeout = '30s'` around it; a busy table fails the restore with `timeout` and changes nothing. The console text for `timeout` names both causes.
- **pg tools and TLS files: fixed.** `PGSSLROOTCERT`, `PGSSLCERT` and `PGSSLKEY` follow the connection string's paths.
- **Backup tables outside the wall: fixed in `server/AGENTS.md`**, a named exception beside `core.data_keys` (its Backups row also wrongly said "behind the project wall").
- **Upgrade leaves a root owned folder: documented** on `/docs/operate/backups/` (run `sudo orvano server backup` once; the CLI fixes owner and mode).
- **Not changed, by choice:** fingerprints outside the dump snapshot (a false `schema_changed` refusal at worst, never wrong rows); fence retries against `MaxAttempts` and the try lock (the sweeps repair, and a stuck backup reports `fence_busy`); ready preview source tars (previews are served too, so a restore must rebuild them; their count is bounded by the deployment cap and the preview prune); the owner login's INHERIT catalog test, the `ArchiveRestore` traversal tests and the Storage fence tests (follow ups); the four nits.
