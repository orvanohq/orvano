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

The workflow never reads a repository secret, only environment secrets. npm, pub.dev and NuGet trust the workflow's own OIDC token, and only inside the `release` environment, which waits for your approval before anything becomes public. Writing to the tap, the bucket and the winget fork needs two stored credentials, so they are `release` environment secrets: only the `Publish` job reads them, after your approval. Signing and attesting need no secret either: `Publish` signs through its own OIDC token (Sigstore's Fulcio gives a short lived certificate for the workflow and tag, Rekor records it), so there is no signing key to store, rotate or leak. One more job reads secrets: `Install link` has a Cloudflare token of its own in the environment `install-link` (one time setup, step 14).

The docs site is not part of a release. The workflow `Website` (`.github/workflows/website.yml`, spec [0103](docs/specs/0103-cloudflare-deploys/index.md)) publishes `orvano.dev` after every merge to `main` whose CI passed (one time setup, step 16).

The first public beta has its own ordered list: [The first public beta](#the-first-public-beta).

## One time setup

You do these once, by hand. `.github/scripts/release-ready.sh all`, run signed in to `gh` as an admin, says which of them are still missing; it only reads. The workflow never does them.

1. **The `release` environment.** In the repository settings, under Environments, create `release`:
   - add yourself as a required reviewer,
   - turn "Prevent self review" off (you push the tag and approve it yourself),
   - under deployment branches and tags, allow tags matching `v*` only.
2. **A tag ruleset.** Under Rules, add a tag ruleset for `v*` that lets only admins create, move or delete those tags. A published version cannot be taken back, so who can start a release matters.
3. **Packages.** In the `orvanohq` organization's package settings, allow members (and so Actions) to create public packages.
4. **The first release bootstrap** (below). npm and pub.dev trusted publishing cannot create a package, so the two new packages are published by you once.
5. **npm trusted publisher.** On npmjs.com, in the `orvano` package's settings, add a trusted publisher: GitHub Actions, repository `orvanohq/orvano`, workflow `release.yml`, environment `release`.
6. **pub.dev automated publishing.** On both `orvano` and `orvano_flutter`, in the admin tab, enable publishing from GitHub Actions: repository `orvanohq/orvano`, tag pattern `v{{version}}`, and require the environment `release`. You may also mark the old `orvano_core` package discontinued.
7. **NuGet trusted publishing** (spec 0073). On nuget.org, signed in with your personal account, open Trusted Publishing and add a policy: package owner the organization `orvano`, repository owner `orvanohq`, repository `orvano`, workflow file `release.yml`, environment `release`, allowed to push new packages and new versions. Then, in the repository settings under Variables, set `NUGET_USER` to the profile name of the **personal account that made the policy** (not an email, and not the organization: nuget.org refuses an organization's name there, even when the organization owns the package); `NuGet/login` sends it with the OIDC token. A policy belongs to its owner, not to a package, so the first tag run can create `Orvano.Sdk` itself. If nuget.org refuses that first push, push the `Orvano.Sdk.<version>.nupkg` from the dry run's artifact once by hand with `dotnet nuget push` and an API key you make for it and delete afterwards, then rerun `Publish`.

   Check the repository ID the saved policy shows against `gh api repos/orvanohq/orvano --jq .id`. When the account already has a policy for the same owner and repository name, the page copies the ID from that one instead of looking it up, so after a repository was deleted and made again the new policy trusts the old one and every push is refused. Delete the old policy first, then make the new one.

   Done for `orvanohq`: the policy `orvano-release` was made by `atteprojects`, which is what `NUGET_USER` holds.
8. **The CLI's npm packages** (spec 0077). npm trusted publishing cannot create a package, so publish the seven CLI packages by hand once (*The CLI channels bootstrap*, below). Then add the same trusted publisher as step 5 to each of the seven, with the command in that bootstrap's step 4 or on npmjs.com: `@orvano/cli`, `@orvano/cli-linux-x64`, `@orvano/cli-linux-arm64`, `@orvano/cli-darwin-arm64`, `@orvano/cli-darwin-x64`, `@orvano/cli-win32-x64` and `@orvano/cli-win32-arm64`. The workflow publishes them with npm 11.5.1 or later, which trusted publishing needs. Done for `orvanohq`.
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

    Done for `orvanohq`: the fork is `Atteprojects/winget-pkgs`, on the maintainer's own account rather than a bot's. That token can write to every public repository of that account, this one included, so keep it nowhere but in the environment secret and revoke it at once if it leaks.

12. **The skills repo** (spec 0078). In the `orvanohq` organization, create the public repository `skills` with a `README.md` and the MIT `LICENSE` on the default branch `main` (one first commit is enough; the first release replaces both with the pack's own). Then, in the release App's installation settings (step 10), add `skills` to the repositories it may reach. Done for `orvanohq`: `orvanohq/skills` exists on `main` with no branch protection, and the App reaches it.

    Every `Publish` commits the pack from `skills/` as "Orvano <version>" on top of `main`, tags it `v<version>`, and moves `main` only when no higher `v*` tag exists, so give `main` no branch protection, ruleset or DCO check that blocks a direct commit from the App, and protect the `v*` tags there as in step 2 if you like (the App only creates tags, never moves them). The repository takes no pull requests: say so in its description, and turn issues off or point them to `orvanohq/orvano`. Until this step is done, `Publish` stops at `Check the skills repo` before anything is published, and names this step.

13. **The skills eval** (spec 0081). A tag is refused unless the `Skills eval` workflow passed every skill on that exact commit, and that workflow runs a paid coding agent, so it needs a model key of its own:
    - in the Anthropic Console, create a workspace for the eval only (for example `orvano-skills-eval`), set its monthly spend limit to 30 USD, and create one API key in it. Nothing else uses that workspace, so the limit caps what the eval can ever spend, and you can revoke the key at any time,
    - in this repository's settings, under Environments, create `skills-eval`, and under deployment branches and tags allow only the branch `main`. Add no required reviewer: the workflow runs only when someone with write access starts it,
    - add the secret `ANTHROPIC_API_KEY` to the `skills-eval` environment (under Environments, not repository secrets) with that key.

    Only the eval step of `.github/workflows/skills-eval.yml` reads the secret. The release workflow reads none for the gate: it uses its own `GITHUB_TOKEN` to find the eval run and read its results. Until this step is done, a run of `Skills eval` marks every scenario skipped with `no_api_key` and fails, and a tag is refused at `Check the skills eval passed on the commit`. Done for `orvanohq`.

    What a run costs: each skill scenario stops at its own cap (0.60 to 1.00 USD an attempt, 8.25 USD for one attempt of all eleven), the agent build gate (`reference-app`, spec 0086) runs three times at up to 3 USD each, and the whole run stops starting attempts at 20 USD (`--run-budget`), keeping room for the gate's runs before any skill's second attempt. A typical run, where most skills pass first time, is expected near 3 USD (about 1.5 USD for the eleven skills; the first gate run took 26 turns and 0.38 USD, so about 1.2 USD for three), at most 20. With the 30 USD monthly limit that allows one worst case run a month: if you need a second one, raise the workspace limit first, because a run that hits the limit midway fails its remaining runs and blocks the release.

14. **`get.orvano.dev`** (spec 0089). The install command is `curl -fsSL https://get.orvano.dev | sudo sh`, so that name must answer with an HTTPS redirect to a release's `install.sh`. Set it up once at your DNS or redirect provider (Orvano's code never touches DNS). It always points at one exact release, `https://github.com/orvanohq/orvano/releases/download/v<version>/install.sh`, also after the first stable one: GitHub's `releases/latest` moves before the release's own checks have run.

    The DNS record and the rule exist for `orvanohq` since 2026-12-28: a proxied `AAAA` record `get` to `100::`, and one Single Redirect rule (302) for `get.orvano.dev`. The job `Install link` moves the rule after each release (spec 0103), and changes nothing but the version in its address. It needs a token once, in this order:

    1. In this repository's settings, under Environments, create `install-link`. Under deployment branches and tags choose *Selected branches and tags* and add one **tag** rule, `v*`. Add no reviewer: `Publish` already waited for you. **Do this before the secrets**: GitHub makes a missing environment by itself the first time a workflow names it, open to every branch. If it is there already, still set the rule first. Done for `orvanohq` on 2026-12-30.
    2. In the Cloudflare dashboard, open *Manage account*, *Account API tokens*, *Create token* (you need to be a Super Administrator of the account). Name it `orvano install link`. Add one policy: scope *Specified Domains*, only `orvano.dev`, with the one permission *Dynamic URL Redirects*: *Edit*. The form lists it in the group *Rules & Configuration*; type `redirect` in its search to find it. Parts of Cloudflare's docs call the same permission *Single Redirect*. *Edit* alone is enough, also for reading the rules, so leave *Read* empty. Set it to expire after one year. Review it: one policy, one domain, one permission. Create it and copy the token, which is shown once.
    3. In the environment `install-link`, add the secret `CLOUDFLARE_API_TOKEN` with that token, and the secret `CLOUDFLARE_ZONE_ID` with the *Zone ID* from the overview page of `orvano.dev` in Cloudflare. Keep the token nowhere else.
    - *Check*: `.github/scripts/release-ready.sh all` no longer has a `later:` line about `install-link`.

    This token can change every single redirect of `orvano.dev`, so it could send the install command to another script, and people run that as root. Cloudflare offers nothing narrower. If it leaks, delete it in Cloudflare at once, then look at the redirect rules. Before it expires, make a new one the same way and replace the secret.

    By hand, when there is no token or Cloudflare changed its API: *Rules*, *Redirect Rules*, the rule for `get.orvano.dev`, change only the version in the target, and deploy it. Cloudflare warns that the rule "may not apply to your traffic", because it misreads the `http*` in the pattern: choose *Ignore and deploy rule anyway*. Then `.github/scripts/install-link.py check <version>` checks it from the outside; it needs no token.

15. **Dependabot** (spec 0096). `.github/dependabot.yml` turns on weekly version updates for Actions, NuGet, the .NET SDK, pnpm, Docker, Compose, pub and Gradle, grouped so minor and patch updates of each come as one pull request, with a 7 day cooldown (14 for a major). Those need nothing from you. Turn on, in the repository settings under Security (Advanced Security): the dependency graph, Dependabot alerts and Dependabot security updates. A Dependabot pull request passes the DCO check without a sign off only when its commits are Dependabot's own, verified by GitHub (`check-dco.sh`); review and merge it like any other. Done for `orvanohq`.
16. **The docs site** (spec 0103). The Cloudflare Worker `orvano-website` serves `orvano.dev` from uploaded files, with its domains and the `www` redirect set up by hand once. The workflow `Website` publishes to it after every merge to `main` whose CI passed. It never touches a domain, a DNS record or a rule. It needs a token once, in this order:

    1. In this repository's settings, under Environments, create `website`. Under deployment branches and tags choose *Selected branches and tags* and add one **branch** rule, `main`. Add no reviewer. Do this before the secrets, for the reason in step 14. Done for `orvanohq` on 2026-12-30.
    2. In the Cloudflare dashboard, open *Manage account*, *Account API tokens*, *Create token*. Name it `orvano website`. Add one policy: scope *Specified Workers*, only `orvano-website`, with the one permission *Individual Workers*: *Editor*. Set it to expire after one year. Review it, create it and copy the token, which is shown once.
    3. In the environment `website`, add the secret `CLOUDFLARE_API_TOKEN` with that token, and the secret `CLOUDFLARE_ACCOUNT_ID` with the *Account ID* from the *Workers & Pages* page. Use two tokens, never one for both: a leaked site token then cannot move the install link. Done for `orvanohq` on 2026-12-31.
    - *Check*: `release-ready.sh all` no longer has a `later:` line about `website`. Then, when `main`'s latest CI run is green, run the workflow `Website` by hand on `main` (Actions, `Website`, *Run workflow*): `Publish what changed` says what it published, and `Check the live site` is green. (While that CI run is still going, the run is green too but publishes nothing: the site was published by hand, so only `main`'s newest commit may replace it.)
    - *If it is red with "Cloudflare refused the token while it should register the site's files"*: Cloudflare's [permissions page](https://developers.cloudflare.com/workers/authorization/workers/) says *Editor* of one Worker is enough to deploy it, but its API reference does not list that role for this one call, and nobody has tried it here yet. Nothing was changed. Publish by hand for now, or give the token the scope *Workers product* with *Editor* instead. That one can change every Worker of the account, so choose it only if there is no other Worker you care about, and correct the row in the threat model (B17).

    With no secret a run stays green, says *Not set up* and changes nothing. With only one of the two, or a token Cloudflare refuses, it is red and names the step.

    By hand, when there is no token or Cloudflare changed its API: build the site from `main` (`pnpm --filter @orvano/website build`) and upload the folder `website/dist` in Cloudflare: *Workers & Pages*, `orvano-website`, *New deployment*. `website/public/_headers` holds the site's security headers and goes along in the upload. `.github/scripts/website-deploy.py check website/dist` checks the live site against your build; it needs no token. A site uploaded this way has no charset on its text files, so the check names those until the workflow publishes again.

    To take a bad page back, revert it on `main`. A rollback in the Cloudflare dashboard works at once, but only until the next merge publishes `main` again.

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

Do this once, for the first release after spec 0077 merged, after steps 9 to 11 of the one time setup. Steps 1 to 5 are done; step 6 waits for the first release.

Publish a version made only for this, `0.0.0-bootstrap.1`, never the one you are about to tag. A version you publish by hand has no provenance, so `Fresh server check` would fail for it, and nobody could verify it.

1. In Actions, run the `Release` workflow by hand on `main` with the version `0.0.0-bootstrap.1`. This is a dry run: it publishes nothing.
2. Download its artifact `release-0.0.0-bootstrap.1`. Its `npm/` folder holds the seven CLI tarballs. Log in with `npm login`, then publish the six platform packages first and `@orvano/cli` last, so the launcher never points at a missing package:

   ```bash
   cd npm && for f in orvano-cli-linux-*.tgz orvano-cli-darwin-*.tgz orvano-cli-win32-*.tgz; do npm publish "$f" --tag latest --access public --provenance=false; done && npm publish orvano-cli-0.0.0-bootstrap.1.tgz --tag latest --access public --provenance=false
   ```

   As in the first release bootstrap, this one hand publish turns provenance off. npm 11 refuses a prerelease without an explicit `--tag`; the first real release moves `latest` to itself.
3. Give the `orvano:developers` team read and write on each of the seven packages, as for `orvano`:

   ```bash
   for p in cli cli-linux-x64 cli-linux-arm64 cli-darwin-arm64 cli-darwin-x64 cli-win32-x64 cli-win32-arm64; do npm access grant read-write orvano:developers "@orvano/$p"; done
   ```

4. Do step 8 of the one time setup (the trusted publishers). One command sets all seven; npm asks you to confirm in the browser:

   ```bash
   for p in cli cli-linux-x64 cli-linux-arm64 cli-darwin-arm64 cli-darwin-x64 cli-win32-x64 cli-win32-arm64; do npm trust github "@orvano/$p" --repository orvanohq/orvano --file release.yml --environment release --allow-publish --yes; done
   ```

5. Check it: `.github/scripts/release-ready.sh all` no longer names an npm package. Then cut the release as always; the workflow publishes the seven packages with provenance, writes the formula and the Scoop manifest, and opens the winget pull request.
6. After that release, mark the bootstrap version as not for use: `npm deprecate "@orvano/cli@0.0.0-bootstrap.1" "Only made the package. Install a newer version."`, and the same for the six platform packages.

## Cut a release

1. Pick the version: `0.3.0-alpha.N` or `0.3.0-beta.N`; the tag adds a `v`. The tag must be on `main`, and `main`'s CI must have passed on that exact commit. Use `main`'s tip after its CI is green: CI cancels a run when a newer push arrives, so an older commit may never have a green run, and `Check the tag` refuses it.
2. Run the skills eval on that commit (one time setup step 13): in Actions, run `Skills eval` on `main` with `only` left empty, and wait for it (up to about six hours; most runs take far less). Its job summary has one row per skill, plus the agent build gate's row (`reference-app`): Claude Code builds the whole board app from a prompt that names no skill, three times, and must pass at least two (`2 of 3 runs passed (2 needed)`); a run that read the checkout or the web fails with `isolation_breach`. If a skill fails, read its section and its transcript in the artifact `skills-eval-results-<attempt>`, fix the skill (or the product) in a pull request, and run the eval again on the new `main` tip. A rerun of the same run counts too: the gate reads the newest completed run on the commit. A run with `only` set never passes the gate.
3. Run `.github/scripts/release-ready.sh all`. `Check the tag` runs its first two parts again and refuses the tag when a package or a setting is missing, before anything is published. Optionally, run a dry run too: the `Release` workflow by hand with that version. Its artifact `release-<version>` holds exactly what would ship.

   Then sync the winget fork: `gh repo sync Atteprojects/winget-pkgs`, or *Sync fork* on its GitHub page. The winget pull request starts from Microsoft's newest commit, and GitHub refuses a branch that brings workflow files the fork does not have yet, because the winget token may not change workflows.

4. Tag and push:

   ```bash
   git fetch origin && git tag -a v0.3.0-alpha.2 origin/main -m "v0.3.0-alpha.2" && git push origin v0.3.0-alpha.2
   ```

5. The run checks the skills eval passed on the tag's commit, builds the images as a `sha-<commit>` candidate, smoke tests them on both processors, builds the CLI and packages, then waits at `Publish`. Read the run, then approve it in the `release` environment.
6. `Publish` first checks the release App, the CLI channel setup (the tap and bucket repos, the winget fork), the templates repo and the skills repo, then promotes the tested images by digest and checks their SBOM and provenance survived, signs each promoted digest with cosign and verifies the signature (asking again for up to a minute when the registry is slow to serve it), publishes npm (with provenance), pub.dev and NuGet, attests the release files and checks the attestation bundle, creates the GitHub Release with generated notes and its ten assets, writes the formula and the Scoop manifest, tags the skills in `orvanohq/skills`, opens the winget pull request, and mirrors the templates to `orvanohq/templates`. `Fresh server check` then downloads the bundle and `install.sh`, checks both against `SHA256SUMS`, runs the bundle with no login, and runs the CLI from npm and Homebrew. It also checks the release the way the docs page does, with no login to GHCR: `cosign verify` of all six images with the exact workflow and tag identity, each image's SBOM and provenance for both processors, `gh attestation verify` of the deploy bundle, `install.sh`, `SHA256SUMS` and the linux-x64 CLI archive (from GitHub's attestation store and from the bundle asset), the provenance of all eight npm packages, and `npm audit signatures`.
   - The winget pull request waits for Microsoft's review. Watch it on `microsoft/winget-pkgs` and answer what its bots or reviewers ask.

