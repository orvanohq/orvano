# 0095. Upgrades and update notice: rationale

## Context

Orvano ships as Docker images pinned by `ORVANO_VERSION` in the server folder's `.env` (spec 0089). Until now an operator upgraded by editing that line and running `docker compose up`: the new `orvano` migrated the database at startup with nothing backed up first, nothing checking that the new version understood the old database, and no defined way back. Spec 0092 gave us an encrypted instance backup and a proven instance restore, and named this feature as the caller of its one backup engine.

Three forces shape the design. First, safety: an upgrade is the moment a self hoster is most likely to lose data, so the move must refuse what it cannot do before it changes anything, and a failure must leave a working server. Second, trust: self hosters choose Orvano partly to avoid a vendor watching their server, so an update check must not become telemetry, and must be easy to turn off. Third, the pre v1.0 migration rule (`server/AGENTS.md`): each schema keeps one baseline migration that is generated again on every change, so two alpha versions may disagree about a schema's history in a way no migration can bridge.

The scope's done line asks for `orvano server upgrade` (backup, pull, migrate, restart), a tested rollback (restore that backup and pin the previous tag), a console notice when an update exists, and `orvano server status` for health. Feature 101's gate later proves an upgrade from the last beta on a fresh server, so the proof here must be runnable against a released image too.

## Options considered

### Option 1: the CLI orchestrates on the server, using the images' own commands (chosen)

`orvano server upgrade` runs as root beside the Compose folder, like `server init` and `server restore`. The new image checks the database it would migrate (`instance status`), the old image takes the backup (`backup create --kind pre_upgrade`), the new image migrates in a one off container (`instance migrate`), and Compose starts the new stack. A failed migration restores the backup with the old image. The instance itself learns of new releases from GitHub's public list and shows them to admins.

**Pros**:
- Reuses spec 0092's backup and restore end to end; the backup is always made by the version a rollback runs.
- The migration runs as its own step, so a failure is caught before the new version serves anything and is rolled back with no data lost.
- Nothing reachable over HTTP can upgrade the server, and `orvano` keeps no Docker access.

**Cons**:
- Updating needs two commands (update the CLI, then upgrade), since the CLI carries the Compose files of its version.
- Downtime for the backup, the migration and the start.

### Option 2: the instance upgrades itself from the console

An admin clicks "Upgrade" and `orvano` pulls images and recreates its own containers through the Docker socket proxy.

**Pros**:
- One click, no shell.

**Cons**:
- `orvano` would need Docker access that spec 0053 deliberately gives only to the executor through an allowlisted proxy; a process cannot reliably replace and migrate itself and roll itself back.
- A web endpoint that can replace the server is a large new attack surface.

### Option 3: automatic updates (a Watchtower style agent)

A container watches the registry and replaces images when a new tag appears.

**Pros**:
- No operator action at all.

**Cons**:
- Surprises self hosters with changes they did not choose, takes no backup, ignores the migration path rule and has no way back.

### Option 4: a shell script in the deploy bundle

`upgrade.sh` beside `compose.yaml` runs the same steps in bash.

**Pros**:
- No CLI release needed to change the procedure.

**Cons**:
- A second implementation beside the tested CLI (spec 0092 put backups and restores in the CLI for this reason), weaker tests, and its own secrets handling.

For the update notice the options were: GitHub's releases list (chosen; public, no release change, works today), a static feed the release workflow publishes (better for rate limits, but the release workflow belongs to feature 98 now; a follow up), or no check at all (the operator watches GitHub; kept as the off switch).

For the way back the options were: restore the pre upgrade backup and pin the old version (chosen), or EF Core down migrations (rejected: the baselines carry hand written SQL that has no down, and a down migration that runs on real data is its own risk).

## Rationale

Option 1 is the only one that keeps both of Orvano's existing walls: no Docker access for `orvano` and no HTTP path to a server wide change. It also makes the backup trustworthy for a rollback by construction: `orvano` is stopped before the backup and stays stopped until the new version starts, and the backup is made by the old image, so the old image can restore it (spec 0092 refuses a backup newer than the image). That holds for every old image an upgrade can meet, because AC-7 refuses any version from before this spec (AC-8).

Running the migration as its own step, instead of trusting startup to migrate, turns the riskiest part of an upgrade into something the CLI can observe and undo: if `instance migrate` fails, no request was served by the new version and the restore loses nothing, so the rollback can safely run without asking. A start that fails after a good migration is different: the new version may have served writes, and a slow start may recover, so the CLI stops and lets the operator choose between `server status` and `server rollback`.

The migration path rule (`MigrationPath`) is the honest answer to the pre v1.0 baseline rule. Comparing the database's applied migration IDs with the image's own list tells apart a database that only needs new migrations, one a newer version migrated, and one whose schema was rebuilt in between. The CLI asks the new image before stopping anything, startup refuses the last two instead of failing inside EF Core, and the instance restore applies the same rule to a backup's manifest. Freezing baselines from the first beta tag (enrolled on feature 100) is what makes feature 101's "upgrade from the last beta" possible; doing it now would end the cheap rebuild workflow the alphas rely on.

The update check stores nothing, like spec 0091's setup checks, so it needs no table, writes no event and leaves no trace; it sends a fixed `User-Agent` without even the version, and the console's release link is built from the parsed version, so even a hostile feed cannot place a link or text in the console. Targeting the CLI's own version keeps the Compose files, the `.env` template and the images in step, the same rule `server init` already follows.

### Why the new files are staged

The cross check proposed a simpler path: swap the files and `.env` first, and run the old image's backup with `ORVANO_VERSION=<from>` in the process environment, which Compose prefers over the env file. It removes the staged folder and `upgrade.env`, but then the old image's backup runs under the new `compose.yaml`, whose settings, volumes or service shape may have changed in ways the old image does not expect, and a failure before the stop would need the swap undone. The staged files are used only for `pull` and `--no-deps` one off `orvano` containers under the same project directory and name, which read no relative bind, so the old stack runs untouched until the backup is done.

## References

- Spec 0092 (backups and restore): `BackupRunner`, `backup create|verify|restore`, the run lock, `orvano server restore`, `restore-test.sh`.
- Spec 0089 (install script and server init): the server folder, `.env`, `ServerStack`, the `docker` checks and `install.sh --no-init`.
- Spec 0091 (setup check): the in memory, single flight check pattern and the Projects notice.
- Spec 0053 (function sandbox): why `orvano` has no Docker access.
- `server/AGENTS.md`: the one baseline per schema rule until v1.0.
- SemVer 2.0.0, section 11 (precedence).
- GitHub REST API, "List releases" (`GET /repos/{owner}/{repo}/releases`) and its unauthenticated rate limit.
