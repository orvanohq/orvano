# 0077. CLI distribution

**Date**: 2026-12-13
**Status**: Accepted

> Amended 2026-12-31 by [spec 0029](../0029-release-pipeline/index.md): the SDK's npm package follows the same rule, so `cli_npm_dist_tag` below is now `npm_dist_tag`, one output for all eight npm packages.

## Summary

This spec gets the `orvano` binary onto your machine through the four channels the design spec names: `npx @orvano/cli` (npm), `brew install orvanohq/tap/orvano` (Homebrew), `scoop install orvano` from our bucket (Scoop) and `winget install Orvano.CLI` (winget). Every channel installs the exact archives the release already builds and lists in `SHA256SUMS`, so there is still one set of bytes per release. The release workflow builds every channel's files in its dry run, installs them on Linux, macOS and Windows to prove `orvano --version` prints the release, and after your approval publishes npm, writes the formula and the Scoop manifest to their own repos, and opens a pull request to `microsoft/winget-pkgs`. Writing to other repos needs credentials, so two secrets live in the `release` environment, readable only by the job you approve.

## Requirements

**User stories**:
- As a developer with Node, I want `npx @orvano/cli <command>` to run the CLI with no other install, so that I can try Orvano in one line.
- As a macOS or Linux developer, I want `brew install orvanohq/tap/orvano` and `brew upgrade`, so that the CLI stays current like my other tools.
- As a Windows developer, I want `scoop install orvano` or `winget install Orvano.CLI`, so that I never download and unpack an archive by hand.
- As the maintainer, I want one tag to update every channel after my approval, with a dry run that proves each channel installs, so that a release never leaves one channel behind or broken.

