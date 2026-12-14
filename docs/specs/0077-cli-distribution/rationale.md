# 0077. CLI distribution: rationale

## Context

Spec 0029 builds the `orvano` binary for six platforms and attaches the archives to each GitHub Release, so today you install the CLI by downloading an archive, unpacking it and moving the binary onto your path. The design spec (`docs/design/spec.md`, CLI section and repos table) already settles where the CLI should be: npm as `@orvano/cli` with platform binaries as optional dependencies, a Homebrew tap in `orvanohq/homebrew-tap`, a Scoop bucket in `orvanohq/scoop-bucket`, and winget through a pull request to `microsoft/winget-pkgs`. Scope row 73 adds that the release workflow updates each channel and that `orvano --version` matches the release.

The forces: the release must stay one tag, one approval and one set of bytes; nothing may go public before the approval (spec 0029, AC-7) and a dry run must touch nothing outside the run. Spec 0029 also promised that the workflow reads no repository secret, which held because npm, pub.dev and NuGet trust GitHub's OIDC token. Homebrew taps, Scoop buckets and winget have no OIDC trust: writing to another repository, or opening a pull request on Microsoft's, needs a credential. The binaries are unsigned until feature 98. Most CLI users today are on alpha builds, and there is no stable release yet.

If this stays undecided, the build would invent where the credentials live, how a rerun behaves after a partial publish, which version each channel shows while only prereleases exist, and how a dry run proves a channel works without publishing it.

## Options considered

### Option 1: Generate every channel from the release archives; npm launcher with optional platform packages; a GitHub App and a winget token in the `release` environment

The `collect` job turns the six archives into seven npm packages and the three manifests, hashes from `SHA256SUMS`. A new job installs them on three systems before the approval. `Publish` publishes npm with OIDC, writes the formula and Scoop manifest through a GitHub App limited to the two repos, and opens the winget pull request with a classic token. Both secrets are `release` environment secrets.

**Pros**:
- One set of bytes, already checksummed; the manifests can only point at what `SHA256SUMS` lists.
- Every channel is installed and run in the dry run.
- The App token lasts an hour and reaches two repos only; nothing is readable before approval.
- Our own manifest writer keeps the files in the repo's tests and in the artifact for review.

**Cons**:
- Two stored credentials and their setup.
- We maintain a small winget and Homebrew writer instead of using a tool that knows every rule.

### Option 2: Hand the channels to dedicated tools (GoReleaser for Homebrew and Scoop, Komac or winget releaser for winget)

GoReleaser can publish prebuilt binaries to a tap and a bucket, and Komac can generate winget manifests from URLs and open the pull request.

**Pros**:
- Well known tools that track each channel's rules.
- Less code of ours.

**Cons**:
- GoReleaser wants to own the release (archives, checksums, GitHub Release) or needs its prebuilt mode configured around ours; two sources of truth for archive names.
- Both still need the same stored tokens (GoReleaser uses a token with write to the tap; Komac a classic token).
- They download and hash the archives again from URLs, which exist only after publish, so a dry run cannot produce or check their manifests.
- More pinned third party code in the one job that holds the credentials.

### Option 3: npm package that downloads the binary on install

`@orvano/cli` alone, with a `postinstall` script that downloads the right archive from the GitHub Release and checks its hash.

**Pros**:
- One npm package instead of seven, one bootstrap and one trusted publisher.

**Cons**:
- pnpm 10 blocks install scripts by default and many teams run `--ignore-scripts`, so `npx` and installs fail in exactly the setups that care about safety.
- Needs network access to GitHub at install time, which breaks npm mirrors and offline caches.
- The design spec chose the optional dependency pattern.

### Option 4: Let the tap and bucket repos pull releases themselves

Each repo runs its own scheduled workflow that reads the latest GitHub Release and commits the new manifest with its own token, so this repo holds no cross repo credential.

**Pros**:
- No credential for the tap and bucket in this repo.

**Cons**:
- The release workflow no longer updates the channels (scope row 73), and a release is not done until a schedule fires.
- Workflow code lives outside this repo, untested by `release-test.sh`; winget still needs a token.

## Rationale

Option 1 keeps the property spec 0029 is built on: one tag produces one set of bytes, checked once, and nothing becomes public before your approval. Generating the channel files from `SHA256SUMS` means a manifest cannot point at a different binary than the release, and it lets the dry run produce and install every channel, which tools that hash published URLs (Option 2) cannot do before publish. Our writer is small because we ship one binary in one fixed layout, and the three file formats change rarely; the risk of drifting from a channel's rules is caught by `brew test` in the dry run and by winget's own validation on the pull request.

Credentials are unavoidable for the tap, the bucket and winget, so the choice is where they live. A GitHub App's installation token is limited to two repos and contents write, lasts an hour and is revoked at job end, which beats a long lived personal token with write to the tap. winget pull requests must come from a user's fork, which an App cannot open on Microsoft's repo, so a classic `public_repo` token (the only kind Komac and the winget tools document as working) is the remaining option; keeping it as a `release` environment secret means only the approved job can read it. That is a change to spec 0029's "no stored secret", recorded there as an amendment: no repository secret still holds.

For npm, the optional dependency pattern needs no install script and no network beyond the registry, which is why the design spec chose it; the cost is seven packages to bootstrap once. The channel rule lets every CLI channel follow the newest alpha while no stable release exists, because otherwise `brew` and winget would have nothing to install until `0.3.0`, and `npx @orvano/cli` would stick to whichever alpha was bootstrapped first.

## References

**Project sources**:
- `docs/design/spec.md`, the CLI section and the repos table
- Spec 0029 (release pipeline), `RELEASING.md`, `.github/workflows/release.yml`
- `cli/AGENTS.md`, the six release RIDs

**Practices & standards**:
- The esbuild optional dependency pattern for native binaries on npm
- npm trusted publishing with provenance
- Least privilege, short lived GitHub App installation tokens
- winget-pkgs manifest schema 1.12.0 (`zip` with a nested `portable` installer)
