# Review, feat/github-deploys, 2026-12-14

**Reviewed by**: Sonnet 5.5 review subagent (author on a different model)
**Scope**: 83 files, branch vs main (merge base ed4f8108)
**Verdict**: Changes requested

## Summary
Spec 0087 adds GitHub deploys for sites: a link per site, a push deploy job, branch and pull request aliases served by `find_route`, one App comment per pull request, a daily preview prune, and the App permission change with a console notice. The design follows the spec closely. Lock order (file lock, project hold, site row, quota), the duplicate and supersede checks inside the insert transaction, the alias move rule, the fork refusal and the token narrowing all hold up on a read. I found no blocker. The headline issues are an out of order pull request event that can leave a closed pull request's alias open, and almost no tests for the ordering, tarball and webhook parsing logic that carries the security and concurrency weight.

## Major
### 🟠 A `closed` event that arrives before `opened` leaves a closed pull request's alias open, `server/src/Modules/Orvano.Modules.Sites/GitHub/SiteRefTarget.cs:162`
**Problem**: In `PullRequestJob.ApplyAsync`, a `closed` event with no alias returns `"closed"` and records nothing (`alias is null`, line 162). The `event_at` ordering rule (AC-9) only protects an alias that already exists. If the `opened` job fails and retries (jobs run up to 20 times, first retry 10 s) or two jobs run out of order, `closed` runs first, then the older `opened` creates an open alias with `event_at` = the older time. Nothing closes it afterwards.
**Why it matters**: The alias keeps serving the closed pull request's preview, and the comment says Ready, until the idle prune removes it 30 days later (`IdleAliasRetention`). It also breaks the ordering guarantee AC-9 states.
**Suggested fix**: When `closed` finds no alias, insert a closed tombstone row (closed_at set, `event_at` = the event's `updated_at`, no deployment), writing `site_alias.created`, so a later older `opened` ends `stale_event`. Add a test that runs `closed` then `opened`.

### 🟠 The order, tarball and webhook parsing logic has almost no direct tests, `server/tests/Orvano.IntegrationTests/SiteGitHubDeployTests.cs` (whole file), `server/src/Modules/Orvano.Modules.Sites/Deployments/SiteArchive.cs:101`, `server/src/Modules/Orvano.Modules.GitHub/Webhooks/RefParser.cs:69`
**Problem**: The tests cover the happy flows (push, preview alias, pull request, fork, deploy now, prune, leak scan). Not covered: `superseded` (a newer deployment of the branch, or the branch head moved), `duplicate_commit`, `stale_event`, a `closed` then `opened` order, the 90 percent preview cap and `limit_reached`, `source_unavailable` on the last attempt, any Next.js GitHub deploy (queued build, alias move on ready, promote on ready), the idle alias prune, a branch recreated after deletion keeping its alias, and the alias route for a closed alias answering 404. `SiteArchive.ReadGitHubAsync` has no unit test for the symlink and hard link refusal, the entry and inflated caps, an entry outside the folder being skipped unchecked, a second top folder, trailing data after the tar, or `pax_global_header`. `RefParser` has no unit tests (a missing `head.repo` counting as a fork, a mismatched base repo, a deleting push with a non zero `after`, a tag ref, `number` fallback).
**Why it matters**: These are the paths that decide which commit is live and whether a stranger's code runs. The guide treats untested branching and security relevant logic as Major.
**Suggested fix**: Add unit tests for `ReadGitHubAsync` and `RefParser`, and integration tests for the ordering outcomes and one Next.js GitHub deploy through the build job. `SiteGitHubDeployTests` can drive them with the existing `GitHubStub` and `FakeExecutor`.

## Minor
### 🟡 `MaxLinksPerPush` truncation is silent for pull request and branch deletion events, `server/src/Modules/Orvano.Modules.Sites/GitHub/SiteRefTarget.cs:27,49`
Both targets drop the `total` from `FindForPushAsync` and log nothing when a repository has more than 200 linked sites, unlike `SitePushTarget`. Sites past the cap silently get no alias, no close and no comment. Log the same warning.

### 🟡 Per link queries inside the webhook transaction, `server/src/Modules/Orvano.Modules.Sites/GitHub/SitePushTarget.cs:46,54`, `SiteRefTarget.cs:37,76`
Each skipped link costs a site name query, and each queued link a `projects.FindAsync` (a second connection) or an uncached `OrganizationAsync`, all while the delivery's transaction is open and GitHub waits for the `202`. With up to 200 links this can approach GitHub's 10 s delivery timeout, which then redelivers. `SiteRefTarget` should cache the organization per project as `SitePushTarget` does, and the site name could come from `find_github_links`.

### 🟡 Deploy now of an already deployed commit answers 200 and does nothing, `server/src/Modules/Orvano.Modules.Sites/GitHub/DeployPushJob.cs:267`
The job ends `duplicate_commit` for any non failed deployment of the same commit, including a deploy now. A user who changed the site's env or retries a deploy that finished sees `200` with the commit and no deployment. This follows AC-6 as written, but the answer should say it will be skipped, or the spec should let deploy now redeploy.

### 🟡 `FailAsync` skips the order and target checks, `server/src/Modules/Orvano.Modules.Sites/GitHub/DeployPushJob.cs:522`
A superseded or `link_changed` push that fails its download on the last attempt still records a `failed` deployment (older `git_pushed_at`, possibly a stale target) and queues a comment. It is harmless to the live site, but it adds noise and counts toward the deployment cap. Run the `CheckAsync` outcome before recording.

### 🟡 `event_at` comparison with `>=` drops a reopen or synchronize in the same second, `server/src/Modules/Orvano.Modules.Sites/GitHub/SiteRefTarget.cs:155`
GitHub's `updated_at` has second resolution, so `closed` then `reopened` within a second yields equal times and the reopen ends `stale_event`, leaving the alias closed. The spec says "later than", so this is consistent, but it is worth breaking ties with the delivery's `received_at`.

### 🟡 Comment job leaves an orphan or stale comment, `server/src/Modules/Orvano.Modules.Sites/GitHub/PullRequestCommentJob.cs:185,213`
If the alias is pruned or the link deleted between `UpsertCommentAsync` and `SetCommentAsync`, the stored ID update hits zero rows and the next run creates a second comment. Link delete and prune also remove the alias without a final Closed edit, so the comment keeps saying Ready. Accepted in the spec for the crash case, but the link delete and prune cases are not.

### 🟡 `prunable_sites` and `sites.prune_previews` budget counts only deployments, `server/src/Modules/Orvano.Modules.Sites/GitHub/PrunePreviewsJob.cs:71`
`budget` is reduced by deployments deleted, so a site whose only candidates are aliases never uses budget, and a run can visit `PrunePerRun` sites that each delete nothing but aliases. That is fine functionally; just note `p_limit` is also `budget`, so sites with only alias candidates can crowd out sites with deployments behind them across runs (ordered by site id).

## Nits
- ⚪ `server/src/Modules/Orvano.Modules.GitHub/App/GitHubApp.cs:81`, the new `PullRequestsOf` was inserted between `MetadataOf` and its `<summary>`: `MetadataOf` lost its summary and `PullRequestsOf` has two.
- ⚪ `server/src/Orvano.Contracts/IGitHubRefTarget.cs`, `GitHubPullRequest.Merged` and `IsOpen` are never read.
- ⚪ `server/src/Modules/Orvano.Modules.Functions/GitHub/LinkRules.cs`, function link errors now carry the shared folder example text (`web or apps/site`) instead of `functions/api`.
- ⚪ `server/src/Modules/Orvano.Modules.Sites/GitHub/DeployPushJob.cs:205`, a GitHub `Retry-After` is passed to `JobRetryException` unbounded; cap it at `MaxRetryDelay`.
- ⚪ `server/src/Modules/Orvano.Modules.Sites/Serving/SiteHost.cs`, any valid `<label>--<site>` host now triggers a `find_route` call and a cache entry; with the route cache at 10,000 entries a flood of random labels clears the cache. The `site_requests` limit bounds it, as it did for random deployment IDs.

## Strengths
- The deploy job rechecks the link, order and duplicate rules in the insert transaction under the site row lock, in the module's lock order, and deletes fresh blobs and the placed source on every non commit exit.
- Alias moves are guarded by `Compare` on `git_pushed_at`, `created_at`, `id`, and the NO ACTION foreign key plus the prune and build trim `NOT EXISTS` checks keep a named deployment alive.
- The comment body is built only from Orvano's own values (`CommentBody`), under a per pull request session advisory lock, with the token narrowed to one repository and `pull_requests: write`.
- Fork pull requests are refused at the ref target before any job, alias or comment, and a missing `head.repo` counts as a fork.
- Migration SQL is tight: `find_route`, `find_github_links` and `prunable_sites` are definer functions with `search_path` pinned, revoked from `PUBLIC`, granted through the module and pinned by the allow list test; alias and link rows sit behind the project wall with check constraints on label, kind and closed state.
- Every alias, link and deployment delete writes its event and audit row in the same transaction; the two no event writes are named in AGENTS.md.

## Test coverage
Covered: the push to production and branch alias flow, folder and previews skips, the pull request alias and comment lifecycle, a fork, the opened with no preview deploy, branch deletion, a failed deployment's reason, deploy now and its dry run, link change and removal, a refused comment, the prune, the leak scan, the installation permission flag, alias label rules (unit), and the allow list scans. Not covered: see the second Major (ordering outcomes, the Next.js path, `SiteArchive`'s GitHub mode, `RefParser`, closed alias serving 404, the 90 percent cap, idle alias prune, site delete cascade).