7. Read `Gate app` (spec 0102). It starts after `Publish`: it installs the release on a runner the way a user does, then runs the whole gate against it, with the todo app from npm, an agent's change over MCP and a Flutter app from pub.dev. Its report is the artifact `alpha-gate-<version>`. If it is red, the release is out and cannot be taken back: `Install link` leaves `get.orvano.dev` where it is, do not move it by hand and do not switch the texts, and fix forward (*After a bad release*). It runs on `http://localhost`, so for the first release of a kind also do the live run on a fresh server with a domain (`tools/alpha-gate/README.md`, spec 0040). Add what either finds to [Known gaps](website/src/content/docs/docs/start/known-gaps.mdx).

8. Read `Install link` (spec 0103). When `Publish`, `Fresh server check` and `Gate app` are all green, it points `get.orvano.dev` at this release's `install.sh` and checks what the address serves. It never goes back to a lower version, and a version that does not move the CLI channels (the table below) does not move the link either. If it says *Not set up*, do it by hand (one time setup, step 14). To look yourself: `curl -fsSL https://get.orvano.dev | grep '^ORVANO_INSTALL_VERSION='` prints this version.
9. From the first beta on, switch the texts to this version (*The first public beta*, step 9). Merging that pull request publishes the docs site (step 10).

Push one tag at a time, and wait for its run to finish. GitHub keeps only one waiting run per concurrency group, so a third tag pushed while one runs and one waits replaces the waiting one.

