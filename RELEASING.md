# Releasing Orvano

This is the maintainer's runbook for the release pipeline (`.github/workflows/release.yml`, spec [0029](docs/specs/0029-release-pipeline/index.md)). One tag, `vX.Y.Z` or `vX.Y.Z-pre.N`, builds and ships everything with that one version:

- the `orvano` and `orvano-executor` images on GHCR, for amd64 and arm64,
- the three function runtime images `orvano-runtime-node22`, `orvano-runtime-dart3` and `orvano-runtime-dotnet10` (spec 0055), with the same version and platforms, which the executor pulls when a project first builds a function,
- the `orvano` npm package,
- the `orvano` and `orvano_flutter` Dart packages on pub.dev,
- the `Orvano.Sdk` C# package on NuGet (spec 0073),
- a GitHub Release with the deploy bundle, six CLI archives and `SHA256SUMS`.

The workflow never reads a repository secret. npm, pub.dev and NuGet trust the workflow's own OIDC token, and only inside the `release` environment, which waits for your approval before anything becomes public.

## One time setup

You do these once, by hand. The workflow never does them.

1. **The `release` environment.** In the repository settings, under Environments, create `release`:
   - add yourself as a required reviewer,
   - turn "Prevent self review" off (you push the tag and approve it yourself),
   - under deployment branches and tags, allow tags matching `v*` only.
2. **A tag ruleset.** Under Rules, add a tag ruleset for `v*` that lets only admins create, move or delete those tags. A published version cannot be taken back, so who can start a release matters.
3. **Packages.** In the `orvanohq` organization's package settings, allow members (and so Actions) to create public packages.
4. **The first release bootstrap** (below). npm and pub.dev trusted publishing cannot create a package, so the two new packages are published by you once.
5. **npm trusted publisher.** On npmjs.com, in the `orvano` package's settings, add a trusted publisher: GitHub Actions, repository `orvanohq/orvano`, workflow `release.yml`, environment `release`.
6. **pub.dev automated publishing.** On both `orvano` and `orvano_flutter`, in the admin tab, enable publishing from GitHub Actions: repository `orvanohq/orvano`, tag pattern `v{{version}}`, and require the environment `release`. You may also mark the old `orvano_core` package discontinued.
7. **NuGet trusted publishing** (spec 0073). On nuget.org, signed in as the account or organization that will own `Orvano.Sdk`, open Trusted Publishing and add a policy: repository owner `orvanohq`, repository `orvano`, workflow file `release.yml`, environment `release`. Then, in the repository settings under Variables, set `NUGET_USER` to that nuget.org profile name (not an email); `NuGet/login` sends it with the OIDC token. A policy belongs to its owner, not to a package, so the first tag run can create `Orvano.Sdk` itself. If nuget.org refuses that first push, push the `Orvano.Sdk.<version>.nupkg` from the dry run's artifact once by hand with `dotnet nuget push` and an API key you make for it and delete afterwards, then rerun `Publish`.

## The first release bootstrap

Do this after the release pipeline is merged, for `0.3.0-alpha.1`.

1. Make sure `main`'s CI passed on its latest commit.
2. In Actions, run the `Release` workflow by hand on `main` with version `0.3.0-alpha.1`. This is a dry run: it publishes nothing.
3. Download its artifact `release-0.3.0-alpha.1` and unpack it in an empty folder. Check it:

   ```bash
   sha256sum --check SHA256SUMS
   ```

   On macOS, use `shasum -a 256 --check SHA256SUMS`. `SHA256SUMS` covers the GitHub Release files (the CLI archives and the deploy bundle), not the npm and Dart packages.

4. Log in with `npm login`, publish the npm package, then give the `orvano` npm organization (scope `@orvano`, team `developers`) access to it. The package asks for provenance, which npm can only make inside CI, so this one hand publish turns it off; every release after it publishes from the workflow with provenance.

   ```bash
   npm publish orvano-0.3.0-alpha.1.tgz --tag next --access public --provenance=false
   ```

   ```bash
   npm access grant read-write orvano:developers orvano
   ```

5. Publish the Dart `orvano` package from its stamped folder, then move it to the `orvano.dev` publisher on pub.dev:

   ```bash
   tar -xzf orvano-dart-0.3.0-alpha.1.tar.gz && cd orvano && dart pub publish
   ```

   `orvano_flutter` already exists on pub.dev, so leave it to the workflow.
