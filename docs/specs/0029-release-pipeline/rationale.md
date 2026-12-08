# 0029. Release pipeline: rationale

## Context

Orvano has built both images for amd64 and arm64 on every change since feature 4, and the Compose smoke test proves the stack starts, but nothing ever leaves CI. `compose.yaml` names `ghcr.io/orvanohq/orvano:${ORVANO_VERSION}`, yet no such image exists, so a self hoster has to clone the repo and build. The three SDK packages are marked private (`"private": true`, `publish_to: none`) and sit at `0.0.0`. The CLI builds only for the machine it runs on. The private alpha gate (feature 41) needs a fresh server to pull a tagged release, so this is on the critical path of Phase 1.

The forces: the repo is public, so anything published is public at once and permanent on npm and pub.dev (neither lets you take a version back after a short window). The maintainer is one person, who wants nothing published without an explicit yes and no long lived credentials to look after. CI only allows actions pinned to a full commit SHA, and its job names are branch protection's required checks. Spec 0001 settled one product version for the CLI, the images and upgrades, GHCR for images, and handed per platform Native AOT builds to this feature. The design spec settled the package names (`orvano` on npm, `orvano` and `orvano_flutter` on pub.dev) and that SDKs publish with npm provenance under a pub.dev verified publisher.

Two facts found during design shape the details. pub.dev already holds `orvano_flutter` 0.2.0 and `orvano_core` 0.2.0 under the maintainer's `orvano.dev` publisher, published in October 2026 from a repo that no longer exists, so a first release below 0.2.0 would never show as the newest `orvano_flutter`. And both npm trusted publishing and pub.dev automated publishing only work for a package that already exists, while npm `orvano` and pub.dev `orvano` do not exist yet.

Without a decision, the alpha has no release to install, the SDK docs keep saying "not on npm yet", and every self hoster builds from source on their server.

## Options considered

### Option 1: One tag driven workflow with a candidate image, an approval environment and OIDC publishing

One `release.yml` runs on `v*` tags. It validates the tag and requires green CI on main, builds and pushes images under a `sha-<commit>` candidate tag only, smoke tests the pulled candidate on amd64 and arm64, builds the CLI natively for six platforms and the stamped packages, then waits in a `release` environment for approval. Publishing promotes the candidate digest to the version tags, publishes npm and pub.dev through OIDC, and creates the GitHub Release with a Compose bundle. A fresh server check runs last. A manual run or a pull request runs the same jobs as a dry run.

**Pros**:
- The bytes that get the version tag are the bytes that passed the smoke test, on both processors.
- Nothing is public until a human approves, and no secret exists to leak.
- One version everywhere, as spec 0001 settled; one tag to remember.
- Every step is safe to rerun, so a flaky registry or runner does not leave a half release.

**Cons**:
- The most jobs and the most runner time per release (six CLI runners, two smoke runs).
- The first release needs manual publishes and registry setup, because OIDC cannot create packages.
- Candidate tags accumulate in GHCR.

### Option 2: Build and push straight to the version tags, no candidate, no approval

The tag run builds and pushes `ghcr.io/orvanohq/orvano:<version>` directly, publishes the packages in the same run, and relies on main's CI for confidence.

**Pros**:
- Fewest jobs and the fastest path from tag to release.
- No candidate tags to clean up.

**Cons**:
- The published image was never smoke tested as a pulled image, and never on arm64.
- A wrong tag publishes before anyone can stop it, and npm and pub.dev versions cannot be taken back.
- Contradicts the maintainer's wish that nothing goes public without an explicit yes.

### Option 3: A release tool (release-please or semantic-release) driving versions from commits

A bot opens a release pull request from the conventional commits, bumps versions in the manifests, writes changelogs, and tags on merge; the publish jobs hang off that tag.

**Pros**:
- Version numbers and changelogs come from the commit history the repo already writes.
- Per package versions become easy later.

**Cons**:
- Another tool and its config to operate, and a bot with write access to `main` (signed off commits for the DCO check need extra setup).
- It writes released versions into the manifests, which makes the stray local publish possible and fights spec 0001's single `<Version>` override.
- It still needs every publishing job of Option 1, so it adds rather than replaces.

### Option 4: Per package tags and versions

`server-vX`, `orvano-ts-vX`, `orvano-dart-vX` each run their own workflow and version.

**Pros**:
- An SDK fix ships without a server release, as the design spec's "SemVer per package" allows.
- pub.dev's automated publishing documents one tag pattern per package, which this matches.

**Cons**:
- Three or more tags and workflows to keep in step, and a compatibility table from day one.
- Contradicts spec 0001's one product version, and the maintainer chose one tag.

## Rationale

Option 1 fits the forces. Publishing is permanent on npm and pub.dev and the repo is public, so the cost of a wrong release is high and the cost of a click is low: the `release` environment turns the tag into a request, not an act, and lets npm and pub.dev refuse any run outside it. Pushing only a `sha-` candidate before approval keeps the one write that must happen early (the smoke test needs a pulled image) out of anyone's version tags, and promoting by digest guarantees the tested bytes are the released bytes. Smoke testing on a native arm64 runner closes a gap CI has always had: arm64 images were built but never started.

OIDC for npm and pub.dev, plus `GITHUB_TOKEN` for GHCR and the GitHub Release, means the workflow reads no secret at all, which suits a single maintainer with no rotation routine. The price is the bootstrap: neither registry can create a package through OIDC, so the first `orvano` versions go up by hand, from the exact files a dry run built, which also makes the bootstrap a real test of the dry run.

One version for everything follows spec 0001 and the maintainer's choice; it costs an image release for an SDK only fix, which is acceptable while every release is an alpha. Starting at 0.3.0 rather than 0.1.0 follows from the old `orvano_flutter` 0.2.0 on pub.dev: below it, pub.dev would keep pointing Flutter users at a package built on the abandoned `orvano_core`. Option 3's automation solves a changelog problem Orvano does not have yet and reintroduces released numbers into the manifests, which this design deliberately keeps out so a stray local publish refuses.

The CLI goes onto the GitHub Release now, built on native runners for each platform, because spec 0001 handed per platform builds to this feature, the alpha benefits from a downloadable CLI, and native runners avoid cross compilation toolchains (GitHub's arm64 Linux and Windows runners are free for public repos). The install channels stay with feature 73, which can point at these archives. The Compose bundle on the release, rather than raw files from the tag, gives a fresh server and feature 93's install script one checksummed download with the version already pinned.

