# Review, feat/backups-restore (clients), 2026-12-15

**Reviewed by**: Sonnet 5.5 (author on another model)
**Scope**: about 45 client side files (cli, console, website, docs, AGENTS.md), branch vs origin/main
**Verdict**: Approve with nits

## Summary
The CLI commands, console pages, palette rows and docs for spec 0092 are careful and match the spec. Process arguments are always lists (never a shell). Every printed line passes the redactor and `Printable`. The typed confirm, `--yes`, `--json` and exit codes follow spec 0031. The JSON is source generated, so it is AOT safe. No blockers or majors; the findings below are edge cases, a few test gaps and one docs flow that was not exercised by hand.

## Minor
### 🟡 `chown` runs on any existing `ORVANO_BACKUP_PATH`, `cli/Orvano.Cli/Commands/Server/BackupFolder.cs:56`
**Problem**: `EnsureAsync` chowns the path to 1654:1654 on every backup, restore and init, even when the folder already existed and was not made by Orvano. Only a newly made folder gets mode 0700; an existing one with another mode is left as it is, although the docs say 0700.
**Why it matters**: pointing `ORVANO_BACKUP_PATH` at a shared folder such as `/var/backups` silently changes its owner. It is operator input and the run is root, so it is a footgun, not an exploit.
**Suggested fix**: chown only when the owner differs and the folder is empty or made here, or say so in the docs; consider repairing the mode as well.

### 🟡 The `db backup` and `db restore` poll has no bound and aborts on one transient error, `cli/Orvano.Cli/Commands/Db/DbBackupCommands.cs:198`
**Problem**: `FollowAsync` loops until `succeeded` or `failed`. A network blip or `5xx` while polling a running restore throws and exits non-zero, with nothing saying the restore keeps running on the server.
**Why it matters**: a script reads that exit as a failed restore, then runs it again or fails over, while the restore may still finish.
**Suggested fix**: on a poll error, say the restore continues and print `orvano db restores get <id>` (or the ID); optionally retry a few times and add an overall cap.

### 🟡 Console names a .NET config key, not the `.env` setting, `console/src/instance-settings/backups-section.tsx:140`
**Problem**: "Backups are off on this server (`Backups:Enabled` is false)... Turn them back on in the server's settings." A self hoster edits `ORVANO_BACKUPS_ENABLED` in `.env`. The CLI's `Disabled` hint and the docs use the env name; the setup-check docs use both.
**Why it matters**: the admin does not find the key the console names.
**Suggested fix**: name `ORVANO_BACKUPS_ENABLED` (and `.env`).

### 🟡 Restore button is a silent no-op while the project's name is not loaded, `console/src/database/backups/backups-page.tsx:201`
**Problem**: the dialog renders only when `projectName !== null`, but `Restore…` is enabled and sets `restoring` regardless. If `useProject` is loading or failed, the click does nothing.
**Why it matters**: an admin sees a dead button with no message.
**Suggested fix**: disable Restore (with a reason) until the name is known, or render the dialog with a loading or error state.

### 🟡 `notRestorableReason` falls back to "key" for every other reason, `console/src/database/backups/backups.ts:173`
**Problem**: when `restorable` is false and the schema matches and the backup has not expired, it always says the server no longer has the key.
**Why it matters**: any other server side reason (a newer version, an unfinished backup) shows a wrong, misleading sentence.
**Suggested fix**: use a neutral fallback ("This backup cannot be restored on this server.") unless the contract carries the reason.

### 🟡 Fresh server docs flow differs from what was run by hand, `website/src/content/docs/docs/operate/backups.mdx:96`
**Problem**: the documented order is `server init` (which claims the instance and may save SMTP sealed under a new key), then swap `ORVANO_MASTER_KEY`, then `docker compose up -d`, then restore. `verify.md` ran stack B with the old key from the start and unclaimed. The `up -d` is also not needed, since restore runs in a one off container and starts the stack itself.
**Why it matters**: the key swap and restart on a claimed instance is untested by hand. If startup or the setup check reads values sealed under the old key it can fail or warn before the restore. The safety backup is also taken here, unlike the tested run. The CI `cli` mode is the only proof, and it first runs in CI.
**Suggested fix**: run this exact flow once by hand (or confirm the `cli` mode does), then drop the `up -d` step if it is not needed.

