# 0103. Cloudflare deploys: why

## Context

The site at `orvano.dev` is a Cloudflare Worker that only serves files. The maintainer built it, zipped it and uploaded it in the dashboard, and edited one redirect rule so that `get.orvano.dev` serves the newest release's install script. Specs 0085, 0089, 0099 and 0102 all left this open for the same reason: it needs a credential that only the maintainer may create.

By hand it goes wrong quietly. A merged docs change is not live until somebody remembers. The link could be moved before a release's gate has passed, or not at all, and `beta-texts.py` refuses to switch the texts until it has. The upload also gave the Markdown pages no charset.

What makes this more than a small job is the credential. The repository is public, the build runs several hundred packages, and the link decides which script people run as root on their servers.

## The interview, answered

The questions `/architect` asks, with the answer taken and why.

| Question | Answer | Why |
|---|---|---|
| A job in `ci.yml`, or a workflow of its own? | Its own, started by CI's end | A newer push cancels a running CI run on `main`, so a deploy inside it could be cut off half way. |
| Publish the commit that started the run? | No, the newest green commit of `main` | A repeated old run would otherwise publish an old site, or take the place of a newer waiting run. |
| Where is the published commit remembered? | In the version's message at Cloudflare | It travels with the deployment, also through a rollback in the dashboard, and is read with the same token. A file on the site can be a stale copy, and GitHub's own list does not know about dashboard deploys. |
| Skip by changed paths or by output? | By output | Pages read the contract, the design tokens and the samples, so a list of paths would go wrong. Two builds of one commit in the same folder give the same bytes (checked). |
| Does the live check read every file? | Yes | About 500 small files take 12 seconds, and a sample could miss the one page that is old. |
| Undo a deploy whose check fails? | No, the run turns red | The usual cause is a slow cache. A second automatic change would hide what happened. |
| One token or two? | Two | They are used from different refs and do different damage. |
| A reviewer on the environments? | No | The link follows a release the maintainer approved minutes before. The site follows a merge. |
| `cli_channels` or a new rule for the link? | `cli_channels` | It already means "this version is what a new user should get". |
| Account ID and zone ID: secrets or variables? | Secrets | Cloudflare does not treat them as secret, but as variables they would stand in public logs. |

## Options considered

### Option 1: Our own small scripts against Cloudflare's API

**Pros**:
- The job with the token runs no package at all.
- Full control over content types, the record and the comparison, and all of it can be tested on a local server.
- `PATCH` leaves settings alone that we do not name.

**Cons**:
- About 400 lines to keep, and Cloudflare recommends Wrangler for most users.

### Option 2: Wrangler, or Cloudflare's GitHub action

The official tool, pinned to a version.

**Pros**:
- Kept up to date by Cloudflare.

**Cons**:
- It installs 33 packages (225 MB) in the job that holds the token, which the task rules out.
- It uses the older upload call for this kind of Worker, turns `workers.dev` addresses on or off by its own defaults, and does nothing for the redirect rule.

### Option 3: Cloudflare builds the site from the repository

Workers Builds, connected in the dashboard.

**Pros**:
- No token in GitHub.

**Cons**:
- It builds every push at once and does not wait for CI, so a red `main` would go live.
- A Cloudflare App gets access to the repository, and the link still needs something else.

## Rationale

Option 1 wins because of one rule: a job that installs packages must not hold a credential for the public site. The API for both steps is documented and small, and the scripts can be run in full against a local stand in.

Cloudflare's permissions changed in 2026. A token can now be limited to one Worker with the role *Editor*, which can deploy it and cannot delete it, and changing a domain or route needs a second permission that this token does not have. So the wish that a deploy must not drop a domain is enforced by Cloudflare and not only by our code. The older permission *Workers Scripts: Edit* covers every Worker of the account.

For redirects there is no such narrow scope. The permission covers all single redirects of the domain. Cloudflare's token form calls it *Dynamic URL Redirects*, and its docs use that name and *Single Redirect* for the same thing. *Edit* alone also covers the read the script does first: for `GET /zones/{zone_id}/rulesets/phases/{phase_name}/entrypoint` Cloudflare asks for "at least one of" a list that has *Dynamic URL Redirects Write* and *Dynamic URL Redirects Read* as separate entries, and its API schema lists the same. (The docs say *Write* where the form says *Edit*.) The script therefore sends one rule and compares the rest afterwards, and the token sits behind the tag rule that already protects releases.

