# 0092. Backups and restore: rationale

## Context

Orvano holds every tenant's data on one server: the platform tables and every project's schema in one Postgres database `orvano` (each project is a schema `prj_<s>` with three roles), uploaded files, function sources and site files in three local folders (`orvano-storage`, `orvano-functions`, `orvano-sites`), and, on the S3 storage backend (spec 0047), file bytes in a bucket the operator runs. Secrets and data keys in the database are sealed by the master key (spec 0009), which lives only in `.env` or a key file. Until now the only backup advice was a line in the README and the setup check's `connected_no_backups` note: back up the database, the volumes and `.env` by hand.

The design spec promises a nightly backup of Postgres and local files, to a local folder or S3, kept 7 days, with `orvano server backup|restore` and `orvano db backup|restore`, and the console's Instance settings and Database pages list "backups and restore". Feature 95 (upgrades) needs one backup entry point to call before every upgrade, and the v1.0 gate requires backup and restore to pass on a fresh server.

The forces: backups copy every tenant's data and, done carelessly, key material, so a copied backup must be harmless; a restore overwrites a live instance, so it must be deliberate, reversible and impossible to start from the web by accident; the `orvano` image is chiseled (no shell, no package manager, no `RUN` in its final stage) and runs read only; the executor never joins the data network; the S3 store's startup check must keep passing after a restore; and the restore must be proven, not assumed, which means an automated test on a fresh stack. Without this feature a disk failure loses everything, and feature 95 cannot ship a safe upgrade.

The product decisions, made with the maintainer on 2026-12-15: a backup never holds the master key (a restore needs the same key in `.env`); backups are encrypted with a key derived from the master key; the console restores a project's database online but shows only the command for an instance restore; files are copied in full each night; a project restore brings back rows only and needs the same schema; S3 backups use their own bucket settings; developers and agents may back up a project, only admin people restore; every restore first backs up what it replaces; and function and Next.js images are rebuilt automatically after a restore.

## Options considered

### Option 1: host side backups from the CLI and a cron entry

`orvano server init` installs a systemd timer that runs `orvano server backup` nightly on the host, which calls `docker compose exec postgres pg_dump` (the Postgres image already has the tools) and `docker run` with the volumes to tar the files; the CLI writes status to a file.

**Pros**:
- No new binary in the `orvano` image; the Postgres image's own tools.
- The host sees everything (volumes, `.env`).

**Cons**:
- Orvano itself does not know when the last backup ran, so the console and setup check need a second channel (a status file read through a mount, or the CLI posting to the API with a credential it does not have).
- No backup under Coolify, Dokploy or any install not made by `server init`, and no project backup from the console, the API or an agent.
- Two implementations of what a backup is (shell in the CLI, and whatever the API does for `orvano db backup`).

### Option 2: Orvano backs itself up, offline restore from the same image (chosen)

`pg_dump` and `pg_restore` 17 are copied into the image from the official Postgres image; the `orvano` process runs the nightly job, writes encrypted files to a host folder or its own bucket, records runs and events, and serves the status. A project's rows restore online through the Database module. The instance restore runs the same binary in a one off container while the service is stopped, driven by `orvano server restore`.

**Pros**:
- One engine for the schedule, the console, the CLI, agents and feature 95, with status, events and audit like every other change.
- Works in any Compose based install, including Coolify and Dokploy.
- The restore reuses the image's own provisioning, store check and migration code.

**Cons**:
- The image carries a second distribution's binaries and their libraries, pinned by digest, and grows by about 7 MB (measured with the bookworm tools on the chiseled base).
- The restore still needs the host (a CLI with Docker) because it stops the API.

### Option 3: a backup sidecar service

A new `orvano-backup` container from the Postgres image with a small scheduler script, mounting the volumes, writing status rows into the database.

**Pros**:
- Keeps `pg_dump` out of the `orvano` image.

**Cons**:
- A new image or a shell script in a container that needs the database password, the volumes, the S3 credentials and the master key (for encryption), which widens where secrets live.
- A second writer of Orvano's tables outside the module rules, events and audit rows.
- More to run on a 4 GB server, and still no project backup from the API.

### Option 4: a logical export written in .NET

