# 0029. Release pipeline

**Date**: 2026-12-08
**Status**: Accepted

> Amended 2026-12-09 after the first release (`v0.3.0-alpha.2`): pub.dev answered the new `orvano` version URL at once but listed the version only later, so `orvano_flutter` failed to resolve it; `Publish` now waits on the package listing, for up to 10 minutes (AC-10). A GHCR package that existed before the workflow (the old `orvano` image) is not linked to the repo and needs `orvanohq/orvano` given Write under "Manage Actions access" before the first push; `RELEASING.md` says so.

> Amended 2026-12-09: the npm organization is `orvano` (scope `@orvano`, team `developers`), not `orvanohq`, which is only the GitHub organization. It already holds `@orvano/js` and `@orvano/nextjs` at 0.2.0, so the `@orvano` scope the design spec names is ours. The bootstrap's hand publish needs `--provenance=false`, since npm makes provenance only inside CI.

> Amended 2026-12-13 by [spec 0073](../0073-csharp-sdk/index.md): `packages` also packs `Orvano.Sdk.<version>.nupkg` with `-p:Version` (no stamped copy) and checks its version, files, no dependency and no local path; `publish` pushes it to nuget.org through `NuGet/login` (pinned by SHA, the repository variable `NUGET_USER`) after the approval, skipping a version nuget.org has. `release-test.sh` checks every release version is a NuGet version, and `RELEASING.md` gains the nuget.org trusted publishing policy.

> Amended 2026-12-13 by [spec 0077](../0077-cli-distribution/index.md): the CLI also ships through npm (`@orvano/cli` and six platform packages), Homebrew, Scoop and winget. The workflow still reads no repository secret, but `Publish` reads two `release` environment secrets after the approval, `RELEASE_APP_PRIVATE_KEY` (a GitHub App for the tap and bucket repos) and `WINGET_TOKEN` (AC-18). The artifact also holds `npm/` and `channels/` (AC-15). `Publish` also needs the new `cli-channels` job, and `Check the tag` adds `cli_channels` and `cli_npm_dist_tag`. Signing comes with feature 98 alone.

> Amended 2026-12-31, after `v0.3.0-beta.2`: `orvano` publishes under `latest` while no stable version exists, by the rule the CLI's npm packages already had (spec 0077, *Channel rule*), so nobody moves the tag by hand after a beta. The two outputs became one, `npm_dist_tag`; `cli_npm_dist_tag` is gone. The cost is that `latest` moves before `Fresh server check` and `Gate app`; trusted publishing sets a tag only as it publishes, and moving it later would need its own npm permission and a second approval. The docs, the skills and the console say `npm install orvano`; `next` stays at `0.3.0-beta.2` until the first prerelease after a stable version. And `Images` tries a failed build and push once more after a minute, with the same inputs: GHCR refused an index whose layers it had just accepted (`blob unknown to registry`) in two attempts of that release. One image's failure no longer cancels the others.

## Summary

This spec turns a git tag like `v0.3.0-alpha.1` into a release. One new GitHub Actions workflow checks that the tagged commit is on `main` with green CI, builds the `orvano` and `orvano-executor` images for amd64 and arm64, pushes them to GHCR under a temporary candidate tag, runs the Compose smoke test against those pulled images on both processors, builds the native CLI for six platforms, and builds the npm and Dart packages stamped with the tag's version. It then waits for your approval in a `release` environment, and only after that gives the images their real tags, publishes `orvano` to npm and `orvano` and `orvano_flutter` to pub.dev with no stored secret (both registries trust the workflow through GitHub's OIDC token, a short lived signed identity), creates the GitHub Release with a Compose bundle and the CLI archives, and finally proves that a fresh server with no registry login can download that bundle, pull the images and start. A manual dry run does everything except push and publish, which is also how the very first npm and pub.dev versions get made.

## Requirements

