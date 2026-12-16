# 0096. Supply chain hardening: rationale

## Context

Orvano ships six images on GHCR, a CLI for six platforms (GitHub Release archives, npm, Homebrew, Scoop, winget), an install script that people pipe into `sudo sh`, a deploy bundle, three SDKs (npm, pub.dev, NuGet), a skills pack and a templates mirror. Spec 0029 built the pipeline that publishes them from one tag, after an approval, with OIDC trusted publishing and actions pinned by SHA, and it explicitly left image signing, SBOMs and build provenance to this feature (they are switched off in the workflow today). A self hoster can check a download against `SHA256SUMS`, but `SHA256SUMS` comes from the same place as the download, so it proves integrity, not origin. Nothing lets them prove an image came from Orvano's workflow.

The forces: the workflow must stay free of stored secrets (only `Publish` reads the two `release` environment secrets, and signing must not add a third); the dry run must publish nothing (spec 0029, AC-15) yet should prove as much as it can, because the first real tag is expensive to fail; the release promotes images by digest rather than rebuilding, so whatever signs must sign that digest; and the registries differ in what they support (npm has provenance, pub.dev and nuget.org do not).

Dependencies are updated by hand today. The repo spans NuGet with central versions, a pnpm 12 workspace with one patched dependency, digest pinned base images, SHA pinned actions, Dart and Flutter packages and an Android Gradle build. Every commit needs a DCO sign off, which an update bot cannot add.

## Options considered

### Option 1: cosign keyless for images, BuildKit attestations in the index, GitHub attestations for files, npm provenance, Dependabot

Images get BuildKit's SBOM and `mode=max` provenance as attestation manifests inside their index; `Publish` signs the promoted index digest with `cosign` keyless, so the one signature covers the image and its attestations. Release files get `actions/attest` (SLSA provenance in GitHub's store, plus the Sigstore bundle as an asset). npm keeps its provenance. Dependabot updates every ecosystem.

**Pros**:
- `cosign verify` is the tool self hosters and policy engines (Kyverno, Sigstore policy controller) already know for images.
- One signature per image covers its SBOM and provenance, because the index lists them by digest.
- No key to store, rotate or leak; the identity is the workflow and tag.
- Dependabot needs no app install or token; it is GitHub native and updates SHA pins with their comments.

**Cons**:
- Two verification tools (`cosign` for images, `gh` for files).
- BuildKit's provenance is unsigned on its own; it is trusted only through the signed index.
- Depends on Sigstore's public good instance during `Publish`.

### Option 2: GitHub artifact attestations for everything

`actions/attest` with `push-to-registry` for each image as well as the files, verified with `gh attestation verify` everywhere.

**Pros**:
- One tool for every artifact.
- Signed SLSA provenance per image, not only through the index.

**Cons**:
- One action call per image (it takes one image subject per call), six more steps in `Publish`.
- `gh attestation verify` needs a GitHub login or a downloaded bundle; `cosign verify` of a public image needs neither.
- Admission controllers and most self hoster guides expect a cosign signature on the image.

### Option 3: cosign with a stored key pair

Sign images and blobs with a long lived cosign key kept as a `release` environment secret, verified with the published public key.

**Pros**:
- Verification needs only the public key, no OIDC or transparency log trust.

**Cons**:
- A new secret, which this feature must not add; a leaked key signs anything until you rotate it, and rotation breaks old verification instructions.

### Option 4: Renovate instead of Dependabot

**Pros**:
- Finer grouping and scheduling, a dependency dashboard, and it can add a sign off.

**Cons**:
- Needs the Renovate GitHub App installed (a setting only you can change) or a self hosted runner with a token; Dependabot is built in.

## Rationale

The no new secret rule rules out Option 3, and Dependabot over Renovate follows from the same force: nothing to install or store, and the DCO gap is closed by an exception tight enough that only GitHub can satisfy it (a verified commit whose author and committer are both `dependabot[bot]`). Between Options 1 and 2, the deciding forces are the promote by digest design and who verifies: images are pulled by servers and checked by admission tooling that speaks cosign, and `cosign verify` of a public image works anonymously, while files are fetched by people who already have `gh`. Signing the promoted digest in `Publish` keeps the promise "signed means approved"; signing the candidate earlier would sign builds nobody approved.

Putting the SBOM and provenance inside the index (rather than separate cosign attestations) means the promotion copies them for free and one signature covers them. The one unproven link, whether `imagetools create` keeps the index digest when the index holds attestation manifests, is exactly what the dry run's local registry tests, along with the attestation check and the sign and verify commands, so the first tag fails only on things that truly need GitHub's OIDC (Fulcio, Rekor, the attestation store), which `Fresh server check` then proves.

pub.dev and nuget.org get no attestation from us: pub.dev republishes from its own archive and has no provenance support, and nuget.org adds a repository signature inside the package, so an attestation over our file would never match a download. Saying so plainly is more useful than attesting bytes nobody can compare. OS code signing for the CLI is a different trust system (Apple and Microsoft certificates, which cost money and must be stored as secrets), so it is deferred with a clear follow up instead of stretched into this feature.

## References

**Project sources**:
- Spec 0029 (*Handed to later specs*: provenance, SBOM, cosign by digest, attest in `Publish`), spec 0077 (CLI npm packages), spec 0089 (install script and `SHA256SUMS`)
- `AGENTS.md` CI and Releases sections; `website/AGENTS.md` (the patched `starlight-llms-txt`)

**Practices & standards**:
- SLSA build provenance; SPDX SBOMs; Sigstore keyless signing; least privilege workflow permissions; dependency update cooldowns

**Links**:
- actions/attest: https://github.com/actions/attest
- Sigstore cosign 3.0: https://blog.sigstore.dev/cosign-3-0-available/
- npm provenance: https://docs.npmjs.com/generating-provenance-statements
- pub.dev automated publishing: https://dart.dev/tools/pub/automated-publishing
- nuget.org trusted publishing: https://learn.microsoft.com/nuget/nuget-org/trusted-publishing
- Dependabot options: https://docs.github.com/en/code-security/dependabot/working-with-dependabot/dependabot-options-reference
- BuildKit provenance: https://docs.docker.com/build/metadata/attestations/slsa-provenance/