Orvano writes its own dump format with `COPY` of every table and its own DDL.

**Pros**:
- No external binary at all.

**Cons**:
- Re-implements `pg_dump` (roles, RLS policies, functions, triggers, sequences, dependency order), the kind of code that fails only on the day you restore.

## Rationale

Option 2 wins on the forces that matter most. Backups must be visible (status in the console and the setup check) and usable by agents and the API (`orvano db backup` before a risky migration), which only works when Orvano runs them itself and records them like any other change. Doing it in process also keeps every secret where it already lives: the master key wraps the per backup data key through the existing keyring, and the S3 credentials stay in `orvano`'s environment. Option 1 would split the truth between a host timer and the API and leave non `server init` installs without backups; Option 3 would spread the master key and the database password to a new container; Option 4 trades a well understood tool for a risky reimplementation.

The cost of Option 2 is the bundled tools. Copying them from `postgres:17-bookworm` keeps the final stage free of `RUN` (so arm64 still builds without emulation) and bookworm's glibc is older than the chiseled Ubuntu base's, so the binaries run; a private `lib/` folder and a per child `LD_LIBRARY_PATH` keep their libraries away from .NET's. The instance restore must stop the API anyway (the database is dropped), so it runs from the host as `server init` does, but through the image's own `backup restore` command, so the steps that matter (role creation, grant repair, the store check) are the same code the server uses every day.

The project restore is rows only and requires the same table shape, so the schema document, rules, migration history and typed models never disagree with the tables; anything else is an instance restore. It runs on the owner login with `session_replication_role = replica` because a consistent snapshot of a whole schema needs no foreign key checks mid load, and it is all or nothing in one transaction. Full copies of the files keep every backup self contained and the restore simple; the S3 backend is the answer for large stores. Encrypting with a key wrapped by the master key adds no new secret to keep (the master key was already required to read any restored secret), while making a leaked backup harmless; the price is that losing the master key loses the backups, which the docs and the restore output state plainly.

## Evidence

**What the instance holds** (from the repo on 2026-12-15):
- Database: one database `orvano`; per project schema `prj_<26>` with roles `_owner`, `_api`, `_sql` (`ProjectSchema`, `ProjectProvisioner`, `ProjectSqlLogin`); platform logins `orvano` (owner, superuser in the bundled Postgres) and `<owner>_app` (`DatabaseLogins`, `AppLoginEnsurer`). `pg_dump` does not dump roles, so a restore must make them before `pg_restore` and repair memberships after.
- Files: `Storage:RootPath` (`projects/`, `tmp/`, `cache/`), `Functions:SourcePath` (`projects/<project>/<build>.tar`, kept while the build exists), `Sites:RootPath` (`projects/<project>/sites/<site>/blobs/...`, plus source tars of active deployments).
- Store check: `storage.store_identity` plus the bucket marker `orvano-store.json` on S3, and a sample of the 5 newest files on both backends (`StoreCheck`). Restoring the database restores the identity, so the same bucket keeps matching.
- Images: built function and Next.js images live in Docker on the executor's side; the executor answers `sandbox.image_not_found` when one is gone (`RunInvoker`, `SsrForwarder`), and the source of every kept build is on disk, which makes the automatic rebuild possible.

## Cross check

On 2026-12-15 a second model read the draft. Its findings were applied: one advisory lock orders every backup and restore (no unique index on runs), the restore job takes its safety backup under that lock and writes `db_restore.started`; the project restore sets `ROLE prj_<s>_owner`, replays `setval` lines and states what waits and what dangles; the fingerprint covers constraints and only the schema document's tables; the one off restore container, the maintenance database, `--into-empty`, the restore marker that keeps a half restored instance from starting, reruns and `--abandon`; free space checks and the work folder on the volume, never `/tmp`; the tar reads immutable files by size and skips a changing one; key rotation keeps previous keys while their backups live, with `backup_key_missing`; trim idempotence, multipart cleanup and `on delete set null` for restores; the `backup_folder_unwritable` reason for installs not made by `server init`; and the harness's polling, local runtime image and timeout. Kept against its simpler option: the automatic image rebuild, which the maintainer chose.