### 🟡 CLI tests miss the input checks of `--from` and `BackupFolder`, `cli/Orvano.Cli.Tests/Server/ServerBackupCommandTests.cs`
**Problem**: no test for a relative `--from`, a `--from` holding `:` or `,`, or a path that is not a folder (`ServerBackups.Source`), none for `--into-empty` reaching the restore arguments, and none for `BackupFolder.EnsureAsync` refusing a link or a file. There is no test for a poll error or a poll that never ends in `DbBackupTests`.
**Why it matters**: these are the argument and mount safety checks; they are branching, security relevant logic.
**Suggested fix**: add short cases for each; the `FakeDocker` harness already exists.

## Nits
- ⚪ `cli/Orvano.Cli/Commands/Server/ServerBackups.cs:144`, `--from` is not checked for a symlink (`BackupFolder` refuses links for its own folder); Docker follows it, so it is only the root operator's own choice.
- ⚪ `cli/Orvano.Cli/Commands/Server/BackupLines.cs:46`, `Printable` strips control characters but not format characters (bidi overrides); text comes from the trusted image, so low risk.
- ⚪ `console/src/instance-settings/backups-section.tsx:277`, the button's accessible name ("Restore from the backup of ...…") does not start with its visible "Restore…" exactly; fine for most readers, but label in name tools may flag it.

## Strengths
- Process safety is consistent: every `docker` and `chown` call is an argument list, `--env-file` is always passed, `IsBackupId` re-checks every ID before it is printed or put in a command, and the image's output is only read as JSON lines (non JSON lines are dropped, never printed).
- The restore handles failure well: it leaves Orvano stopped, picks the next command from whether a safety backup exists (`NothingChanged`, rerun, `--abandon`), and `--abandon` refuses the other restore flags.
- `db restore` shows the dry run first, refuses agent tokens before any call, maps `backup.disabled` to exit 9 and keeps `--json` clean (progress on the notice channel).
- The console follows the project's conventions: `<When>` for times, shared states, `hasRole`, focus returned to the opener, status regions, the shared `TypeToConfirm` extended with `help` and `disabled`, and axe in every spec.
- The docs page's settings and variables match `deploy/.env.example` and `compose.yaml`, and the CLI commands and error codes it names exist with the right exit codes (5, 6, 8, 9).

## Test coverage
CLI: ServerBackupCommandTests (about 30 cases) cover argument lists, stopped versus running, the typed word, `--yes`, no terminal, redaction, failure by reason, dry run, `--abandon`, Linux only and the pinned commands; DbBackupTests cover follow, `--no-wait`, dry run, confirm, refusals and the agent block. Gaps are listed above (`--from` validation, `--into-empty`, `BackupFolder` checks, poll errors). Console: `backups.spec.ts` and `db-backups.spec.ts` cover roles, the dry run, the typed confirm, failure and refusal states, focus return and axe; the palette effects table is updated. The dialog's close during an active restore and the unloaded project name case are not covered.

## Resolution (the building session, after this review)

1. `BackupFolder`: the chown every run stays on purpose (the folder is Orvano's own, and a rerun repairs it); the mode is now repaired every run too, and the docs say the folder must be one of its own. Test: `An_existing_backup_folder_gets_its_mode_and_owner_back`.
2. `FollowAsync`: a read that fails after the client's retries keeps its code and exit and adds a hint that the backup or restore keeps running on the server. Test: `A_read_that_fails_while_following_says_the_restore_keeps_running`.
3. The backups off note names `ORVANO_BACKUPS_ENABLED` in `.env`.
4. Restore stays disabled until the project's name has loaded.
5. The fallback reason is the neutral "This backup cannot be restored on this server."
6. The fresh server flow: copy the folder, swap in the old master key without restarting, then restore (the restore stops and starts Orvano), matching `deploy/restore-test.sh`.
7. CLI tests added for `--from` refusals (relative, `:`, `,`, missing) and a backup path that is a file or a link; `--into-empty` was already covered.
- Nits not changed.
