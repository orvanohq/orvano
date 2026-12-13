# Verify: GitHub App and push deploys · spec 0066

These steps run a real Orvano against a GitHub stand in, since a real GitHub cannot reach a machine on loopback. Start a small loopback server that answers GitHub's routes (the manifest conversion, installation tokens, repository, branch head, tarball with its redirect to the archive host, token revoke, installations and repositories); `GitHubStub` in `server/tests/Orvano.IntegrationTests/Support/` lists every route and shape. Then start the SDK test server with these in your shell, which its host inherits: `GitHub__ApiUrl` and `GitHub__WebUrl` the stand in's origin, `GitHub__CodeloadHost` its host and port, `GitHub__AllowLocal=true`. Read `url`, `project`, `cli_token` and `agent_token` from `.sdk-test-server.json`.

In every step, `M` means `curl -s "$url<path>" -H "Authorization: Bearer $cli_token" -H "Orvano-Project: $project"` (the CLI token acts as the admin on `management` operations).

## Commands

- [x] `M /v1/github/app` → `200`, `app` null, `webhook_url` `<url>/github/webhook`, `public_url_check` with a result and a reason → AC-4, AC-12
- [x] `POST /v1/github/app/manifest` with `{"owner":"user"}` → `200` with `action_url` `<web>/settings/apps/new?state=…`, a manifest holding `contents: read`, `metadata: read`, `default_events` `["push"]`, the webhook and callback URLs, and a `Set-Cookie: __Host-orvano_github_flow` with `Secure`, `HttpOnly`, `SameSite=Lax` → AC-2
- [x] `GET /github/app/callback?code=<stand in code>&state=<state>` without the cookie → `303` to the console with `github_error=state_invalid`, and the stand in saw no conversion call → AC-3
- [x] Start again and call the callback with the cookie → `303` to `/console/settings/?github=created`; `M /v1/github/app` now shows the App (slug, owner, `install_url`, `settings_url`) and no key, secret or client ID; `github.app` stores only sealed bytes (`psql`: no column holds the PEM or the secrets in plain text); `github_app.created` has its audit row → AC-3, AC-4, AC-13
- [x] `M /v1/github/installations` and `M /v1/github/installations/77/repositories` → the stand in's installation and `octo/api` → AC-5
- [x] `M /v1/github/app/deliveries` → `200` with `deliveries` empty → AC-12
- [x] `orvano functions create hello --runtime node22`, then `orvano functions github link hello --repo octo/api --branch main --folder fn/hello` → the link is shown; `orvano functions github show hello` names repository, branch and folder; `function_github_link.created` has its audit row → AC-8, AC-15
- [x] Link to a repository the App cannot see → `422` `github.repository_not_found` → AC-8
- [x] A signed `push` delivery to `/github/webhook` for `main`, touching `fn/hello/index.js` → `202` `{"status":"accepted","queued":1}`; a second send with the same delivery ID → `200` `duplicate` → AC-6, AC-7
- [x] The same body with a wrong signature → `401` `github.signature_invalid`; with no signature header → `400` `github.delivery_invalid` → AC-6
- [x] A push touching only `README.md` → no build; `M /v1/logs?service=functions` (or the push log line) says `skipped (no change under fn/hello)` → AC-7, AC-18
- [x] After the push, `M /v1/functions/hello/builds` lists a build with `source_format` `github` and `git` naming `octo/api`, `main` and the commit; the stand in saw one installation token request with `repository_ids` `[9401]` and `contents: read` only, the tarball with the token, the archive host without `Authorization`, and a token revoke → AC-9, AC-11
- [x] `orvano functions github deploy hello --no-wait` → a new build for the branch's current head; with `Orvano-Dry-Run: true` the API answers the planned build and the stand in sees no tarball call → AC-10, AC-15
- [x] An agent token without `admin` on `POST /v1/functions/hello/github` → `agent.approval_required`; `orvano functions github unlink hello` with an agent token → refused → AC-8, AC-14
- [x] Search the host's log, a dump of the database and every answer above for the webhook secret, the client secret, `PRIVATE KEY`, `ghs_` and `codeload_` → no hit → AC-18
- [x] `DELETE /v1/github/app` → `204`; `M /v1/functions/hello/github` still shows the link → AC-4, AC-8

## Covered by tests, not by hand

- The manifest flow's every refusal, the cookie and the conversion failures: `GitHubAppTests` → AC-2, AC-3
- Every webhook refusal, the size and rate limits, stale pushes, tags, deletions, fan out cap, renamed repositories: `GitHubWebhookTests` → AC-6, AC-7
- A GitHub call to a private address with `AllowLocal` off is refused by the guard: `GitHubAppTests` → AC-11
- Push order, supersede, duplicate commit, link changed, archive failures by reason, retries, the build cap, narrowed tokens: `GitHubDeployJobTests` → AC-9, AC-11
- A push that builds and deploys (`deploy=true`) with the executor: `GitHubPushDeployTests` → AC-9
- Hostile archives (links, escapes, too many entries, inflation): `SourcePackageTests` and `GitHubSourceTests` → AC-9
- Roles, agent marks, MCP tools, contract cases and the leak scan over logs, events, audit rows, jobs and build logs: `GitHubLinkTests`, `RoleCoverageTests`, `ContractCaseTests`, `McpUnitTests` → AC-13, AC-14, AC-18
- The trim and project delete cleanup: `GitHubLinkTests` → AC-17
- The console section: `console/tests/github.spec.ts` → AC-16
- The docs page and CLI reference: `website/tests/docs.spec.ts` and `samples:check` → AC-19
- Compose and Caddy: `deploy/smoke-test.sh` (status read and a refused delivery) → AC-20
- The module's settings at startup (each bad `GitHub:` and `Functions:GitHub:` value stops the host naming the setting): `GitHubOptionsTests` → AC-1

## Acceptance criteria coverage

AC-2 · AC-3 · AC-4 · AC-5 · AC-6 · AC-7 · AC-8 · AC-9 · AC-10 · AC-11 · AC-12 · AC-13 · AC-15 · AC-18 by hand above; AC-1 · AC-14 · AC-16 · AC-17 · AC-19 · AC-20 by the named tests.

## Notes from the last run

- The SDK test server runs the host from the repo root, so `appsettings.json` is not loaded and ASP.NET Core's request lines (which hold the callback's `code` and `state`) log at Information there. The container runs from `/app`, where `Microsoft.AspNetCore` stays at `Warning`, the same rule signed file links rely on (spec 0043). Searching that log for them is a test server artifact, not a leak.
- The SDK test server has no executor, so a pushed build stays `queued`; the build and deploy are covered by `GitHubPushDeployTests` and the smoke test's function steps.