## The charset, after the first deploy

The first real run on 2026-12-31 published the site, and its live check was red: 303 of 494 answers had their type without the charset. Every file was the right one, and the security headers were right.

| Choice | Why, or why not |
|---|---|
| **Rules in `_headers` for `.md` and `.txt`, the bare type accepted for pages and style sheets** (chosen) | These two are what specs 0085 and 0099 ask for, and they have no other way to say their charset. All 138 pages have a `<meta charset>` in their first 1024 bytes, and a style sheet takes the encoding of the page that asks for it. |
| Rules for pages and style sheets too | Pages answer at addresses with no ending, so this takes more rules that must never overlap, and nobody gains anything. |
| Accept the bare type everywhere | A browser may then show a Markdown page's quotes and dashes as garbage, which is the item that was owed. |
| A rule per file | Over Cloudflare's limit of 100 rules. |
| A Worker script that sets the type | Code and its cost for every request, only for the type of a missing `.md` address. |

Cloudflare's own published parser and matcher, run over the built site, give all 158 text files their charset, leave every other type alone and report no rule as invalid.

## The cross check

Another model read the draft before anything was built and found twelve points. Eleven changed the spec: when the live check runs, which values of a ruleset Cloudflare raises itself, a switched off rule, the user agent, a rerun that undoes a link pointed back by hand (`INSTALL_LINK_SKIP`), how files map to addresses, GitHub's run list being a moment behind, how the digest is made, the exact calls and why a patch from the newest version is safe, the facts about the workflow, environments GitHub makes by itself, and the texts and tests that said no other job reads a secret. One was wrong: Cloudflare allows 1000 bytes for a version's message, not 100, so the record fits.

## What was checked

On 2026-12-30, from the outside and without any credential:

- The live site answers `text/markdown`, `text/plain`, `text/html` and `text/css` with no charset, and all four security headers, on the 404 page too.
- A page without its last slash answers 307. `www` answers 301. `get.orvano.dev` answers 302 to the release's `install.sh`.
- Two builds in the same folder are byte for byte equal. Builds in different folders are not (Astro puts a hash of the path into class names), so a local build cannot be compared with the site page by page, while two runs on GitHub's runners can.
- All files compared with the live site took 12 seconds with eight requests at a time.

## References

**Project sources**: specs 0029, 0077, 0085, 0089, 0096, 0097, 0099 and 0102; `RELEASING.md`; `website/public/_headers`.

**Practices**: least privilege per credential; no secret in a job that runs third party code; check from the outside after a change.

**Links** (read on 2026-12-30):
- Workers roles and permissions: https://developers.cloudflare.com/workers/authorization/workers/
- Account API tokens: https://developers.cloudflare.com/fundamentals/api/get-started/account-owned-tokens/
- Direct uploads: https://developers.cloudflare.com/workers/static-assets/direct-upload/
- Patch the latest Worker version: https://developers.cloudflare.com/api/workers/versions/latest/methods/edit/
- Headers for static assets: https://developers.cloudflare.com/workers/static-assets/headers/
- Redirect rules by API: https://developers.cloudflare.com/rules/url-forwarding/single-redirects/create-api/
- API token permissions (read on 2026-12-31): https://developers.cloudflare.com/fundamentals/api/reference/permissions/
- View a ruleset, with the permissions it takes (read on 2026-12-31): https://developers.cloudflare.com/ruleset-engine/rulesets-api/view/
- Update a rule, with the permissions it takes (read on 2026-12-31): https://developers.cloudflare.com/ruleset-engine/rulesets-api/update-rule/
- Cloudflare's API schema (read on 2026-12-31): https://github.com/cloudflare/api-schemas
- The dropped charset (read on 2026-12-31): https://github.com/cloudflare/workers-sdk/issues/9599
- How rules match and join, in Cloudflare's code (read on 2026-12-31): https://github.com/cloudflare/workers-sdk/tree/main/packages/workers-shared
- Update a rule: https://developers.cloudflare.com/ruleset-engine/rulesets-api/update-rule/
- GitHub, `workflow_run`: https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#workflow_run
