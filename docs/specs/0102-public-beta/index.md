# 0102. Public beta: everything a stranger needs to run a tagged beta and tell us what breaks

**Date**: 2026-12-23
**Status**: In Progress

## Summary

This feature prepares the first beta release of Orvano; it does not release it. People get one place to report problems (GitHub Issues, with forms), one page that says which versions belong together and what may break between betas, and an upgrade path that keeps working, because every database migration that ships in a beta is frozen from then on. The problems that would stop a stranger on their own server are fixed first, and every release now runs the todo app and a Flutter test against what it just published. The maintainer gets an exact list of steps for the first beta, and one script that changes the texts once the release is really out.

## Requirements

**User stories**:
- As someone who runs a beta on my own server, I want one place to report a problem, so that I do not have to guess who reads what.
- As an app developer, I want to know which SDK version works with which server and what may break, so that I can plan an upgrade.
- As a server owner, I want every upgrade from a beta to run in place, so that my data survives.
- As the maintainer, I want an ordered runbook, so that the first beta ships without a surprise and a bad one has a known way back.

**Acceptance criteria** (each is checked on its own):

*Feedback*
- **AC-1**: GitHub Issues is the one place. A new issue starts from a form (a problem, or an idea or question), blank issues are off, and the chooser links to the private security report and to the known gaps. The problem form asks for the version, where Orvano runs, what happened, how to make it happen again, and the output of `orvano server status`, and says to remove domains, emails, tokens and keys. The forms use only labels that exist today, so no GitHub setting is needed.
- **AC-2**: The README, a docs page (`/docs/start/feedback/`), the console (the palette, Instance settings and the crash page), the CLI (`orvano --help` and the unexpected error) and every GitHub Release's notes point at that one address, and a test fails when one of them names another.