### Which tags a version gets

| Version | Image tags | npm dist tag | GitHub latest | CLI channels |
|---|---|---|---|---|
| Prerelease (`0.3.0-alpha.1`), no stable yet, the highest tag | `0.3.0-alpha.1` | `next` | no | move; `@orvano/cli` on `latest` |
| Prerelease after a stable, or not the highest tag | `0.3.0-alpha.1` | `next` | no | stay; `@orvano/cli` on `next` |
| Stable and the highest stable (`0.3.0`) | `0.3.0`, `0.3`, `0`, `latest` | `latest` | yes | move; `@orvano/cli` on `latest` |
| Stable but older than the highest (`0.2.5` after `0.3.0`) | `0.2.5` | `backport` | no | stay; `@orvano/cli` on `backport` |

"CLI channels" are Homebrew, Scoop and winget, and the dist tag of the seven CLI npm packages. Until the first stable release, every CLI channel follows the newest prerelease.

## The first public beta

Everything the repo needs is in place (spec [0102](docs/specs/0102-public-beta/index.md)). These steps are yours, in this order. Each says how you know it worked.

The recommended version is **`v0.3.0-beta.1`**, after one rehearsal as **`v0.3.0-alpha.4`**. The rehearsal is worth its time: the signing, the CLI channels, C#, the install script and the gate have never run on a real tag, and a version number cannot be used twice. From the first beta tag on every shipped migration is frozen, so a schema mistake the rehearsal finds is still cheap to fix.

