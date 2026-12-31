# 0103. Cloudflare deploys: GitHub Actions publishes the docs site and moves the install link

**Date**: 2026-12-30
**Status**: Accepted

## Summary

Two steps were done by hand in the Cloudflare dashboard: uploading the docs site, and pointing `get.orvano.dev` at a new release's install script. GitHub Actions now does both. The site goes out after a merge to `main` whose CI passed, and the link moves after a release passed its own checks. Each job has its own Cloudflare token that can do only that one thing, and the job that holds a token installs no package. Until the maintainer creates the tokens, both jobs say so and change nothing.

## Requirements

**User stories**:
- As the maintainer, I want a merged docs change to reach `orvano.dev` without me, so that the site never lags behind `main`.
- As someone who installs Orvano, I want `get.orvano.dev` to serve only a release that passed its checks, so that the one line install works.
- As the maintainer, I want a leaked token to be able to do as little as possible, so that a mistake stays small.

**Acceptance criteria** (each is checked on its own):

*Website*
- **AC-1**: The workflow `Website` (`.github/workflows/website.yml`) starts when a `CI` run for a push to `main` completed with success, or by hand on `main`. It publishes the newest commit of `main` that has a successful CI push run, whichever run started it. A red, cancelled or pull request run of CI, a fork's branch named `main`, and a manual run on another branch publish nothing.
- **AC-2**: An older commit never replaces a newer one. The deployed commit is recorded with the deployment at Cloudflare. A commit that is an ancestor of the recorded one is skipped with a notice. When the active deployment has no record (somebody published by hand), or names a commit `main` does not have, only the tip of `main` may replace it.
- **AC-3**: A build equal to the published one is not deployed. The comparison covers every file's path, content type and bytes, the header rules and the routing settings.
- **AC-4**: A deploy sends the files, `_headers`, HTML handling `auto-trailing-slash` and not found handling `404-page` to the Worker `orvano-website`, and nothing else. It never sends a domain, a route or a DNS record, and its token could not change one.
- **AC-5** (changed on 2026-12-31, after the first deploy): Text files carry a charset: `.md` answers `text/markdown; charset=utf-8` and `.txt` answers `text/plain; charset=utf-8`, set by two rules in `_headers`. `.html` and `.css` may answer their bare type, because a page names its charset itself and a style sheet has the one of its page. A page that has other letters than ASCII and does not name UTF-8 in its first 1024 bytes stops the deploy. This closes the owed item of specs 0085 and 0099 once the live site shows it.
- **AC-6**: After a deploy, and also when the same build was already there (`deployed` or `unchanged`, never `older` or `not_set_up`), a step with no token compares the live site with the build: every file's status, bytes and content type; the headers of `_headers`' `/*` rule on every answer; a missing page answers 404 with the site's own page; a page without its last slash redirects to it; `https://www.orvano.dev/` answers 301 to `https://orvano.dev/`. It asks again for what does not match yet for up to three minutes, then fails and names what is wrong.

*Install link*
- **AC-7**: The job `Install link` of `release.yml` runs only on a tag, only when `Publish`, `Fresh server check` and `Gate app` all passed, and only for a version that moves the CLI channels (spec 0077: the highest prerelease until the first stable release, then the highest stable one). A dry run never runs it.
- **AC-8**: Before it changes anything it downloads the release's `install.sh` and `SHA256SUMS` and checks the checksum and the version stamp.
- **AC-9**: It changes only the target of the one redirect rule for `get.orvano.dev`. It stops with nothing changed when there is not exactly one such rule, or when the rule points at something else than a release's `install.sh`. It also stops when that rule is switched off. Afterwards it compares the whole ruleset with the one before, without the `version` and `last_updated` that Cloudflare raises itself, and fails when anything else differs.
- **AC-10**: It never moves the link to a lower version. A rerun for the version the link already names changes nothing and still checks it. A version the maintainer names in the variable `INSTALL_LINK_SKIP` of the environment `install-link` (one or more, with spaces or commas between them) is never moved to, so a rerun cannot undo a link that was pointed back by hand.
- **AC-11**: Then a step with no token checks that `https://get.orvano.dev` serves `ORVANO_INSTALL_VERSION="<version>"` with the checksum from the release's `SHA256SUMS`, asking again for up to three minutes.

