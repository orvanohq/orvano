# Verify: supply chain hardening · spec 0096

These are the checks you can run to see feature 98 work. Each step names the acceptance criterion it proves. The ticked ones passed in the `/check verify` run of 2026-12-16 on commit `433f3ce7` (macOS host), and again after the review fixes. This feature is CI and release machinery, so there are three layers of proof: the local commands below, the pull request's release dry run, and the first real tag. Each layer proves what the one before it cannot.

## Commands (local)

- [x] `bash .github/scripts/release-test.sh` → `595 passed, 0 failed` (590 before the review fixes). The spec 0096 section runs `release-images.sh` against a fake `docker` and `cosign` that hold a registry in files: `attestations` passes a good index and refuses one with no SBOM, no provenance, no arm64, an extra platform, an attestation pointing at the wrong image and a single manifest; `promote` tags all six images by digest, skips a second run, refuses a version tag already on another digest (leaving it unchanged), a tag list without the version, a short commit, a bad version and a candidate without attestations, and honors `RELEASE_IMAGES`; `sign` signs six digests (never a tag), verifies each with the exact identity and issuer, skips on a rerun, fails on another tag's identity or a failed sign, and uses the dry run's key flags only with both key files → AC-1, AC-3, AC-4, AC-8
- [x] The same run checks `release-attest.sh`: the bundle is kept as `orvano-0.3.0.sigstore.json` only when its one statement is SLSA provenance whose subjects are exactly the files `SHA256SUMS` lists plus `SHA256SUMS`, with matching digests; a missing subject, an extra subject, a wrong digest, a non provenance statement, two entries, no envelope and a missing file are each refused with nothing kept → AC-5
- [x] The same run checks the workflow: only `publish` has `id-token: write` and `attestations: write`, only `fresh-server` has `attestations: read`, `images-dry-run` writes nothing, logs in nowhere and reads no secret, the dry run registry is pinned by digest, both image matrices and the fresh server loop equal `release-images.sh list`, every build passes only `VERSION`, no build takes a secret, both builds use `mode=max` and the pinned SBOM scanner, `Publish` promotes and signs through the script before npm, keeps the bundle through the checkout's script (no step that moves its working directory names a repository script by a relative path, in any workflow, the review's blocker), publishes npm with `--provenance` twice and counts ten assets, and `cosign-installer` and `actions/attest` are pinned by SHA → AC-2, AC-5, AC-6, AC-8, AC-9
- [x] The same run checks every `FROM` in `deploy/*.Dockerfile` is pinned by digest (the check accepts `--platform` and `AS`, and refuses a tag alone, a digest alone and an unpinned build stage); the CLI's eight npm packages carry `repository.url` `git+https://github.com/orvanohq/orvano.git` → AC-6, AC-10
- [x] The same run parses `.github/dependabot.yml`: version 2, the eight ecosystems, every named directory exists, every entry weekly on Monday with a 7 and 14 day cooldown, one `minor` and `patch` group and a `ci` or `build` prefix with scope, `ci` for actions, the `starlight-llms-txt` ignore (still patched in `pnpm-workspace.yaml`) and the `postgres` major holds for Docker and Compose → AC-11
- [x] The same run checks the docs page against the workflow: the exact identity on the page equals the one `release-images.sh` verifies with and the one `Fresh server check` builds, the issuer, the `gh attestation verify` flags, the `--bundle` file, the SBOM and provenance `--format` lines, `npm audit signatures` and `dist.attestations.provenance` appear in both, and the page's image loop equals the list → AC-13
- [x] `bash .github/scripts/check-dco-test.sh` → `20 passed, 0 failed`: the rule as before (signed, unsigned, a sign off with another email, a merge skipped, pages joined); a verified Dependabot commit on its own pull request passes, alone or two of them; each condition failing on its own fails (not a Dependabot pull request, another opener, a fork, a branch not named `dependabot/`, no base repository, a forged or missing author login, a committer other than `web-flow`, unverified, a reason other than `valid`); a person's unsigned commit on a Dependabot branch fails and a signed one passes → AC-12
- [x] `actionlint` (1.7.12, with shellcheck) over every workflow → clean; `shellcheck -S warning` over `release-images.sh`, `release-attest.sh`, `release-test.sh` and both DCO scripts → clean → AC-9
- [x] `pnpm --filter @orvano/website lint` and `build` → both pass, 99 pages; `dist/docs/operate/verify-a-release/` and its `.md` twin exist and `llms.txt` lists the page once → AC-13
- [x] `pnpm exec playwright test tests/docs.spec.ts tests/llms.spec.ts` in `website/` → `135 passed`, including the sidebar test with `Verify a release` after `Backups and restore`, the axe scans and the `.md` slice checks → AC-13
- [x] `dotnet test --project cli/Orvano.Cli.Tests -- --filter-class '*DocsCommandLineTests'` → 27 passed; `dotnet test --project server/tests/Orvano.UnitTests -- --filter-class '*DocsPackTests'` → 35 passed (the server embeds the new page) → AC-13