**User stories**:
- As the maintainer, I want one tag push to produce every release artifact with the same version, so that the images, SDKs, CLI and Compose files never disagree.
- As the maintainer, I want nothing to go public until I approve it, and a dry run I can start by hand, so that a wrong tag or a broken build costs nothing.
- As a self hoster, I want to download one bundle for a version and start it with Compose, with no clone and no build, so that a fresh server runs a pinned release and I can roll back by pinning the previous one.
- As an app developer, I want `npm install orvano@next` and `orvano: ^0.3.0-alpha.1` on pub.dev to work, so that I can build against the alpha (from 2026-12-31 a plain `npm install orvano`).
- As the private alpha gate (feature 41), I want each release to prove it comes up on a fresh server, so that the gate starts from a release that already works.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: A pushed tag matching `v*` that is not exactly `v<MAJOR>.<MINOR>.<PATCH>` with an optional SemVer prerelease (`-alpha.1`, `-rc.2`; no build metadata, no leading zeros) fails in the first job, `Check the tag`, with an error naming the expected form. No later job runs, so nothing is built, pushed or published.
- **AC-2**: A valid tag whose commit is not an ancestor of `origin/main`, or that has no successful `CI` workflow run for that exact commit on a push to `main`, fails in `Check the tag` with an error naming which of the two failed (and, for the second, that you can rerun the job once main's CI has passed). Nothing is built.
- **AC-3**: Every artifact of a release carries the tag's version without the `v`: the `org.opencontainers.image.version` label and the assembly version of both images, `orvano --version` of every CLI binary, the npm package's `version`, both pubspecs' `version`, `orvanoSdkVersion` in `version.dart`, `orvano_flutter`'s dependency `orvano: ^<version>`, and `ORVANO_VERSION` in the bundle's `.env.example`. The stamping happens on the runner only; the committed files keep their development values.
- **AC-4**: On a tag, the `Images` job builds each image for `linux/amd64` and `linux/arm64` in one manifest list and pushes it to `ghcr.io/orvanohq/<image>` only under the candidate tag `sha-<full commit SHA>`. No version tag, moving tag or package is published before AC-7's approval. When `ghcr.io/orvanohq/<image>:<version>` already exists (a rerun after a promotion), the job builds and pushes nothing for that image, so a published version tag is never pointed at new bytes.
- **AC-5**: On a tag, `Smoke test (amd64)` and `Smoke test (arm64)`, on native runners of each processor, run `deploy/smoke-test.sh` in pull mode against the candidate tag: Compose pulls both images from GHCR (logged in with the workflow's read token) and never reads `compose.build.yaml` or builds. Every existing smoke step passes. A failure on either stops the release before approval.
- **AC-6**: The `CLI` jobs build `orvano` with Native AOT on a native runner for each of `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64` and `win-arm64`, run the binary to check that `--version` prints exactly the version, and package it as `orvano-cli-<version>-<rid>.tar.gz` (`.zip` for Windows) holding the binary and the CLI's `LICENSE`. Any failure stops the release before approval.
- **AC-7**: The `Publish` job runs in the GitHub environment `release` and needs every job above. Until a required reviewer approves it, no image gets a version tag and nothing is published; rejecting it leaves only the candidate images in GHCR.
- **AC-8**: After approval, `Publish` gives each image the tags of *Tag rules* by pointing them at the candidate's manifest list (no rebuild): the version's digest equals the candidate's digest, both read with `docker buildx imagetools inspect`. When the version tag already exists with the candidate's digest, the step skips; with any other digest, it fails and changes nothing. The exact version is always tagged. `X.Y`, `X` and `latest` move only for a stable version that is the highest stable `v*` tag in the repo; a prerelease or an older stable version moves none of them.
- **AC-9**: `Publish` publishes the stamped npm tarball of `orvano` through npm trusted publishing (no token in the repo or its secrets) with provenance, under the dist tag of *Tag rules*: `latest` for the highest stable version, and for the highest prerelease while no stable version exists; `next` for any other prerelease; `backport` for an older stable version. When that version already exists on npm, the step logs that and skips instead of failing.
- **AC-10**: `Publish` publishes `orvano` and then `orvano_flutter` to pub.dev through automated publishing (an OIDC token with audience `https://pub.dev`, fetched right before each publish). It waits up to 10 minutes for the `orvano` package listing on the pub.dev API to include that version before publishing `orvano_flutter`, and fails the job if it never does. A version that already exists on pub.dev is logged and skipped.
- **AC-11**: `Publish` creates the GitHub Release for the tag with notes generated from the merged pull requests, marked as a prerelease for a prerelease version and as the latest release only under AC-8's rule, with exactly eight assets: the deploy bundle, the six CLI archives and `SHA256SUMS` listing the SHA-256 of the other seven (the npm tarball and Dart folders are not release assets). `Publish` checks `sha256sum --check SHA256SUMS` before uploading. When the release already exists (a rerun), it uploads the assets with replacement instead of failing.
- **AC-12**: The deploy bundle `orvano-deploy-<version>.tar.gz` unpacks to one folder `orvano/` holding `compose.yaml` (byte for byte `deploy/compose.yaml`), `Caddyfile` (byte for byte `deploy/Caddyfile`) and `.env.example` (`deploy/.env.example` with only the `ORVANO_VERSION=` line set to the version). It holds no build file, no Dockerfile and no secret value.
- **AC-13**: After `Publish`, the `Fresh server check` job, on a runner that never logs in to any registry, downloads the bundle and `SHA256SUMS` from the release's public download URLs, verifies the checksum, writes `.env` as a copy of `.env.example` with two appended lines (a generated `POSTGRES_PASSWORD` and `ORVANO_MASTER_KEY`; `ORVANO_DOMAIN` stays unset, so Caddy serves `localhost` from its local authority), pulls with up to 3 attempts 10 seconds apart, runs `docker compose up -d --wait --wait-timeout 300`, gets `200` with `{"status":"ok"}` from `https://localhost/healthz` through Caddy, and finds the running `orvano` and `orvano-executor` containers' image version label equal to the version. When the anonymous pull is denied it fails with a message saying the GHCR packages must be public. On failure it prints `docker compose logs`, and it always runs `docker compose down -v` at the end.
- **AC-14**: Rerunning a failed tag run, or only its failed jobs, completes the release: the candidate push, the promotion and the release asset upload replace what is there, and each registry publish skips a version that already exists (AC-9, AC-10). No step fails only because an earlier attempt got further.
- **AC-15**: A dry run publishes nothing. A manual run (`workflow_dispatch` with a required `version` input, AC-1's rules without the `v`) and a pull request that changes the release files (with version `0.0.0-dryrun.<run number>`) run `Check the tag` without AC-2's gate, build both images for both processors without pushing, run the CLI jobs, stamp and pack the packages with `npm publish --dry-run --provenance=false` and `dart pub publish --dry-run` (`orvano_flutter` with a temporary override to the stamped `orvano`), build the deploy bundle, and upload one workflow artifact `release-<version>` holding the npm tarball, both stamped Dart package folders as `.tar.gz`, the CLI archives, the bundle and `SHA256SUMS`. The smoke, publish and fresh server jobs are skipped, and no job of a dry run has `packages: write`, `contents: write` or `id-token: write`.
- **AC-16**: A new CI job, `Release scripts and workflow lint`, runs `actionlint` (with shellcheck) on every workflow, the release scripts' own tests (`.github/scripts/release-test.sh`), and the npm and Dart publish dry runs of AC-15 on a test version. `ci-changes.sh` turns it on for `.github/`, `deploy/`, `sdks/`, `cli/`, `Directory.Build.props` and the root Node files, and `--all` includes it. Every existing CI job keeps its name.
- **AC-17**: The Dart packages pass `dart pub publish --dry-run` with no warning (the override hint of AC-15 aside): `orvano_flutter` gains an MIT `LICENSE`, both pubspecs gain `repository`, `homepage` and `issue_tracker`, both packages gain a `CHANGELOG.md`, and the stamp adds a `## <version>` entry at its top linking to the GitHub Release.
- **AC-18**: Every action the release workflow and the new CI job use is pinned to a full commit SHA with its version in a comment. A tag name or `version` input reaches a shell only through an environment variable, and only `Check the tag` reads it raw; every later job uses its validated output. Each job declares its own least `permissions` and a `timeout-minutes`, and every checkout sets `persist-credentials: false`; only `Images` on a tag (`packages: write`) and `Publish` (`contents: write`, `packages: write`, `id-token: write`) can write. One tag run executes at a time and a tag run is never cancelled (*Workflow*, concurrency). The workflow reads no repository secret.
- **AC-19**: The docs site gains `Install a release` under Start here (download and verify the bundle, configure `.env`, start, check, pin a version, upgrade, roll back by pinning the previous version), with its sidebar entry and the sidebar test updated. `deploy/README.md` loses its "until the release pipeline publishes the images" line and points to the page. The TypeScript and Next.js SDK pages show `npm install orvano`, the Dart and Flutter pages show the pub.dev dependency, and `RELEASING.md` at the repo root is the maintainer's runbook: the one time setup, the first release bootstrap, cutting a release, rerunning one and what to do after a bad one.
- **AC-20**: The development version moves to `0.3.0-dev` everywhere it is written (`Directory.Build.props`, `deploy/.env.example`, `deploy/smoke-test.sh`, the CI image build args, `deploy/README.md`), so a local build never looks older than the first release.

## Decision

**Chosen option**: Option 1: One tag driven workflow with a candidate image, an approval environment and OIDC publishing.

A new `.github/workflows/release.yml` builds and checks everything from one `vX.Y.Z[-pre]` tag, pushes images only as a `sha-<commit>` candidate, smoke tests the pulled candidate on both processors, waits for approval in the `release` environment, then promotes the images and publishes npm, pub.dev and the GitHub Release with no stored secret, and checks a fresh server pull afterwards.

**Implementation skills**: `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) · `dart-run-static-analysis` (`dart-lang/skills`, `.claude/skills/dart-run-static-analysis/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| [Spec 0001](../0001-stack-architecture/index.md), product version row | `<Version>` starts at `0.1.0-dev`; the release pipeline overrides it from the tag | Starts at `0.3.0-dev`, because pub.dev already holds `orvano_flutter` 0.2.0 from an earlier repo; the first release is `v0.3.0-alpha.1`. The release overrides it from the tag (AC-3) |
| Spec 0001, handed to feature 40 | Native AOT builds for every platform | Built natively on six GitHub hosted runners (AC-6) and attached to the GitHub Release; the install channels stay with feature 73 |
| [Spec 0002](../0002-compose-stack-skeleton/index.md), smoke test | Always builds the images | Also runs in pull mode against a published tag (`ORVANO_SMOKE_IMAGE_TAG`), used by the release (AC-5) |
| `docs/design/spec.md`, CLI and package names | `@orvano` scope on npm for `@orvano/cli` | The npm organization you own is `orvano` (scope `@orvano`); the unscoped `orvano` package belongs to it, and the CLI wrapper can be `@orvano/cli` as the design spec says (feature 73) |
| `sdks/AGENTS.md` | None published yet | Published by the release workflow from the first tag on |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `.github/workflows/release.yml` | New: the release and dry run workflow (*Workflow*) |
| `.github/scripts/release-version.sh` | New: validates a tag or version and prints the derived values (*Value sourcing*) as `name=value` lines for `$GITHUB_OUTPUT` |
| `.github/scripts/release-stamp.sh` | New: `release-stamp.sh <version> <out dir>` copies the three publishable packages into `<out dir>` and stamps them (*Stamping*); never edits the checkout |
| `.github/scripts/release-bundle.sh` | New: `release-bundle.sh <version> <out dir>` writes the deploy bundle (AC-12) |
| `.github/scripts/release-test.sh` | New: plain bash tests of the three scripts above (valid and invalid versions, tag rules, stamping output, bundle content) |
| `.github/workflows/ci.yml` | Adds the `release-check` job (AC-16) and moves the image build args to `0.3.0-dev`; no existing job renamed |
| `.github/scripts/ci-changes.sh` | Adds the `release` output (AC-16) |
| `deploy/smoke-test.sh` | Pull mode (*Smoke test pull mode*); `VERSION` default `0.3.0-dev` |
| `deploy/.env.example`, `deploy/README.md`, `Directory.Build.props` | `0.3.0-dev` (AC-20); README points to the docs page |
| `sdks/dart/orvano/pubspec.yaml`, `sdks/dart/orvano_flutter/pubspec.yaml` | `repository`, `homepage`, `issue_tracker`; descriptions lose "Not published yet". Version stays `0.0.0`, `publish_to: none` and the path dependency stay (the stamp replaces them) |
| `sdks/dart/orvano/CHANGELOG.md`, `sdks/dart/orvano_flutter/CHANGELOG.md`, `sdks/dart/orvano_flutter/LICENSE` | New (AC-17) |
| `website/src/content/docs/docs/start/install-a-release.mdx`, `website/astro.config.mjs`, `website/tests/docs.spec.ts`, the four SDK pages | AC-19 |
| `RELEASING.md` | New: the maintainer runbook (AC-19, *One time setup*) |

Nothing under `server/src/Modules/` changes.

### Workflow

`release.yml`, `name: Release`. Triggers: `push` of tags `v*`; `workflow_dispatch` with input `version` (string, required); `pull_request` with `paths` `.github/workflows/release.yml` and `.github/scripts/release-*`. Top level `permissions: contents: read`. `concurrency: { group: release-${{ github.event_name == 'push' && 'publish' || github.ref }}, cancel-in-progress: ${{ github.event_name != 'push' }} }`: tag runs share one group and never cancel each other, a newer dry run on the same ref cancels an older one, and dry runs never block a release. GitHub keeps only one pending run per group, so a third tag pushed while one runs and one waits replaces the waiting one; `RELEASING.md` says to push one tag at a time. A job's `if` uses `needs.prepare.outputs.dry_run`. Every job sets `timeout-minutes` (prepare 5, images 45, smoke 30, cli 30, packages 25, collect 10, publish 30, fresh-server 20).

`prepare`'s outputs, one `name=value` line each from `release-version.sh`: `version` (no `v`), `sha` (`GITHUB_SHA`), `dry_run` (`true`/`false`), `prerelease` (`true`/`false`), `image_tags` (space separated tag names without the repository, the exact version first), `npm_dist_tag`, `make_latest` (`true`/`false`).

| Job (name) | Runs on | Runs when | Permissions | Does |
|---|---|---|---|---|
| `prepare` (`Check the tag`) | `ubuntu-latest` | always | `contents: read`, `actions: read` | Full history checkout. Reads the raw version from `GITHUB_REF_NAME` (tag), `inputs.version` (manual) or `0.0.0-dryrun.$GITHUB_RUN_NUMBER` (pull request) through `env`, runs `release-version.sh`, and on a tag runs the AC-2 gate. Outputs every *Value sourcing* value |
| `images` (`Image <name>`), matrix `orvano`, `orvano-executor` | `ubuntu-latest` | always | tag: `contents: read`, `packages: write`; dry run: `contents: read` | `docker/setup-buildx-action`, `docker/login-action` to `ghcr.io` with `github.actor` and `GITHUB_TOKEN` (tag only). On a tag it first runs `docker buildx imagetools inspect ghcr.io/orvanohq/<name>:<version>`; if that answers, it skips the build (AC-4). Otherwise `docker/build-push-action` with both platforms, `build-args: VERSION=<version>`, `push` only on a tag, tag `ghcr.io/orvanohq/<name>:sha-<sha>`, `provenance: false`, `sbom: false`, the CI's `gha` cache scopes. No job output (a matrix keeps only one leg's): later jobs read digests from the registry |
| `smoke` (`Smoke test (<arch>)`), matrix `amd64` on `ubuntu-latest`, `arm64` on `ubuntu-24.04-arm` | as named | tag only | `contents: read`, `packages: read` | `docker/login-action` to GHCR with `github.actor` and `GITHUB_TOKEN`, then `ORVANO_SMOKE_IMAGE_TAG=sha-<sha> deploy/smoke-test.sh` |
| `cli` (`CLI <rid>`), matrix of six | `ubuntu-latest` (linux-x64), `ubuntu-24.04-arm` (linux-arm64), `macos-latest` (osx-arm64), `macos-15-intel` (osx-x64), `windows-latest` (win-x64), `windows-11-arm` (win-arm64) | always | `contents: read` | `actions/setup-dotnet` from `global.json`; every step `shell: bash`. `dotnet publish cli/Orvano.Cli -c Release -r <rid> -p:Version=<version> -o out`; runs `out/orvano$EXT --version` (`EXT` is `.exe` on Windows) and compares. Copies only `out/orvano$EXT` (no `.pdb` or `.dbg`) and `cli/LICENSE` into a folder `orvano-cli-<version>-<rid>/`, then archives it: `tar -czf` with `--owner=0 --group=0` and the binary mode `0755` on Linux and macOS, `7z a -tzip` on Windows. Uploads artifact `cli-<rid>` |
| `packages` (`SDK packages and deploy bundle`) | `ubuntu-latest` | always | `contents: read` | pnpm and Node from `.nvmrc`, Flutter through `.github/scripts/setup-flutter.sh` (its `dart` runs every Dart command). `pnpm install --frozen-lockfile`, `pnpm --filter orvano build`, `pnpm --filter orvano test:dist` in the checkout; then `release-stamp.sh <version> $RUNNER_TEMP/stamp` (*Stamping*), `pnpm pack` in the npm copy, the tarball checks of *Stamping*, `npm publish --dry-run --provenance=false <tgz>`, `dart pub get` and `dart pub publish --dry-run` in each Dart folder, `release-bundle.sh <version> $RUNNER_TEMP/bundle`. Uploads artifact `packages`: the tarball, `orvano-dart-<version>.tar.gz` and `orvano_flutter-<version>.tar.gz` (each stamped folder without `.dart_tool`, `pubspec.lock` or the override) and the bundle |
| `collect` (`Collect the release files`) | `ubuntu-latest` | always | `contents: read` | `actions/download-artifact` for `cli-*` and `packages`; writes `SHA256SUMS` over the bundle and the six CLI archives only (`sha256sum`, sorted by name, file names without folders); uploads one artifact `release-<version>` holding everything (AC-15). `Publish` uses exactly these files |
| `publish` (`Publish`) | `ubuntu-latest`, `environment: release` | tag only, needs all above | `contents: write`, `packages: write`, `id-token: write` | *Publish steps*. A sparse checkout of `.nvmrc` and `.github/scripts` only; `gh` runs with `GH_TOKEN` (`GITHUB_TOKEN`) and `GH_REPO` (`GITHUB_REPOSITORY`) |
| `fresh-server` (`Fresh server check`) | `ubuntu-latest` | tag only, needs `publish` | `contents: read` | AC-13, with `curl` and no `docker login` and no checkout; `curl -k` against `https://localhost` |

Every third party action is pinned to a full commit SHA, reusing the CI's pins where the CI already uses the action (checkout, setup-dotnet, setup-node, pnpm, setup-buildx, build-push, upload-artifact) and pinning `docker/login-action` and `actions/download-artifact` at their current release. The workflow calls `gh` (preinstalled) for the release, never a release action.

### Publish steps

In this order, each one safe to repeat (AC-14):

1. Download `release-<version>`, run `sha256sum --check SHA256SUMS`, untar the two Dart folders.
2. For each image (images first, because the fresh server check needs them; a later failure is fixed by a rerun, AC-14): read the candidate digest with `docker buildx imagetools inspect ghcr.io/orvanohq/<image>:sha-<sha>`. If the version tag exists, skip when its digest matches and fail when it does not. Otherwise `docker buildx imagetools create` with one `-t` per tag of *Tag rules* from `ghcr.io/orvanohq/<image>@<candidate digest>`, then inspect the version tag and fail unless its digest equals the candidate's (AC-8).
3. npm: `actions/setup-node` with `.nvmrc` and `registry-url: https://registry.npmjs.org`; fail unless `npm --version` is at least 11.5.1 (trusted publishing needs it). If `npm view orvano@<version> version` prints the version, log and skip; otherwise `npm publish orvano-<version>.tgz --tag <npm_dist_tag> --access public`. Provenance comes from `publishConfig.provenance` and trusted publishing.
4. pub.dev, for `orvano` then `orvano_flutter`: if `https://pub.dev/api/packages/<name>/versions/<version>` answers `200`, log and skip. Otherwise fetch an OIDC token (`curl "$ACTIONS_ID_TOKEN_REQUEST_URL&audience=https://pub.dev"` with `ACTIONS_ID_TOKEN_REQUEST_TOKEN`), `dart pub token add https://pub.dev --env-var PUB_TOKEN` with that token in `PUB_TOKEN`, and `dart pub publish --force` from the stamped folder (Flutter's `dart` for both). Between the two packages, poll the `orvano` package listing (`https://pub.dev/api/packages/orvano`, which `dart pub` resolves from) every 10 seconds for up to 10 minutes until its `versions` include the version; the version URL answers sooner than the listing, so it is no proof the solver will find it.
5. GitHub Release: if `gh release view v<version>` fails, `gh release create v<version> --verify-tag --generate-notes --title v<version>` with `--prerelease` for a prerelease and `--latest` or `--latest=false` per *Tag rules*, plus the assets; otherwise `gh release upload v<version> --clobber` with the assets.
6. Write a job summary listing every tag, package and asset published.

### Tag rules

`release-version.sh` derives them from the version and the repo's existing `v*` tags (`git tag --list 'v*'` after a `fetch-depth: 0` checkout, kept only when they pass AC-1, compared by SemVer precedence, not string order). The version being released always counts as one of the tags, whether or not the tag exists yet (a dry run computes what its tag would get):

| Version | Image tags | npm dist tag | GitHub latest |
|---|---|---|---|
| Prerelease (`0.3.0-alpha.1`), no stable yet, the highest tag | `0.3.0-alpha.1` | `latest` | no |
| Prerelease after a stable, or not the highest tag | `0.3.0-alpha.1` | `next` | no |
| Stable and the highest stable tag (`0.3.0`) | `0.3.0`, `0.3`, `0`, `latest` | `latest` | yes |
| Stable but older than the highest stable (`0.2.5` after `0.3.0`) | `0.2.5` | `backport` | no |

`0` as a major tag is kept for `0.x` too, so the rule has no special case.

### Stamping

`release-stamp.sh <version> <out>` works on copies (`<out>/npm/orvano`, `<out>/dart/orvano`, `<out>/dart/orvano_flutter`), refuses an `<out>` inside the git checkout (a Dart dry run there warns about modified files), and fails if any expected line is missing:

- npm copy of `sdks/ts/orvano`: only `package.json`, `README.md`, `LICENSE` and the already built `dist/` (it fails when `dist/` is missing). `version` set to the version and `private` removed (with `jq`). The copy is packed with `pnpm pack`, which applies `publishConfig` (the `dist/` exports and types), so the tarball needs no workspace. The `packages` job then checks the tarball's `package.json`: the version, no `private`, every `exports` and `types` path under `dist/`, and `publishConfig.provenance` `true`.
- `dart/orvano`: `version:` set, `publish_to: none` removed, `orvanoSdkVersion` in `lib/src/client/version.dart` set.
- `dart/orvano_flutter`: the same two pubspec edits, and the `orvano:` path dependency replaced by `orvano: ^<version>`.
- Both Dart `CHANGELOG.md` files get `## <version>` and a line linking `https://github.com/orvanohq/orvano/releases/tag/v<version>` at the top.
- `<out>/dart/orvano_flutter/pubspec_overrides.yaml` pointing `orvano` at `../orvano`, so the `packages` job's dry run (on every run, tag runs included) resolves a version that is not on pub.dev yet. The archived folder in the artifact leaves it out, so `Publish` resolves the real `orvano` from pub.dev.

### Smoke test pull mode

`deploy/smoke-test.sh` reads `ORVANO_SMOKE_IMAGE_TAG` (its clean restart keeps it). When set, `VERSION` is its value and every place that names `compose.build.yaml` drops it: the `compose()` helper, the `config --quiet` checks of missing settings, and the first start, which becomes `compose pull --quiet` (up to 3 attempts 10 seconds apart, since the Docker Hub images can hit a pull limit) then `compose up --wait --wait-timeout 300` with no `--build`. The `nokey` stack already uses `compose.yaml` alone with `--no-build`. Every other step is unchanged, and none reads build output. Unset, it builds exactly as today.

### One time setup (in `RELEASING.md`, done by you, never by the workflow)

1. GitHub: create environment `release` with yourself as required reviewer, "Prevent self review" off (you push the tag and approve it), and a deployment rule allowing tags `v*` only. Add a tag ruleset so only admins can create, move or delete `v*` tags: a published version cannot be taken back, so who can start one matters. In the org's package settings, allow members (and so Actions) to create public packages.
2. First release bootstrap, after this feature is merged: run the `Release` workflow by hand on `main` with version `0.3.0-alpha.1`, download `release-0.3.0-alpha.1`, then publish the two new packages yourself from it: `npm publish orvano-0.3.0-alpha.1.tgz --tag next --access public --provenance=false` (then grant the `orvano` npm org's `developers` team access) and `dart pub publish` in the stamped `orvano` folder (then move it to the `orvano.dev` publisher). `orvano_flutter` already exists and is left to the workflow.
3. npm: on the `orvano` package, add a trusted publisher: GitHub Actions, `orvanohq/orvano`, workflow `release.yml`, environment `release`.
4. pub.dev: on `orvano` and `orvano_flutter`, enable automated publishing from GitHub Actions: repository `orvanohq/orvano`, tag pattern `v{{version}}`, require environment `release`. Optionally mark `orvano_core` discontinued.
5. Push `v0.3.0-alpha.1` on the commit the dry run used, which must be `main`'s tip after its CI passed (main's CI cancels a run when a newer push arrives, so an older commit may never have a green run). The first candidate push creates the two GHCR packages, linked to this repo through the `org.opencontainers.image.source` label the Dockerfiles carry, so the repo's Actions keep write access. When the run waits for approval, set both packages public (package settings, Danger Zone), check under "Manage Actions access" that `orvanohq/orvano` still has write, then approve. The npm and `orvano` pub steps skip (the versions exist), `orvano_flutter` publishes, and the fresh server check proves the anonymous pull.

No repository secret is created at any point. The CLI binaries are not code signed (macOS quarantine, Windows SmartScreen warn); signing is feature 73's and 98's.

### Gate details

`status=success` on `main`'s push run also counts a run whose `changes` job turned jobs off, but a push to `main` always runs every job (`ci-changes.sh --all`), so a green push run means every job passed.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Check the tag | raw version | `GITHUB_REF_NAME` without `v` (tag), `inputs.version` (manual), `0.0.0-dryrun.<GITHUB_RUN_NUMBER>` (pull request) |
| Check the tag | `dry_run` | `true` unless the event is a tag push |
| Check the tag | `prerelease` | the version has a `-` part (AC-1 grammar) |
| Check the tag | `image_tags`, `npm_dist_tag`, `make_latest` | *Tag rules*, from the version and `git tag --list 'v*'` |
| Check the tag | on main | `git merge-base --is-ancestor $GITHUB_SHA origin/main` after a full fetch |
| Check the tag | CI green | `gh api repos/{repo}/actions/workflows/ci.yml/runs?head_sha=<sha>&event=push&branch=main&status=success`, `total_count > 0` |
| Images | candidate tag | `sha-` plus `GITHUB_SHA` |
| Images | image version label and assembly version | the `VERSION` build arg, from the validated version (the Dockerfiles already pass it to `-p:Version`) |
| CLI | binary version | `-p:Version=<version>` |
| Packages | npm and Dart versions, Flutter's dependency, CHANGELOG entry | `release-stamp.sh` from the validated version |
| Packages | bundle `ORVANO_VERSION` | `release-bundle.sh` from the validated version |
| Publish | npm credential | npm trusted publishing (the job's OIDC token, environment `release`) |
| Publish | pub.dev credential | OIDC token, audience `https://pub.dev`, fetched in the step |
| Publish | GHCR and GitHub Release credential | `GITHUB_TOKEN` with the job's permissions |
| Publish | release notes | `--generate-notes` from merged pull requests since the previous tag |
| Fresh server check | bundle URL | `https://github.com/orvanohq/orvano/releases/download/v<version>/orvano-deploy-<version>.tar.gz`, built from `GITHUB_REPOSITORY` |
| Fresh server check | `POSTGRES_PASSWORD`, `ORVANO_MASTER_KEY` | `openssl rand -hex 32`, `openssl rand -base64 32` on the runner |

### Key invariants

- One version per release: every artifact's version equals the validated tag version (AC-3).
- Nothing public before approval: before `Publish`, the only write anywhere is the candidate image push to GHCR, which starts private for a new package and is a `sha-` tag for an existing one.
- A version tag on an image always names the exact bytes that passed the smoke test on both processors (same digest).
- A prerelease never moves `latest` on GHCR or GitHub, and on npm only while no stable version exists; an older stable release never moves a moving tag.
- The committed repo never holds a released version number or a publishable manifest (`private: true` and `publish_to: none` stay), so a stray local `npm publish` or `dart pub publish` refuses.
- The workflow reads no repository secret.

### Security model

- Who can release: whoever can push a `v*` tag starts a run, but only a required reviewer of the `release` environment can let it publish. npm and pub.dev accept OIDC tokens only from `orvanohq/orvano`'s `release.yml` (npm) or tag pattern `v{{version}}` (pub.dev), and only in environment `release`, so a fork, another workflow or a branch run cannot publish.
- Pull request dry runs come from forks too: they get only `contents: read`, no environment and no OIDC permission, and check out the pull request's code without any secret.
- Script injection: the tag and the `version` input are attacker shaped strings. They reach `release-version.sh` only through an environment variable, it rejects anything outside AC-1's grammar before printing it, and every other job reads only its outputs.
- Supply chain now: actions pinned by SHA; npm provenance through trusted publishing. Image signing, SBOMs and build provenance are feature 98 (*Handed to later specs*).
- No regulated data is involved.

### Configuration required

No environment variable and no secret. Outside the repo, by you (*One time setup*): the `release` environment, the npm trusted publisher, pub.dev automated publishing on both packages, GHCR visibility after the first push, and the first manual publishes of npm `orvano` and pub.dev `orvano`.

### Observability

Each job writes a short `$GITHUB_STEP_SUMMARY`: `Check the tag` the version and derived values, `Publish` everything it published or skipped, `Fresh server check` the version it found running. A failed smoke test prints every container log (it already does).

### Docs site

`docs/start/install-a-release` ("Install a release"), second in Start here after the overview, before `check-your-server`. It covers what you need (a Linux server with Docker Engine and Compose v2, ports 80 and 443), downloading `orvano-deploy-<version>.tar.gz` and `SHA256SUMS` from the release page, `sha256sum --check --ignore-missing`, filling `.env` (password, master key, domain), `docker compose up -d --wait`, claiming the instance (link to First run), pinning (the `ORVANO_VERSION` line is the pin), upgrading (new bundle or new `ORVANO_VERSION`, `docker compose pull`, `up -d --wait`), and rolling back (restore your backup, pin the previous version; link to the backup note until feature 96). Its commands are bash blocks; it has no compiled sample, since nothing in it is SDK code.

### Critical test scenarios

- Happy path: the tag `v0.3.0-alpha.1` on a green main commit builds, smoke tests both processors, waits, and after approval publishes images, packages and the release, then the fresh server check passes. Verified for real on your first tag; before that by the dry run plus `release-test.sh`, verifies **AC-3** to **AC-13**
- Bad tag: `v0.3`, `v0.3.0+build.1`, `v01.2.3` and `v0.3.0-` fail in `Check the tag` (script tests), verifies **AC-1**
- Gate: a commit off main and a commit with no green push CI are refused (the gate's logic is a function in `release-version.sh` tested with stubbed answers), verifies **AC-2**
- Tag rules: prerelease, highest stable and older stable map to the table's tags (script tests), verifies **AC-8**, **AC-9**, **AC-11**
- Stamping and bundle: the stamped copies hold the version everywhere and the checkout is unchanged; the bundle holds exactly three files with one changed line (script tests and the CI job), verifies **AC-3**, **AC-12**, **AC-17**
- Smoke pull mode: run locally against images built and tagged by hand as `sha-test`, with no build file in the Compose command, verifies **AC-5**
- Rerun: each publish step skips an existing version (script level check of the skip conditions), verifies **AC-14**
- Permissions: `actionlint` passes and a dry run's jobs show no write permission, verifies **AC-15**, **AC-16**, **AC-18**

### Handed to later specs

- Feature 41 (private alpha gate): starts from `Install a release` and a published `v0.3.0-alpha.N`; the `Fresh server check` job is the minimal version of its first step.
- Feature 73 (CLI distribution): points npm, Homebrew, Scoop and winget at the `orvano-cli-<version>-<rid>` archives and `SHA256SUMS`; decides the npm scope for the CLI wrapper.
- Feature 93 (install script): downloads the same bundle.
- Feature 95 (upgrades): `orvano server upgrade` pins `ORVANO_VERSION` the same way the docs page does.
- Feature 98 (supply chain hardening): turns on `provenance: mode=max` and `sbom: true` in `images` (they are explicitly off now), adds `cosign sign` by digest and `actions/attest-build-provenance` in `Publish` after step 2 (the job already has `id-token: write`), and signs `SHA256SUMS`. npm provenance already ships from the first OIDC publish.

## Build plan

Tracer bullet: the thinnest end to end release first (validate, one image candidate, stamped packages, a dry run), then thicken.

1. `release-version.sh` with AC-1's grammar, *Tag rules* and the gate function, plus `release-test.sh` covering them, satisfies **AC-1**, **AC-2**, **AC-8**
2. `release-stamp.sh` and `release-bundle.sh`, the Dart package fixes (`LICENSE`, `CHANGELOG.md`, pubspec fields), and their tests; check both `dart pub publish --dry-run` and `npm publish --dry-run` locally on the stamped copies, satisfies **AC-3**, **AC-12**, **AC-17**
3. Move the development version to `0.3.0-dev`, satisfies **AC-20**
4. `deploy/smoke-test.sh` pull mode, checked locally against hand tagged images, satisfies **AC-5**
5. `release.yml` with `prepare` (the tag check and the main and CI gate), `images`, `cli`, `packages` and `collect` (the dry run path), satisfies **AC-1**, **AC-2**, **AC-4**, **AC-6**, **AC-15**, **AC-18**
6. `smoke`, `publish` and `fresh-server` jobs, satisfies **AC-5**, **AC-7**, **AC-8**, **AC-9**, **AC-10**, **AC-11**, **AC-13**, **AC-14**
7. The `release-check` CI job and `ci-changes.sh` mapping, satisfies **AC-16**
8. Docs page, sidebar and its test, SDK install lines, `deploy/README.md`, `RELEASING.md`, satisfies **AC-19**
9. Run `actionlint` and every script test locally; the pull request itself runs the dry run (AC-15's pull request trigger) and the new CI job, satisfies **AC-15**, **AC-16**, **AC-18**

## Consequences

**Positive**:
- One tag gives a coherent, approved, smoke tested release on both processors, and each release proves the fresh server path feature 41 needs.
- No long lived publishing secret exists to leak or rotate.
- A dry run, by hand or on every pull request that touches the release, shows exactly what would ship.

**Negative / tradeoffs**:
- The SDKs share the server's version, so an SDK only fix still means a full release (and an image release with no server change). Splitting versions later needs per package tags and a compatibility table.
- The first release needs manual steps on three registries; trusted publishing cannot create a new package.
- A tag run costs about six CLI runners, two image builds and two smoke runs; macOS and Windows arm runners are slower to start.
- Candidate `sha-` tags pile up in GHCR (one per tag run) until a cleanup is added.
- The pub.dev shared tag pattern for two packages in one repo and the `windows-11-arm` Native AOT toolchain are not proven until the first real run; *Follow-up* names the fallbacks.

**Neutral**:
- The repo keeps `0.3.0-dev` and `0.0.0` in its manifests; released numbers live only in tags, registries and artifacts.
- `release-check` is a new CI job, not a required check, unless you add it to branch protection.

## Follow-up

- [ ] One time setup and the first release (`RELEASING.md`): you, after this feature merges. Nothing is published by the build of this feature.
- [ ] If pub.dev refuses one tag pattern for both Dart packages, use `orvano-v{{version}}` and `orvano_flutter-v{{version}}` patterns and have `RELEASING.md` push those two extra tags beside `v<version>` (a workflow token's tag push does not start a workflow).
- [ ] If `windows-11-arm` lacks the ARM64 MSVC tools for Native AOT, or `windows-11-arm` or `macos-15-intel` cannot install the `global.json` SDK, cross compile that RID on `windows-latest` or `macos-latest` and skip running its `--version` there. The first dry run after merge shows it.
- [ ] Feature 73: publish the CLI wrapper as `@orvano/cli` in the `orvano` npm org, the scope the design spec names.
- [ ] Deprecate `@orvano/js` and `@orvano/nextjs` (0.2.0) with a pointer to `orvano`, once `orvano` is on npm (you, by hand).
- [ ] A cleanup of old `sha-` candidate tags in GHCR (a scheduled job, or with feature 98).
- [x] Update `docs/design/spec.md` for the npm org name (`orvano`) and the first version (0.3.0).
