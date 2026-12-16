# Releasing Orvano

This is the maintainer's runbook for the release pipeline (`.github/workflows/release.yml`, spec [0029](docs/specs/0029-release-pipeline/index.md)). One tag, `vX.Y.Z` or `vX.Y.Z-pre.N`, builds and ships everything with that one version:

- the `orvano`, `orvano-executor` and `orvano-caddy` images on GHCR, for amd64 and arm64 (`orvano-caddy` is Caddy with five DNS provider plugins, spec 0083; a new image's package starts private, so make it public like the others),
- the three function runtime images `orvano-runtime-node22`, `orvano-runtime-dart3` and `orvano-runtime-dotnet10` (spec 0055), with the same version and platforms, which the executor pulls when a project first builds a function,
- the `orvano` npm package,
- the `orvano` and `orvano_flutter` Dart packages on pub.dev,
- the `Orvano.Sdk` C# package on NuGet (spec 0073),
- a GitHub Release with the deploy bundle, six CLI archives, `install.sh`, `SHA256SUMS` and the attestation bundle `orvano-<version>.sigstore.json`,
- the same CLI binaries through npm (`@orvano/cli` and its six platform packages), the Homebrew tap, the Scoop bucket and a pull request to winget (spec [0077](docs/specs/0077-cli-distribution/index.md)).

Each release is also signed and attested (spec [0096](docs/specs/0096-supply-chain-hardening/index.md)): every image carries an SPDX SBOM and SLSA provenance inside its index and is signed with cosign, keyless; the CLI archives, the deploy bundle, `install.sh` and `SHA256SUMS` get one GitHub build provenance attestation, whose bundle ships as a release asset; and every npm package is published with provenance. pub.dev and NuGet offer no provenance, and the CLI binaries carry no Apple or Windows code signature. People check all of it the way [Verify a release](https://orvano.dev/docs/operate/verify-a-release/) shows.

The workflow never reads a repository secret. npm, pub.dev and NuGet trust the workflow's own OIDC token, and only inside the `release` environment, which waits for your approval before anything becomes public. Writing to the tap, the bucket and the winget fork needs two stored credentials, so they are `release` environment secrets: only the `Publish` job reads them, after your approval. Signing and attesting need no secret either: `Publish` signs through its own OIDC token (Sigstore's Fulcio gives a short lived certificate for the workflow and tag, Rekor records it), so there is no signing key to store, rotate or leak.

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
8. **The CLI's npm packages** (spec 0077). npm trusted publishing cannot create a package, so publish the seven CLI packages by hand once (*The CLI channels bootstrap*, below). Then, on npmjs.com, add the same trusted publisher as step 5 to each of the seven: `@orvano/cli`, `@orvano/cli-linux-x64`, `@orvano/cli-linux-arm64`, `@orvano/cli-darwin-arm64`, `@orvano/cli-darwin-x64`, `@orvano/cli-win32-x64` and `@orvano/cli-win32-arm64`. The workflow publishes them with npm 11.5.1 or later, which trusted publishing needs.
9. **The tap and bucket repos.** In the `orvanohq` organization, create two public repositories, each with a `README.md` and the MIT `LICENSE`, on the default branch `main`:
   - `homebrew-tap`, with an empty `Formula/` folder (a `Formula/.gitkeep` file), so `brew install orvanohq/tap/orvano` finds it,
   - `scoop-bucket`, with an empty `bucket/` folder (a `bucket/.gitkeep` file).

   The release writes `Formula/orvano.rb` and `bucket/orvano.json` straight to `main`, so give them no branch protection, ruleset or DCO check that blocks a direct commit from the App of step 10.

   The templates mirror (spec 0079) needs a third public repository, `templates`, on `main` with only a `README.md` and the MIT `LICENSE`, under the same no protection rule. Each release replaces its whole tree with the templates the CLI embeds (with an MIT `LICENSE`) in one commit and tags it `v<version>`.
10. **The release GitHub App.** In the `orvanohq` organization settings, under Developer settings, create a GitHub App:
    - name it (for example `Orvano release`), with the repository URL as its homepage, and turn the webhook off,
    - under Repository permissions, give Contents read and write (Metadata read only comes with it) and nothing else,
    - let it be installed only on this account,
    - create it, note its Client ID, then on the App's Credentials tab, under Key pairs, choose New key (a `.pem` file downloads),
    - install it on `orvanohq` for only the two repositories of step 9, `skills` (step 12) and `templates`.

    Then, in this repository's settings, add the variable `RELEASE_APP_CLIENT_ID` (under Variables) with the Client ID, and add the secret `RELEASE_APP_PRIVATE_KEY` to the `release` environment (under Environments, not repository secrets) with the whole `.pem` file. Delete the downloaded file afterwards. Each `Publish` makes a token limited to the repositories it writes, valid for one hour and revoked when the job ends. Every release needs it, since every release tags the skills (step 12).

    Done for `orvanohq`: the App `orvano-release` is installed on `homebrew-tap`, `scoop-bucket`, `skills` and `templates`, and the variable and the secret are set.
11. **The winget fork and token.** winget takes a new version as a pull request to `microsoft/winget-pkgs`, made from a fork:
    - pick the account that opens those pull requests. A separate bot account is best, because its token can write to every public repository that account can,
    - signed in as that account, fork `microsoft/winget-pkgs`,
    - make a classic personal access token on that account with only the `public_repo` scope (fine grained tokens cannot open a pull request on a repository the account does not own),
    - in this repository's settings, add the variable `WINGET_FORK_OWNER` with that account's login, and add the secret `WINGET_TOKEN` to the `release` environment with the token.

    On the first pull request, a bot asks that account to agree to the Microsoft contributor license agreement: reply as it asks, signed in as that account. If the token expires, make a new one and replace the secret; `Publish` checks both values before it publishes anything and says which step to redo.

12. **The skills repo** (spec 0078). In the `orvanohq` organization, create the public repository `skills` with a `README.md` and the MIT `LICENSE` on the default branch `main` (one first commit is enough; the first release replaces both with the pack's own). Then, in the release App's installation settings (step 10), add `skills` to the repositories it may reach. Done for `orvanohq`: `orvanohq/skills` exists on `main` with no branch protection, and the App reaches it.

    Every `Publish` commits the pack from `skills/` as "Orvano <version>" on top of `main`, tags it `v<version>`, and moves `main` only when no higher `v*` tag exists, so give `main` no branch protection, ruleset or DCO check that blocks a direct commit from the App, and protect the `v*` tags there as in step 2 if you like (the App only creates tags, never moves them). The repository takes no pull requests: say so in its description, and turn issues off or point them to `orvanohq/orvano`. Until this step is done, `Publish` stops at `Check the skills repo` before anything is published, and names this step.

13. **The skills eval** (spec 0081). A tag is refused unless the `Skills eval` workflow passed every skill on that exact commit, and that workflow runs a paid coding agent, so it needs a model key of its own:
    - in the Anthropic Console, create a workspace for the eval only (for example `orvano-skills-eval`), set its monthly spend limit to 30 USD, and create one API key in it. Nothing else uses that workspace, so the limit caps what the eval can ever spend, and you can revoke the key at any time,
    - in this repository's settings, under Environments, create `skills-eval`, and under deployment branches and tags allow only the branch `main`. Add no required reviewer: the workflow runs only when someone with write access starts it,
    - add the secret `ANTHROPIC_API_KEY` to the `skills-eval` environment (under Environments, not repository secrets) with that key.

    Only the eval step of `.github/workflows/skills-eval.yml` reads the secret. The release workflow reads none for the gate: it uses its own `GITHUB_TOKEN` to find the eval run and read its results. Until this step is done, a run of `Skills eval` marks every scenario skipped with `no_api_key` and fails, and a tag is refused at `Check the skills eval passed on the commit`.

    What a run costs: each skill scenario stops at its own cap (0.60 to 1.00 USD an attempt, 8.25 USD for one attempt of all eleven), the agent build gate (`reference-app`, spec 0086) runs three times at up to 3 USD each, and the whole run stops starting attempts at 20 USD (`--run-budget`), keeping room for the gate's runs before any skill's second attempt. A typical run, where most skills pass first time, is expected near 3 USD (about 1.5 USD for the eleven skills; the first gate run took 26 turns and 0.38 USD, so about 1.2 USD for three), at most 20. With the 30 USD monthly limit that allows one worst case run a month: if you need a second one, raise the workspace limit first, because a run that hits the limit midway fails its remaining runs and blocks the release.

14. **`get.orvano.dev`** (spec 0089). The install command is `curl -fsSL https://get.orvano.dev | sudo sh`, so that name must answer with an HTTPS redirect to a release's `install.sh`. Set it up once at your DNS or redirect provider (Orvano's code never touches DNS). Until the first stable release, point it at the newest prerelease's asset, `https://github.com/orvanohq/orvano/releases/download/v<version>/install.sh`, and move it with every release (*Cut a release*, step 8). From the first stable release on, point it once at `https://github.com/orvanohq/orvano/releases/latest/download/install.sh` and never change it again. Until it exists, the docs give the release address.

15. **Dependabot** (spec 0096). `.github/dependabot.yml` turns on weekly version updates for Actions, NuGet, the .NET SDK, pnpm, Docker, Compose, pub and Gradle, grouped so minor and patch updates of each come as one pull request, with a 7 day cooldown (14 for a major). Those need nothing from you. Turn on, in the repository settings under Security (Advanced Security): the dependency graph, Dependabot alerts and Dependabot security updates. A Dependabot pull request passes the DCO check without a sign off only when its commits are Dependabot's own, verified by GitHub (`check-dco.sh`); review and merge it like any other.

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

## The CLI channels bootstrap

Do this once, for the first release after spec 0077 merged, after steps 9 to 11 of the one time setup.

1. In Actions, run the `Release` workflow by hand on `main` with the version you are about to tag. This is a dry run: it publishes nothing, and its `CLI channels` jobs prove every channel installs.
2. Download its artifact `release-<version>`. Its `npm/` folder holds the seven CLI tarballs. Log in with `npm login`, then publish the six platform packages first and `@orvano/cli` last, so the launcher never points at a missing package:

   ```bash
   cd npm && for f in orvano-cli-linux-*.tgz orvano-cli-darwin-*.tgz orvano-cli-win32-*.tgz; do npm publish "$f" --tag latest --access public --provenance=false; done && npm publish orvano-cli-<version>.tgz --tag latest --access public --provenance=false
   ```

   As in the first release bootstrap, this one hand publish turns provenance off. `--tag latest` is what the workflow would use while no stable release exists (*Which tags a version gets*); npm 11 refuses a prerelease without an explicit `--tag`.
3. Give the `orvano:developers` team read and write on each of the seven packages, as for `orvano`:

   ```bash
   for p in cli cli-linux-x64 cli-linux-arm64 cli-darwin-arm64 cli-darwin-x64 cli-win32-x64 cli-win32-arm64; do npm access grant read-write orvano:developers "@orvano/$p"; done
   ```

4. Do step 8 of the one time setup (the trusted publishers).
5. Tag the commit the dry run used and push the tag (*Cut a release*). `Publish` skips the seven npm versions that exist, writes the formula and the Scoop manifest, and opens the winget pull request.

## Cut a release

1. Pick the version. Alpha releases are `0.3.0-alpha.N`; the tag adds a `v`. The tag must be on `main`, and `main`'s CI must have passed on that exact commit. Use `main`'s tip after its CI is green: CI cancels a run when a newer push arrives, so an older commit may never have a green run, and `Check the tag` refuses it.
2. Run the skills eval on that commit (one time setup step 13): in Actions, run `Skills eval` on `main` with `only` left empty, and wait for it (up to about six hours; most runs take far less). Its job summary has one row per skill, plus the agent build gate's row (`reference-app`): Claude Code builds the whole board app from a prompt that names no skill, three times, and must pass at least two (`2 of 3 runs passed (2 needed)`); a run that read the checkout or the web fails with `isolation_breach`. If a skill fails, read its section and its transcript in the artifact `skills-eval-results-<attempt>`, fix the skill (or the product) in a pull request, and run the eval again on the new `main` tip. A rerun of the same run counts too: the gate reads the newest completed run on the commit. A run with `only` set never passes the gate.
3. Optionally, run a dry run first: the `Release` workflow by hand with that version. Its artifact `release-<version>` holds exactly what would ship.
4. Tag and push:

   ```bash
   git fetch origin && git tag -a v0.3.0-alpha.2 origin/main -m "v0.3.0-alpha.2" && git push origin v0.3.0-alpha.2
   ```

5. The run checks the skills eval passed on the tag's commit, builds the images as a `sha-<commit>` candidate, smoke tests them on both processors, builds the CLI and packages, then waits at `Publish`. Read the run, then approve it in the `release` environment.
6. `Publish` first checks the release App, the CLI channel setup (the tap and bucket repos, the winget fork), the templates repo and the skills repo, then promotes the tested images by digest and checks their SBOM and provenance survived, signs each promoted digest with cosign and verifies the signature, publishes npm (with provenance), pub.dev and NuGet, attests the release files and checks the attestation bundle, creates the GitHub Release with generated notes and its ten assets, writes the formula and the Scoop manifest, tags the skills in `orvanohq/skills`, opens the winget pull request, and mirrors the templates to `orvanohq/templates`. `Fresh server check` then downloads the bundle and `install.sh`, checks both against `SHA256SUMS`, runs the bundle with no login, and runs the CLI from npm and Homebrew. It also checks the release the way the docs page does, with no login to GHCR: `cosign verify` of all six images with the exact workflow and tag identity, each image's SBOM and provenance for both processors, `gh attestation verify` of the deploy bundle, `install.sh`, `SHA256SUMS` and the linux-x64 CLI archive (from GitHub's attestation store and from the bundle asset), the provenance of all eight npm packages, and `npm audit signatures`.
   - The winget pull request waits for Microsoft's review. Watch it on `microsoft/winget-pkgs` and answer what its bots or reviewers ask.