**Acceptance criteria** (the contract, each checkable on its own):
- **AC-1**: The npm package `@orvano/cli` has the fields of *npm packages*: the bin `orvano`, no `dependencies`, no `scripts` (so no install script), and `optionalDependencies` on the six platform packages of *Platforms* at exactly its own version. Its launcher finds the platform package with `require.resolve("<package>/package.json")` from Node's `process.platform`, `process.arch` and (Linux) the C library, spawns `bin/orvano` (`bin/orvano.exe`) of that package with an argument list (no shell), the arguments unchanged and stdin, stdout and stderr inherited, and exits with the binary's exit code. Signals, as *Launcher signals* sets out: `SIGINT`, `SIGQUIT` and `SIGBREAK` reach the binary from the terminal's process group, so the launcher keeps a handler that does nothing and never sends them again (a `kill -INT` aimed at the launcher alone is therefore not passed on, by design); `SIGTERM` and `SIGHUP` are passed to the binary. When the binary ends by a signal, the launcher removes its handlers and raises the same signal on itself, with `process.exitCode` set to `128 + os.constants.signals[<signal>]` first, so it exits that way if the signal does not end it. On `win32` a binary never reports a signal, only an exit code.
- **AC-2**: The launcher tells three failures apart, each one line on stderr starting `orvano: `, nothing on stdout and exit `1`. A platform with no build (for example `linux` on musl, `freebsd`, `win32` on `ia32`): the line names the platform it found, the supported list and the GitHub Releases page. A supported platform whose package does not resolve (`require.resolve` throws, as after `--omit=optional`): the line names the missing package and says to install again with optional dependencies. A binary the system cannot start (the spawn `error` event, such as `ENOENT` or `EACCES`): the line names its path and the error. Before spawning on Linux and macOS, a binary without the executable bit gets mode `0755` when the launcher may set it.
- **AC-3**: Each platform package `@orvano/cli-<platform>-<arch>` holds only `package.json`, `README.md`, `LICENSE` and `bin/orvano` (`bin/orvano.exe` on Windows), mode `0755`, byte for byte the binary in that platform's release archive. Its `package.json` has `os` and `cpu` of *Platforms* (and `libc: ["glibc"]` on Linux), `preferUnplugged: true`, no `bin`, no scripts and no dependencies. The packages are built from the archives `SHA256SUMS` lists, after checking each archive's hash, never from a second build.
- **AC-4**: The repo keeps `cli/npm/package.json` at version `0.0.0` with `private: true` and no `optionalDependencies`; `release-cli-npm.sh` writes stamped copies outside the checkout (version set, `private` removed, `optionalDependencies` added, `cli/LICENSE` copied) and packs all seven, refusing an out dir inside the checkout or not empty, a missing archive, an archive whose hash differs from `SHA256SUMS`, and an invalid version.
- **AC-5**: `release-cli-channels.sh` writes, from `SHA256SUMS` and the archives, `homebrew/orvano.rb`, `scoop/orvano.json` and `winget/manifests/o/Orvano/CLI/<version>/` (`Orvano.CLI.yaml`, `Orvano.CLI.installer.yaml`, `Orvano.CLI.locale.en-US.yaml`), each with the content of *Channel files*: every download URL is `https://github.com/orvanohq/orvano/releases/download/v<version>/<archive>` and every hash is that archive's line in `SHA256SUMS` (checked against the archive). It refuses the same inputs as AC-4. The same inputs always give the same bytes. `release-cli-channels.sh check <version> <release dir> <channels dir>` reads the files back and fails unless each one's version, every URL and every hash match the archives, the Scoop `extract_dir` and the winget `RelativeFilePath` hold `orvano.exe` inside each zip, and the Scoop manifest is valid JSON; `collect` runs it.
- **AC-6**: Every run (tag and dry run) uploads the npm tarballs under `npm/` and the channel files under `channels/` in the artifact `release-<version>`, beside the release assets. `npm publish --dry-run` passes for each of the seven tarballs, and the release's eight GitHub assets and `SHA256SUMS` are unchanged by this feature (the npm and channel files are not release assets).
- **AC-7**: Before `Publish`, the job `CLI channels (<rid>)` runs on the six native runners of the `cli` job, from the artifact alone. On each it installs the artifact's `@orvano/cli` and that runner's platform tarball into an empty npm project by `file:` dependencies and an `overrides` entry, with `--offline` and an empty npm cache, so no byte can come from the registry. It checks that the installed platform package resolves inside the project, that its binary has the executable bit (not on Windows), that `orvano --version` run through npm's own shim (`npx --no-install orvano`) prints exactly the version, and that `orvano no-such-command` through the shim exits `2` (spec 0031's usage error, so exit codes pass through on every system). On the Linux and macOS runners it also serves the release folder on `127.0.0.1`, installs the formula with its URLs pointed there from a local tap (*Workflow changes*), checks `orvano --version` and runs `brew test`; the runner's own Homebrew is used, and only the Linux arm64 image may lack it, in which case the step writes that to the summary and passes (the other three fail without Homebrew). On the two Windows runners it unpacks the zip and runs `orvano --version` from the Scoop `extract_dir` and the winget `RelativeFilePath`. Scoop and winget themselves are not run (neither is on every runner); their manifests are checked by AC-5's check. `Publish` needs all six.
- **AC-8**: The release decides `cli_channels` and `cli_npm_dist_tag` in `Check the tag` (*Channel rule*): Homebrew, Scoop and winget take a stable version only when it is the highest stable `v*` tag, and a prerelease only while no stable `v*` tag exists and it is the highest `v*` tag of all (SemVer precedence), so a rerun of an older tag never moves a channel back. `@orvano/cli` and its platform packages publish under `latest` whenever `cli_channels` is true, else under the release's `npm_dist_tag` (`next` or `backport`). When `cli_channels` is false, `Publish` writes one line to the step summary saying which channels it left alone and why.
- **AC-9**: After approval, `Publish` publishes the six platform packages and then `@orvano/cli` through npm trusted publishing with provenance, each under `cli_npm_dist_tag`; a version npm already has is logged and skipped, so a rerun completes. A skipped version keeps the dist tags it has (trusted publishing cannot move a tag; `RELEASING.md` says how to by hand).
- **AC-10**: When `cli_channels` is true, after the GitHub Release exists, `Publish` mints a GitHub App installation token limited to `orvanohq/homebrew-tap` and `orvanohq/scoop-bucket` with contents write, and writes `Formula/orvano.rb` and `bucket/orvano.json` through the GitHub contents API, one commit each with the message `orvano <version>`. It skips a file whose content is already identical, and skips with a notice a file whose version is higher than this release (a channel never moves backwards). A write the API refuses (a `409` or `422` for a stale `sha`, a race with another writer) fails the step; a rerun reads the file again.
- **AC-11**: When `cli_channels` is true, `Publish` opens one pull request to `microsoft/winget-pkgs` from the branch `orvano-cli-<version>` of the fork `<WINGET_FORK_OWNER>/winget-pkgs`, adding only the three manifests in one commit on top of upstream's default branch head. Title and commit message: `New package: Orvano.CLI version <version>` while upstream has no `manifests/o/Orvano/CLI` folder, else `New version: Orvano.CLI version <version>`; the body links the GitHub Release and says the release workflow made it. It skips when upstream already has that version's folder or an open pull request from that branch exists.
- **AC-12**: When `cli_channels` is true, the first steps of `Publish`, before any image is promoted or anything is published, check that `RELEASE_APP_CLIENT_ID`, `RELEASE_APP_PRIVATE_KEY`, `WINGET_FORK_OWNER` and `WINGET_TOKEN` are set and that `WINGET_FORK_OWNER` is a GitHub login (`^[A-Za-z0-9-]{1,39}$`), mint the App token, and make read only calls: both tap and bucket repos answer to the App token, and `<WINGET_FORK_OWNER>/winget-pkgs` is a fork of `microsoft/winget-pkgs` the winget token can push to. Any failure stops `Publish` with a message naming the value or repo and the `RELEASING.md` setup step, before anything is public. Later, the tap, bucket and winget steps each run when the GitHub Release step succeeded, even if another of the three failed, so one channel's failure does not hold back the others; rerunning the failed job finishes the rest.
- **AC-13**: `Fresh server check` also runs `npx --yes @orvano/cli@<version> --version` in an empty folder with no npm login and checks it prints the version (up to 30 attempts 10 seconds apart, for the registry to show all seven packages). When `cli_channels` is true it also runs `brew install orvanohq/tap/orvano` with the runner's Homebrew and checks `orvano --version`.
- **AC-14**: The two secrets are `release` environment secrets, never repository secrets: only `Publish` can read them, and no dry run job, pull request run or job before the approval can. The App token is limited to two repositories and contents write and is revoked when the job ends; the winget token is a classic token with `public_repo` only. Neither value reaches a command argument, a URL, the step summary or an artifact: each reaches `gh` only through a step level `GH_TOKEN` that replaces the job's. Actions masks both secrets in logs, and `create-github-app-token` masks the token it makes. *Amended by [spec 0079](../0079-project-init-templates/index.md) (AC-25):* the App token's repositories gain `orvanohq/templates`, which `Publish` checks before publishing and writes the release's templates mirror to after the GitHub Release, on the same channel rule; still one token.
- **AC-15**: `release-test.sh` covers `release-cli-npm.sh` and `release-cli-channels.sh` on fake archives (layout, content, hashes, determinism, every refusal), `compare` and the channel rule in `release-version.sh`, and `release-cli-push.sh` against a fake `gh` (create, update, identical, backwards, a missing value, the winget skips and the request bodies). `node --test cli/npm/test/` covers the launcher (platform choice, musl, the three AC-2 messages, exit codes and signals with a shell script standing in for the binary, so on Linux and macOS only; AC-7 runs the real binary through the launcher on Windows). The CI job `Release scripts and workflow lint` runs both, and `actionlint` passes.
- **AC-16**: The CLI quickstart's Install section shows each channel (npm, Homebrew, Scoop with its `scoop bucket add orvano https://github.com/orvanohq/scoop-bucket`, winget, and the archive as before) with its upgrade command; `cli/npm/README.md` is the npm page. `RELEASING.md` gains numbered one time setup steps for the npm bootstrap and trusted publishers of the seven packages, the tap and bucket repos, the GitHub App and its two values, and the winget fork and token.