1. **Finish the one time setup.** Done on 2026-12-27, except `get.orvano.dev` (step 4 below). The model key, the NuGet policy, the npm trusted publishers and the winget token are first used by steps 2 and 3 below, so a mistake in one of them shows there.
   - *Check*: `.github/scripts/release-ready.sh all` says `ready`. Its lines that start with `later:` belong to steps 3 and 4.
2. **Run `Skills eval`** on `main`'s tip and wait for it (*Cut a release*, step 2). Merge nothing until the tag is pushed, since the tag must be on that commit.
   - *Check*: the run is green and its summary has a row for every skill and the build gate.
3. **Rehearse with `v0.3.0-alpha.4`** (*Cut a release*, steps 3 to 7). While the run waits at `Publish`, set the new image packages public: `orvano-caddy`, `orvano-runtime-node22`, `orvano-runtime-dart3` and `orvano-runtime-dotnet10`, each linked to this repository with write access.
   - *Check*: `Publish`, `Fresh server check` and `Gate app` are green, and `release-ready.sh all` has no line about an image. Done on 2026-12-28. The four packages were public already; winget refused the package, because its page on `orvano.dev` did not exist (step 4).
4. **Publish the docs site**, before the beta tag. The CLI's packages link to `https://orvano.dev/docs/cli/quickstart/`, and winget refuses a package whose page does not answer. No workflow published the site then, so it was done by hand, in this order (since spec 0103 steps 7 and 10 below happen by themselves):
   1. Point `get.orvano.dev` at `v0.3.0-alpha.4`'s `install.sh` (one time setup, step 14). The landing page's install command uses it.
   2. Build the site from `main` (`pnpm --filter @orvano/website build`) and upload the folder `website/dist` in Cloudflare: *Workers & Pages*, `orvano-website`, *New deployment*. `website/public/_headers` holds the site's security headers and goes along in the upload.
   3. Have winget check its pull request again. Only a winget moderator can rerun the checks (`@wingetbot run`), so say in a comment that the page answers now and wait. Done on 2026-12-28: Microsoft reran them by itself after the comment that accepted its license agreement.
   - *Check*: `curl -fsSL https://get.orvano.dev | grep '^ORVANO_INSTALL_VERSION='` prints `0.3.0-alpha.4`, `https://orvano.dev/docs/cli/quickstart/` opens, a page that does not exist answers 404 with the site's own page, `curl -sI https://orvano.dev/` shows the security headers, and the winget pull request loses its `URL-Validation-Error` label.
