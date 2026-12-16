# Review, claude/supply-chain-4ceb16, 2026-12-16

**Reviewed by**: Sonnet 5.5 (fresh reviewer; author model not stated)
**Scope**: 21 files, branch vs main
**Verdict**: Blocked

## Summary
Spec 0096 adds attestations to the six image builds, an image script (`release-images.sh`) for the promotion, signing and checking of those images, keyless cosign signing and `actions/attest` in `Publish`, a registry-backed dry run, and a Dependabot config. It also adds a Dependabot exception to the DCO check, a docs page, and an extended `release-test.sh`. The design is careful and the scripts are well tested (`release-test.sh` 590 passed, `check-dco-test.sh` 20 passed, actionlint and shellcheck clean). One real bug will fail `Publish` on the first tag: the attestation bundle step calls a script by a relative path from the wrong working directory, and no test catches it.

## Blockers
### 🔴 `release-attest.sh` is called by a path that does not exist from that step's working directory, `.github/workflows/release.yml:786-790`
**Problem**: The step "Keep the attestation bundle" sets `working-directory: ${{ runner.temp }}/release` and runs `.github/scripts/release-attest.sh "$VERSION" "$BUNDLE" .`. That relative path resolves under `$RUNNER_TEMP/release/`, not under the checkout, so the shell answers "No such file or directory" (exit 127). Every other script call in `Publish` uses a path relative to the checkout and has no `working-directory`, or it uses `$RUNNER_TEMP/...` arguments. This is the only call that combines the two.
**Why it matters**: On the first real tag, `Publish` fails after the images are promoted and signed and after npm, pub.dev and NuGet are published, but before the GitHub Release exists. A rerun fails the same way, so the release can never finish. The dry run cannot catch it because `publish` does not run in dry runs. `release-test.sh` line 1271 only greps for the text `release-attest.sh "$VERSION"`, so it passes.
**Suggested fix**: Call it as `"$GITHUB_WORKSPACE/.github/scripts/release-attest.sh"` (or drop `working-directory` and pass `"$RUNNER_TEMP/release"` as the directory argument). Tighten the `release-test.sh` check to match the exact invocation. Better still, add a check that no step with a `working-directory` under `runner.temp` runs a bare `.github/scripts/` path.

## Major
None.

## Minor
### 🟡 Docs claim the bundle check needs no GitHub sign in, but only a real tag proves it, `website/src/content/docs/docs/operate/verify-a-release.mdx:84-91`
**Problem**: The page says that with `--bundle` `gh` "asks GitHub's attestation store nothing". `Fresh server check` runs it with `GH_TOKEN` set, so it never proves the anonymous case. `gh attestation verify` also fetches a TUF trust root, and whether it needs a login in that mode is unproven.
**Why it matters**: The documented "no sign in" path is the one most self hosters would try, and nothing exercises it unauthenticated.
**Suggested fix**: In `Fresh server check`, run the `--bundle` verification once with `GH_TOKEN` unset (and `gh auth` absent). If that fails, change the docs wording.

### 🟡 `promote` can leave the extra tags unset after a partial failure, `.github/scripts/release-images.sh:90-96`
**Problem**: `imagetools create` writes each tag in order, with the version tag first. If it dies after the version tag is written, a rerun sees `<version>` equal to the candidate, skips, and never sets `X.Y`, `X` or `latest`. This is the same behavior as spec 0029's old inline loop, but now that sign and verify build on it, it is worth knowing.
**Why it matters**: A stable release could end with a version tag and no `latest`, with a green rerun.
**Suggested fix**: On the skip path, also check that every requested tag already resolves to the candidate, and create the missing ones.

### 🟡 Dry run proof of cosign key mode is the only evidence for the v3 flags, `.github/scripts/release-images.sh:109,129`
**Problem**: `--use-signing-config=false --tlog-upload=false` (sign) and `--key ... --insecure-ignore-tlog=true` (verify) on cosign v3.1.6, with a localhost registry, are tested only against a fake `cosign`. The real PR dry run is the first proof.
**Why it matters**: If a flag name or the key plus new-bundle-format combination is rejected, the dry run (and so the pull request check) fails. This is a real-run-only risk, not a known bug.
**Suggested fix**: Read the first PR dry run's logs closely; keep this in mind before merging.

## Nits
- ⚪ `.github/dependabot.yml:72-84`, `docker` ignores `node` and `dart` majors for all of `/deploy`, and `dotnet-sdk` in `global.json` can move independently of the `mcr.microsoft.com/dotnet/sdk:10.0.404` pins in the Dockerfiles. Fine, but note the skew.
- ⚪ `.github/dependabot.yml`, `cooldown` on `dotnet-sdk` and `docker-compose`: I could not confirm from the schema that every ecosystem accepts `semver-major-days`; the first Dependabot run will report a config error if one does not.
- ⚪ `.github/scripts/release-attest.sh:24`, `base64 -d` is fine on Linux runners, but older macOS base64 uses `-D`; the tests run on macOS locally and pass, so no action unless a contributor's macOS lacks `-d`.

## Strengths
- `check-dco.sh` exception is tight: the PR author, same-repo head, `dependabot/` branch, the commit's `author.login`, `committer.login == web-flow` and `verification.verified == true` with reason `valid` must all hold, and each commit is judged alone. I found no way for a non-Dependabot commit to pass: a person's commit on a Dependabot branch still needs a sign off, and a forged author cannot carry GitHub's verified web-flow signature. The script is read from the base branch, so a PR cannot weaken it.
- `release-images.sh` checks the attestation index structurally (exact platform counts, one attestation manifest per platform bound by `vnd.docker.reference.digest`, SBOM and provenance predicate types), and signs only a digest read from the registry. Its `promote` refuses a different existing digest and rechecks attestations on a skip.
- Permissions follow the spec: only `publish` has `id-token: write` and `attestations: write`, `fresh-server` has `attestations: read` only, the dry run has no write permissions and no login, and signing needs no new secret. Every new action is SHA pinned.
- `release-test.sh` covers the image script against fakes, the bundle checker (missing or extra subject, wrong digest, non-provenance, two entries), the workflow permission invariants, Dockerfile digest pins, `dependabot.yml` directories and ignores, and docs-to-workflow drift. `fresh-server` runs the same commands the docs page gives.

## Test coverage
Covered by the bash tests: image script modes, attestation bundle parsing, DCO rule and exception (pass, each condition failing alone, a mixed PR), the workflow's permission and list invariants, and the docs drift. Not covered: the exact way `publish` invokes `release-attest.sh` (the blocker), cosign v3 flags against the real binary, `actions/attest` v4 output (bundle shape, `subject-path` naming by basename, default SLSA provenance predicate), GHCR accepting attestations and referrers, keyless signing, `gh attestation verify` offline and online, and npm provenance. Those are what only a real tag (or the PR dry run for the image half) proves; the spec already schedules an alpha tag as the rehearsal.
