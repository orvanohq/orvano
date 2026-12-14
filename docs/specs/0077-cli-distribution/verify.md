# Verify: CLI distribution · spec 0077

These are the steps that prove the CLI installs through every channel. Run them in order; each names the acceptance criteria it covers. `<v>` is the version you dry run (for example `0.3.0-alpha.99`); `<release>` is a folder laid out like the `release-<v>` artifact.

## Release dry run (GitHub)

- [x] Run the `Release` workflow by hand on the branch with version `<v>` (`gh workflow run release.yml --ref <branch> -f version=<v>`) → every job up to `Publish` passes, and `Publish` and `Fresh server check` are skipped → AC-6, AC-7
- [x] The six `Native CLI` jobs each print `<v>` from `orvano --version` → AC-7 (the binaries every channel carries)
- [x] `Collect the release files` lists `npm/` with seven tarballs and `channels/` with `homebrew/orvano.rb`, `scoop/orvano.json` and the three winget files in its summary, the channel check passes, and the seven `npm publish --dry-run` calls pass → AC-3, AC-4, AC-5, AC-6
- [x] `SHA256SUMS` in the artifact still lists exactly the seven release assets → AC-6
- [x] The six `CLI channels (<rid>)` jobs pass: npm install prints `<v>` and `no-such-command` exits 2 on all six, Homebrew installs and `brew test` passes on Linux x64 and both macOS runners (Linux arm64 notes a skip when its image has no Homebrew), and the zip layout runs on both Windows runners → AC-7

## Local (macOS)

- [x] Build real `osx-arm64` and `osx-x64` binaries with `dotnet publish cli/Orvano.Cli -c Release -r <rid> -p:Version=<v>`, lay out the six archives (stand ins for Linux and Windows) and `SHA256SUMS`, then run `release-cli-npm.sh`, `release-cli-channels.sh` and `release-cli-channels.sh check` → seven tarballs, five channel files, "match the archives" → AC-3, AC-4, AC-5
- [x] `npm publish --dry-run --provenance=false --tag latest` on each tarball → all seven pass with the right name and version → AC-6
- [x] The stamped `@orvano/cli` has `optionalDependencies` on all six packages at `<v>`, no `private`, no scripts, no dependencies; the `darwin-arm64` package holds `LICENSE`, `README.md`, `package.json` and `bin/orvano` at mode `0755`, byte for byte the archive's binary; Linux packages carry `libc: ["glibc"]` → AC-1, AC-3
- [x] `release-cli-check.sh npm <v> <release>` → "npx orvano --version prints `<v>`" and "no-such-command exits 2" → AC-7 (and the local packed tarball check)
- [x] `release-cli-check.sh brew <v> <release>` → install, version and `brew test` pass, and no tap, formula or server is left behind → AC-7
- [x] Run the launcher without its platform package, as `freebsd`, with a stand in that exits 3, one killed by `SIGTERM`, one with mode `0644`, and a file that is no binary → the AC-2 missing package line, the "no build" line, exit 3, exit 143, the mode set back to `0755`, and one "could not start … ENOEXEC" line, each exit 1 where AC-2 says so → AC-1, AC-2

## Commands

- [x] `bash .github/scripts/release-test.sh` → every test passes (the channel rule, `compare`, the npm and channel scripts and their refusals, and the push script against a fake `gh`) → AC-8, AC-10, AC-11, AC-12, AC-15
- [x] `node --test cli/npm/test/` → every test passes → AC-1, AC-2, AC-15
- [x] `actionlint .github/workflows/release.yml .github/workflows/ci.yml` and `shellcheck -x -S warning .github/scripts/release-*.sh` → clean → AC-15
- [x] Read the quickstart's Install section, `cli/npm/README.md` and `RELEASING.md` one time setup steps 8 to 11 → each channel with its upgrade command, the Scoop bucket add line, and numbered setup for the npm packages, the tap and bucket repos, the App and the winget fork → AC-16

## After the first tag (needs the maintainer setup)

These run only on a real tag after `RELEASING.md` steps 8 to 11, so a dry run cannot show them:

- [ ] `Publish` checks the App, the tap, the bucket and the fork before anything is public, then publishes the seven npm packages under `latest` (or `next` / `backport`), writes the formula and the Scoop manifest and opens the winget pull request → AC-9, AC-10, AC-11, AC-12, AC-14
- [ ] `Fresh server check` runs `npx --yes @orvano/cli@<v> --version` and `brew install orvanohq/tap/orvano` → both print `<v>` → AC-13

Last run: 2026-12-14, dry run `0.3.0-alpha.99` (GitHub Actions run 49238984996, all jobs up to `Publish` green; Linux arm64 had Homebrew and ran the formula too), and the local steps on macOS arm64 with real `osx-arm64` and `osx-x64` binaries.

## Acceptance-criteria coverage

- AC-1, AC-2: the launcher tests and the local launcher runs
- AC-3, AC-4, AC-5, AC-6: the local collect run and the dry run's `collect` job
- AC-7: the dry run's six `CLI channels` jobs, and the local npm and Homebrew checks
- AC-8: `release-test.sh` (the channel rule) and the dry run's `Check the tag` outputs
- AC-9 to AC-14: `release-test.sh` against a fake `gh` and the workflow lint; live only after the first tag
- AC-15: the two test suites and the lint
- AC-16: the docs read