## After the review

What the author changed, for the next reader:

- **Closed before opened** (Major 1): `PullRequestJob` now writes a closed alias row with the event's `event_at` when a `closed` event finds no alias, so a late, older `opened` ends `stale_event`. No comment is posted for it. Test: `A_closed_pull_request_stays_closed_when_its_older_opened_event_runs_late`.
- **Missing tests** (Major 2): `SiteArchiveGitHubTests` (folder as root, links inside and outside the folder, a second top folder, absolute paths, the entry and inflated caps, trailing data, the reserved folder, an empty folder) and `GitHubRefParserTests` (deletions, forks including a null or missing head repository, the base repository check, actions, the number fallback, staleness). Integration: a superseded push, a duplicate commit through deploy now, the preview share and `limit_reached`, a branch pushed again after its deletion, and a Next.js site built from pushes (production on ready, the alias only at ready). The idle alias prune and a closed alias answering `404` were already covered (`The_prune_removes_closed_aliases_and_old_previews_no_one_names`, the pull request test).
- **Minors fixed**: the cap warning and a per delivery organization cache in `SiteRefTarget`; `FailAsync` runs the same link and order checks as a success, so a superseded or relinked push records no failure; a GitHub `Retry-After` is capped at the job's `MaxRetryDelay`.
- **Nits fixed**: the summaries in `GitHubApp`, the unused `GitHubPullRequest.IsOpen`, and the folder example (`functions/api or apps/web`) for both link kinds. A branch deletion's log line now reads "deletion of <branch>" (found in the verify).
- **Left as specced**: deploy now of a live commit ends `duplicate_commit` (AC-6), the `>=` on `event_at` (AC-9 says later than), the comment left saying Ready after a link delete or prune, and the prune budget counting deployments only. Each is noted in the spec's follow up.
