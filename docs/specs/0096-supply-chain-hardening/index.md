# 0096. Supply chain hardening

**Date**: 2026-12-16
**Status**: In Progress

## Summary

This spec makes every Orvano release provable: you can check that what you pull is exactly what the release workflow built from a tagged commit. The six images get a keyless signature (a signature made with the workflow's own short lived GitHub identity instead of a stored key, through Sigstore's `cosign`) on the exact digest the release promotes, and carry an SBOM (a list of every package inside) and build provenance (a record of how and from what they were built). The GitHub Release files (the CLI archives, the deploy bundle, `install.sh` and `SHA256SUMS`) get GitHub artifact attestations, the npm packages keep npm provenance, and a new docs page shows a self hoster how to check all of it. Dependabot (GitHub's dependency update bot) opens grouped weekly pull requests for every ecosystem the repo uses, and none of this needs a new secret.

## Requirements

**User stories**:
- As a self hoster, I want to check that an Orvano image I pull was built by Orvano's release workflow from a tagged commit, so that a compromised registry, mirror or account cannot hand me other bytes.
- As a self hoster, I want to read the list of packages inside each image, so that I can tell whether a published vulnerability affects me.
- As a self hoster or app developer, I want to check a CLI archive, `install.sh` or an npm package came from the release workflow, so that I trust what I run on my server or laptop.
- As the maintainer, I want dependency updates to arrive as a few grouped, reviewable pull requests that pass the DCO check, so that the stack stays current without a flood.
- As the maintainer, I want the dry run to prove the signing and attestation path before a real tag, so that the first signed release does not fail at `Publish`.

**Acceptance criteria**:
- **AC-1**: On a tag, the `images` job builds each of the six images with `provenance: mode=max` and `attests: type=sbom,generator=docker/buildkit-syft-scanner:1.13.0@sha256:a190…` (BuildKit's SBOM scanner, pinned by digest instead of the moving `stable-1` that `sbom: true` pulls). After the push, `release-images.sh attestations` checks the candidate `sha-<commit>` index: it has exactly one `linux/amd64` and one `linux/arm64` image manifest, and for each of them one attestation manifest holding an SPDX SBOM (`https://spdx.dev/Document`) and a SLSA provenance statement (`https://slsa.dev/provenance/v0.2` or `/v1`). Any gap fails the job before approval.
- **AC-2**: The only build argument any image build gets is `VERSION` (because `mode=max` records build argument values), and no image build uses a secret mount. `release-test.sh` fails otherwise.
- **AC-3**: In `Publish`, after the approval, `release-images.sh promote` gives each image its tags by digest (spec 0029, AC-8, unchanged in behavior, moved from inline shell into the script) and then checks the promoted version tag still has AC-1's attestations and the candidate's index digest.
- **AC-4**: In `Publish`, after the promotion and before any package is published, `release-images.sh sign` signs each image's promoted digest (`ghcr.io/orvanohq/<image>@sha256:…`, never a tag) with `cosign sign --yes`, keyless, through the job's OIDC token, then verifies it with `cosign verify --certificate-identity https://github.com/orvanohq/orvano/.github/workflows/release.yml@refs/tags/v<version> --certificate-oidc-issuer https://token.actions.githubusercontent.com`. The identity's repository part is `github.repository` exactly, case included. `cosign` comes from `sigstore/cosign-installer` v4.1.4 (pinned by SHA) with `cosign-release: v3.1.6`. When that verify already passes (a rerun), it skips the sign and says so in the summary. A failed sign or verify fails `Publish` before npm, pub.dev, NuGet or the GitHub Release.
- **AC-5**: In `Publish`, before the GitHub Release is created, `actions/attest` (v4.2.2, pinned by SHA, no `push-to-registry`, so no `artifact-metadata` permission) makes one SLSA build provenance attestation whose subjects are the eight files `SHA256SUMS` lists plus `SHA256SUMS` itself, stored in GitHub's attestation store, and its Sigstore bundle (`steps.attest.outputs.bundle-path`) is copied to `$RUNNER_TEMP/release/orvano-<version>.sigstore.json`, after a check that it holds one statement with those nine subjects. The release gets ten assets: the eight, `SHA256SUMS` and the bundle. A rerun makes a fresh attestation and replaces the bundle asset.
- **AC-6**: Every npm publish (`orvano` and the seven `@orvano/cli` packages) passes `--provenance`. The packed `orvano` keeps `publishConfig.provenance: true` (checked in `packages`, as now), and every packed package's `repository.url` is `git+https://github.com/orvanohq/orvano.git`, which npm provenance requires to match the workflow's repository (checked in `packages` and in `release-test.sh` for the CLI's eight). `@orvano/management` stays private and unpublished.
- **AC-7**: `Fresh server check`, in its empty workspace with no registry login, verifies the release the way the docs page says: `cosign verify` with AC-4's exact identity for each of the six images at `<version>`; each image's SBOM and provenance readable for both platforms with `docker buildx imagetools inspect --format`; `gh attestation verify` for the downloaded bundle, `install.sh`, `SHA256SUMS` and the `linux-x64` CLI archive, once against GitHub's attestation store (`--repo orvanohq/orvano --signer-workflow orvanohq/orvano/.github/workflows/release.yml --source-ref refs/tags/v<version>`) with `GH_TOKEN` set to the job's token, and once from the downloaded `orvano-<version>.sigstore.json` (`--bundle`, no attestation store lookup; Sigstore's trusted root still comes over the network) with no token and an empty gh config, as the docs page promises someone with no GitHub sign in; `npm view <package>@<version> dist.attestations.provenance.predicateType` answers a SLSA provenance type for each of the eight npm packages (with the job's existing 30 attempt wait, since attestations can lag); and `npm audit signatures` passes in a scratch project (`npm init -y`, then `npm install orvano@<version> @orvano/cli@<version>`). Any failure fails the job.
- **AC-8**: A dry run proves the image half with nothing leaving the runner: `images-dry-run` waits for a registry service container (`registry:3`, pinned by digest, port 5000) to answer `/v2/`, builds with AC-1's attestations through a `network=host` builder that treats `localhost:5000` as plain HTTP, pushes `localhost:5000/orvanohq/<image>:sha-<sha>`, runs `release-images.sh attestations` on the candidate, `promote` with `prepare`'s `version` as the only tag (`RELEASE_IMAGES` narrows the script to the leg's one image), `attestations` again on the promoted tag, reads the SBOM and provenance for both platforms with the same `imagetools inspect --format` commands `Fresh server check` runs, then `sign` and `verify` with a key pair made in the job (`cosign generate-key-pair`, empty password, `--use-signing-config=false --tlog-upload=false`, verified with `--insecure-ignore-tlog=true`). No dry run job gets `id-token: write`, `attestations: write` or `packages: write` (spec 0029, AC-15, extended).
- **AC-9**: Only `Publish` has `id-token: write` and `attestations: write`; `Fresh server check` has `attestations: read` and no write permission. Signing and attesting read no secret: only `Publish` reads `RELEASE_APP_PRIVATE_KEY` and `WINGET_TOKEN`, as before. Every new action is pinned to a full commit SHA with its version in a comment.
- **AC-10**: Every `FROM` in `deploy/*.Dockerfile` names `image:tag@sha256:<digest>`, the multi platform index digest (as the registry answers for the tag), including the `--platform=$BUILDPLATFORM` build stages and both Caddy images; `release-test.sh` fails on one that does not, accepting `--platform` flags and `AS` clauses.
- **AC-11**: `.github/dependabot.yml` turns on version updates, each on a weekly Monday schedule with a cooldown (7 days, 14 for a major), for: `github-actions` (`/`, which updates the SHA and its version comment), `nuget` (`/`, central versions in `Directory.Packages.props`), `dotnet-sdk` (`/`, `global.json`), `npm` (`/`, the pnpm workspace), `docker` (`/deploy`), `docker-compose` (`/deploy`, `/deploy/dev`), `pub` (`/sdks/dart/orvano`, `/sdks/dart/orvano_flutter`, `/examples/flutter`) and `gradle` (`/examples/flutter/android`). Minor and patch updates of an ecosystem come as one grouped pull request (group `<ecosystem>-minor-patch`, `update-types: [minor, patch]`); majors come one by one. `open-pull-requests-limit` is 5 per ecosystem, every pull request gets the label `dependencies`, and commit messages are conventional (`commit-message: prefix: ci` for actions, `prefix: build` for the rest, both `include: scope`, so `ci(deps):` and `build(deps):`). It ignores `starlight-llms-txt` (patched in `patches/`, bumped by hand per `website/AGENTS.md`), `@types/node` majors (Node stays on 26 by `engines`) and `postgres` majors (a data upgrade). `release-test.sh` checks the file parses, every directory it names exists, and the ignores are present.
- **AC-12**: The DCO check passes a commit with no sign off only when all of these hold: the pull request was opened by `dependabot[bot]` (`DCO_PR_AUTHOR`, from the event), its head branch is in this repository (`DCO_HEAD_REPO` equals `DCO_BASE_REPO`) and starts with `dependabot/` (`DCO_HEAD_REF`); and the commit's `author.login` is `dependabot[bot]`, its `committer.login` is `web-flow`, and `commit.verification` is `verified: true` with reason `valid` (what a real Dependabot commit carries). Each commit is judged on its own, so a person's commit pushed onto a Dependabot branch still needs a sign off, and every other pull request is judged exactly as before. `check-dco-test.sh` covers the pass, each condition failing on its own, and a mixed pull request, and the `release-check` CI job runs it; `ci-changes.sh` already runs that job for every `.github/` path.
- **AC-13**: The docs site gains `Verify a release` in the Operate group (after Backups and restore): verifying an image with `cosign verify` (exact identity, and the per version identity explained), reading its SBOM and provenance, verifying a CLI archive, `install.sh` and `SHA256SUMS` with `gh attestation verify` (signed in, or offline with the bundle), verifying npm packages with `npm audit signatures`, and saying plainly what pub.dev and NuGet offer instead and that the CLI binaries carry no Apple or Windows code signature. `release-test.sh` checks the page's identity, issuer and `gh` flags equal the workflow's (the page's commands are the sample, run for real by `Fresh server check`). The sidebar test lists the page.
- **AC-14**: `RELEASING.md` says what each release signs and attests, how `Publish` and `Fresh server check` prove it, what only you can turn on (Dependabot alerts and security updates, the dependency graph), and replaces "Signing comes with feature 98" with the deferred code signing follow up. The root `AGENTS.md` release lines name this spec.

## Decision

**Chosen option**: Option 1: cosign keyless signatures on the promoted image digests with BuildKit's SBOM and provenance inside the image index, GitHub artifact attestations for the release files, npm provenance for npm, and Dependabot.

Images are signed after the approval in `Publish`, on the digest it promotes; their SBOM and provenance ride inside the signed index, so one signature covers all three. Files use GitHub's own attestation action and store, with the Sigstore bundle attached for offline checks. The dry run proves the image path against a registry on the runner with a throwaway key.

**Implementation skills**: `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

- Spec 0029: AC-4's candidate push gains attestations; AC-8's promotion moves into `release-images.sh` and is followed by signing (AC-4 here); AC-11's asset count goes from nine (as amended by spec 0089) to ten; AC-13's fresh server check gains AC-7's verification; AC-15's dry run pushes to a registry on the runner (still nothing leaves it). Its *Handed to later specs* line for feature 98 is done by this spec.
- Spec 0077: the CLI npm publishes pass `--provenance` explicitly.
- Spec 0089: `install.sh` is now attested too; the install script itself still checks the CLI archive against `SHA256SUMS` only (a server needs neither `gh` nor `cosign`).
- `check-dco.sh` (CONTRIBUTING's DCO rule) gains the Dependabot exception of AC-12.

### Projects and files this feature creates or changes

| Path | Change |
|---|---|
| `.github/workflows/release.yml` | `images`: attestations on, the check step. `images-dry-run`: registry service, `network=host` builder, push, check, promote, throwaway sign and verify. `publish`: `attestations: write`, cosign installer, promote and sign through the script, `actions/attest`, ten assets. `fresh-server`: `attestations: read`, cosign installer, the verification steps |
| `.github/scripts/release-images.sh` | New: `list`, `digest`, `attestations`, `promote`, `sign`, `verify` (*Image script*) |
| `.github/scripts/release-test.sh` | Tests of `release-images.sh` against fake `docker` and `cosign`, the workflow invariants (AC-2, AC-9, matrices equal `list`), the Dockerfile pins (AC-10), `dependabot.yml` (AC-11) and the docs drift (AC-13) |
| `.github/scripts/check-dco.sh`, `.github/scripts/check-dco-test.sh` | AC-12 |
| `.github/workflows/ci.yml` | `release-check` runs `check-dco-test.sh` |
| `.github/dependabot.yml` | New, AC-11 |
| `deploy/orvano.Dockerfile`, `orvano-executor.Dockerfile`, `orvano-caddy.Dockerfile` | Every `FROM` pinned by digest (the runtime images already are) |
| `website/src/content/docs/docs/operate/verify-a-release.mdx`, `website/sidebar.mjs`, `website/tests/docs.spec.ts` | AC-13 |
| `RELEASING.md`, `AGENTS.md`, `deploy/AGENTS.md` | AC-14 (through `/sync`) |

### Image script

`release-images.sh <mode> …`, bash, `set -euo pipefail`, reading registry state only through `docker buildx imagetools inspect` and signing only through `cosign`, so the tests run it against fakes on `PATH`. `REGISTRY` (default `ghcr.io/orvanohq`) is the image prefix; the dry run sets `localhost:5000/orvanohq`.

- `list`: prints the six image names, one per line. The single list; `release-test.sh` checks both matrices equal it.
- `digest <ref>`: prints the index digest (`.Manifest.digest` of `--format '{{json .Manifest}}'`), fails unless it starts `sha256:`.
- `attestations <ref>`: reads `--raw`; requires `mediaType` an OCI index or Docker manifest list; exactly one manifest each with platform `linux/amd64` and `linux/arm64`; for each, exactly one manifest annotated `vnd.docker.reference.type: attestation-manifest` whose `vnd.docker.reference.digest` names it; reads that attestation manifest by digest (`--raw <repo>@<digest>`) and requires a layer with `in-toto.io/predicate-type` `https://spdx.dev/Document` and one starting `https://slsa.dev/provenance/`.
- `promote <sha> <version> <tags…>`: spec 0029's loop for every image: candidate digest, skip when `<version>` already has it, refuse when it has another, `imagetools create` with every tag, then check `<version>`'s digest equals the candidate's and run `attestations` on it. Writes one summary line per image to `$GITHUB_STEP_SUMMARY` when set.
- `sign <version>`: for every image, the digest of `<version>`; `verify` it first and skip when it passes; else `cosign sign --yes <repo>@<digest>`, then `verify`, asked up to six times ten seconds apart (amended 2026-12-30: GHCR served a new signature a few seconds late on `v0.3.0-beta.1`). With `RELEASE_SIGN_KEY` set (the dry run), signs with `--key "$RELEASE_SIGN_KEY" --use-signing-config=false --tlog-upload=false` and `--allow-http-registry`.
- `verify <version>`: for every image, `cosign verify <repo>@<digest>` with AC-4's identity and issuer, built from `GITHUB_REPOSITORY` (default `orvanohq/orvano`) and `<version>`; with `RELEASE_SIGN_PUB` set, `--key "$RELEASE_SIGN_PUB" --insecure-ignore-tlog --allow-http-registry` instead.

### Publish order

1. Check the files and the release App setup (unchanged).
2. Promote the images (`release-images.sh promote`).
3. Sign the images (`release-images.sh sign`).
4. npm, pub.dev, CLI npm, NuGet (unchanged, plus `--provenance` on npm).
5. Attest the release files (`actions/attest`, `subject-path` the nine files, then copy `steps.attest.outputs.bundle-path` to `orvano-<version>.sigstore.json`).
6. Create the GitHub Release with ten assets, then the tap, bucket, skills, winget and templates steps (unchanged).

### Value sourcing

| Action | Value | Source |
|---|---|---|
| sign, verify, fresh server, docs | certificate identity | `https://github.com/` + `GITHUB_REPOSITORY` + `/.github/workflows/release.yml@refs/tags/v` + the validated version from `prepare` |
| sign, verify | OIDC issuer | the constant `https://token.actions.githubusercontent.com` |
| sign | the digest signed | the registry: `imagetools inspect` of the promoted `<version>` tag, right before signing |
| promote | candidate digest | the registry: `sha-<sha>` from `prepare`'s `sha` |
| attestations | SBOM | `docker/buildkit-syft-scanner:1.13.0` pinned by digest, through `attests` |
| attestations | provenance | BuildKit (`provenance: mode=max`), the run's metadata |
| attest | subjects | the files in the downloaded artifact, after `sha256sum --check SHA256SUMS` |
| dry run sign | key pair | `cosign generate-key-pair` in the job, empty password, deleted with the runner |
| dry run registry | registry | service container `registry:3` pinned by digest on `localhost:5000` |
| dry run promote | version and tags | `prepare`'s `version` (`0.0.0-dryrun.<run>` or the input), as the only tag |
| fresh server, npm | the eight package names | `orvano`, `@orvano/cli` and the six `@orvano/cli-<platform>` names, written out in the job |
| fresh server | image list | the six names, written out in the job (it has no checkout); `release-test.sh` checks they equal `list` |
| npm provenance | attestation | npm, through trusted publishing and `--provenance` |

### Key invariants

- A signature is only ever made on a digest read from the registry after the promotion, and only in `Publish`, after the approval.
- The identity checked everywhere is exact for the version; nothing in the repo or docs tells a self hoster to accept any tag's identity without saying what that trusts.
- Nothing a dry run does reaches a public registry, transparency log or attestation store.
- No new secret: OIDC only.

### Security model

The trust root is GitHub's OIDC issuer plus Sigstore's public good instance (Fulcio certificates and the Rekor transparency log). A signature proves the workflow `release.yml` of `orvanohq/orvano` ran for tag `v<version>`; with spec 0029's tag ruleset (admins only) and the `release` environment approval, that means a person approved it. It does not prove the source was free of bugs or that every dependency is honest: the SBOM is there to answer that question later. Provenance `mode=max` makes the build arguments public; the only one is `VERSION` (AC-2). The provenance records the git source and commit that buildx reads from the checkout, but the proof of origin is the signature's identity, not the provenance text.

### Configuration required

None. No secret, variable or environment change. Repository settings only you can change are listed in `RELEASING.md` (AC-14).

### Critical test scenarios

- Fake registry index with both platforms and their attestations passes `attestations`; a missing SBOM, a missing provenance, a missing platform or a tag that is not an index fails it, AC-1.
- `promote` skips an existing equal digest, refuses another digest, and checks the promoted tag, AC-3.
- `sign` skips when verify passes, signs the digest (never a tag) when it fails, and fails when the second verify fails; key mode passes the dry run flags, AC-4, AC-8.
- Workflow checks: only `Publish` has `id-token` and `attestations: write`; no dry run job writes; only `VERSION` as a build argument; the matrices and the fresh server list equal `list`, AC-2, AC-8, AC-9.
- A `FROM` without a digest fails, AC-10. `dependabot.yml` with a missing directory fails, AC-11.
- The DCO cases of AC-12.
- The docs page's identity, issuer and flags equal the workflow's, AC-13.
- The pull request's `Release` dry run runs AC-8 end to end on GitHub's runners.

### What only a real tag proves

GHCR accepting the attestation manifests and cosign's signatures; keyless signing through Fulcio and Rekor; `actions/attest` writing to GitHub's store; anonymous `cosign verify` and `gh attestation verify` against the published release; npm showing provenance and `npm audit signatures` passing. `Fresh server check` (AC-7) proves each of these on the first tag after this merges.

## Build plan

Tracer Bullet: the image path end to end first (it carries the most risk and the dry run can prove it), then the files, then the docs and the update bot.

1. `release-images.sh` with `list`, `digest`, `attestations`, `promote`, and its tests against a fake `docker`, satisfies AC-1, AC-3.
2. `images` and `images-dry-run`: attestations on, the registry service, push, check, promote; `Publish` uses `promote`, satisfies AC-1, AC-2, AC-3, AC-8.
3. `sign` and `verify` modes, the cosign installer, signing in `Publish` and the throwaway key in the dry run, with tests against a fake `cosign`, satisfies AC-4, AC-8, AC-9.
4. `actions/attest` and the bundle asset in `Publish`; `--provenance` on npm, satisfies AC-5, AC-6, AC-9.
5. `Fresh server check` verification, satisfies AC-7.
6. Digest pins in the three Dockerfiles and their check, satisfies AC-10.
7. `dependabot.yml`, its check, and the DCO exception with `check-dco-test.sh`, satisfies AC-11, AC-12.
8. The docs page, the sidebar test and the drift check, satisfies AC-13.
9. `RELEASING.md` and the `AGENTS.md` lines (`/sync`), satisfies AC-14.

## Consequences

**Positive**:
- A self hoster can prove an image, a CLI archive, `install.sh` or an npm package came from the release workflow for one tag, with public tools and no Orvano key to trust or rotate.
- Each image's SBOM travels with it, so a vulnerability question has an answer without pulling and scanning.
- Dependencies stay current in a few grouped pull requests a week, with a cooldown that keeps a freshly compromised release out for a week.

**Negative / tradeoffs**:
- GHCR lists `unknown/unknown` platform entries (the attestation manifests) and `sha256-…` signature tags beside each version. Harmless, but visible.
- Provenance `mode=max` publishes the build definition and arguments. Fine for an open source repo with one public argument; a future secret build argument would leak and is forbidden (AC-2).
- Signing depends on Sigstore's public good instance being up during `Publish`. An outage fails the step; a rerun finishes it.
- pub.dev and nuget.org have no provenance to give: those packages rely on trusted publishing (OIDC tied to this workflow and the `release` environment) and, for NuGet, nuget.org's repository signature.
- The dry run now pushes to a registry on the runner, which adds a few minutes to each image leg.
- Dependabot pull requests add review work and run CI; the cooldown and grouping keep it to a handful a week.

**Neutral**:
- The CLI binaries still carry no Apple notarization or Windows Authenticode signature, which needs paid certificates stored as secrets. Deferred (Follow-up).
- Dependabot alerts and security updates are repository settings only you can turn on; version updates start when `dependabot.yml` reaches `main`.

## Follow-up

- [ ] OS code signing for the CLI (Apple Developer ID and notarization, Windows Authenticode): needs paid certificates and two new `release` environment secrets, so it needs its own spec and your decision.
- [ ] Turn on Dependabot alerts, Dependabot security updates and the dependency graph in the repository settings (only you can).
- [ ] After the first tag with this feature, tick `verify.md`'s real tag steps from `Fresh server check`.
- [ ] Consider pinning the `# syntax=docker/dockerfile:1` frontend by digest. Dependabot updates neither it nor the SBOM scanner and registry digests in the workflow, so bump those by hand when you touch the release.
- [ ] `promote` skips an image whose version tag already holds the candidate (spec 0029's rerun rule), so a run that died between the version tag and `X.Y`, `X` or `latest` leaves those unset on a rerun. Fix it by setting the missing tags on the skip path, without moving one that a newer release owns (found by the review, 2026-12-16).
- [ ] Make the first tag after this merges an alpha (`0.3.0-alpha.N`): it is the rehearsal for keyless signing, the attestation store and npm provenance, which no dry run can reach.