5. **Do the live run, then install it like a user**, one after the other on one fresh server with a domain. The gate claims the server itself, so it cannot run on one the install script set up.
   - First the gate, as [its README](tools/alpha-gate/README.md) says, with `server-up.sh`. Copy the report, then run `bash server-up.sh --reset`.
   - Then the release's own install script, on the same server: `curl -fsSL https://github.com/orvanohq/orvano/releases/download/v0.3.0-alpha.4/install.sh | sudo sh`. Try `sudo orvano server status` and `sudo orvano server backup`, and open the Flutter sample (`examples/flutter`) against it on a real phone; no machine does that for you. Keep this server for step 6.
   - *Check*: the report says passed, and `server status` says every service is healthy. Commit it as the README says; that closes feature 41. Done on 2026-12-28: the live run, the install, a backup and the Flutter sample on an iPhone all passed ([report](docs/reviews/2026-12-28-gate-private-alpha-live.md)).
   - Something is wrong: fix it on `main` and rehearse again with the next alpha.
6. **Tag `v0.3.0-beta.1`** the same way, with a new `Skills eval` run on the commit you tag. Once it is out, upgrade the server of step 5, the CLI first: `curl -fsSL https://github.com/orvanohq/orvano/releases/download/v0.3.0-beta.1/install.sh | sudo sh -s -- --no-init`, then `sudo orvano server upgrade`. It works if no baseline changed since the alpha; if one did, it refuses and changes nothing.
   - *Check*: the three jobs are green, the release page shows the notes' opening and ten assets, and `sudo orvano server status` says `0.3.0-beta.1`. Done on 2026-12-30, and the server of step 5 upgraded with its data intact. The run needed three reruns: a macOS runner that never came, a signature GHCR served a few seconds late, and a winget fork behind Microsoft's (*Cut a release*, step 3).
