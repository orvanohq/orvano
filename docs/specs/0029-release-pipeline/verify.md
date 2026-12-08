# Verify: Release pipeline · spec 0029 · updated 2026-12-08

_Steps derived from spec 0029 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Nothing here publishes. A real tag run (AC-4, AC-5 on GitHub, AC-7 to AC-11, AC-13, AC-14) needs the one time setup in `RELEASING.md` and your approval, so before the first tag those criteria are checked through the dry run, the script tests and the workflow's text. Run from the repo root with Docker, bash, jq, `actionlint`, `shellcheck`, pnpm, Flutter and the .NET SDK. Use an empty folder outside the checkout (below, `$OUT`) for anything the scripts write.

## Scripts

- [x] `bash .github/scripts/release-test.sh` → every test passes (versions, `resolve` per event, injection, the gate, tag rules, stamping, the checkout unchanged, the bundle) → AC-1, AC-2, AC-3, AC-8, AC-12, AC-17
- [x] `RELEASE_EVENT=push RELEASE_RAW=v0.3` (and `v0.3.0+build.1`, `v01.2.3`, `v0.3.0-`) `release-version.sh resolve` → fails naming the form `vMAJOR.MINOR.PATCH[-prerelease]` → AC-1
- [x] `RELEASE_EVENT=workflow_dispatch RELEASE_RAW=0.3.0-alpha.1 … resolve` → `dry_run=true`, `prerelease=true`, `image_tags=0.3.0-alpha.1`, `npm_dist_tag=next`, `make_latest=false`; a `pull_request` gives `0.0.0-dryrun.<run>` → AC-8, AC-15
- [x] `gate_decision` with a commit off main, and with no green push run → refused, naming which check failed and that the job can be rerun → AC-2

## Packages and bundle (a local copy of the `packages` job)

- [x] `pnpm --filter orvano build && pnpm --filter orvano test:dist`, then `release-stamp.sh 0.3.0-alpha.1 $OUT/stamp`, `pnpm pack` the npm copy → the tarball's `package.json` has the version, no `private`, `publishConfig.provenance` `true`, every `exports` and `types` path under `./dist/` → AC-3, AC-15
- [x] `npm publish --dry-run --provenance=false --tag next` on the tarball → `+ orvano@0.3.0-alpha.1` under tag `next` → AC-9, AC-15
- [x] `dart pub publish --dry-run` in both stamped Dart folders → `orvano` 0 warnings, `orvano_flutter` 0 warnings and the override hint → AC-17
- [x] The stamped Dart archives → pubspec `version: 0.3.0-alpha.1`, no `publish_to`, `orvano_flutter` depends on `orvano: ^0.3.0-alpha.1`, `orvanoSdkVersion` is the version, `CHANGELOG.md` starts with `## 0.3.0-alpha.1` and the release link, no `pubspec_overrides.yaml` → AC-3, AC-17
- [x] `release-bundle.sh 0.3.0-alpha.1 $OUT` → `orvano/compose.yaml`, `orvano/Caddyfile`, `orvano/.env.example`; the first two byte for byte the `deploy/` files, the third differing only in `ORVANO_VERSION=0.3.0-alpha.1` → AC-12
- [x] `git status` after all of the above → nothing changed in the checkout; the committed manifests still say `0.0.0` with `private: true` and `publish_to: none` → AC-3

## CLI

