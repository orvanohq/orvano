# Verify: GitHub deploys and preview URLs · spec 0087

These steps run a real Orvano against a GitHub stand in, since a real GitHub cannot reach a machine on loopback, and a verify must never change the real GitHub App. Start a small loopback server that answers GitHub's routes (the manifest conversion, installations with their `permissions` and `events`, installation tokens, repository, branch head, tarball with its redirect to the archive host, token revoke, issue comments create and edit); `GitHubStub` in `server/tests/Orvano.IntegrationTests/Support/` lists every route and shape. Give it a way to add a commit (a GitHub style `owner-name-sha7/` archive) and to sign and send a delivery with the App's webhook secret. Then start the SDK test server with these in your shell, which its host inherits: `GitHub__ApiUrl` and `GitHub__WebUrl` the stand in's origin, `GitHub__CodeloadHost` its host and port, `GitHub__AllowLocal=true`. Read `url`, `project` and `cli_token` from `.sdk-test-server.json`.

In every step, `M` means `curl -s "$url<path>" -H "Authorization: Bearer $cli_token" -H "Orvano-Project: $project"` (the CLI token acts as the admin on `management` operations, and needs no CSRF header). A site address is `curl -s "$url/" -H "Host: <label>.sites.localhost"`.

## Commands

- [x] Make the App through the manifest flow (start, then the callback with the flow cookie), then `M /v1/github/installations` → each installation has `pull_request_comments: true`; with the stand in answering no `pull_requests` permission, `false` → AC-12, AC-20
- [x] `M /v1/sites/shop/github` before a link → `404` `site_github_link.not_found`; `M /v1/sites/nope/github` → `404` `site.not_found` → AC-3
- [x] `POST /v1/sites/shop/github` with `{"repository":"octo/shop","production_branch":"main","folder":"site"}` → `200` with `repository_id`, `previews` `all`, `last_deployment` null; a bad folder (`../x`) → `400` naming `folder`; a dry run answers the link and writes nothing → AC-2, AC-18
- [x] A signed `push` to `main` touching `site/index.html` → `202`; the jobs run; `M /v1/sites/shop/deployments` shows a `ready` deployment with `source` `github` and `git` (`repository`, `branch` `main`, `commit`, `pushed_at`, `target` `production`), and `shop.sites.localhost` serves it → AC-5, AC-6, AC-16
- [x] A push to `main` touching only `README.md` → no new deployment (`queued: 0`); the tenant log has `skipped (no change under site)` → AC-5, AC-19
- [x] A push to `feature/Login` → a preview deployment, production unchanged; `M /v1/sites/shop/aliases` lists `feature-login` with `url` `http://feature-login--shop.sites.localhost:<port>`; that host serves the preview; a second push to the branch moves the alias to the new deployment → AC-6, AC-8, AC-15
- [x] A `pull_request` `opened` from `feature/Login` → a `pr-<n>` alias on the head deployment and exactly one comment on the stand in, starting with `<!-- orvano:preview:`, naming the preview address and the deployment's own address; another push edits the same comment (`PATCH .../issues/comments/<id>`, no second one); the comment token asked for one repository ID and `pull_requests: write` only → AC-9, AC-11, AC-12
- [x] A `pull_request` `opened` from a fork → `queued: 0`, nothing built, no alias, no comment, and a `sites` log line naming the fork → AC-9
- [x] `POST /v1/sites/shop/github/deploy` with `{"branch":"main"}` → `202` and a new production deployment of the head; a missing branch → `422` `github.branch_not_found` → AC-14
- [x] A `pull_request` `closed` → the `pr-<n>` alias is closed (`deployment_id` null) and the comment says the preview is gone; a branch deletion push for `feature/Login` → its branch alias is deleted → AC-9, AC-10, AC-11
- [x] `POST /v1/sites/shop/github` again with another `previews` → `site_github_link.updated` (diff of the four fields); `DELETE` → `204`, `site_github_link.deleted` and `site_alias.deleted` for its aliases; the audit log holds `site_github_link.*` and `site_alias.created|updated|deleted` rows → AC-3, AC-17
- [x] The host's whole log (790 KB) holds none of the webhook secret, the client secret, `PRIVATE KEY`, `codeload_`, `Bearer ey`, `ghs_` or any issued token; the stand in saw every token ask narrowed to one repository (`contents: read`, `pull_requests: write`, or `metadata: read` by name for the link check). Events, audit rows, jobs and stored answers: the leak scan test → AC-19
- [ ] Not run by hand (the Compose stack; CI's smoke job runs it). `deploy/smoke-test.sh`: the AC-21 step reads `site_github_link.get` → `404` and `site_alias.list` → an empty page → AC-21
- [ ] Not run by hand: `console/tests/github.spec.ts` covers it with axe (21 passed). Console: Instance settings, GitHub, with an installation that lacks the permission → the warning with "How to update the App" and the per installation review link; with the permission, no warning → AC-20

Ran on 2026-12-14 against the SDK test server and a loopback stand in (`GitHub__*` pointed at it); every result above was seen in the answers, the stand in's call and comment log, the site host and `log.list` with `service=sites`.

## Covered by tests, not by hand

- Order and races (an older push after a newer one, a closed pull request whose older opened runs late, a branch pushed again after its deletion, a duplicate commit), the deployment cap and the preview share, failures as deployments (`source_unavailable`, `limit_reached`), and a Next.js site built from a push: `SiteGitHubDeployTests` → AC-6, AC-9, AC-10, AC-16
- The archive caps, links, top folders, trailing data and the folder rule: `SiteArchiveGitHubTests`; the deletion and pull request readers (forks, base repository, actions, staleness): `GitHubRefParserTests` → AC-4, AC-7, AC-9
- Alias labels (slug, hash form, length, reserved), the host parser and `CommentBody`: `PreviewAliasRulesTests`, `SiteServingRulesTests` → AC-8, AC-11
- The comment's forbidden and busy paths, the sticky ID: `SiteGitHubDeployTests` with `CommentsForbidden` → AC-11, AC-12
- Preview retention (`sites.prune_previews`, never a promoted or pointed at deployment): `SiteGitHubDeployTests` → AC-13
- The lookups only their folders may name (`find_github_links` in each module, `prunable_sites`): `FindGitHubLinksAllowListTests` → AC-5, AC-13
- The leak scan over logs, events, audit rows, jobs, idempotency answers, tenant and build logs: `SiteGitHubDeployTests.No_token_jwt_or_codeload_secret_reaches_a_log_event_audit_row_job_or_answer` → AC-19
- Contract, events, errors, schedules, grants: the pinned tests and `ContractCases` → AC-17, AC-18