7. **Point `get.orvano.dev`** at the release's `install.sh`. For a later beta the job `Install link` does this; by hand it is one time setup, step 14.
   - *Check*: `curl -fsSL https://get.orvano.dev | grep '^ORVANO_INSTALL_VERSION='` prints `0.3.0-beta.1`. Done on 2026-12-30, by hand.
8. **Move npm's `latest`** for the SDK, which still names an old alpha, so that a plain `npm install orvano` is not a trap: `npm dist-tag add orvano@0.3.0-beta.1 latest`. Do it again after each beta. pub.dev has no such tag, so its pages keep telling people to name the version.
   - *Check*: `npm view orvano dist-tags`. Done on 2026-12-30.
9. **Switch the texts.** On a branch, run `.github/scripts/beta-texts.py 0.3.0-beta.1`. It refuses unless the release is out and `get.orvano.dev` serves it. It changes the landing page, the install page, the README, `CONTRIBUTING.md`, `SECURITY.md`, the SDK pages and the skills together. Read `git diff`, open a pull request and merge it.
   - *Check*: CI is green; `beta-texts.py --check` says every text names `0.3.0-beta.1`. Done on 2026-12-30 ([pull request 160](https://github.com/orvanohq/orvano/pull/160)).
10. **Publish the docs site again**, now that its texts say beta. For a later beta the workflow `Website` does this when step 9 is merged: wait until its run is green. By hand it is one time setup, step 16. Until then `orvano.dev` still says alpha, so do not announce before this is done.
   - *Check*: the landing page says *Public beta*, and `https://orvano.dev/docs/start/feedback/` opens. Done on 2026-12-30, by hand.
11. **Try it as a stranger**: a new server, only the landing page's command, then `/docs/start/first-app/`. Then say it is out.
    - *Check*: [the issue chooser](https://github.com/orvanohq/orvano/issues/new/choose) shows two forms and two links and no blank issue.

**A later beta** needs steps 2, 6, 8 and 9, a look at 7 and 10 (they happen by themselves), and an entry in [Breaking changes](website/src/content/docs/docs/operate/compatibility.mdx#breaking-changes) for everything it breaks, written in the pull request that breaks it. Put the same list at the top of the release notes.

**The first stable release** needs texts of its own: `beta-texts.py` refuses it on purpose.

**A bad beta**: see *After a bad release*. In short: fix forward, point `get.orvano.dev` back, say it at the top of the notes, and never edit a migration that shipped.

## Rerun a release

Every publish step is safe to repeat: an image tag that already has the tested digest, an npm, pub.dev or NuGet version that already exists, and an existing GitHub Release are skipped or updated in place. Signing skips an image whose signature for this tag already verifies, and a rerun makes a fresh attestation and replaces the bundle asset. So when a step fails (a registry hiccup or a pub.dev delay), rerun the failed jobs from the Actions page. Rerunning `Publish` asks for approval in the `release` environment again. If an existing image tag points at a different digest, `Publish` stops rather than overwrite it.

The CLI steps are safe to repeat too: a CLI npm version that exists is skipped, a formula or Scoop manifest that already matches is left alone (and one with a higher version is never moved back), and the winget step skips when its version or its open pull request exists. `Install link` changes nothing when the link already names this version or a higher one, and only checks it. A skipped npm version keeps the dist tags it had; move one by hand with `npm dist-tag add @orvano/cli@<version> latest` (and the same for each platform package) if you need to. If one of the tap, bucket and winget steps fails, the others still run; rerun the failed job to finish it. A winget step that could not create its branch (`HTTP 404`) needs the fork synced first (*Cut a release*, step 3). The skills step skips a `v<version>` tag that already holds the same files, and stops if it holds other files (a tag never moves).

## After a bad release

You cannot unpublish: npm, pub.dev, NuGet and the image tags keep that version for good. Instead:

1. Fix the problem on `main` and release the next version (`0.3.0-alpha.3`).
2. If the bad version could harm people, deprecate it with `npm deprecate orvano@<version> "<why>"` (and `@orvano/cli@<version>` the same way), retract it on pub.dev (the package's admin tab, within 7 days), deprecate it on nuget.org (the package's Manage page), and edit its GitHub Release notes to say what to use instead. The next release moves the formula, the Scoop manifest and `@orvano/cli`'s `latest` forward; close the winget pull request if it is still open.
3. Point `get.orvano.dev` at the last good release until the fix is out, by hand (one time setup, step 14), and check it as in *Cut a release*, step 8. **First** add the variable `INSTALL_LINK_SKIP` with the bad version (`0.3.0-beta.2`) to the environment `install-link` (Environments, not repository variables). A second bad version goes beside the first, with a space between them. Without it, rerunning any failed job of the bad release would move the link to it again. The next version moves the link as usual, so the variable may stay.
4. Tell people who run the bad version what to do, at the top of its release notes. Either way goes through the CLI, which takes a backup and checks the database; a version changed by hand in `.env` skips both, and an older image refuses the newer database:
   - to move to the fix, once it is out: update the CLI first, then `sudo orvano server upgrade`, which moves a server to the CLI's own version and does nothing with the old CLI ([Upgrade a server](website/src/content/docs/docs/operate/upgrades.mdx#upgrade-a-server)),
   - to go back to the version before: `sudo orvano server rollback`, with the data from before the upgrade ([Upgrades](website/src/content/docs/docs/operate/upgrades.mdx)).
5. Never repair a migration that shipped, even in a bad release. Somebody's server ran it. Add a new migration that puts things right; `release-freeze.sh` refuses the other way.

## Notes

- The repository never holds a released version number. `Directory.Build.props` says `0.3.0-dev`, the SDK manifests say `0.0.0` with `private: true` and `publish_to: none`, so a stray local `npm publish` or `dart pub publish` refuses. The workflow stamps the version into copies. The C# package takes the version at pack time (`-p:Version`), so a local `dotnet pack` makes `0.3.0-dev`, which nobody can push without the owner's API key.
- The CLI binaries carry no Apple or Windows code signature, so macOS and Windows may warn when you first run one from an archive. Their GitHub attestation proves where they came from, but the operating system does not read it. OS code signing needs paid certificates and stored secrets, so it waits for its own decision (spec 0096, follow up).
- A dry run (a manual run, or a pull request touching the release files) builds the six images with their SBOM and provenance, pushes them to a registry inside the runner, promotes, and signs and verifies them with a key pair made for that run, so the image half of `Publish` is proven before a tag. Keyless signing, GitHub's attestation store and npm provenance only run on a tag; make the first tag after spec 0096 an alpha, and read `Fresh server check`.
- The versions published by hand in the bootstraps (`--provenance=false`) have no npm provenance, and `Fresh server check` would fail its npm provenance step for such a version. So a new package is made with a version of its own (`0.0.0-bootstrap.1`), never with one you tag.
- Candidate `sha-<commit>` image tags stay in GHCR until a cleanup is added; you may delete old ones by hand.
- The npm organization is `orvano` (scope `@orvano`), not `orvanohq`, which is the GitHub organization. It also holds `@orvano/js` and `@orvano/nextjs` at 0.2.0, which the unscoped `orvano` package replaces; you may deprecate them with a pointer to `orvano`.