- [x] `dotnet publish cli/Orvano.Cli -c Release -r osx-arm64 -p:Version=0.3.0-alpha.1 -o $OUT/cli`, then `$OUT/cli/orvano --version` → prints exactly `0.3.0-alpha.1` → AC-3, AC-6 (the other five platforms run on their own runners in the PR's dry run)

## Workflow

- [x] `actionlint` → no finding (with shellcheck on every `run:` block) → AC-16, AC-18
- [x] `release.yml`: every `uses:` is pinned to a 40 character SHA with a version comment; every checkout sets `persist-credentials: false`; every job has `permissions` and `timeout-minutes`; only `images` (tag only, `packages: write`) and `publish` (`environment: release`, `contents`, `packages` and `id-token: write`) can write; no `secrets.` anywhere; the tag and the `version` input reach a shell only through `env` in `prepare` → AC-7, AC-15, AC-18
- [x] `release.yml` concurrency: tag runs share `release-publish` and are never cancelled; other runs group by ref and cancel the older → AC-18
- [x] `publish` steps read in order: checksum check, promote by digest with the existing tag check, npm with the version skip, pub.dev with a token per publish and the 5 minute poll, `gh release create` or `upload --clobber` → AC-8 to AC-11, AC-14
- [x] `fresh-server`: no checkout, no login, bundle and `SHA256SUMS` by public URL, 3 pull attempts with the "make the packages public" message, `up -d --wait --wait-timeout 300`, `healthz` through Caddy, both version labels, logs on failure, `down -v` always → AC-13
- [ ] The pull request's own `Release` run (the dry run on `pull_request`) → `Check the tag`, `Images (dry run)` on both processors, six `CLI` jobs, `SDK packages and deploy bundle` and `Collect the release files` pass; smoke, publish and fresh server are skipped; the artifact `release-0.0.0-dryrun.<run>` holds the npm tarball, both Dart archives, six CLI archives, the bundle and `SHA256SUMS` → AC-6, AC-15

## Compose

- [ ] `deploy/smoke-test.sh` (build mode, `ORVANO_SMOKE_IMAGE_TAG` unset) → passes as before, now on `0.3.0-dev` → AC-5, AC-20 (not run here: Docker Desktop on this machine hung resolving `docker/dockerfile:1` and even in its credential helper, so the CI `smoke` job on the pull request covers it)
- [x] `ORVANO_SMOKE_IMAGE_TAG=<tag> deploy/smoke-test.sh` with images of that tag present → every Compose command uses `compose.yaml` alone, the first start pulls then runs `up --no-build`, every other step passes → AC-5 (checked here with a recording `docker` stand in that let the real `compose config` checks run: both missing setting checks passed with `-f compose.yaml` alone, then `pull --quiet` and `up --no-build --wait --wait-timeout 300`, and no call named `compose.build.yaml`; the real pull from GHCR runs on the first tag)

## CI

- [x] `.github/scripts/ci-changes.sh` on a change to `.github/`, `deploy/`, `sdks/`, `cli/`, `Directory.Build.props` or the root Node files → `release=true`; `--all` → `release=true`; a docs only change → `release=false` → AC-16
- [ ] The pull request's `CI` run → `Release scripts and workflow lint` passes, and every existing job name is unchanged → AC-16

## Docs and version

- [x] The docs build shows `/docs/start/install-a-release/` second in Start here; `pnpm --filter @orvano/website test:e2e` passes with the updated sidebar test; the TypeScript and Next.js pages show `npm install orvano@next`, the Dart and Flutter pages `^0.3.0-alpha.1`; `deploy/README.md` points to the page; `RELEASING.md` covers the one time setup, the bootstrap, cutting a release, a rerun and a bad release → AC-19
- [x] `0.3.0-dev` in `Directory.Build.props`, `deploy/.env.example`, `deploy/smoke-test.sh`, the CI image build args and `deploy/README.md`; no `0.2.0-dev` left → AC-20

## Value sourcing

- [x] The version comes from `GITHUB_REF_NAME` without `v`, `inputs.version` or `0.0.0-dryrun.<run>`, only through `release-version.sh resolve` → `prepare`
- [x] Image tags, the npm dist tag and GitHub latest come from *Tag rules* over `git tag --list 'v*'` → `tag_rules`
- [x] Every stamped value comes from the validated version → `release-stamp.sh`, `release-bundle.sh`, `-p:Version`, the `VERSION` build arg
- [x] Credentials: OIDC for npm and pub.dev, `GITHUB_TOKEN` for GHCR and the release, generated secrets in the fresh server check → `publish`, `fresh-server`