## On the pull request (the release dry run)

A pull request that touches the release files runs `release.yml` as a dry run. These steps can only be ticked from that run. Ticked on 2026-12-23 from the last run of [pull request 146](https://github.com/orvanohq/orvano/pull/146).

- [x] `Images (dry run)` for all six images: the registry service answers, the build pushes `localhost:5000/orvanohq/<image>:sha-<sha>` with attestations, `attestations` passes on the candidate, `promote` keeps the candidate's index digest under the dry run version (this is the one open question about `imagetools create` with an index that holds attestations), `attestations` passes again, the SBOM and provenance read for `linux/amd64` and `linux/arm64`, and the throwaway key `sign`, `verify` and second `sign` (prints `already signed`) pass with cosign 3.1.6 → AC-1, AC-3, AC-4, AC-8
- [x] `release-check` passes (actionlint, `release-test.sh`, `check-dco-test.sh`) and the `packages` job's tarball check passes with the `repository.url` condition → AC-6, AC-9, AC-12
- [x] The `DCO` check passes on the pull request itself (every commit signed off) → AC-12

## On the first real tag

Only a tag runs `Publish` and `Fresh server check`. Make the first one an alpha rehearsal (`v0.3.0-alpha.N`) so a gap costs nothing.

- [ ] `Publish`: keyless `cosign sign` of six digests through Fulcio and Rekor, each verified with the exact identity; `actions/attest` writes one attestation with nine subjects to GitHub's store and the bundle passes `release-attest.sh`; npm accepts `--provenance` for the eight packages; the release has ten assets → AC-3, AC-4, AC-5, AC-6
- [ ] `Fresh server check`: anonymous `cosign verify` for six images at the version; SBOM and provenance readable for both platforms from GHCR (referrers or the `sha256-` tag fallback); `gh attestation verify` from the store, and from the bundle with no token and no gh config (the docs page's signed out path), for the deploy bundle, `install.sh`, `SHA256SUMS` and the `linux-x64` CLI archive; `npm view ... dist.attestations.provenance.predicateType` for eight packages; `npm audit signatures` passes → AC-7
- [ ] Run the docs page's commands by hand once against that tag, on a machine that never logged in to GHCR → AC-13

## Settings only you can turn on

- [x] In the repository's Security settings: the dependency graph, Dependabot alerts and Dependabot security updates (on, read on 2026-12-23, with no open alert) → AC-11, AC-14
- [ ] Version updates from `dependabot.yml` run on their own on a Monday: none had run by 2026-12-23, so look at Insights, Dependency graph, Dependabot after the next one → AC-11
- [x] The first Dependabot pull request passes the `DCO` check without a sign off ([pull request 149](https://github.com/orvanohq/orvano/pull/149)) → AC-12

## Acceptance criteria coverage

- AC-1: local (fake registry) ✅, dry run ✅, tag pending
- AC-2: local ✅
- AC-3: local ✅, dry run ✅, tag pending
- AC-4: local (fake cosign) ✅, dry run ✅, keyless on the tag pending
- AC-5: local ✅, tag pending
- AC-6: local ✅, dry run `packages` ✅, tag pending
- AC-7: tag pending (the workflow steps are checked locally for their flags only)
- AC-8: local ✅, dry run ✅
- AC-9: local ✅
- AC-10: local ✅
- AC-11: local ✅, the first weekly version update pending
- AC-12: local ✅, pull request 149 ✅
- AC-13: local ✅, by hand on the first tag pending
- AC-14: checked at `/sync`