6. Do steps 5 and 6 of the one time setup.
7. Tag the same commit the dry run used and push the tag (see *Cut a release*). The npm step and the Dart `orvano` step skip, because those versions exist; `orvano_flutter` publishes. If `main` has moved on since the dry run, tag `main`'s tip with the next version (`0.3.0-alpha.2`) instead, so every package comes from one commit. That is what the first release did.
8. The first tag run pushes the two GHCR packages for the first time, and they start private. A package that already existed before the workflow (the old `orvano` image was pushed by hand) is not linked to the repository, so its push fails with `permission_denied: write_package`: in that package's settings, under "Manage Actions access", add `orvanohq/orvano` with the Write role, then rerun the failed jobs. When the run waits for approval:
   - in each package's settings (Danger Zone), set it public,
   - under "Manage Actions access", check that `orvanohq/orvano` still has write access,
   - then approve the run.

   The `Fresh server check` job then proves an anonymous pull works. The three runtime packages (spec 0055) start private too: set them public as well, or a self hoster's first function build cannot pull its runtime image (the executor pulls with no login).

## Cut a release

1. Pick the version. Alpha releases are `0.3.0-alpha.N`; the tag adds a `v`. The tag must be on `main`, and `main`'s CI must have passed on that exact commit. Use `main`'s tip after its CI is green: CI cancels a run when a newer push arrives, so an older commit may never have a green run, and `Check the tag` refuses it.
2. Optionally, run a dry run first: the `Release` workflow by hand with that version. Its artifact `release-<version>` holds exactly what would ship.
3. Tag and push:

   ```bash
   git fetch origin && git tag -a v0.3.0-alpha.2 origin/main -m "v0.3.0-alpha.2" && git push origin v0.3.0-alpha.2
   ```

4. The run builds the images as a `sha-<commit>` candidate, smoke tests them on both processors, builds the CLI and packages, then waits at `Publish`. Read the run, then approve it in the `release` environment.
5. `Publish` promotes the tested images by digest, publishes npm and pub.dev, and creates the GitHub Release with generated notes. `Fresh server check` then downloads the bundle and runs it with no login.

6. For each alpha, run the private alpha gate against it on a fresh server (`tools/alpha-gate/README.md`, spec 0040), and add what it finds to [Known gaps in the alpha](https://orvano.dev/docs/start/known-gaps/).

Push one tag at a time, and wait for its run to finish. GitHub keeps only one waiting run per concurrency group, so a third tag pushed while one runs and one waits replaces the waiting one.

### Which tags a version gets

| Version | Image tags | npm dist tag | GitHub latest |
|---|---|---|---|
| Prerelease (`0.3.0-alpha.1`) | `0.3.0-alpha.1` | `next` | no |
| Stable and the highest stable (`0.3.0`) | `0.3.0`, `0.3`, `0`, `latest` | `latest` | yes |
| Stable but older than the highest (`0.2.5` after `0.3.0`) | `0.2.5` | `backport` | no |

## Rerun a release

Every publish step is safe to repeat: an image tag that already has the tested digest, an npm, pub.dev or NuGet version that already exists, and an existing GitHub Release are skipped or updated in place. So when a step fails (a registry hiccup, a pub.dev delay, or a smoke test on a runner whose port 443 is already taken), rerun the failed jobs from the Actions page. Rerunning `Publish` asks for approval in the `release` environment again. If an existing image tag points at a different digest, `Publish` stops rather than overwrite it.

## After a bad release

You cannot unpublish: npm, pub.dev, NuGet and the image tags keep that version for good. Instead:

1. Fix the problem on `main` and release the next version (`0.3.0-alpha.3`).
2. If the bad version could harm people, deprecate it with `npm deprecate orvano@<version> "<why>"`, retract it on pub.dev (the package's admin tab, within 7 days), deprecate it on nuget.org (the package's Manage page), and edit its GitHub Release notes to say what to use instead.
3. People who already run it upgrade by setting `ORVANO_VERSION` in `.env` and pulling ([Install a release](https://orvano.dev/docs/start/install-a-release/)).

## Notes

- The repository never holds a released version number. `Directory.Build.props` says `0.3.0-dev`, the SDK manifests say `0.0.0` with `private: true` and `publish_to: none`, so a stray local `npm publish` or `dart pub publish` refuses. The workflow stamps the version into copies. The C# package takes the version at pack time (`-p:Version`), so a local `dotnet pack` makes `0.3.0-dev`, which nobody can push without the owner's API key.
- The CLI binaries are not code signed yet, so macOS and Windows warn when you first run them. Signing comes with features 73 and 98.
- Candidate `sha-<commit>` image tags stay in GHCR until a cleanup is added; you may delete old ones by hand.
- The npm organization is `orvano` (scope `@orvano`), not `orvanohq`, which is the GitHub organization. It also holds `@orvano/js` and `@orvano/nextjs` at 0.2.0, which the unscoped `orvano` package replaces; you may deprecate them with a pointer to `orvano`.
