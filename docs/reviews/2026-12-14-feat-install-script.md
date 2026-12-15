# Review, feat/install-script, 2026-12-14

**Reviewed by**: Claude Sonnet 5.5 (author on an unspecified model)
**Scope**: 44 files, branch vs origin/main
**Verdict**: Changes requested

## Summary
Adds `deploy/install.sh` (POSIX installer), the `orvano server init` command (folder, secrets, Compose start, claim over the Docker network, SMTP), release stamping, a fresh-distro CI harness and docs. The design is careful: the checksum is verified before the binary runs, Docker's apt key is pinned by fingerprint, secrets pass a redactor, files are written temp-then-move at 0600, and the claim goes to the container's own address with no published port. One real side-effect bug in the folder handling needs fixing before merge; the rest is minor.

## Major
### 🟠 An existing, non-empty `--dir` is chmod'ed to 0700 and gets a lock file before the "not empty" refusal, `cli/Orvano.Cli/Commands/Server/ServerInit.cs:185-191` (`ServerFolder.cs:96-103`)
**Problem**: `WriteFiles` calls `folder.EnsureFolder()` (creates the folder and `SetUnixFileMode(Dir, 0700)`), then `folder.Lock()` (creates `.init.lock`), and only then checks `HasEnv || !HoldsOnlyOwnFiles()` to refuse with `server_dir_not_empty`. A fresh run with `--dir /srv` (or any existing folder that holds other data and no `.env`) fails, but only after the folder's mode was changed to 0700 and a stray `.init.lock` was left there.
**Why it matters**: A refusal that is supposed to leave the machine untouched changes permissions on an arbitrary directory as root (other services or users may lose access). The failure path does not undo it.
**Suggested fix**: Run the emptiness and `.env` checks before any chmod or lock creation (create-and-chmod only when the folder did not exist, or when it holds only this command's own files), or take the lock in the parent and apply the chmod after the check passes. Add a test that a refused non-empty folder keeps its mode and gains no file.

## Minor
### 🟡 A failed `up` is hidden behind a 10 minute wait, `cli/Orvano.Cli/Commands/Server/ServerStack.cs:64-97`
**Problem**: When `up` fails but some services already exist (for example caddy created but port 80 taken between the probe and `up`, or a failing container), `upError` is only thrown when no service exists. Otherwise the loop polls until the 600 s deadline and reports only "caddy was not healthy", dropping the real `upError`. The re-run of `up` only happens for services Compose never created.
**Why it matters**: A user waits 10 minutes and loses the actual cause.
**Suggested fix**: Keep the last `up` error and add it to the timeout error, or stop early when `up` failed and the same set of services does not change.

### 🟡 Lock failures of any kind are reported as "server busy", `cli/Orvano.Cli/Commands/Server/ServerFolder.cs:118-120`
**Problem**: `catch (IOException)` turns a full disk, a read-only file system or a permission problem into `cli.server_busy`. Only a sharing violation means another run holds the lock.
**Suggested fix**: Map only the sharing/lock case (HResult or `FileShare` conflict) to `ServerBusy`; let other I/O errors surface with their own message.

### 🟡 `fresh` is decided before the lock, so a second concurrent run can fail with the wrong error, `cli/Orvano.Cli/Commands/Server/ServerInit.cs:45,191`
**Problem**: Two runs both see no `.env`. The loser either gets `server_busy` (fine) or, if it takes the lock after the winner finished, `server_dir_not_empty` instead of treating the folder as an existing install.
**Suggested fix**: After taking the lock, re-read whether `.env` exists and switch to the rerun path if it does.

### 🟡 A fresh install silently overwrites an existing `compose.yaml` and `Caddyfile`, `cli/Orvano.Cli/Commands/Server/ServerFolder.cs:128-130`, `ServerInit.cs:215-217`
**Problem**: `HoldsOnlyOwnFiles` accepts a folder with no `.env` but with `compose.yaml` or `Caddyfile`, and fresh mode then overwrites both. An operator who lost or moved `.env` (with a customised Compose file) gets the Compose file replaced, and a new database password against an existing `postgres` volume is already guarded only by the Docker project check.
**Suggested fix**: Treat a differing existing `compose.yaml` or `Caddyfile` as "not empty", or move it aside to a dated backup.

### 🟡 `--admin-password-file -` cannot work through the installer, `deploy/install.sh:295-298`
**Problem**: With a terminal the installer `exec`s with stdin redirected to `/dev/tty`, so `-` reads the keyboard rather than the caller's pipe. Without a terminal (cloud-init) stdin is the already consumed script pipe, so `-` reads EOF. The usage text advertises `-` as an option of `server init`.
**Suggested fix**: Document that the installer needs `--admin-password-file <path>`, or refuse `-` in the script with a clear message.

### 🟡 The AC-17 process argument check in the harness proves nothing, `deploy/install-test.sh:278`
**Problem**: `ps -eo args` runs after `server init` has exited, so it can never show an argument of that run. The check passes whatever the CLI passes to `docker`.
**Suggested fix**: Sample `ps` in a background loop on the server during the init, or assert the argument lists in the unit tests only and drop the claim from the harness.

### 🟡 The redactor hides exact strings only, `cli/Orvano.Cli/Commands/Server/Redactor.cs:18-47`
**Problem**: Values shorter than 6 characters are not masked, and encoded forms (URL encoded, JSON escaped) of a password containing `"`, `\` or non-ASCII characters are not. SMTP passwords have no minimum length and may be short.
**Why it matters**: Low probability (error text rarely echoes the password), but the property is promised as absolute in AC-17.
**Suggested fix**: Also add the JSON-escaped and URL-encoded forms of each secret, and state the 6 character limit in the docs.

## Nits
- ⚪ `deploy/install.sh:268` `-h` is consumed by the installer; a future `server init -h` never reaches the CLI. Match `--help` only.
- ⚪ `deploy/install.sh:101,218` with `ORVANO_DOWNLOAD_URL` the archive and `SHA256SUMS` come from the same origin, so the checksum guards transport only. The header says so for the default; one sentence about mirrors would help.
- ⚪ `deploy/install-test.sh:152` the harness leaves the pulled Postgres, proxy and Mailpit images behind; fine for CI, but the header says it removes "everything it makes".

## Strengths
- Installer order is right: whole script runs in `main` on the last line, checksum and exactly-one-line match before the binary is executed, version printed and compared, atomic `mv` of a staged file, trap that cleans only its own temp folder and staged file.
- Docker apt key is verified by fingerprint before apt trusts it, and the repository file is removed when the codename is unsupported.
- `.env` is created with mode 0600 at creation (`UnixCreateMode`) and chmod'ed again before the move, so there is no umask window; links are refused for the folder and each file.
- The claim uses the container's own address on the `edge` network found by labels, with validated names in the inspect template, no proxy, no redirect, no cookie jar; no port is published.
- The Docker environment is scrubbed of `ORVANO_*`, `COMPOSE_*` and `POSTGRES_*`, and all Compose output goes through the redactor.
- CI cleanup in the harness is scoped by `orvano-install-test-*` names and labels, and retags are tracked and removed only when this run made them.

## Test coverage
Well covered: the CLI has about 800 lines of command tests plus asset tests and a fake Docker, the shell refusals run under dash and bash with stubs, `release-install.sh` is tested for the one-line diff, and the fresh-distro harness covers the tampered archive, rerun idempotence, modes and the secret scan of logs. Not covered: the refusal-must-not-touch-the-folder case (Major above), the `up` failure with partly created services, and the wrong-error case for a lock taken after another run finished.

## Resolution (author, 2026-12-14)

Each finding was checked against the code before any change.

- 🟠 Non empty folder changed before the refusal: fixed. A fresh run now refuses a folder holding anything but the lock and this command's own leftovers right after the checks, before any prompt, chmod or lock (`ServerInit.cs`). `A_folder_with_other_files_is_refused` now asserts the folder keeps its mode, gains no file and Docker never pulls; a new test proves no prompt is asked. AC-10 in the spec says so.
- 🟡 Failed `up` hidden behind the wait: fixed. The deadline error now ends with `docker compose up said: <its last line>`, redacted (`The_deadline_keeps_the_error_of_a_failed_up`).
- 🟡 Every lock failure reported as busy: fixed. Only a held lock is `cli.server_busy`: errno `EWOULDBLOCK` as .NET reports it (11 on Linux, checked in the .NET 10 SDK container; 35 on macOS) or a Windows sharing violation. Any other I/O error surfaces as itself.
- 🟡 `fresh` decided before the lock: fixed. A fresh run that finds `.env` under the lock (another run finished first) answers `cli.server_busy` with "or set it up while this one ran", and running again takes the rerun path.
- 🟡 A fresh install overwrites `compose.yaml` and `Caddyfile`: kept, by design (AC-10). With no `.env`, those two are this command's own leftovers of a run cut short, and the folder of an operator who lost `.env` still holds Docker state, which `cli.server_state_exists` refuses first.
- 🟡 `--admin-password-file -` through the installer: documented on `/docs/start/install/` (give a path; under `curl | sudo sh` standard input is the download).
- 🟡 The harness's process argument check: fixed. A background loop samples `ps -eo args` five times a second while init and its rerun run, and the check fails unless it saw `orvano server init` and `docker compose` running.
- 🟡 Redactor: improved. It also holds each secret's JSON escaped (default and relaxed) and URL encoded forms (`The_redactor_hides_the_json_escaped_and_url_encoded_forms_too`). The 6 character floor stays, and AC-17 now states it (only an SMTP password can be that short).
- ⚪ `-h`: kept, so `sh install.sh -h` prints the script's help as users expect; `orvano server init --help` covers the CLI. ⚪ Mirror sentence: added to the script's header. ⚪ Harness images: the header now says the pulled public images stay in the Docker cache.
