# Verify: Upgrades and update notice · spec 0095

Two kinds of runs back these steps.

- **The console run**: a real `orvano` from this checkout built as a release version (`dotnet build server/src/Orvano.Host -p:Version=0.4.1`, so it is not a development build and checks for updates) against a Postgres 17 container, with no Compose: a master key file, breached password checks off, fresh storage, sites, functions and backup folders, `Console__RootPath` set to the built `console/out`, `Executor__BaseUrl` pointing at a port where nothing listens, `Updates__FeedUrl=http://127.0.0.1:7694/releases.json` and `Updates__AllowHttp=true`. The feed is a plain `python3 -m http.server` serving a JSON array with `v0.5.0` (stable), `v0.4.1`, `v0.6.0-beta.1` (a prerelease), `v9.9.9` (a draft) and `nightly` (no version). `ASPNETCORE_URLS=http://127.0.0.1:7693`, `Api__PublicUrl=http://localhost:7693`. The console is driven in a browser at `http://localhost:7693/console/`.
- **The Compose run**: `deploy/upgrade-test.sh` at commit `6a65ec27`, images and CLI built twice from the checkout as `0.3.0-ut.1` and `0.3.0-ut.2`. On this Mac it ran inside `mcr.microsoft.com/dotnet/sdk:10.0` with the Docker socket mounted, `--network host`, `--add-host host.docker.internal:host-gateway` and `ORVANO_UPGRADE_TEST_HOST=host.docker.internal` (Docker Desktop's host network reaches container addresses, which the CLI's `/readyz` wait needs, but not the published loopback ports), with `docker.io`, `docker-compose-v2` and `docker-buildx` installed. It passed in 204 seconds with the images cached. The review fixes came after it; CI's `Upgrade test` job runs it again on the pull request.

Verified 2026-12-16 on `feat/upgrades-update-notice`.

## UI / manual (the console run)

- [x] Claim the instance, open Projects → the notice "Orvano 0.5.0 is available. You run 0.4.1." below the setup check notice, with "See how to upgrade" and "Dismiss the notice for Orvano 0.5.0"; the prerelease, the draft and `nightly` were skipped → AC-2, AC-5
- [x] See how to upgrade → Instance settings `#updates`: "This server runs Orvano 0.4.1.", 0.5.0 with its age and "Read the release notes" (`https://github.com/orvanohq/orvano/releases/tag/v0.5.0`), the two commands in copy blocks (`curl -fsSL https://get.orvano.dev | sudo sh -s -- --version 0.5.0 --no-init`, `sudo orvano server upgrade`), the Homebrew, Scoop, winget and npm line, and the rollback sentence → AC-3, AC-4
- [x] Check now → the request `?max_age=0` after the page's `?max_age=3600`; the feed log shows one request only, since the first check was under a minute old → AC-3, AC-4
- [x] Dismiss on Projects → the notice goes, stays gone after a reload, and `localStorage["orvano.update-notice.dismissed"]` is `0.5.0` → AC-5
- [x] `v0.5.1` added to the feed; a forced read inside the minute answers the old result with the same `checked_at`; one after it answers `0.5.1` with a new `checked_at`, and Projects shows "Orvano 0.5.1 is available." again → AC-3, AC-5
- [x] ⌘K, "upgrade" → one result, Updates; Enter opens Instance settings with the Updates section focused → AC-5
- [x] The feed stopped, a forced read after the minute → still `update_available` 0.5.1 with the last `checked_at`, `last_error` `unreachable`; the host log has one Warning, "The update check failed: unreachable (status (null)). The last good result is kept." (since reworded to "(no answer)" when there is no status), and no feed body or `tag_name` anywhere → AC-2, AC-23
- [x] Anonymous `GET /v1/updates/status` → `401` `auth.required` → AC-3
- [x] Restarted with `Updates__CheckEnabled=false` → `status` `unknown`, `reason` `check_off`, `check` `off`; the section shows "Update checks are off (ORVANO_UPDATE_CHECK=false). See the releases on GitHub" linking `https://github.com/orvanohq/orvano/releases`, with no Check now; Projects shows no notice; the host log has no `UpdateChecker` line → AC-1, AC-4, AC-5
- [x] The host log holds neither the admin password nor the database password → AC-23

## Commands (the Compose run)

- [x] Both versions build (images, the node22 runtime and the CLI); the checkout's probe migration and `.env.example` line are gone again afterwards → AC-20
- [x] The fake feed lists the new version, and `update.get_status?max_age=0` on the old stack answers `update_available` with `sudo orvano server upgrade` → AC-1, AC-2, AC-3, AC-19
- [x] `server status` (new CLI) exits `0` → AC-17
- [x] A changed `Caddyfile` → exit `7` `cli.upgrade_blocked` `local_changes`, `.env` unchanged, no `upgrade.json`, the old version still runs → AC-11, AC-15
- [x] A failing migration (the shim deletes `InitialCore`'s history row first) → exit `1` `cli.upgrade_failed`; `upgrade.json` says `rolled_back`, `migration_failed`; the old version runs with its 3 rows and core's history row is back → AC-8, AC-13, AC-14
- [x] The upgrade → exit `0`, result from and to, `upgrade.json` `succeeded`, the pin and the added `.env` setting, all three images on the new tag, the probe table exists, rows, file and function answer, `update.get_status` `up_to_date`, `instance.upgraded` in the audit log, `server status` exit `0`, no `.env` secret in `upgrade.json`, the release file or the CLI's output, no staged folder left → AC-6, AC-7, AC-8, AC-10, AC-12, AC-14, AC-15, AC-17, AC-20, AC-23
- [x] The old CLI's `server upgrade` → exit `6` `cli.upgrade_downgrade`, the pin unchanged → AC-11
- [x] A row written after the upgrade, then `server rollback` → exit `0`, `rolled_back`, the old pin and image, 3 rows (the new one gone), the probe table gone, the file and function answer; a second rollback → exit `7` `cli.rollback_unavailable` → AC-16
- [x] The trap removes every container, network and folder it made → AC-20

## Covered by tests, not by hand

- The feed parser, candidates, headers, every failure code, the cap, `304`, stale after 7 days, the shared and once a minute forced checks, a development build sending nothing, the settings validator: `UpdateCheckerTests` → AC-1, AC-2
- `update.get_status` roles (developer `403`, key and agent `403`), `max_age` bounds, check off, a bad feed URL stopping startup, and the contract: `UpdateStatusTests`, `ContractCaseTests` → AC-3
- The console states (failed check, failed read, a developer making no call) and axe: `console/tests/updates.spec.ts` → AC-4, AC-5
- `ReleaseVersion`, `MigrationPath`, the fingerprints, `instance status` and `instance migrate` and the startup refusals: the unit and integration tests of milestone 1 → AC-6 to AC-10
- Every CLI refusal, the argument lists, the staged env files, the record, a resume, the automatic rollback and redaction with `FakeDocker`: `Orvano.Cli.Tests`; from the review, Ctrl-C during the migrations, an automatic rollback with the old files gone, a resumed start's unknown count and the kept `previous/` folder → AC-11 to AC-18
- A run a crash left `running` is no running backup, only the run lock counts, and `backup create` ends it as `interrupted`: `InstanceCommandTests` → AC-11, AC-14
- The docs page, sidebar, palette row, sample compile and Markdown slices: `website/tests/docs.spec.ts`, `llms.spec.ts`, `samples:check` → AC-21
