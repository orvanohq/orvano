# 0087. GitHub deploys and preview URLs: rationale

The decision record behind [index.md](index.md). `/develop` builds from `index.md`; this file says why.

## Context

Feature 84 in `docs/scope/sites.md`: a linked repository deploys on push, and every branch and pull request deploy gets its own preview address, posted back to the pull request as a comment. Spec 0066 already gave the instance one GitHub App, a signed webhook that fans a push out to every `IGitHubPushTarget`, and a GitHub client whose tokens are narrowed per call; functions deploy from it. Spec 0076 gave sites immutable deployments with a preview address per deployment and a production pointer, spec 0082 added Next.js builds in the sandbox, and spec 0083 custom domains. What was missing: a way to tie a site to a repository, a stable address per branch and pull request (a deployment address changes every push), a way back to the pull request, and a cleanup so previews do not pile up.

Questions the engineer answered:

| Question | Answer |
|---|---|
| Preview address shape | Stable aliases: `<branch slug>--<site>` and `pr-<n>--<site>`, pointing at the newest ready deploy; the comment shows the alias and the deployment address |
| Which branches deploy | All: the production branch to production, every other branch to a preview; a per site `previews` setting (`all`, `pull_requests`, `none`) |
| Retention | Prune closed previews: aliases go when a pull request closes or a branch is deleted; preview deployments nothing names are deleted after 7 days |
| Fork pull requests | Never built |
| Static sites | Serve the folder as it is in the commit; a sandboxed static build is a follow up |
| Pull request comment | One sticky comment per pull request and site, edited in place |

Constraints: GitHub is reached only through the GitHub module and `GuardedConnector` (spec 0066); deployments are immutable and production is a pointer (spec 0076); code Orvano did not write runs only in the sandbox (spec 0053); every state change writes its event and audit row; the real GitHub App's settings are never changed by Orvano, and existing installations accept a new permission on GitHub themselves.

## Options considered

### Option A: a site link, a Sites deploy job and alias rows (chosen)

The Sites module stores one link per site, implements `IGitHubPushTarget`, and a job downloads the commit's archive, reads the linked folder through the same archive rules as an upload, and inserts an ordinary deployment. Aliases are rows that name a deployment, moved by the deploy and served by `find_route`. A comment job keeps one comment per pull request current.

- Pro: one deployment path; every cap, quota and sandbox rule of an upload applies unchanged.
- Pro: aliases are labels on the existing host branch and wildcard, so no Caddy or Compose change.
- Pro: mirrors spec 0066's function links, so the order and race rules are already proven.
- Con: one more permission on the App and maintainer steps for existing Apps.

### Option B: deploy from CI with the CLI, posting comments from a GitHub Action

Ship a GitHub Action that runs `orvano sites deploy` and comments with `GITHUB_TOKEN`.

- Pro: no new server code and no App permission.
- Con: every repository needs a workflow file and an Orvano key stored as a GitHub secret, which is exactly the secret handling the App was made to avoid (spec 0066).
- Con: no stable aliases without the server anyway.

### Option C: commit statuses or GitHub Deployments instead of a comment

Report each preview as a commit status or a GitHub Deployment with an environment URL.

- Pro: native GitHub UI, no comment noise.
- Con: needs `statuses: write` or `deployments: write`, and a status per commit does not give reviewers one stable place to look; the engineer chose the sticky comment. Kept as a follow up.

### Option D: one alias per deployment only (no branch or pull request aliases)

Post the deployment's own preview address on each push.

- Pro: nothing new to route.
- Con: the address changes on every push, so a reviewer's link goes stale; the engineer chose stable aliases.

## Rationale

Option A keeps a push and an upload on one deployment path, so the trust model of specs 0076 and 0082 carries over: no token reaches a build, no secret is used for a static site, and a Next.js preview runs exactly as a preview from the CLI does. Aliases cost one table and one more parameter on `find_route`, and they live under the wildcard every preview already uses, so self hosters change nothing. The App's new `pull_requests: write` permission is the smallest one that lets the App write an issue comment on a pull request; each call narrows its token to one repository and that permission, so a leaked token cannot read code or touch other repositories. Fork pull requests are never built because a fork's code would otherwise run with the project's secrets in a Next.js preview.

Order matters because GitHub delivers webhooks out of order and jobs retry. Deployments of one branch are made in push order (the `received_at` check, as spec 0066 does for functions), aliases only move forward, pull request events apply only in `updated_at` order, and a branch deletion spares a newer push of a recreated branch. The comment job renders from current state, never from its payload, so whichever job runs last writes the right text.

Retention widens spec 0076's "deployments are never deleted one by one" in one narrow place: a GitHub preview deployment that is final, older than the retention and named by no pointer, alias or domain. Uploads and production deployments are never touched, so the rollback promise of spec 0076 holds for everything a person deployed on purpose.

Static sites serve the folder as it is because a static build would be a second sandbox build path with its own output handoff; the engineer chose to ship deploys first and add the build later.

## References

None (references level: none). The design rests on specs 0066, 0076, 0082 and 0083 and on GitHub's documented webhook payloads and REST endpoints for issue comments, which the GitHub stub models.

## Cross check

A read only pass on another model (Sonnet) checked the draft against specs 0066, 0076, 0082, 0083 and the Sites code. Its findings, all applied:

- Alias labels: a cut could end in `-` and give `--`, breaking `SiteLabel.Parse`; the hash form for an empty slug started with `-`. The rule now trims after every cut and uses `b-<hex>` for an empty slug.
- Next.js image trim (`Builds:KeepImages`) would expire deployments aliases name; it now spares them. The alias step at `ready` rereads the link and compares a new `git_repository_id` on the deployment.
- Link edits left stale aliases (a new production branch, a narrowed `previews`); a set now deletes the ones it ends. Lost `closed` or branch deletion deliveries left aliases for ever; the prune now deletes aliases idle for 30 days.
- The comment job had no installation source that survives a rename; pull request aliases now store the newest event's installation and full name. The comment's states now cover a branch with no deployment, an older ready alias behind a building or failed head, and only `preview` deployments count.
- A pull request deploy on every `synchronize` duplicated the push's job; it now runs only on `opened` and `reopened` when nothing else would deploy the branch.
- A promoted preview could be pruned after the pointers moved on; deployments now carry `promoted_at`, and the prune spares any that was ever in production. Preview deploys stop at 90 % of the site's deployment cap so production keeps room.
- Smaller points stated in the spec: route cache forgets after commit, the TLS ask tests the alias form, redeliveries are ended by the order checks, a failed static row's `archive_format` and `total_bytes`, the comment lock held off the walled transaction, a crash between comment create and store may leave a second comment (accepted), and alias HTTPS needs preview certificates.
- The draft moved the GitHub tarball walk into `Orvano.Infrastructure`; the build keeps `SourcePackage` as it is and gives `SiteArchive` its own GitHub mode, which changes nothing for functions.
