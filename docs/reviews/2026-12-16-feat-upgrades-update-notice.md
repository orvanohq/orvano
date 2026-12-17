# Review, feat/upgrades-update-notice, 2026-12-16

**Reviewed by**: Sonnet 5.5 reviewer pass (author on the same family, fresh context)
**Scope**: 90 files, branch vs main (generated files skimmed only; the CLI upgrade/rollback/status, UpgradeFiles, InstanceCommands, MigrationPath, DatabaseStartup, UpdateChecker, restore/backup changes, console notice and CI job read in full; the console section, docs page, `upgrade-test.sh` body and unit tests only skimmed)
**Verdict**: Changes requested

## Summary
The change is well structured and follows the spec closely: refusal order matches AC-11, the record is written after each step, the migration path rule is shared by startup, `instance migrate` and `backup restore`, and the update check's request is minimal (three headers, no redirect, no trace propagation, no decompression header). One state machine hole can leave the server stopped with no command that finishes or undoes the upgrade (resume after a crash during the backup step). Several smaller inconsistencies are listed below.

## Major
### 🟠 Resume after a crash in the backup step is refused with `backup_running`, leaving orvano stopped, `ServerUpgrade.cs:239` and `ServerUpgrade.cs:61-130`
**Problem**: Step 3 stops `orvano` and saves stage `stopped`; step 4 runs `backup create` in a one off container. If that container or the CLI is killed (Ctrl-C, lost terminal, OOM), `backups.runs` keeps a row with status `running`. The documented way out is "run `server upgrade` again", but the resume path runs the same `CheckStatus` as a fresh run, and `instance status` reports `backups.running = true` (`RunStore.AnyOpenAsync` counts `queued`/`running`), so the resume stops with `cli.upgrade_blocked` (`backup_running`). The row is only failed by `BackupCleanup.FailInterruptedAsync`, which runs when a later backup takes the run lock, i.e. inside the very backup step the resume is refused before reaching. Nothing else reaps it while orvano is stopped.
**Why it matters**: orvano stays down. `server init` refuses while the record says `running`, `server rollback` refuses a `running` record (`no_upgrade`), and `upgrade` refuses. The only way back is hand editing `upgrade.json` or `docker compose up`, which the output never says.
**Suggested fix**: On a resume at stage `stopped` or `backed_up` (and in `RollbackAsync` before the restore), do not treat an open run as `backup_running`; let `backup create` reap it (it takes the run lock and calls the cleanup), or have `instance status` report a run as running only when the run lock is actually held. Add a FakeDocker test of a resume whose status says `backups.running` at stage `stopped`.

## Minor
### 🟡 Added settings and secrets are generated twice, `ServerUpgrade.cs:137` and `ServerUpgrade.cs:422`
`Additions` calls `ServerEnv.NewSecrets()` once for the staged `upgrade.env` (used for the pull and `instance status`) and again at the swap for the real `.env`. The two differ for any generated-secret name. Only the first set is added to the redactor, so the secret that actually lands in `.env` is never registered with it (it is not printed today, but AC-23 relies on the redactor as the backstop). Compute the additions once, keep them in the run, and register them all.

### 🟡 `FinishStartAsync` reports `migrations_applied: 0`, `ServerUpgrade.cs:297-308`
A rerun after `start_failed` prints and returns 0 applied even though the upgrade applied migrations. Keep the count in the record (or omit it) so `--json` is not wrong.

### 🟡 Automatic rollback silently continues without the old files, `ServerUpgrade.cs:512-515`
`RollBackAsync` skips `RestorePrevious` when `previous/<from>/` is missing, then pins `from` with the new `compose.yaml` still in place and starts the old images with the new Compose file. Fail with `cli.rollback_failed` (backup id and restore command) instead.

### 🟡 Ctrl-C during step 6 leaves the migrate container running, `ServerStack.cs` (`RunTimedCommandAsync`)
Only a timeout removes the named container; cancellation by the user kills the client and the container may keep migrating. A resume then starts a second `instance migrate`, which only the advisory lock serializes. Remove the named container on any cancellation.

### 🟡 `SavePrevious` can trim the folder it just wrote, `UpgradeFiles.cs:155-162`
It keeps the three highest versions, not the three newest saved. After a rollback chain with higher versions already present, the `from` folder can be the one deleted. Always keep `from`.

### 🟡 Pre-lock checks, `ServerUpgrade.cs:40-134`
The record, local changes and service health are read before the folder lock is taken (line 169). Two concurrent runs can both pass them. Take the lock first, then check.

## Nits
- ⚪ `ServerUpgrade.cs:179` stages `compose.yaml` and `Caddyfile` that the staged runs never read (they only use the staged compose via `--file`); the Caddyfile copy is dead weight.
- ⚪ `ServerRollback.cs:104` maps every verify failure other than `expired` to `backup_missing`; an old image without `verify` gives a misleading reason.

## Strengths
- The refusal order, the record after each step and the keep-backup-only-while-stopped rule on resume are implemented as the spec says, and the `.env` rewrite never touches existing secrets.
- `MigrationPath` is one pure classifier reused by startup, `instance migrate`, `backup restore` and the fingerprint test; startup refuses before EF touches the database.
- The update check is leak tight: three fixed headers, no redirect, no trace propagation (`ActivityHeadersPropagator = null`), no decompression, capped body, log line with code and status only, link built from the parsed version.
- The proof script avoids `grep -q` on pipes and cleans up in a trap.

## Test coverage
Extensive: unit tests for the checker and version rules, integration tests for status and `instance` commands, 637 lines of FakeDocker CLI tests, Playwright for the console and the Compose proof. Not covered as far as read: the resume-after-crashed-backup path above, a missing `previous/<from>/` during the automatic rollback, and user cancellation during migrate.