*Tokens*
- **AC-12**: Two tokens in two GitHub environments. `website` (only the branch `main`): an account token for the Worker `orvano-website` alone with *Individual Workers: Editor*. `install-link` (only tags `v*`): an account token for the domain `orvano.dev` alone with *Dynamic URL Redirects: Edit* (group *Rules & Configuration*; Cloudflare's docs also call it *Single Redirect*). The account ID and the zone ID are environment secrets too, so they are masked in the public logs.
- **AC-13**: Only one step per workflow reads the secrets. Its job installs and builds nothing, runs only scripts of this repository with the runner's Python, and gets the build as an artifact. No pull request, fork or dry run reaches it. A token goes only to `https://api.cloudflare.com`, never through a redirect, and never into a log or an error text.
- **AC-14**: With neither of its two secrets set, each job ends green with a warning that names the step of `RELEASING.md` and changes nothing. With only one of them set, or a token Cloudflare refuses, it fails and says which.

*Docs and checks*
- **AC-15**: `RELEASING.md` has the exact one time setup for both tokens, environments and secrets, says what is automatic now, and keeps the way by hand as the fallback. `release-ready.sh all` says `later:` when an environment or secret is missing, and refuses when an environment that exists allows anything else than exactly the branch `main` (`website`) or exactly the tags `v*` (`install-link`).
- **AC-16**: `.github/scripts/cloudflare-test.sh` runs the scripts against a local server that plays Cloudflare, GitHub and the live site, and runs in the CI job `Release scripts and workflow lint`. It covers the version order, the missing token, the dry run, the live checks, and which step may read a secret.
- **AC-17**: Boundary B17 of the threat model names the two tokens, what each could do in the wrong hands, and the test that proves each control.

## Decision

**Chosen option**: Option 1: small scripts of our own against Cloudflare's API, in two jobs with two tokens.

**Implementation skills**: none.

## Feature design

### The files

| File | Does |
|---|---|
| `.github/workflows/website.yml` | Jobs `build` (no secret) and `deploy` (environment `website`) |
| `.github/workflows/release.yml`, job `install-link` | Moves and checks the link (environment `install-link`) |
| `.github/scripts/website-source.sh` | Prints the commit to publish |
| `.github/scripts/website-deploy.py` | `deploy <folder> --commit <sha>` and `check <folder>` |
| `.github/scripts/install-link.py` | `move <version>` and `check <version>` |
| `.github/scripts/cloudflare_api.py` | What both share: the API call, the setup check, the outputs |
| `.github/scripts/cloudflare-test.sh`, `cloudflare-fake.py` | The tests and the server they run against |

The scripts are Python with the standard library only, like `beta-texts.py`. So the job with the token needs no Node, no pnpm and no Wrangler.

### Website: what is published, and when

`workflow_run` on `CI`, type `completed`, branch `main`. Both jobs run only for a manual run on `main`, or when the CI run was a `push`, of this repository, on `main`, with success. The concurrency group is `website` for those and unique for every other run, so a run that will do nothing cannot push a waiting one out of the queue. Nothing is cancelled half way.

The concurrency group is on the whole workflow, so the two jobs of two runs never mix. The workflow may only read (`contents: read`), and `build` may also read runs (`actions: read`).

1. `build` checks out `main` with its history. `website-source.sh` asks GitHub for the last 100 successful push runs of `ci.yml` on `main`, adds the commit of the CI run that started it (GitHub's list can be a moment behind), and prints the newest of these commits that is on `main`. Because every run picks the newest one, it does not matter which waiting run GitHub drops. No such commit fails the run.
2. It checks out that commit, installs with the frozen lockfile, builds with `pnpm --filter @orvano/website build` and uploads `website/dist` as the artifact `website`. The commit is the job's output. It uses no dependency cache.
3. `deploy` checks out that same commit with `main`'s history, so the scripts that get the token passed CI too. It downloads the artifact outside the checkout and runs `website-deploy.py deploy`. Its output `state` decides whether `check` runs.

`deploy` asks Cloudflare for the active deployment, reads the message of its version and decides:

| Active version | This commit | Result |
|---|---|---|
| has the same digest | any | `unchanged`, nothing sent |
| records a commit that comes after this one | older | `older`, nothing sent |
| records this commit or one before it | same or newer | deploy |
| no record, or a commit `main` does not have, or traffic split over versions | the tip of `main` | deploy |
| the same | not the tip | `older`, nothing sent |

The digest row is read only when the record is readable. The first row wins over the second, since nothing would change.

A deploy is three calls, as Cloudflare documents for direct uploads (paths under `/accounts/<account>`):

| Call | Sends | Answers |
|---|---|---|
| `POST /workers/scripts/orvano-website/assets-upload-session` | `{"manifest": {"/index.html": {"hash", "size"}, ...}}` | `jwt` and `buckets`, the hashes it does not have, in groups. No groups means this `jwt` is already the finished one |
| `POST /workers/assets/upload?base64=true`, once per group, with that `jwt` and not the token | a form with one part per file: named by its hash, its content type, its bytes in base64 | the finished `jwt` with the last group |
| `PATCH /workers/workers/orvano-website/versions/latest?deploy=true` (`application/merge-patch+json`) | `annotations` (`workers/message`, `workers/tag`), `assets` (the finished `jwt`, the routing settings), `modules` (only `_headers`, `text/plain`, base64) | the new version |

`PATCH` keeps every setting that is not named, which is why it is used instead of the older upload call (that one replaces the settings, and Cloudflare has deprecated it). It starts from the newest version, which is not the active one after a rollback in the dashboard, and Cloudflare offers no other start. That is safe here: the Worker has no code and no binding, and the call replaces everything the site is made of. The record is read through `GET /workers/scripts/orvano-website/deployments` (the first one is active) and `GET /workers/workers/orvano-website/versions/<id>`. After a deploy the same two calls must answer the new message at 100%.

- A file's hash is the first 32 hex characters of the SHA-256 of its content type, a zero byte and its bytes. The type is part of it because Cloudflare keeps a file it already has together with its old type.
- The digest is the SHA-256 of the JSON list `[[path, hash] sorted by path, the text of _headers, the routing settings]`.
- Content types come from a table in the script. An unknown extension is `application/octet-stream`, as it is served today.
- Cloudflare serves the type a file was uploaded with, but drops its charset. Its team calls that right (`workers-sdk` issue 9599). Rules in `_headers` replace what it sends, so `/*.md` and `/*.txt` set the whole type there. Only one rule may set the type of an address: when two match, Cloudflare joins both values with a comma.
- A rule goes by the address and not by the file, so a missing address that ends in `.md` or `.txt` answers 404 with the site's page under that text type, and a browser shows its source. Every other missing address keeps `text/html`. One rule per file would avoid it, but Cloudflare takes 100 rules and the site has 158 such files.
- The message is `orvano-website commit=<40 hex> digest=<64 hex>`, 134 of the 1000 bytes Cloudflare allows.
- A symlink, a hidden file, a file over 25 MiB or a folder with no `index.html`, `404.html` or `_headers` stops it before the first call.

`check` asks for these addresses, with a user agent of its own, no compression, and no redirect followed:

| Address | Must answer |
|---|---|
| `/docs/x/` for `docs/x/index.html`, `/x` for `x.html`, the path itself for every other file (percent encoded) | 200, the file's bytes and type (with its charset for `.md` and `.txt`), the headers of `/*` |
| `/no-such-page-<random>/` | 404, `404.html`, the headers of `/*` |
| the first folder with a page, without its last slash | 307 to it with the slash |
| `https://www.orvano.dev/` | 301 to `https://orvano.dev/` |

`_headers` is never served, so it is not asked for.

### Install link

The job checks out the tag, only for the scripts. `install-link.py move <version>`:

1. checks the release's files (AC-8),
2. reads the redirect rules of the zone (`GET .../rulesets/phases/http_request_dynamic_redirect/entrypoint`),
3. finds the one rule whose `expression` has the whole name `get.orvano.dev` in it, switched on, and in its target (a fixed address, or the expression the dashboard writes for a wildcard rule) the one address `https://github.com/orvanohq/orvano/releases/download/v<version>/install.sh`,
4. compares the versions with `release-version.sh compare`: a higher one there gives `newer`, the same one `current`, and nothing is sent,
5. otherwise sends that rule back with only the version in its address changed (`PATCH .../rulesets/<id>/rules/<id>`, which needs all fields of the rule but `id`, `version` and `last_updated`),
6. compares the ruleset before and after (AC-9).

`check` runs for `moved` and `current`, never for `newer`, `skipped` (`INSTALL_LINK_SKIP`) or `not_set_up`. The link always names one exact version, also after the first stable release: GitHub's `releases/latest` address changes the moment `Publish` ends, before the checks have run. This replaces that sentence of spec 0089.

**Value sourcing**:

| Action | Value | Source |
|---|---|---|
| Publish the site | the commit | GitHub's list of successful CI push runs on `main`, and `git rev-list origin/main` |
| Publish the site | the published commit and digest | the message of the active version at Cloudflare |
| Publish the site | the Worker's name, HTML and not found handling | constants in `website-deploy.py` |
| Publish the site | the headers | `website/dist/_headers`, from `website/public/_headers` |
| Check the site | the wanted bytes, types and headers | the build artifact, the same table, the same `_headers` |
| Move the link | the version | the tag, through `prepare` |
| Move the link | whether this version moves it | `prepare`'s `cli_channels` |
| Move the link | the version there now | the rule's own target |
| Move the link | the versions never to move to | the environment variable `INSTALL_LINK_SKIP` |
| Check the link | the checksum | the release's `SHA256SUMS` on GitHub |
| Both | token and ID | the environment's secrets `CLOUDFLARE_API_TOKEN` with `CLOUDFLARE_ACCOUNT_ID` or `CLOUDFLARE_ZONE_ID` |

**Key invariants**:
- What is on `orvano.dev` comes from a commit of `main` that passed CI.
- The published commit only moves forward, unless a person rolls it back in Cloudflare.
- `get.orvano.dev` only moves forward by itself, only to a release that passed all three checks, and never to one the maintainer withdrew.
- No job that has a Cloudflare token runs code from a package.

**Security model**:
- Two tokens and not one, because the jobs run from different refs (`main` and a tag) and a leak of one must not open the other.
- In the wrong hands, the website token can change or roll back the content of `orvano.dev`, and nothing else: it cannot delete the Worker, or touch a domain, route, DNS record or other Worker. The link token can change every single redirect of `orvano.dev`, so also `www`, and could send the install command to another script. That is the most dangerous secret here. It is reachable only from a `v*` tag, which only admins can create, and Cloudflare offers no narrower permission than the domain's redirects.
- Both tokens expire after one year, so a forgotten one ends by itself.
- `workflow_run` runs with `main`'s rights, so the workflow never checks out the commit or branch of the event, only a commit it found on `main` itself.
- The packages that build the site run in a job with no secret. They can still change what is published, exactly as they could when the site was built by hand.

**Configuration required** (GitHub environment secrets, made by the maintainer):
- `website`: `CLOUDFLARE_API_TOKEN`, `CLOUDFLARE_ACCOUNT_ID`
- `install-link`: `CLOUDFLARE_API_TOKEN`, `CLOUDFLARE_ZONE_ID`, and the variable `INSTALL_LINK_SKIP` only after a bad release
- GitHub makes an environment that a workflow names and that does not exist, open to every branch. So both are made, with their branch or tag rule, before the pull request is merged and before any secret goes in.

**Critical test scenarios**:
- A first deploy over a version made by hand, a second run with the same build, a change to one byte, one content type and `_headers`, verifies **AC-2** to **AC-5**.
- An older commit after a newer one, an unknown record from the tip and from behind the tip, verifies **AC-2**.
- The newest green commit is picked when the tip is red and when an old run is repeated, verifies **AC-1**.
- The live site serves an old page first and the new one later; a page, a header, a type, the 404 page or `www` that stays wrong fails and is named, verifies **AC-6**.
- The link moves up, stays for the same version, stays for a lower one (`beta.10` over `beta.9`), for both forms of the rule, verifies **AC-9**, **AC-10**.
- No rule, two rules, a switched off rule, an unknown target, a wrong checksum, a withdrawn version: nothing is sent, verifies **AC-8**, **AC-9**.
- No secrets, half of them, and a refused token, and the token in no output, verifies **AC-13**, **AC-14**.
- The workflows' conditions, needs, environments, permissions and secrets, read from the workflow files with `awk` as `release-test.sh` does, verifies **AC-1**, **AC-7**, **AC-13**.

## Build plan

Tracer Bullet: the site end to end first, then the link, then the words around them.

1. **The site goes out** (AC-1 to AC-6, AC-13, AC-14)
   1. `cloudflare_api.py`, `website-deploy.py deploy` and the server the tests use.
   2. `website-deploy.py check`, run once against the real site with a local build (it only reads).
   3. `website-source.sh` and `website.yml`.
2. **The link moves** (AC-7 to AC-11, AC-13, AC-14)
   1. `install-link.py`.
   2. The job in `release.yml`.
3. **Checks and words** (AC-12, AC-15 to AC-17)
   1. `cloudflare-test.sh` in CI; the secret checks of `release-test.sh`; `release-ready.sh` (the new environments, and its `later:` line for the link); the new scripts in the paths that start a release dry run; the header of `release.yml`.
   2. `RELEASING.md`, the threat model, specs 0085, 0089 and 0099, `AGENTS.md`, the scope.

## Consequences

**Positive**:
- The texts pull request after a release publishes itself when it is merged.
- The install link can no longer be forgotten, or moved to a release whose gate failed.

**Negative**:
- The scripts speak to Cloudflare's API directly, so a change of that API is ours to follow. The way by hand stays as the fallback.
- The tests run against a server that plays Cloudflare, so they know only what we know. The first real run (2026-12-31) published with the narrow token, which settles that *Editor* of the one Worker is enough for every call, also the one for which Cloudflare's API reference lists only wider roles. The same run showed that Cloudflare drops the charset, which the local server had kept. It drops it now too. The calls of the install link are still unproven until the next release.
- A newer commit with the same build does not renew the record (`unchanged` sends nothing). If that newest commit then loses its green CI run, for example while it is run again, a commit between the two could be published until the next run. Accepted: it is rare, that commit passed CI too, and the next run puts it right.
- A rollback in the Cloudflare dashboard lasts until the next run. To keep it, revert the change on `main` too.
- Docs on `main` go live before the release that carries what they describe, as they already do on GitHub.
- A missing address that ends in `.md` or `.txt` answers 404 with the wrong type for its page.

**Neutral**:
- No endpoint, contract, SDK, database or image changes.

## Follow-up

- [x] The maintainer: create both environments with their rules, and the website token with its two secrets (`RELEASING.md`, one time setup, steps 14 and 16). Done on 2026-12-31.
- [x] The maintainer: create the install link token and its two secrets (step 14), then merge. Done on 2026-12-31.
- [ ] The maintainer: look at the API tokens in the Cloudflare account. A deployment made with Wrangler about two months ago shows that an older token may still work. Delete it if nothing uses it.
- [ ] See the charset on the live site after the next `Website` run, then close the item in specs 0085 and 0099.
- [ ] Renew both tokens before they expire after one year.

## Rationale

See [rationale.md](rationale.md).