*Versions*
- **AC-3**: `/docs/operate/compatibility/` has one table with every published package (server images, CLI, TypeScript, Dart, Flutter, C#), the version to use with a server and the oldest runtime it needs. A test compares the table with the package manifests, so it cannot go stale. The page says what an install without a version gives today (npm's `latest` is the newest release, which may be newer than the server; pub.dev's newest stable can be older; amended 2026-12-31 with spec 0029), tells people to pin the exact version, and the starter templates of `orvano init` pin it too.
- **AC-4**: The same page states the beta promise: one version number for everything, use the same one on the server, the CLI and the SDKs; any beta may break the API, the SDKs, the CLI or `orvano.json`; every break is listed in that page's *Breaking changes* section and at the top of the release notes; data in a server on a beta or later is carried by `orvano server upgrade`; only the newest beta gets fixes.

*Migrations*
- **AC-5**: A check fails when a migration that shipped in a frozen tag is changed, renamed or removed, or when a new migration would sort before one that shipped. `fingerprints.json` must list exactly the migrations the code has, so a deleted one cannot stay on the list. A frozen tag is every `v*` tag that is not an alpha. With no such tag the check passes and says so; with no tags at all it fails, because then they were not fetched. It runs in CI on every change to a migration or its fingerprints, and in `prepare` before anything is published.
- **AC-6**: Root `AGENTS.md` and `server/AGENTS.md` carry the rule in place of the old one (one baseline until v1.0): until the first beta tag a schema change rebuilds its baseline, from that tag on it adds a migration. The upgrade docs' *Before v1.0* section says the same to server owners.
- **AC-7**: A migration's fingerprint does not hold the EF Core version, so an ordinary update of EF Core changes no fingerprint. An update that changes the SQL itself still does, and stops there for a person to look at.

*What would stop a stranger*
- **AC-8**: `Fresh server check` writes every variable `compose.yaml` requires and a backup folder the server may write to; a test compares that step with the Compose file, so a new required variable fails before a tag does.
- **AC-9**: Every `orvano server` command (init's restart, upgrade, rollback, backup, restore, status) runs Compose with the folder's override file when there is one, just as `docker compose` does. An upgrade checks the new files together with the override after it staged them, before it pulls or stops anything; a rollback checks the old files the same way. A service only the override adds is started, kept, and never makes an upgrade fail.
- **AC-10**: `ORVANO_DOMAIN_ROUTING_ADDRESSES` in `.env` reaches the server (custom domains behind a load balancer), and the settings page lists it.
- **AC-11**: `docker-guard` lets the executor pull only the runtime images this server is set to build with; every other reference is refused. With this, issue 84 is fully answered.
- **AC-12**: The local alpha gate starts again (it never built the Caddy image the stack needs).
- **AC-13**: What is not fixed is written on the known gaps page in plain words: no field descriptions in the API reference, a CLI that macOS and Windows do not know as signed, and what the open finding SR-07 weakens (its invariant only).

*Proof on every release*
- **AC-19**: `release-ready.sh` checks what a tag needs outside the repo: the eight npm packages and both pub.dev packages exist (trusted publishing cannot create one), the variables of the release App, NuGet and winget are set, and, when the maintainer runs it by hand, that the `skills-eval` environment exists, the images are public and `get.orvano.dev` answers. Each miss names its step in `RELEASING.md`. `prepare` runs its first two checks on a tag, so nothing is published half way.
- **AC-14**: After `Publish`, a job starts the published release on a runner and runs the whole gate: claim, project, migration, types, the todo app from npm, an agent's change over MCP. A dry run runs the same gate on a stack built from the checkout, so a pull request that touches the release files, the gate or the sample proves the job itself. Only the report and the image digests are uploaded, by name; the setup token never reaches the log. No job that starts Orvano on a runner needs the runner's port 443: the gate publishes port 80 only, and `Fresh server check` lets Docker pick its ports, since a runner may have a service of its own there.
- **AC-15**: The gate has a Flutter step: a new app that depends on `orvano_flutter` at the released version signs a user up, writes a row, reads it back and signs out against the gate's server. Without Flutter on the machine the report says *skipped* and the gate can still pass; the release job passes `--require-flutter`, which makes that a failure.

*Texts and the runbook*
- **AC-16**: Today's texts are true today: the README, `CONTRIBUTING.md` and `SECURITY.md` say that alpha releases exist, that there was a security review by the project itself against a written threat model and no outside test, and that a beta comes next.
- **AC-17**: One script, `.github/scripts/beta-texts.py <version>`, changes every text that turns with the beta: the landing page and install page together, the README, `CONTRIBUTING.md`, `SECURITY.md`, the SDK pages, the skills and every page that names the current release or calls Orvano an alpha. It first checks that the release is out with its `install.sh` and that `get.orvano.dev` serves that version, and changes nothing otherwise. It fails when a text it should change is missing, a second run changes nothing, and a later version runs through the same script. Sentences about the past (what the alphas lacked) are not rewritten with a new number. A test runs it on a copy of the repo, and a check fails when a page names a release that is neither the current one nor on a short list of history, or still says alpha after the switch.
- **AC-18**: `RELEASING.md` has the beta runbook: the maintainer's steps in order for the first beta, the recommended version, how to check each step, what a later beta needs, and what to do when a beta is bad: `orvano server upgrade` or `rollback`, never a version edited by hand in `.env`, and a bad beta's migrations stay frozen.

## Decision

**Chosen option**: Option 1: prepare the beta in the repo, leave every outside step to the maintainer, and prove the path on every release.

GitHub Issues with forms is the feedback place, one page holds the versions and the promise, a script over `fingerprints.json` freezes migrations from the first beta tag, the gate runs on every release, and one tested script changes the texts after the release is out.

**Implementation skills**: `docker-compose-patterns`, `playwright-best-practices` (installed for the user).

## Feature design

### Feedback (AC-1, AC-2)

- `.github/ISSUE_TEMPLATE/problem.yml` (label `bug`), `.github/ISSUE_TEMPLATE/idea.yml` (labels `enhancement`), `.github/ISSUE_TEMPLATE/config.yml` (`blank_issues_enabled: false`, contact links: *Report a security problem* to `https://github.com/orvanohq/orvano/security/advisories/new`, *Known gaps* to the page's source on GitHub, which is up whether or not the docs site is).
- The one address: `https://github.com/orvanohq/orvano/issues/new/choose`. It is a constant in the console (`console/src/feedback/feedback.ts`) and in the CLI (`CliText`), written out in the README, the docs page and the release notes. `FeedbackLinkTests` (beside `DocsSettingsTests`) reads all of them, and `ci-changes.sh` runs the .NET job when one of these files changes.
- Console: palette action *Report a problem*, a line in Instance settings beside *Updates*, and a link on the crash page. Each opens a new tab with `rel="noreferrer"`; no version, address or error text goes into the link, so nothing about a server reaches GitHub until its owner writes it.
- CLI: the last line of `orvano --help`, and the hint of `cli.unexpected`.
- Release notes: `release-notes.sh <version>` prints a short opening (what this release is, how to install or upgrade, the compatibility page, the known gaps, where to report), and `gh release create` gets it as `--notes` beside `--generate-notes`. Links go to the files on `main`, because the texts are switched right after a release is out, so the copies at the tag still describe the release before it.

### Versions (AC-3, AC-4)

One version number covers a release, so the table needs no column per version: the version to use is the server's own. `orvano server status` and Instance settings show it.

| Column | Source |
|---|---|
| Package and registry | the images of `release-images.sh list`, `cli/npm/package.json`, `sdks/ts/orvano/package.json`, the two `pubspec.yaml`, `Orvano.Sdk.csproj` |
| Version to use | the server's version, always the same |
| Needs at least | `engines.node`, `peerDependencies` (`next`, `react`), `environment.sdk`, `environment.flutter`, the target framework; for the CLI `CLI_RIDS` in `release-cli-lib.sh`; for the images Docker and Compose as `DockerChecks` in the CLI requires them |

`DocsCompatibilityTests` (beside `DocsSettingsTests` in `cli/Orvano.Cli.Tests`) reads the page's table and the manifests and compares both ways: a package missing from the table fails, and so does a row nobody publishes.

The page tells a developer to pin an exact version in each package manager, because a caret range moves to the next beta on its own.

### Frozen migrations (AC-5 to AC-7)

`.github/scripts/release-freeze.sh [<version>]` reads the repo. `prepare` gives it the tag's version, so a newer tag does not count and an older tag's run can be repeated; CI gives none:

1. List the tags `v*`, drop every alpha (a prerelease that starts with `alpha`), and say `no frozen release yet` when none is left.
2. For each tag read `server/tests/Orvano.UnitTests/Migrations/fingerprints.json` with `git show`. A frozen tag without the file is a failure.
3. Every schema and migration ID in it must be in today's file with the same hash, or be in `.github/frozen-migrations.txt` with today's hash.
4. Every ID in today's file that a schema's frozen set does not have must sort after the last frozen one, because migrations run in ID order.

`MigrationFingerprintTests` ties `fingerprints.json` to the code, and from now on both ways (a listed migration the code no longer has fails too), so the two together mean: what shipped is what still runs. The CI job that builds .NET fetches the tags (one level deep) and runs the script; `prepare` runs it with the full history.

The fingerprint hashes the SQL of one migration without the history row's `ProductVersion`, which names a tool version and not the schema. The fingerprints are written again once, now, while nothing is frozen.

There is no switch to skip the check. When an EF Core or Npgsql update writes the same schema in other words, or a spec decides that a shipped migration must change, one line in `.github/frozen-migrations.txt` records it: schema, migration ID, the new hash and the spec's number. The file starts empty; a line for a migration or hash that does not match fails.

### The server commands and the override file (AC-9)

`docker compose` in a folder reads `compose.yaml` and the first override file it finds. The CLI passes `--file`, which turns that off, so an upgrade today starts the stack without the owner's changes and `--remove-orphans` deletes the services they added.

- `ServerStack` looks in the server folder for the names Compose looks for, in its order: `compose.override.yml`, `compose.override.yaml`, `docker-compose.override.yml`, `docker-compose.override.yaml`, and adds a second `--file` for the first one found.
- `upgrade` runs `docker compose config --quiet` with the new `compose.yaml`, the new version and the override right after it staged the new files and before it pulls (a dry run lists the check and does not run it). A failure is `cli.upgrade_blocked` with reason `override_invalid` and Compose's own message; nothing changed. The plan names the override file.
- `upgrade` first checks the override against the files it has now, since a failed migration rolls back to them with the same override. Every check also reads `docker compose config --images`: an override that sets one of Orvano's images to another version is refused the same way, since that version would keep running after the upgrade.
- The health wait and `status` judge the services of Orvano's own `compose.yaml`. A service only the override has is listed by `status` and never decides the verdict.
- `rollback` checks the override against the old files the same way (`cli.rollback_unavailable`, `override_invalid`). It is the owner's file: never copied or changed.

### Settings and the guard (AC-10, AC-11)

- `Sites__Domains__RoutingAddresses: ${ORVANO_DOMAIN_ROUTING_ADDRESSES:-}` on `orvano` in `compose.yaml`, a commented line in `.env.example`, a row on the settings page and the sentence on the custom domains page.
- `docker-guard` gets the executor's two image settings, `Guard__RuntimeRegistry` and `Guard__BaseImages`, from the same variables. The executor sends the whole reference in `fromImage`; the guard no longer takes a separate `tag`, and a pull passes only when `fromImage` is exactly one of the allowed references, worked out as the executor does. The AppHost and the executor's test host pass the same settings. `DockerGuardTests` proves a refusal for another image, another tag, another registry and a digest of another image.

### The gate on every release (AC-14, AC-15)

- Job `alpha-gate` (*Gate app*) on `ubuntu-latest`, `needs: [prepare, publish]` for a tag: check out the tag, set up Node, pnpm, Chromium and Flutter, `server-up.sh <version> --domain http://localhost`, then `gate.ts run`. The CLI comes from the GitHub Release and the packages from npm and pub.dev, as a user gets them.
- Job `alpha-gate-dry-run` for a dry run: `local.sh up`, then the run line it prints, with the packed SDK, the built CLI and the stamped Dart packages.
- It runs after `Publish`, so a failure cannot stop the release. It turns the run red, and the runbook says what then: fix forward, and do not switch the texts or the redirect to that version.
- Uploaded: `report.md`, `report.json` and `digests.txt`, each by name (the run folder also holds the CLI's sign in and the app's files). `server-up.sh`'s output goes to a file, and the token in it is masked before any later step prints.
- `release.yml` runs as a dry run for pull requests that change `tools/alpha-gate/`, `examples/next/` or the Compose files, too.
- The Flutter step makes a scratch app from files in `tools/alpha-gate/flutter/` with the dependency on `orvano_flutter` filled in: the released version, or with `--flutter-sdk <folder>` the stamped copies, where a `dependency_overrides` entry points `orvano` at its stamped copy too. It runs `flutter pub get`, then `flutter test`. The test uses a real HTTP client, an in memory session store and `handleLinks: false`, since a runner has no phone. A registry can lag a new version by minutes, so `pub get` and the app's `npm install` are retried for up to 10 minutes when they ask for a released version. Running the sample app on a real phone stays a line in the runbook.

### The texts (AC-16, AC-17)

`beta-texts.py` holds two lists. *Turns once*: pairs of old and new text per file (the landing page's status and note, the install page's note, the README's status, `CONTRIBUTING.md`, the table in `SECURITY.md`, the known gaps opening). *Every release*: a list of files that name the current release, where the version written in `.github/docs-version` is replaced by the new one. Every place that still says `0.3.0-alpha.1` or `alpha.2` for "the current release" is first brought to `alpha.3`. The script

1. refuses an alpha, a version older than the recorded one, and a stable version (the first stable release needs texts of its own);
2. asks GitHub whether the release exists and has `install.sh`, and fetches `https://get.orvano.dev` (redirects followed, 1 MB at most) and compares it with that `install.sh`; `--offline` skips this for the test and prints that it did;
3. computes every new file in memory, and stops with the file and text named if anything is missing;
4. writes them all, then `.github/docs-version`.

`--check` compares the files with `.github/docs-version` and runs in `release-test.sh`, and `ci-changes.sh` runs that job when a page, a skill or one of the listed files changes. It fails on a release number outside the lists and, once the switch was made, on "in alpha" and "pre alpha". `landing.spec.ts` accepts exactly two states of the landing page's status: alpha, or public beta. (Changed on 2026-12-28: the rehearsal `0.3.0-alpha.4` carries everything the docs describe, so the notes that the install command is not live and that the release is older than the docs went with it, not with the beta.)

**Value sourcing**:

| Action | Value | Source |
|---|---|---|
| Open the feedback link | the address | one constant per surface, compared by `FeedbackLinkTests` |
| Read the compatibility table | packages and minimums | the package manifests, compared by `DocsCompatibilityTests` |
| Freeze check | frozen tags | `git tag --list 'v*'`, without alphas |
| Freeze check | frozen hashes | `fingerprints.json` at each tag |
| Upgrade with an override | the override's name | the first of Compose's four names in the server folder |
| Fresh server check | required variables | `:?` in `deploy/compose.yaml` |
| Guard: allowed pulls | the references | `ORVANO_BUILD_BASE_IMAGES`, else the runtime images of this release under `ORVANO_RUNTIME_REGISTRY` |
| Gate on a tag | the setup token | made by `server-up.sh`, read from its `.env`, masked |
| Gate, Flutter step | the user's email and password | made by the runner per run, kept in `secrets.json`, never uploaded |
| Text switch | the version | the script's argument, checked against the release and `get.orvano.dev` |
| `release-ready.sh` | packages and settings | npm's public API; `vars` in `prepare`, `gh variable list` by hand |
| Text switch | the version to replace | `.github/docs-version` |
| Release notes opening | the version | the tag |

**Key invariants**:
- A migration that shipped in a frozen tag never changes, moves or disappears.
- No text says a release, an address or a check exists before it does.
- Nothing the console or CLI sends to a feedback link carries data about the server.
- An `orvano server` command and `docker compose` in the same folder describe the same stack.
- The guard's allowed images and the executor's come from the same settings and the same code.

**Security model**: no endpoint, credential or role is added. `docker-guard` gets narrower (boundary B12 in the threat model, updated with the test's name). The new release jobs read no secret and have `contents: read` only. Issue forms are public, so they ask people to remove domains, emails and secrets, and send security problems to the private report.

**Configuration required**:
- `ORVANO_DOMAIN_ROUTING_ADDRESSES`: optional, addresses separated by commas, for a server behind a load balancer.

**Critical test scenarios**:
- Freeze: in a scratch repo with a beta tag, an unchanged file passes, and a changed hash, a removed migration, a removed schema and an ID that sorts too early each fail; with only alpha tags everything passes, verifies **AC-5**.
- Upgrade with an override that adds a service: the service keeps running, the stack starts with it, an exited one does not fail the upgrade; a broken override is refused before the backup, verifies **AC-9**.
- A Compose file with one more required variable makes `release-test.sh` fail, verifies **AC-8**.
- The guard refuses a pull of any image that is not allowed, verifies **AC-11**.
- `release-ready.sh` with a missing package and a missing variable, each named with its step, verifies **AC-19**.
- The local gate passes with its Flutter step, verifies **AC-12**, **AC-14**, **AC-15**.
- The text switch on a copy: before, after, a second run, a later version, a missing text, a release that is not out, verifies **AC-17**.
- The docs site after the switch still builds and passes `landing.spec.ts`, verifies **AC-17**.

## Build plan

Tracer Bullet: first the path a stranger takes, end to end and proven, then the parts around it.

1. **The path works** (AC-8, AC-9, AC-10, AC-11, AC-12)
   1. `local.sh` builds the Caddy image; run the gate; fix what it finds.
   2. `Fresh server check` writes the full `.env`; the check in `release-test.sh`.
   3. The override file in `ServerStack`, `upgrade`, `rollback` and `status`, with tests and docs.
   4. The routing addresses; the guard's allowed images; spec 0053's residual risks; the threat model.
2. **The gate on every release** (AC-14, AC-15, AC-19)
   1. The Flutter step, its files and tests.
   2. The two jobs, their checks in `release-test.sh`, `ci-changes.sh`.
   3. `release-ready.sh` and its place in `prepare`.
3. **Frozen migrations** (AC-5, AC-6, AC-7)
   1. The fingerprint without the tool version; `fingerprints.json` written again.
   2. `release-freeze.sh`, its tests, CI and `prepare`; the rules in both `AGENTS.md` files and the upgrade docs.
4. **Feedback and versions** (AC-1 to AC-4, AC-13)
   1. The forms, the docs page, README, console, CLI, release notes and the shared test.
   2. The compatibility page and its test; the known gaps page.
5. **Texts and the runbook** (AC-16 to AC-18)
   1. The texts that are untrue today.
   2. `beta-texts.py`, `.github/docs-version` and tests; `landing.spec.ts`.
   3. The runbook in `RELEASING.md`.

## Consequences

**Positive**:
- A broken install, upgrade or SDK shows up in the release run, not in a stranger's report.
- Upgrades between betas keep data, and a mistake that would break that fails in CI.

**Negative**:
- A schema mistake that ships in a beta is corrected by another migration, never by a clean rewrite.
- A tag's run takes about 15 minutes longer, and a dry run builds the three images once more.
- The gate runs after `Publish`, so a broken beta can be public for some minutes. Running it before would test images nobody can pull yet, which the smoke test already does.
- The docs inside the first beta's own image (the MCP docs tools) still name `0.3.0-alpha.4`, because the texts change only after the release is out. The next beta carries them.
- Issues only: a question sits beside the bugs. Discussions can be turned on later.

**Neutral**:
- No endpoint, contract, SDK or database schema changes.

## Follow-up

- [ ] Deploy `website/` to `orvano.dev` (feature 90, the maintainer's later piece). The release notes' links work without it, because they go to GitHub. The CLI's packages link to the site, and winget refused `0.3.0-alpha.4` because that page did not exist, so the site is published by hand before the beta tag (`RELEASING.md`, *The first public beta*, step 4).
- [ ] A breaking change check on `contract/` against the last release (feature 101).
- [ ] Field descriptions in the API reference.
- [ ] Code signing for the CLI on macOS and Windows (needs paid certificates).

## Rationale

See [rationale.md](rationale.md).