7. For each alpha, run the private alpha gate against it on a fresh server (`tools/alpha-gate/README.md`, spec 0040), and add what it finds to [Known gaps in the alpha](https://orvano.dev/docs/start/known-gaps/).

8. Until the first stable release, point `get.orvano.dev` at this release's `install.sh` (one time setup step 14), then check it: `curl -fsSL https://get.orvano.dev | grep '^ORVANO_INSTALL_VERSION='` prints this version.

Push one tag at a time, and wait for its run to finish. GitHub keeps only one waiting run per concurrency group, so a third tag pushed while one runs and one waits replaces the waiting one.

### Which tags a version gets

| Version | Image tags | npm dist tag | GitHub latest | CLI channels |
|---|---|---|---|---|
| Prerelease (`0.3.0-alpha.1`), no stable yet, the highest tag | `0.3.0-alpha.1` | `next` | no | move; `@orvano/cli` on `latest` |
| Prerelease after a stable, or not the highest tag | `0.3.0-alpha.1` | `next` | no | stay; `@orvano/cli` on `next` |
| Stable and the highest stable (`0.3.0`) | `0.3.0`, `0.3`, `0`, `latest` | `latest` | yes | move; `@orvano/cli` on `latest` |
| Stable but older than the highest (`0.2.5` after `0.3.0`) | `0.2.5` | `backport` | no | stay; `@orvano/cli` on `backport` |

"CLI channels" are Homebrew, Scoop and winget, and the dist tag of the seven CLI npm packages. Until the first stable release, every CLI channel follows the newest alpha.

## Rerun a release

Every publish step is safe to repeat: an image tag that already has the tested digest, an npm, pub.dev or NuGet version that already exists, and an existing GitHub Release are skipped or updated in place. Signing skips an image whose signature for this tag already verifies, and a rerun makes a fresh attestation and replaces the bundle asset. So when a step fails (a registry hiccup, a pub.dev delay, or a smoke test on a runner whose port 443 is already taken), rerun the failed jobs from the Actions page. Rerunning `Publish` asks for approval in the `release` environment again. If an existing image tag points at a different digest, `Publish` stops rather than overwrite it.

The CLI steps are safe to repeat too: a CLI npm version that exists is skipped, a formula or Scoop manifest that already matches is left alone (and one with a higher version is never moved back), and the winget step skips when its version or its open pull request exists. A skipped npm version keeps the dist tags it had; move one by hand with `npm dist-tag add @orvano/cli@<version> latest` (and the same for each platform package) if you need to. If one of the tap, bucket and winget steps fails, the others still run; rerun the failed job to finish it. The skills step skips a `v<version>` tag that already holds the same files, and stops if it holds other files (a tag never moves).

## After a bad release

You cannot unpublish: npm, pub.dev, NuGet and the image tags keep that version for good. Instead:

1. Fix the problem on `main` and release the next version (`0.3.0-alpha.3`).
2. If the bad version could harm people, deprecate it with `npm deprecate orvano@<version> "<why>"` (and `@orvano/cli@<version>` the same way), retract it on pub.dev (the package's admin tab, within 7 days), deprecate it on nuget.org (the package's Manage page), and edit its GitHub Release notes to say what to use instead. The next release moves the formula, the Scoop manifest and `@orvano/cli`'s `latest` forward; close the winget pull request if it is still open.
3. People who already run it upgrade by setting `ORVANO_VERSION` in `.env` and pulling ([Install a release](https://orvano.dev/docs/start/install-a-release/)).

## Notes

- The repository never holds a released version number. `Directory.Build.props` says `0.3.0-dev`, the SDK manifests say `0.0.0` with `private: true` and `publish_to: none`, so a stray local `npm publish` or `dart pub publish` refuses. The workflow stamps the version into copies. The C# package takes the version at pack time (`-p:Version`), so a local `dotnet pack` makes `0.3.0-dev`, which nobody can push without the owner's API key.
- The CLI binaries carry no Apple or Windows code signature, so macOS and Windows may warn when you first run one from an archive. Their GitHub attestation proves where they came from, but the operating system does not read it. OS code signing needs paid certificates and stored secrets, so it waits for its own decision (spec 0096, follow up).
- A dry run (a manual run, or a pull request touching the release files) builds the six images with their SBOM and provenance, pushes them to a registry inside the runner, promotes, and signs and verifies them with a key pair made for that run, so the image half of `Publish` is proven before a tag. Keyless signing, GitHub's attestation store and npm provenance only run on a tag; make the first tag after spec 0096 an alpha, and read `Fresh server check`.
- The versions published by hand in the bootstraps (`--provenance=false`) have no npm provenance, and `Fresh server check` would fail its npm provenance step for such a version. Both bootstraps are behind you (tags up to `v0.3.0-alpha.3` exist), so every version the workflow publishes from now on has provenance; if you ever bootstrap a new package by hand, expect that step to fail for its first version.
- Candidate `sha-<commit>` image tags stay in GHCR until a cleanup is added; you may delete old ones by hand.
- The npm organization is `orvano` (scope `@orvano`), not `orvanohq`, which is the GitHub organization. It also holds `@orvano/js` and `@orvano/nextjs` at 0.2.0, which the unscoped `orvano` package replaces; you may deprecate them with a pointer to `orvano`.