## Decision

**Chosen option**: Option 1: Channel files generated from the release archives, an npm launcher with optional platform packages, and a GitHub App plus a winget token held by the `release` environment.

The release keeps one set of binaries; npm repackages those exact binaries, Homebrew, Scoop and winget point at the GitHub Release archives by hash, and the `Publish` job updates our tap and bucket through a GitHub App and opens the winget pull request with a classic token, both only after your approval.

**Implementation skills**: `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) for the binaries the channels carry.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| [Spec 0029](../0029-release-pipeline/index.md), AC-18 | The workflow reads no repository secret | Still no repository secret. `Publish` reads two `release` environment secrets, `RELEASE_APP_PRIVATE_KEY` and `WINGET_TOKEN`, only after the approval (AC-14) |
| Spec 0029, AC-15 | The artifact holds the npm tarball, Dart folders, CLI archives, bundle and `SHA256SUMS` | Also `npm/` (the seven CLI tarballs) and `channels/` (AC-6) |
| Spec 0029, *Workflow* | `Publish` needs `images`, `smoke`, `collect` | Also needs `cli-channels` (AC-7); `collect` checks out the release scripts and `cli/npm` |
| Spec 0029, `RELEASING.md` notes | Signing comes with features 73 and 98 | Signing comes with feature 98; feature 73 ships unsigned binaries through the channels |
| `docs/design/spec.md`, CLI section | Also ships through the `get.orvano.dev` script | That script is feature 93's (install script and server init); this feature ships npm, Homebrew, Scoop and winget |
| `pnpm-workspace.yaml` | "Later: cli/npm (feature 73)" | `cli/npm` stays out of the workspace: it has no dependencies and its optional dependencies exist only in stamped copies |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `cli/npm/package.json` | New: `@orvano/cli` at `0.0.0`, `private: true` (AC-4) |
| `cli/npm/bin/orvano.js` | New: the launcher (AC-1, AC-2), CommonJS, no dependency |
| `.gitignore` | `!cli/npm/bin/` after the .NET `bin/` rule, so the launcher is tracked |
| `cli/npm/lib/platform.js` | New: the platform table and binary lookup the launcher and tests share |
| `cli/npm/README.md` | New: the npm page (AC-16) |
| `cli/npm/test/*.test.js` | New: `node --test` tests (AC-15), left out of the package by `files` |
| `.github/scripts/release-cli-npm.sh` | New: `release-cli-npm.sh <version> <release dir> <out dir>` (AC-3, AC-4) |
| `.github/scripts/release-cli-channels.sh` | New: `release-cli-channels.sh <version> <release dir> <out dir>` (AC-5) |
| `.github/scripts/release-cli-lib.sh` | New: the RID list, archive names and `SHA256SUMS` checks the three scripts below share |
| `.github/scripts/release-cli-check.sh` | New: `release-cli-check.sh npm|brew|zip <version> <artifact dir>`, the installs of AC-7 |
| `.github/scripts/release-cli-push.sh` | New: `release-cli-push.sh preflight|tap|bucket|winget <version> <channels dir>` (AC-10, AC-11, AC-12) |
| `.github/scripts/release-version.sh` | Adds `compare <a> <b>` (SemVer precedence) and the `cli_channels` and `cli_npm_dist_tag` outputs (AC-8) |
| `.github/scripts/release-test.sh` | Adds the tests of AC-15 |
| `.github/workflows/release.yml` | `collect` builds the npm and channel files; new `cli-channels` job; `Publish` and `Fresh server check` steps; `cli/npm/**` in the pull request paths |
| `.github/workflows/ci.yml` | `release-check` runs `node --test cli/npm/test/` |
| `.github/scripts/ci-changes.sh` | A change under `cli/npm/` runs only the release check, not the .NET and SDK integration jobs |
| `website/src/content/docs/docs/cli/quickstart.mdx` | The Install section (AC-16) |
| `RELEASING.md`, `cli/AGENTS.md`, `AGENTS.md` | AC-16 and the sync |

### Platforms

| Release archive (RID) | npm package | `os` | `cpu` | `libc` | Binary |
|---|---|---|---|---|---|
| `linux-x64` | `@orvano/cli-linux-x64` | `linux` | `x64` | `glibc` | `bin/orvano` |
| `linux-arm64` | `@orvano/cli-linux-arm64` | `linux` | `arm64` | `glibc` | `bin/orvano` |
| `osx-arm64` | `@orvano/cli-darwin-arm64` | `darwin` | `arm64` | | `bin/orvano` |
| `osx-x64` | `@orvano/cli-darwin-x64` | `darwin` | `x64` | | `bin/orvano` |
| `win-x64` | `@orvano/cli-win32-x64` | `win32` | `x64` | | `bin/orvano.exe` |
| `win-arm64` | `@orvano/cli-win32-arm64` | `win32` | `arm64` | | `bin/orvano.exe` |

The six RIDs are spec 0029's; no musl, 32 bit or other OS build is added. The launcher treats Linux as musl when `process.report.getReport().header.glibcVersionRuntime` is absent.

### npm packages

- `@orvano/cli` (`cli/npm/package.json`, stamped): `name`, `version`, `description`, `keywords`, `homepage` (the quickstart), `bugs`, `repository` (`git+https://github.com/orvanohq/orvano.git`, `directory: cli/npm`, which provenance checks against the workflow's repo), `license: MIT`, `bin: {"orvano": "bin/orvano.js"}`, `files: ["bin", "lib", "README.md", "LICENSE"]`, `engines.node: ">=18"`, `publishConfig: {"access": "public", "provenance": true}`, and in the stamped copy only `optionalDependencies`.
- Each platform package: `name`, `version`, `description` (the platform, and "install @orvano/cli, not this package"), `homepage`, `repository` (same, `directory: cli/npm`), `license: MIT`, `os`, `cpu`, `libc` (Linux), `files: ["bin", "README.md", "LICENSE"]`, `preferUnplugged: true`, `publishConfig` as above. No `exports` field, so `require.resolve("<package>/package.json")` works.
- The launcher reads the C library with `process.report.getReport()` after setting `process.report.excludeNetwork = true`. The binary is linked on `ubuntu-latest`, so it needs that runner's glibc or a compatible one; `cli/npm/README.md` says Alpine and musl are not supported (*Follow-up* covers an older glibc baseline).

### Launcher signals

| Signal to the launcher | What the launcher does |
|---|---|
| `SIGINT`, `SIGQUIT`, `SIGBREAK` | Nothing: the terminal sent it to the binary too. It waits for the binary to end |
| `SIGTERM`, `SIGHUP` | Sends it to the binary, if still running, and waits |
| The binary ended by signal `S` | Removes its handlers, sets `exitCode = 128 + n`, raises `S` on itself |
| The binary exited with code `c` | Exits `c` |

### Channel files

All three come from one script so they agree. `<base>` is `https://github.com/orvanohq/orvano/releases/download/v<version>`; `<sha>` is the archive's `SHA256SUMS` hash (lower case for Homebrew and Scoop, upper case for winget, as its repo writes them).

- **Homebrew** `Formula/orvano.rb` in `orvanohq/homebrew-tap`: a header comment saying the release workflow writes it, `class Orvano < Formula`, `desc "Command-line tool for the Orvano backend"`, `homepage "https://orvano.dev/docs/cli/quickstart/"`, `version "<version>"` (kept although the URL carries it, with a comment saying prerelease names may not parse), `license "MIT"`, `on_macos` and `on_linux` each with `on_arm` and `on_intel` holding `url "<base>/orvano-cli-<version>-<rid>.tar.gz"` and `sha256 "<sha>"`, `def install` with `bin.install "orvano"` (Homebrew enters the archive's single folder), and `test do` with `assert_equal version.to_s, shell_output("#{bin}/orvano --version").strip`.
- **Scoop** `bucket/orvano.json` in `orvanohq/scoop-bucket`: `version`, `description`, `homepage`, `license: "MIT"`, `architecture.64bit` and `architecture.arm64` each with `url`, `hash` and `extract_dir: "orvano-cli-<version>-<rid>"`, and `bin: "orvano.exe"`. No `checkver` or `autoupdate`: the release is the only writer.
- **winget** under `manifests/o/Orvano/CLI/<version>/`, `ManifestVersion: 1.12.0`, `PackageIdentifier: Orvano.CLI`, `PackageVersion: <version>`:
  - `Orvano.CLI.yaml`: `DefaultLocale: en-US`, `ManifestType: version`.
  - `Orvano.CLI.installer.yaml`: `InstallerType: zip`, `NestedInstallerType: portable`, `Commands: [orvano]`, installers for `x64` and `arm64` each with `NestedInstallerFiles` (`RelativeFilePath: orvano-cli-<version>-<rid>\orvano.exe`, `PortableCommandAlias: orvano`), `InstallerUrl` and `InstallerSha256`, `ManifestType: installer`.
  - `Orvano.CLI.locale.en-US.yaml`: `PackageLocale: en-US`, `Publisher: Orvano`, `PublisherUrl: https://orvano.dev/`, `PackageName: Orvano CLI`, `PackageUrl` (the quickstart), `License: MIT`, `LicenseUrl` (`cli/LICENSE` on GitHub), `ShortDescription`, `Moniker: orvano`, `Tags`, `ReleaseNotesUrl` (the GitHub Release), `ManifestType: defaultLocale`.
  - Each starts with the `yaml-language-server` schema comment for its type. No `ReleaseDate`, so the files depend only on the version and hashes.

### Channel rule

`release-version.sh resolve` adds two lines (the version itself counts as a tag, as in spec 0029):

| Version | `cli_channels` | `cli_npm_dist_tag` |
|---|---|---|
| Prerelease, no stable `v*` tag exists, the highest `v*` tag | `true` | `latest` |
| Prerelease, a stable `v*` tag exists or a higher tag exists | `false` | `next` |
| Stable and the highest stable | `true` | `latest` |
| Stable but older than the highest | `false` | `backport` |

So `npx @orvano/cli`, `brew`, Scoop and winget all follow the newest alpha until the first stable release, then only stable releases. `release-version.sh compare <a> <b>` prints `-1`, `0` or `1` by SemVer precedence (prerelease identifiers compared numerically or in ASCII order, a release above its prereleases), which the push script uses for "never backwards".

### Workflow changes

- `collect` (every run): checks out `.github/scripts`, `cli/npm`, `cli/LICENSE` and `.nvmrc` (sparse, no credentials), sets up Node, and after `SHA256SUMS` is written (its 7 asset count unchanged) runs `release-cli-npm.sh` and `release-cli-channels.sh` into `$RUNNER_TEMP`, then `release-cli-channels.sh check`, copies the results to `release/npm/` and `release/channels/`, and runs `npm publish --dry-run --provenance=false --tag <cli_npm_dist_tag>` on each tarball. `Publish`'s asset list globs only the top of the folder, so the two subfolders never become release assets.
- `cli-channels` (every run, new, `contents: read`, the six runners of `cli`): AC-7. The npm project is an empty folder whose `package.json` has `dependencies` `@orvano/cli` and `@orvano/cli-<platform>` as `file:` paths to the tarballs and an `overrides` entry pinning `@orvano/cli-<platform>` to the same `file:` path, installed with `npm install --offline --cache <empty folder> --no-audit --no-fund`. Homebrew (Linux x64, macOS arm64 and x64, and Linux arm64 when its image has it) is the runner's own (`eval "$(/home/linuxbrew/.linuxbrew/bin/brew shellenv)"` on Linux) with `HOMEBREW_NO_AUTO_UPDATE=1`: the job copies `channels/homebrew/orvano.rb` with `sed` replacing `<base>` by `http://127.0.0.1:<port>`, runs `brew tap-new --no-git orvano/local`, copies the formula to `$(brew --repository orvano/local)/Formula/orvano.rb`, runs `brew install orvano/local/orvano`, `orvano --version`, `brew test orvano/local/orvano`, and always `brew uninstall` and `brew untap`. The server is `python3 -m http.server --bind 127.0.0.1` in the release folder, stopped at the end.
- `Publish`, in order: when `cli_channels` is true, the preflight of AC-12 (a shell check of the four values, the private key as `secrets.RELEASE_APP_PRIVATE_KEY != ''` so it is checked before a token is minted, `actions/create-github-app-token` pinned by SHA with `client-id: ${{ vars.RELEASE_APP_CLIENT_ID }}`, `private-key: ${{ secrets.RELEASE_APP_PRIVATE_KEY }}`, `owner: orvanohq`, `repositories: homebrew-tap,scoop-bucket`, `permission-contents: write`, then `release-cli-push.sh preflight`); the existing steps (images, npm, pub.dev, NuGet); `Publish the CLI to npm` (AC-9); `Create the GitHub Release` (given an `id`); then the tap, bucket and winget steps, each `if: ${{ !cancelled() && needs.prepare.outputs.cli_channels == 'true' && steps.release.outcome == 'success' }}`, with a step level `GH_TOKEN` (the App token for tap and bucket, `secrets.WINGET_TOKEN` for winget) and `WINGET_FORK_OWNER: ${{ vars.WINGET_FORK_OWNER }}`. The job level `GH_REPO` stays harmless: the script calls only `gh api` with full paths. The sparse checkout keeps `.github/scripts`.
- `Fresh server check`: AC-13, with the runner's own Node and npm (it has no checkout; installing a published package needs no particular npm version) and the runner's own Homebrew.

### Push script

`release-cli-push.sh` only calls `gh api` with full `repos/<owner>/<repo>/...` paths (the token comes from `GH_TOKEN`, never an argument):

- `preflight <version> <channels dir>`: with the App token, `gh api repos/orvanohq/homebrew-tap` and `repos/orvanohq/scoop-bucket` must answer; with `WINGET_TOKEN` (passed to this one call through the environment as `WINGET_TOKEN`), `repos/<owner>/winget-pkgs` must answer with `fork: true`, `parent.full_name: microsoft/winget-pkgs` and `permissions.push: true`. Each failure names the repo and the `RELEASING.md` step.

- `tap` and `bucket`: read the file with `gh api repos/<repo>/contents/<path>` (a `404` means a first write). Compare the new file with the old (identical: skip). Read the old version (the formula's `version` line, the manifest's `.version`); when `compare` says it is higher, skip with a notice. Otherwise `PUT` the contents with `message`, the base64 content and the old `sha` when there was one.
- `winget`: check `WINGET_FORK_OWNER` again; skip when `repos/microsoft/winget-pkgs/contents/manifests/o/Orvano/CLI/<version>` exists or `repos/microsoft/winget-pkgs/pulls?state=open&head=<owner>:orvano-cli-<version>` is not empty. Otherwise read upstream's default branch and its head commit (`git/commits/<sha>` gives its tree SHA; never a recursive tree, the repo is huge), make three blobs, a tree with `base_tree` that tree, and one commit on the fork (`repos/<owner>/winget-pkgs/git/...`; a fork shares its network's objects), point `refs/heads/orvano-cli-<version>` at it (`POST git/refs`; on `422`, `PATCH` with `force: true`, because a failed run left it; on `404`, fail with a message to sync the fork, amended 2026-12-30: GitHub refuses a branch that brings workflow files the fork lacks, since the token has only `public_repo`), and open the pull request on upstream with `head: <owner>:orvano-cli-<version>` and a body linking the GitHub Release.
- Every request body is built with `jq` and sent with `--input -`, so no file content or value goes through the shell's word splitting.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| npm, every channel | version | `Check the tag`'s validated `version` output (spec 0029) |
| Channel files | archive names | `orvano-cli-<version>-<rid>` of spec 0029 AC-6 and *Platforms* |
| Channel files | hashes | the `SHA256SUMS` lines, checked against the archives |
| Channel files | download URLs | `<base>` above: the repo and tag of the GitHub Release `Publish` creates |
| Platform packages | binary | the release archive of that RID |
| `@orvano/cli` | optional dependency versions | the version, exact |
| Publish | which channels move, npm dist tag | `cli_channels`, `cli_npm_dist_tag` (*Channel rule*) |
| tap, bucket | old version | the file's current content in its repo |
| tap, bucket | App client ID, private key | repository variable `RELEASE_APP_CLIENT_ID`, `release` environment secret `RELEASE_APP_PRIVATE_KEY` |
| winget | fork owner, token | repository variable `WINGET_FORK_OWNER`, `release` environment secret `WINGET_TOKEN` |
| winget | base commit | upstream's default branch head at publish time |
| Launcher | which package | `process.platform`, `process.arch`, the C library check |

### Key invariants

- One set of binaries: every channel's bytes are the release archives' bytes, and every hash comes from `SHA256SUMS`.
- Nothing outside this repo changes before the approval, and nothing changes in a dry run.
- A channel never moves backwards, and a rerun never fails only because an earlier attempt got further.
- The repo never holds a released version: `cli/npm/package.json` stays `0.0.0` and private.

### Security model

- Credentials: an App installation token (two repos, contents write, one hour, revoked at job end) and a classic `public_repo` token from the fork owner's account, both readable only in `Publish` after approval (AC-14). The workflow still reads no repository secret.
- npm: trusted publishing (OIDC, no token) with provenance for all seven packages.
- Signing: none in this feature. Homebrew and the npm launcher run the binary without a quarantine flag; Windows may show SmartScreen for an unsigned binary started from Explorer, not from a terminal. Feature 98 adds signing.
- The launcher runs only the binary inside the resolved platform package, never a path from the environment, and spawns it with an argument list (no shell).

**Configuration required** (set once by the maintainer, `RELEASING.md`):
- `RELEASE_APP_CLIENT_ID`: repository variable, the GitHub App's client ID.
- `RELEASE_APP_PRIVATE_KEY`: `release` environment secret, the App's private key.
- `WINGET_FORK_OWNER`: repository variable, the account that owns the `winget-pkgs` fork.
- `WINGET_TOKEN`: `release` environment secret, that account's classic token with `public_repo`.

**Critical test scenarios**:
- Happy path: a dry run builds seven tarballs and three channel files, and `orvano --version` through npm on six runners, through Homebrew on Linux and macOS and from the zip layout on Windows prints the version, verifies **AC-3** to **AC-7**
- Launcher: a stand in binary exits `3` → launcher exits `3`; killed by `SIGTERM` → launcher ends by `SIGTERM`; musl → the AC-2 line on stderr, nothing on stdout, exit `1`, verifies **AC-1**, **AC-2**
- Tampered archive: a hash differing from `SHA256SUMS` stops both scripts, verifies **AC-4**, **AC-5**
- Rerun: the tap already holds the same formula → skipped; the bucket holds a higher version → skipped with a notice; winget has an open pull request → skipped, verifies **AC-10**, **AC-11**
- Missing setup: no `WINGET_TOKEN` → the step fails naming the setup step, the tap and npm stay published, verifies **AC-12**
- Older stable or a prerelease after a stable → no channel moves, npm under `backport` or `next`, verifies **AC-8**

## Build plan

Tracer Bullet: prove one channel end to end in the dry run first, then add the others.

1. `release-version.sh compare`, `cli_channels` and `cli_npm_dist_tag`, with tests, satisfies **AC-8**, **AC-15**
2. `cli/npm` (package, launcher, platform table, README) and its `node --test` tests, satisfies **AC-1**, **AC-2**, **AC-15**
3. `release-cli-npm.sh` with tests, then `collect` packing and dry running the seven tarballs, and the npm part of `cli-channels` on three runners, satisfies **AC-3**, **AC-4**, **AC-6**, **AC-7**
4. `release-cli-channels.sh` with tests, the files in the artifact, and the Homebrew, Scoop and winget checks in `cli-channels`, satisfies **AC-5**, **AC-6**, **AC-7**
5. `release-cli-push.sh` with the fake `gh` tests, then the `Publish` steps (npm CLI packages, App token, tap, bucket, winget) and `Fresh server check`, satisfies **AC-9** to **AC-14**
6. `release-check` runs the launcher tests; `actionlint`; the quickstart, `cli/npm/README.md`, `RELEASING.md` and the AGENTS files, satisfies **AC-15**, **AC-16**

## Consequences

**Positive**:
- Four install channels from one tag, each proven to install and print the version before anything goes public.
- No second build: npm and every manifest carry the bytes `SHA256SUMS` already covers.
- No install script: `npx` and pnpm's blocked build scripts work, and an offline mirror of npm works.

**Negative / tradeoffs**:
- Two stored credentials for the first time, and their setup (an App, a fork, a classic token) is yours. The classic winget token can write to every public repo its account can; using a separate bot account limits that.
- Seven more npm packages to bootstrap by hand once and to configure trusted publishing for.
- Each winget version waits for Microsoft's review; the first one also for a new package review and the CLA. Its validation scans the unsigned zip (Defender, SmartScreen reputation), which may hold the first pull request until a person looks at it.
- winget orders versions by dotted parts, not SemVer, so `0.3.0` may not sort above `0.3.0-alpha.N` for `winget upgrade`; winget-pkgs accepts such versions (Deno shipped `1.0.0-rc1` there). If the first stable release does not upgrade, the fix is a winget only follow-up, not a change to the tag scheme.
- A tap, bucket or winget step that fails after npm and the GitHub Release leaves those published; the preflight makes this rare, and a rerun finishes it.
- Prereleases ride `latest` on every CLI channel until the first stable release, so early users get alpha builds by default.

**Neutral**:
- Alpine and other musl systems get a clear message instead of a binary; a musl build can be added later as a seventh platform.
- The Homebrew formula is a binary formula in our tap, not `homebrew-core`.

## Follow-up

- [ ] Code signing and macOS notarization of the binaries (feature 98).
- [ ] A `linux-musl-x64` and `linux-musl-arm64` build if Alpine users ask.
- [ ] The `get.orvano.dev` script (feature 93).
- [ ] An older glibc baseline for the Linux binaries (build in an older distribution's container), if users on older distributions hit a loader error.
