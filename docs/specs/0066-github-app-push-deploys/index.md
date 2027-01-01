# 0066. GitHub App and push deploys: one GitHub App per instance made through the manifest flow, links from a repository branch and folder to a function, and signed push webhooks that build and deploy

**Date**: 2026-12-12
**Status**: Accepted

> Amended 2026-12-31 by [spec 0105](../0105-console-address/index.md): with a console address set, the manifest's `redirect_url` and the way back after the callback use it. The App's URL, setup URL and webhook URL keep the API address.

## Summary

This spec lets you deploy a function by pushing to GitHub. An admin creates a GitHub App that belongs to this instance alone, with one click in the console, through GitHub's app manifest flow (GitHub makes the App from a description Orvano sends and hands back its keys once). A developer links a function to a repository, a branch and a folder; when GitHub tells Orvano about a push to that branch (a signed webhook), Orvano fetches that commit's files with a short lived, read only token for that one repository, and builds them with `deploy=true`, so a successful build goes live like `orvano functions deploy`. An instance GitHub cannot reach (behind a firewall, or on `localhost`) is told so in the console and pointed at deploying from CI with the CLI instead. A new `GitHub` module owns the App, the webhook and the source fetch, so Sites (M8) can reuse them.

## Requirements

**User stories**:
- As an instance admin, I want to create a GitHub App for my instance from the console in one click, so that I never handle a shared Orvano app, a pasted private key or a webhook secret by hand.
- As an app developer, I want to link my function to a repository, a branch and a folder, so that pushing to that branch deploys it.
- As an app developer, I want a push that does not touch my function's folder to leave it alone, and a failed fetch to show up as a failed build with a reason, so that I always know why a push did or did not deploy.
- As an app developer, I want to deploy the branch head now, so that I can deploy right after linking or retry without pushing again.
- As a self hoster whose instance GitHub cannot reach, I want the console to say so and show me how to deploy from CI with the CLI, so that I do not wait for webhooks that never come.
- As a self hoster, I want the App's private key, webhook secret and client secret sealed, every webhook checked for its signature and replay, and every GitHub token scoped to one installation and one repository, read only, so that a leak of one piece cannot deploy code or read other repositories.
- As an AI agent with an agent token, I want to read and set a function's link and deploy its branch head, so that I can wire a repository without a person in the console.
- As a contributor building Sites (M8), I want the App, the webhook and the source fetch behind `Orvano.Contracts` interfaces, so that a site links a repository the same way.

**Acceptance criteria**:
- **AC-1** (the module): a new module `Orvano.Modules.GitHub` (schema `github`, raw Npgsql through `GitHubSql`, `AddGitHubModule` and `MapGitHubEndpoints`, wired by the Host) owns the App, the manifest flow, the webhook receiver and every call to GitHub. It exposes two interfaces in `Orvano.Contracts`: `IGitHubSource` (resolve a repository, resolve a branch head, download a commit's archive) and `IGitHubPushTarget` (what a module implements to receive pushes; Functions implements it here, Sites later). Settings live under `GitHub:` (`GitHubOptions`, `ValidateOnStart`, exit 1 naming the setting) and `Functions:GitHub:` (see *Configuration required*). The module's `.csproj` joins `deploy/orvano.Dockerfile`'s restore list and `Orvano.slnx`; `ReferenceRules` and spec 0001's module list gain it.
- **AC-2** (start the manifest flow): `POST /v1/github/app/manifest` (`github_app.start`, admin) takes `owner` (`user` or `organization`, required), `organization` (required when `owner` is `organization`, a GitHub login matching `^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$`, else `400`) and `name` (optional, 1 to 34 characters with no control character; default `Orvano ` plus the host of `Api:PublicUrl`, cut to 34 characters). It refuses `409` `github.app_exists` when an App is set up, and `409` `github.public_url_unreachable` when the public URL check (AC-12) says `unreachable` (its `hint` names the CI deploy docs). Otherwise it makes a state and a browser nonce (each 32 random bytes, base64url), stores only their SHA-256 hashes in `github.manifest_flows` with the calling account, the requested `owner` and `organization`, and `expires_at` one hour on, sets the nonce in the cookie `__Host-orvano_github_flow` (`Secure`, `HttpOnly`, `SameSite=Lax`, `Path=/`, `Max-Age` 3600, so GitHub's top level redirect back carries it), and answers `200` `GitHubManifest`: `action_url` (`<GitHub:WebUrl>/settings/apps/new?state=<state>` for `user`, `<GitHub:WebUrl>/organizations/<organization>/settings/apps/new?state=<state>` for `organization`), `manifest` (the JSON text the browser posts in the form field `manifest`) and `expires_at`. The manifest is: `name`; `url` the public URL; `hook_attributes` `{"url": "<public URL>/github/webhook", "active": true}`; `redirect_url` `<public URL>/github/app/callback`; `setup_url` `<public URL>/console/settings/`; `setup_on_update` true; `public` false; `default_permissions` `{"contents": "read", "metadata": "read"}`; `default_events` `["push"]`. The endpoint accepts and ignores `Idempotency-Key` (`.IgnoresIdempotencyKey()`), since each call makes a new single use state. A dry run runs every check and answers `200` with `action_url` and `manifest` null and stores nothing.
- **AC-3** (the callback): `GET /github/app/callback` (outside `/v1` and the contract, like spec 0022's OAuth callback: no `/v1` stage acts on it, it builds its own answers, and a test pins its path and method and that the contract export skips it) takes `code` (`^[A-Za-z0-9_-]{1,128}$`) and `state`. It looks the state up by its SHA-256 and deletes that flow row at once, whatever follows (single use), and clears the cookie. It answers `303` to `<public URL>/console/settings/?github_error=<reason>` when the state is missing, unknown or expired, when the request's `__Host-orvano_github_flow` cookie is missing or its SHA-256 differs from the flow's nonce hash (so a state seen elsewhere cannot finish a flow in another browser), or when the flow's account is no longer an admin (each `state_invalid`); when an App is already set up (`app_exists`); or when the exchange fails or its answer does not check out (`exchange_failed`). No call to GitHub happens before these checks pass. Then it calls `POST <GitHub:ApiUrl>/app-manifests/<code>/conversions` (AC-11), checks the answer (`id` above 0, `slug` matching `^[a-z0-9][a-z0-9-]{0,99}$`, `owner.login`, `owner.type`, `html_url` on the host of `GitHub:WebUrl`, `client_id`, non empty `client_secret` and `webhook_secret`, a `pem` that imports as an RSA private key of at least 2,048 bits, and for an `organization` flow an `owner.login` equal, ignoring case, to the requested organization), seals `pem`, `webhook_secret` and `client_secret` with `ISecretProtector` (scope instance, purposes `github.app.private_key`, `github.app.webhook_secret`, `github.app.client_secret`, context `app:<id>`), and inserts the one `github.app` row with `github_app.created` and its audit row (actor the flow's account) in one transaction; a concurrent insert that loses the singleton key answers `app_exists`. Then it answers `303` to `<public URL>/console/settings/?github=created`. The callback has its own per address limit (`GitHub:CallbackRateLimit`, 30 a minute, `429`). Neither the code nor the state reaches a log, an event, an audit row, a trace or a stored row (only the state's hash); the request is left out of request traces.
  > Amended 2027-01-01 (AC-3): a database error in the callback answers `503` `service.unavailable` whose hint says to start again in the console and to delete the unused App on GitHub, since the state is used and the cookie cleared.
- **AC-4** (read and remove the App): `GET /v1/github/app` (`github_app.get`, viewer) answers `GitHubAppStatus`: `app` (`app_id`, `slug`, `name`, `owner`, `owner_type` (`user` or `organization`), `html_url`, `install_url` (`<GitHub:WebUrl>/apps/<slug>/installations/new`), `settings_url` (`<GitHub:WebUrl>/settings/apps/<slug>` for a user owner, `<GitHub:WebUrl>/organizations/<owner>/settings/apps/<slug>` for an organization), `created_at`) or null; `webhook_url` (`<public URL>/github/webhook`); `last_delivery_at` (the newest `github.deliveries` row, or null); and `public_url_check` (AC-12). It never carries a key, a secret or anything derived from one. `DELETE /v1/github/app` (`github_app.delete`, admin) removes the row (and with it every sealed value) and every manifest flow, writes `github_app.deleted`, and answers `204`; with no App it answers `409` `github.app_not_configured`. Links stay (AC-8): a new App installed on the same repositories serves them again, since links name repositories by GitHub's repository ID. A dry run answers the same and changes nothing.
- **AC-5** (installations and repositories): `GET /v1/github/installations` (`github_installation.list`, viewer) lists the App's installations live from GitHub (`GET /app/installations`, 100 a page; the cursor is GitHub's page number as decimal text, 1 to 1,000, else `400`; the next cursor is set when GitHub's answer filled the page): `id`, `account` (the login), `account_type` (`organization` when GitHub says `Organization`, else `user`), `repository_selection` (`all` or `selected`) and `html_url`. `GET /v1/github/installations/{installation}/repositories` (`github_repository.list`, viewer) lists that installation's repositories live (`GET /installation/repositories` with an installation token of `metadata: read`, 100 a page): `id`, `full_name`, `default_branch`, `private` and `html_url`. Orvano stores neither list. No App answers `409` `github.app_not_configured`; an unknown installation `404` `github.installation_not_found`; GitHub's rate limit `429` `github.rate_limited` with `Retry-After`; any other GitHub failure `502` `github.unavailable`.
  > Amended 2027-01-01 (AC-5): the cursor holds GitHub's page number and the page size, and the next page uses that size whatever `limit` says, since a page number means another place at another size. A cursor that holds only the page number still works, with the size from `limit`.
- **AC-6** (the webhook): `POST /github/webhook` (outside `/v1` and the contract, no credential) takes GitHub's deliveries. In order: a body over `GitHub:MaxWebhookKb` (5,120) answers `413` `github.delivery_too_large` (a declared length over the cap before anything is read, and a body read with a bound that stops at the cap either way); more than `GitHub:WebhookRateLimit` (600) requests a minute from one address (the request's remote address, read as spec 0022's callback reads it) answer `429` `github.too_many_requests` with `Retry-After`; a missing or malformed `X-GitHub-Event` (`^[a-z_]{1,64}$`), `X-GitHub-Delivery` (a GUID) or `X-Hub-Signature-256` (`sha256=` and 64 hex characters) answers `400` `github.delivery_invalid`; no App answers `409` `github.app_not_configured`; a signature that does not equal HMAC-SHA256 of the raw body under the opened webhook secret (compared in constant time), or an `X-GitHub-Hook-Installation-Target-ID` header that is present and differs from the App's ID, answers `401` `github.signature_invalid`; a webhook secret that fails to open answers `502` `github.unavailable`. Only a verified body is parsed. Then, in one transaction, the delivery is recorded in `github.deliveries` (delivery ID, event, `received_at`) with `ON CONFLICT DO NOTHING`; a delivery already recorded answers `200` `{"status":"duplicate"}` and does nothing else. A `ping` answers `200` `{"status":"ok"}`. A `push` is acted on (AC-7). Any other event answers `202` `{"status":"ignored"}`. A failure while routing (a push target throws, the database fails) rolls the transaction back, delivery record included, and answers `500` `github.delivery_failed` (`503` for a database outage), so GitHub's redelivery of the same ID is acted on and not taken as a duplicate. No answer echoes the body or a header.
- **AC-7** (push routing): a verified `push` is ignored (`202` `{"status":"ignored"}`, recorded) when its `ref` is not `refs/heads/<branch>`, when `deleted` is true, when `after` is not 40 lowercase hex characters or is all zeros, when `installation.id` or `repository.id` is missing, or when `repository.pushed_at` (inside the signed body, so a replay carries its first value; an integer of Unix seconds or an ISO 8601 text, either accepted; missing or unparseable is ignored as `invalid`) is older than `GitHub:MaxPushAge` (3 days) before now (`stale`; together with the delivery record kept `GitHub:DeliveryRetention`, 7 days, this refuses every replay). Otherwise the receiver builds a `GitHubPush` (delivery ID, installation ID, repository ID, `repository.full_name`, branch, commit `after`, `received_at` (the clock), and the changed paths: the union of every commit's `added`, `modified` and `removed`, or null (unknown) when `commits` is empty, `forced` or `created` is true, `commits` holds 20 or more entries (GitHub lists at most 20 and may cut the file lists of larger pushes), the union is empty while `commits` is not, or the union passes 20,000 paths; paths compare ordinally, with no normalization) and calls every `IGitHubPushTarget.QueueAsync` in the delivery's transaction, then answers `202` `{"status":"accepted","queued":<n>}`. Functions' target finds the links of that repository ID and branch across all projects through the security definer function `functions.find_github_links(repository_id, branch)` (only `Functions/GitHub/` and `Persistence/` may name it, `FindGitHubLinksAllowListTests`). For each link whose folder is the root, or whose folder holds a changed path (a path equal to the folder or starting with the folder and `/`), or when the changed paths are unknown, it enqueues `functions.deploy_push` (AC-9) with the project set, the dedupe key `deploy_push:<function>:<delivery>` and the payload `{project_id, function_id, delivery_id, installation_id, repository_id, repository, branch, commit, received_at}` (no token, ever); any other link is skipped with a tenant log entry (AC-18). One clock read gives the delivery's `received_at`, every payload's `received_at` and so every build's `git_pushed_at`. At most `Functions:GitHub:MaxLinksPerPush` (200) links of one push are queued, in function ID order (a link the push skips takes no place, amended 2026-12-31); the rest are skipped with a warning log naming the repository ID and the count. A project being deleted is left to the job (its `HoldAsync` ends it `link_changed`).
- **AC-8** (links): `POST /v1/functions/{function}/github` (a set, `POST` since the API conventions allow no `PUT`) (`function_github_link.set`, developer, agent write) takes `repository` (`owner/name`: owner `^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$`, name `^[A-Za-z0-9._-]{1,100}$` and not `.` or `..`), `branch` (1 to 255 UTF-8 bytes, a valid git branch name: no control character, space, `~`, `^`, `:`, `?`, `*`, `[` or `\`, no `..` or `@{`, not `@`, not starting with `-` or `/`, not ending with `/`, `.` or `.lock`, no `//`, no segment starting with `.`) and `folder` (default empty, meaning the repository root; otherwise a relative path that passes `SourcePaths`, at most 1,024 bytes, with no leading or trailing `/`); a bad field answers `400` `request.validation_failed` naming it. An agent token without the `admin` scope gets `403` `agent.approval_required` (`InvokeRules.AdminRequired`, as an upload with `deploy=true` does, spec 0062), since a link changes what runs. It then asks GitHub (AC-11) whether the App is installed on that repository and reads its ID and full name; not installed, not selected or not found answers `422` `github.repository_not_found` (its `hint` says to install the App on the repository); no App `409` `github.app_not_configured`. It stores the link (one per function: `repository_id`, `repository` the full name GitHub gave, `branch`, `folder`) and answers `200` `FunctionGitHubLink`, writing `function_github_link.created` or `.updated`; a set equal to the stored link (same repository ID, branch and folder) writes nothing and answers the link. `GET /v1/functions/{function}/github` (`function_github_link.get`, viewer, agent read) answers the link with `last_build` (the newest build of the function whose source is `github`: `id`, `status`, `git_commit`, `created_at`, or null), or `404` `function_github_link.not_found`. `DELETE /v1/functions/{function}/github` (`function_github_link.delete`, developer, no agent mark) removes it (`204`, `function_github_link.deleted`; `404` when none). Every change takes the function's row lock first. A dry run of each checks everything (the set's GitHub lookup included) and writes nothing.
- **AC-9** (the push deploy job): `functions.deploy_push` (`MaxConcurrency` 2 per process, 20 attempts, first retry after 30 seconds, factor 2, at most 10 minutes apart, a 15 minute try timeout) works in this order. (1) In a short transaction that first calls `IProjectDirectory.HoldAsync`, it reads the function and its link; a function or link gone, or a link whose repository ID or branch differs from the push, ends the job (`link_changed`). (2) A build of the function whose `git_pushed_at` is later than this push's `received_at` ends the job (`superseded`), so pushes deploy in the order GitHub sent them; so does a branch head that is no longer this commit (`GET /repos/<repository>/commits/<branch>`, AC-11) or a branch that is gone. A newest github build of the function (by `git_pushed_at`) with the same commit that is not `failed` or `canceled` ends it `duplicate_commit`. (3) It downloads the commit's archive through `IGitHubSource` to a private temporary file under `<Functions:SourcePath>/tmp/` (mode 600, deleted on every exit) with a cap of `Functions:GitHub:MaxArchiveMb`. (4) It unpacks it with `SourcePackage` in its GitHub mode: a gzip tar only, exactly one top folder, `pax_global_header` entries skipped, only entries under `<top>/<folder>/` kept with that prefix stripped (all of them for the root), every kept entry checked by `SourcePaths` and spec 0055's entry rules, the whole archive's inflated bytes counted against `Functions:GitHub:MaxArchiveInflatedMb` and the written tar against `Functions:Builds:MaxSourceMb` and its entry cap; a folder missing or with no file answers `source_invalid` naming the folder; the archive's entries are counted against `Functions:GitHub:MaxArchiveEntries` (100,000) whether kept or not, and an entry outside the folder is counted and skipped with no other check (a symlink inside it follows spec 0055's rules). (5) In one transaction it calls `HoldAsync`, takes the function's row lock, checks the link and the order of step 2 again, checks the active build cap under `orvano.function_builds:<project>` as an upload does, and inserts a `queued` build with `deploy` true, `source_format` `github`, `git_repository` (the push's full name), `git_branch`, `git_commit` and `git_pushed_at` (the push's `received_at`), with `function_build.created` (actor `system`) and the `functions.run_build` job, exactly as an upload with `deploy=true` (spec 0060, AC-2); a function gone at this point ends the job `link_changed` without a retry. Since builds of a function are created in push order, spec 0060's activation rule (a build deploys only when no newer build of the function by `created_at` has deployed) keeps an older build that finishes last from replacing a newer one. A full cap throws so the job tries again; on its last attempt the job records the build `failed` instead (`queue_timeout`, with the `system` line `build not started: the project had the most active builds allowed`). A download refused for good (GitHub `404`, `403` without a rate limit, or the App gone: `source_unavailable`), an archive over a cap (`source_too_large`) or one that breaks a rule (`source_invalid`) records the build directly as `failed` with that reason, `deploy` true, the git fields, no source file and one `system` log line saying why in words that name no secret, writing `function_build.created` and `function_build.failed` in one transaction; a GitHub outage, a timeout or a rate limit throws so the job tries again, and on the job's last attempt records the build `failed` with `source_unavailable` instead. Every outcome writes a tenant log entry (AC-18).
  > Amended 2027-01-01 (AC-7): the changed paths are also unknown when any one commit names no path, not only when all name none: GitHub may leave the lists of a very large commit empty. A commit whose `message` starts as git or GitHub writes a merge (`Merge pull request #`, `Merge branch `, `Merge branches `, `Merge remote-tracking branch `, `Merge commit ` or `Merge tag `) may name none beside others that do, since the commits it brings are listed in the same push. When no commit names a path they stay unknown.
- **AC-10** (deploy now): `POST /v1/functions/{function}/github/deploy` (`function_github_link.deploy`, developer, agent write; an agent without `admin` is refused as in AC-8) checks the link (`404` `function_github_link.not_found`), the App (`409`) and the active build cap (`409` `function_build.limit_reached`), resolves the installation of the link's repository and the head commit of its branch on GitHub (`422` `github.branch_not_found` when the branch does not exist or the repository is empty, GitHub's `404`, `409` or `422`; `422` `github.repository_not_found` when the App can no longer read the repository, including one renamed or moved since it was linked), downloads and unpacks it as AC-9 does (refusals answer `422` `function_build.source_invalid` or `413` `function_build.source_too_large`; GitHub failures `502` `github.unavailable` or `429` `github.rate_limited`) and inserts the build as AC-9 step 5 does, with `git_pushed_at` the clock, answering `201` `Build`. An `Idempotency-Key` replays the stored `201`. A dry run checks the link, the App and the cap, resolves the branch head, downloads nothing and stores nothing, and answers `200` with the commit it would build.
- **AC-11** (calls to GitHub): every request to GitHub goes through `GitHubClient`, the GitHub module's one `HttpClient`, made directly on a `SocketsHttpHandler` whose connect step is `GuardedConnector` (spec 0057; no proxy, no automatic redirect, no cookies, no trace headers, TLS 1.2 or 1.3, never through `IHttpClientFactory`), and `OutboundGuardAllowListTests` holds the module to that. It reaches only the host of `GitHub:ApiUrl` and, for an archive's one redirect only, `GitHub:CodeloadHost`. Each request sends `User-Agent: Orvano/<version>` (the assembly's informational version up to any `+`), `Accept: application/vnd.github+json` and `X-GitHub-Api-Version: 2022-11-28`, carries the request option `Orvano.Untraced` (so no span records its path or query), runs under `GitHub:RequestTimeout` (30 seconds; `GitHub:ArchiveTimeout`, 10 minutes, for an archive) and reads at most 1 MiB of a JSON answer. The App authenticates with a JWT (RS256 over `{"alg":"RS256","typ":"JWT"}` and `iat` the clock less 60 seconds, `exp` the clock plus 8 minutes, `iss` the App's `client_id`), signed with the private key opened only for that signature and kept only for that call. Installation tokens come from `POST /app/installations/<id>/access_tokens` narrowed every time: `{"repository_ids":[<id>],"permissions":{"contents":"read"}}` for a branch head or an archive, `{"repositories":["<name>"],"permissions":{"metadata":"read"}}` to read one repository when linking, and `{"permissions":{"metadata":"read"}}` to list an installation's repositories. A token request GitHub answers `422` (a repository not in the installation, a permission the App lacks) maps to `forbidden`. A token lives only for the operation it serves, is never stored, cached or put in a job payload, and is revoked with `DELETE /installation/token` when the operation ends (best effort). A branch head is `GET /repos/<full name>/commits/<branch>` with that request's `Accept` set to `application/vnd.github.sha`, whose body must be 40 lowercase hex characters. An archive is `GET /repos/<full name>/tarball/<commit>`, which must answer `302` with a `Location` that is `https`, on exactly `GitHub:CodeloadHost`, port 443, with no user info (else `unavailable`); that one redirect is followed without the `Authorization` header and the body is streamed to the caller's file, stopping at the cap. Any other redirect is not followed: a `301` on a repository endpoint (a renamed or moved repository) maps to `not_found`, any other to `unavailable`. GitHub's answers map to `not_found` (`404`), `forbidden` (`401` with an installation token, or `403` without a rate limit), `rate_limited` (`403` or `429` with `x-ratelimit-remaining: 0` or `retry-after`, or a `403` whose body, read up to 4 KiB, mentions a secondary rate limit; the wait from `retry-after`, else `x-ratelimit-reset`, clamped to 1 to 3,600 seconds), `unavailable` for a `401` on a JWT call (most often clock skew, which the log hint says) and `unavailable` (`5xx`, a timeout, a refused connection, an unexpected shape). Logs name the operation, the status and `x-github-request-id`; never a token, a JWT, a key, a secret, a code, a state, a redirect URL or a body.
  > Amended 2026-12-31 (AC-8): a set equals the stored link only when the repository's full name is the same too, so linking again after a rename stores the new name.
- **AC-12** (reachability and CI deploys): `public_url_check` judges `Api:PublicUrl`: `unreachable` when its host is a loopback or other address the strict outbound rule denies, `localhost`, or a name ending in `.localhost`, `.local`, `.internal`, `.home.arpa` or `.localdomain`; `unlikely` when its name resolves (within 2 seconds) to any address the strict rule denies; `unknown` when it does not resolve; `likely` otherwise; each with a `reason` in words. `GET /v1/github/app/deliveries` (`github_app.deliveries`, admin) asks GitHub for the App's 10 newest webhook deliveries (`GET /app/hook/deliveries?per_page=10`, JWT) and answers `delivered_at`, `event`, `status_code` and `status` for each (GitHub's `delivered_at`, `event`, `status_code` and `status`), leaving out deliveries older than the App's `created_at`; `reachable` (true when any delivery got a `2xx`, false when there are deliveries and none did, else null) and `last_delivery_at` (every recorded delivery counts, ignored ones included). The console shows the CI notice (AC-16) when the check is `unreachable` or `unlikely`, or when `reachable` is false; the notice and the `github.public_url_unreachable` hint link the docs section on deploying from CI with `orvano functions deploy` and an agent token in `ORVANO_TOKEN`. `GitHub:AllowLocal` (only with a loopback `Api:PublicUrl`, else startup fails naming the setting) lets a test or a developer's machine skip the `unreachable` refusal and reach a GitHub stub on a local address over `http`.
  > Amended 2027-01-01 (AC-11): a branch head is `GET /repos/<full name>/commits/heads/<branch>`, which finds a branch only; a bare name also finds a tag or a commit, so a deleted branch would not count as gone.
  >
  > Amended 2027-01-01 (AC-11): with no `retry-after`, the wait is `x-ratelimit-reset` only when `x-ratelimit-remaining` is `0`, else 60 seconds: with calls left the limit is a secondary one, which that reset says nothing about.
  > Amended 2027-01-01 (AC-12): the 2 seconds hold also while the system's resolver goes on with its lookup; the check then answers `unknown`.
- **AC-13** (events, audit and named exceptions): new events, each with its audit row (same `action` and `occurred_at`, diff through `AuditDiff`): `github_app.created` and `github_app.deleted` (resource `github_app`, instance level; payload `app_id`, `slug`, `owner`, `owner_type`; diff `slug` and `owner`), `function_github_link.created`, `.updated` and `.deleted` (resource `function_github_link`; payload `function_id`, `function`, `repository_id`, `repository`, `branch`, `folder`; diff `repository`, `branch`, `folder`). `function_build.created`, `.started`, `.succeeded`, `.failed` and `.deleted` payloads gain `source_format` and `git_commit` (null unless `github`); `Build` gains `git` (`repository`, `branch`, `commit`, `pushed_at`, or null), `source_format` gains `github`, and the failure reasons gain `source_unavailable`. Writes with no event, added to the root `AGENTS.md` list: the manifest flow rows (`github.manifest_flows`: written by the start, deleted by the callback or the trim) and the delivery rows (`github.deliveries`: written by the webhook, deleted by the trim). A link removed with its function or project is covered by `function.deleted` or `project.deleted`.
- **AC-14** (surfaces): the six `/v1/github/` operations are `management` with no `.RequiresProject()` (instance level): `github_app.get`, `github_installation.list`, `github_repository.list` `.RequiresRole(Viewer)`; `github_app.start`, `github_app.delete`, `github_app.deliveries` `.RequiresRole(Admin)`; no agent mark on any. The four link operations are `management` with `.RequiresProject()`: get `.RequiresRole(Viewer)` and `.AllowsAgents(FunctionsRead)`, set and deploy `.RequiresRole(Developer)` and `.AllowsAgents(FunctionsWrite)`, delete `.RequiresRole(Developer)` with no agent mark. MCP tools: `get_function_github_link`, `link_function_github` and `deploy_function_github` (none destructive). No endpoint answers a secret. The contract, `ContractCases` and the SDKs (management targets) are regenerated: 10 new operations, 5 new event types, the new error codes.
- **AC-15** (CLI): `orvano functions github show <name>`, `functions github link <name> --repo <owner/name> --branch <branch> [--folder <path>]`, `functions github unlink <name>` and `functions github deploy <name> [--no-wait]` (follows the build log and reports the deployment like `functions deploy`, with the same exit codes). Each follows spec 0031's rules (`--json`, `--dry-run`, exit classes); an agent token works for all but `unlink`.
- **AC-16** (console): the Instance settings page gains a GitHub section (`src/instance-settings/github/`). With no App it explains push deploys, shows the webhook URL and the public URL check, and for an admin offers the owner (personal account or an organization with its name) and the App name, then **Create GitHub App**, which calls `github_app.start` and submits a form `POST` to `action_url` with the field `manifest` (the console's Content Security Policy allows `form-action` to `GitHub:WebUrl`; a name GitHub already uses is reported on GitHub's own page, and the console's help says to start again with another name); when the check is `unreachable` the button is disabled and the CI notice shows; when `unlikely`, a warning shows and the admin may continue. After the callback, `?github=created` shows a success status and `?github_error=<reason>` an error in words; after GitHub's install redirect, `?installation_id=` refreshes the installations. With an App it shows its name (linking `html_url`), owner and date, **Install on GitHub** (`install_url`), the installations (account, all or selected repositories, a manage link), the last delivery received, and for an admin **Check deliveries** (the list of AC-12, with the CI notice when `reachable` is false) and **Remove** (a typed confirm of the App name, then a note linking `settings_url` to delete the App on GitHub too). Non admins see it read only. It meets WCAG AA and has Playwright and axe tests on the API mock.
- **AC-17** (cleanup): deleting a function removes its link (the foreign key cascades); `functions.forget_project` removes the project's links with its functions; a link whose repository the App lost leaves each push recorded as a failed build (`source_unavailable`) until it is changed or removed. The daily `github.trim` (a code schedule, `25 3 * * *`, pinned in `SchedulerTests`; the module has no event consumer) deletes deliveries older than `GitHub:DeliveryRetention` and expired manifest flows.
- **AC-18** (observability): a new meter `Orvano.GitHub` (in `OrvanoMeters`) has `orvano.github.webhooks` (counter, tags `event` (`push`, `ping` or `other`) and `outcome` (`accepted`, `ignored`, `stale`, `duplicate`, `signature_invalid`, `invalid`, `too_large`, `not_configured`)), `orvano.github.requests` (counter, tags `operation` and `outcome`) and `orvano.github.request.duration` (histogram, ms, tag `operation`); `Orvano.Functions` gains `orvano.functions.push_deploys` (counter, tag `outcome`: `queued`, `skipped`, `superseded`, `link_changed`, `duplicate_commit`, `failed`). Each push outcome for a link writes one tenant log entry (spec 0065) through a new `TenantLogEntry` builder (service `functions`, the function, fields `repository`, `branch`, `commit`, `outcome` and `reason`). A leak scan plants the private key, the webhook and client secrets, an installation token, a JWT, a manifest code, a state and a codeload URL token through a GitHub stub, runs the whole flow, and finds none of them in `orvano`'s log output, `core.events`, `core.audit_events`, `core.jobs`, `core.idempotency_keys`, `functions.build_logs`, the tenant log entries or any API answer.
- **AC-19** (docs): the docs site gains `/docs/functions/github-deploys/` (create the App, install it, link with the CLI, what a push does and when it skips, deploy now, what is fetched (the folder of the commit, no submodules, Git LFS files as their pointers), the order rule, failures, security: the App's read only permissions, that any developer may link any repository the App can see and that push access to a linked branch is deploy power, the reachability check, and **Deploy from CI**: a GitHub Actions workflow that runs `orvano functions deploy` with an agent token in `ORVANO_TOKEN`), linked in the Functions sidebar group after `deployments-and-secrets`; the sidebar test is updated; `/docs/cli/reference/` lists the new commands.
- **AC-20** (deploy and smoke): no new Compose variable. `deploy/smoke-test.sh` reads `GET /v1/github/app` through Caddy with its console session (`app` null and a `public_url_check`), posts a delivery with well formed headers and a wrong signature to `/github/webhook` expecting `409` `github.app_not_configured` (a delivery with no signature header answers `400` first), and leaves its MCP read tools list alone, since its token holds only `database.read` and `get_function_github_link` needs `functions.read`.

## Decision

**Chosen option**: Option A: a per instance GitHub App made through the manifest flow, push webhooks received by a new `GitHub` module, links owned by Functions, and source fetched by `orvano` with a one repository read only token and built like an upload with `deploy=true`.

GitHub tells Orvano about pushes; Orvano checks the signature and the delivery, finds the linked functions, and fetches only the pushed commit with a token that can read only that repository, so a push becomes the same build an upload makes.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`, for the CLI) · `playwright-best-practices` (`.claude/skills/playwright-best-practices/`, for the console tests)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0001 | An eleventh module, `Orvano.Modules.GitHub`, with schema `github`; `ReferenceRules` treats it as any module |
| Spec 0055, AC-9 and AC-14 | `Build` gains `git`; `source_format` gains `github`; failure reasons gain `source_unavailable`; build event payloads gain `source_format` and `git_commit` |
| Spec 0055, AC-6 | `SourcePackage` gains a GitHub mode (gzip tar only, one top folder, a kept subfolder, `pax_global_header` skipped, an inflated budget for the whole archive) |
| Spec 0060, Follow-up | The feature 60 item is done: a push builds with `deploy=true` |
| Spec 0057 | `OutboundGuardAllowListTests` also holds the GitHub module to one client on `GuardedConnector` |
| Spec 0065 | A new `TenantLogEntry` builder for push outcomes |
| Root `AGENTS.md` | The two named exceptions of AC-13; `github_app.start` joins the endpoints that accept and ignore `Idempotency-Key` |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.GitHub/` | `App/` (start, callback, get, delete, deliveries endpoints; `ManifestBuilder`, `AppStore`, `AppJwt`), `Installations/` (the two list endpoints), `Webhooks/` (`WebhookEndpoint`, `WebhookSignature`, `PushParser`), `Client/` (`GitHubClient`, `GitHubFailure`), `Source/` (`GitHubSource` behind `IGitHubSource`), `Reachability/` (`PublicUrlCheck`), `Cleanup/` (`github.trim`), `GitHubOptions`, errors, events, metrics, `Persistence/` (`InitialGitHub`) |
| `server/src/Orvano.Contracts/` | `IGitHubSource`, `IGitHubPushTarget` and their records (`GitHubPush`, `GitHubRepository`, `GitHubSourceException` with its reason) |
| `server/src/Orvano.Wire/GitHub/`, `Orvano.Wire/Functions/` | `GitHubAppStatus`, `GitHubManifest`, installation, repository and delivery types; `FunctionGitHubLink`, `SetGitHubLinkRequest`, `Build.git`, the new failure reason |
| `server/src/Modules/Orvano.Modules.Functions/` | `GitHub/` (link endpoints, `GitHubLinkStore`, `FunctionPushTarget`, `DeployPushJob`, `GitBuildStarter`, shared by the job and deploy now); `Builds/SourcePackage` GitHub mode; `InitialFunctions` regenerated; `FunctionsOptions.GitHub`; events, metrics, errors |
| `server/src/Orvano.Host/`, `Orvano.slnx`, `deploy/orvano.Dockerfile` | Wire the module; the restore list |
| `cli/Orvano.Cli/Commands/Functions/` | AC-15 |
| `console/src/instance-settings/github/` | AC-16 |
| `tools/Orvano.GitHubStub/` or a test helper | A GitHub stub for the integration, CLI and smoke free tests: the manifest conversion, installations, tokens, repositories, commits, tarball with its codeload redirect, hook deliveries, and a signing helper for webhooks |
| `contract/`, SDKs, `website/` | AC-14, AC-19 |

### Data model

Schema `github` (new; instance level, so no project wall; baseline `InitialGitHub`):

| Table | Column | Type | Rules |
|---|---|---|---|
| `app` | `id` | `smallint` | PK, default 1, check `id = 1` (one App per instance) |
| | `app_id` | `bigint` | required |
| | `slug`, `name`, `owner`, `owner_type`, `html_url`, `client_id` | `text` | required; `owner_type` check `user` or `organization` |
| | `private_key`, `webhook_secret`, `client_secret` | `bytea` | required, `ISecretProtector` output only |
| | `created_at` | `timestamptz` | required |
| | `created_by` | `uuid` | required, the account (no foreign key across modules) |
| `manifest_flows` | `state_hash` | `bytea` | PK, SHA-256 of the state |
| | `nonce_hash` | `bytea` | required, SHA-256 of the browser nonce |
| | `account_id` | `uuid` | required |
| | `owner` | `text` | required, `user` or `organization` |
| | `organization` | `text` | null unless `owner` is `organization` |
| | `created_at`, `expires_at` | `timestamptz` | required |
| `deliveries` | `delivery_id` | `uuid` | PK |
| | `event` | `text` | required |
| | `received_at` | `timestamptz` | required, indexed for the trim and `last_delivery_at` |

Schema `functions` (`InitialFunctions` regenerated):

| Table | Column | Type | Rules |
|---|---|---|---|
| `github_links` (new, behind the project wall) | `function_id` | `uuid` | PK, FK `functions.id` on delete cascade |
| | `project_id` | `uuid` | required, the wall's column, indexed |
| | `repository_id` | `bigint` | required |
| | `repository` | `text` | required, the full name when linked |
| | `branch` | `text` | required, at most 255 bytes |
| | `folder` | `text` | required, empty for the root, at most 1,024 bytes |
| | `created_at`, `updated_at` | `timestamptz` | required |
| `builds` (new columns) | `git_repository`, `git_branch`, `git_commit` | `text` | null unless `source_format` is `github`; then all required (a check), `git_commit` 40 lowercase hex |
| | `git_pushed_at` | `timestamptz` | same rule |
| | `source_format` | `text` | check gains `github` |
| | `failure_reason` | `text` | check gains `source_unavailable` |

Indexes: `github_links (repository_id, branch)`; `builds (function_id, git_pushed_at desc) where git_pushed_at is not null` for the order check and `last_build`. `functions.find_github_links(bigint, text)` is `LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog`, owned by the owner login, returning `project_id`, `function_id` and `folder` of the matching links with every name schema qualified; `REVOKE ALL ... FROM PUBLIC`, execute granted to the app login only, and a test shows a project role cannot call it.

### State transitions

The App: absent → set up (callback) → absent (delete). A manifest flow: made (start) → used or expired (callback, trim). A delivery: recorded once → trimmed. A link: absent ⇄ set (set, delete; changes by set), gone with its function. A push for a link: skipped, or a job → `link_changed`, `superseded`, a `queued` build (then spec 0055's lifecycle), or a `failed` build.

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/github/app` | GET | none | `GitHubAppStatus` | viewer | none |
| `/v1/github/app/manifest` | POST | `owner`, `organization`?, `name`? | `GitHubManifest` | admin | `400`, `409` `github.app_exists`, `github.public_url_unreachable` |
| `/v1/github/app` | DELETE | none | `204` | admin | `409` `github.app_not_configured` |
| `/v1/github/app/deliveries` | GET | none | `GitHubDeliveries` | admin | `409`, `429`, `502` |
| `/v1/github/installations` | GET | `cursor`? | `Page<GitHubInstallation>` | viewer | `409`, `429`, `502` |
| `/v1/github/installations/{installation}/repositories` | GET | `cursor`? | `Page<GitHubRepository>` | viewer | `404` `github.installation_not_found`, `409`, `429`, `502` |
| `/v1/functions/{function}/github` | GET | name | `FunctionGitHubLink` | viewer; agent read | `404` `function.not_found`, `function_github_link.not_found` |
| `/v1/functions/{function}/github` | POST | `repository`, `branch`, `folder`? | `FunctionGitHubLink` | developer; agent write | `400`, `404`, `409` `github.app_not_configured`, `422` `github.repository_not_found`, `429`, `502` |
| `/v1/functions/{function}/github` | DELETE | name | `204` | developer | `404` |
| `/v1/functions/{function}/github/deploy` | POST | name | `201` `Build` | developer; agent write | `404`, `409` `function_build.limit_reached`, `github.app_not_configured`, `413`, `422` `github.branch_not_found`, `github.repository_not_found`, `function_build.source_invalid`, `429`, `502` |
| `/github/app/callback` (not in the contract) | GET | `code`, `state` | `303` to the console | the state | `303` with `github_error`, `429` |
| `/github/webhook` (not in the contract) | POST | GitHub's delivery | `200`, `202` | the signature | `400`, `401`, `409`, `413`, `429`, `500`, `502`, `503` |

Every `/v1` change but the start honors `Idempotency-Key` and `Orvano-Dry-Run`. The two routes outside `/v1` build their answers from `GitHubErrors` as problem JSON (`application/problem+json` with `code` and `hint`) for the webhook, and redirects for the callback.

### Value sourcing

| Action | Value produced / displayed | Source |
|---|---|---|
| Start | Public URL, webhook, redirect and setup URLs | `Api:PublicUrl` (`PublicUrl`) plus the fixed paths |
| Start | Default App name | `Orvano ` plus the public URL's host, cut to 34 characters |
| Start | `action_url` host | `GitHub:WebUrl` |
| Start | State, browser nonce | 32 bytes each from the system's secure random source; their SHA-256 hashes stored, the nonce also in the `__Host-orvano_github_flow` cookie |
| Callback | App fields, keys and secrets | GitHub's conversion answer |
| Callback | Actor, `created_by` | The flow row's `account_id`; its admin role read again through `IMembershipDirectory` |
| Get App | `install_url`, `settings_url` | `GitHub:WebUrl`, `slug`, `owner`, `owner_type` |
| Get App | `last_delivery_at` | `max(received_at)` of `github.deliveries` |
| Get App, start | `public_url_check` | `PublicUrlCheck` on `Api:PublicUrl` with `IOutboundDns` and the strict outbound rule |
| Deliveries | Each delivery, `reachable` | GitHub's `GET /app/hook/deliveries`; `reachable` derived as in AC-12 |
| Installations, repositories | Every field | GitHub's answers, never stored |
| Webhook | Signature key | `github.app.webhook_secret`, opened per delivery |
| Webhook | `received_at` | The clock when the delivery is recorded |
| Push routing | Branch, commit, repository ID and name, installation | The verified payload's `ref`, `after`, `repository.id`, `repository.full_name`, `installation.id` |
| Push routing | Changed paths | The payload's commits, or null per AC-7 |
| Push routing | Matching links | `functions.find_github_links` |
| Link set | `repository_id`, canonical `repository` | GitHub: the repository's installation (JWT), then the repository (installation token) |
| Link get | `last_build` | The newest `github` build of the function by `git_pushed_at`, then `created_at` |
| Deploy job | Installation, repository, commit, push time | The job payload `{project_id, function_id, delivery_id, installation_id, repository_id, repository, branch, commit, received_at}` |
| Deploy job | Still the branch head | GitHub `GET /repos/<repository>/commits/heads/<branch>` with `Accept: application/vnd.github.sha` |
| Deploy now | Installation | GitHub `GET /repos/<repository>/installation` (JWT) |
| Deploy now | Commit | GitHub `GET /repos/<repository>/commits/heads/<branch>` with `Accept: application/vnd.github.sha` |
| Deploy now | `git_pushed_at` | The clock |
| Both deploys | Build source, `deploy` | The unpacked folder; always true |
| Tokens | Scope | The narrowed bodies of AC-11 |
| App JWT | `iss`, key | `client_id`; the opened `github.app.private_key` |

### Key invariants

- At most one App per instance (the singleton key), and its private key, webhook secret and client secret exist in Postgres only sealed, opened only by the JWT signer and the webhook check for the moment they are used.
- Nothing from a delivery is acted on before its signature is checked against the raw body, and no delivery is acted on twice (the delivery record) or after `MaxPushAge` (shorter than the record's retention).
- Every installation token is narrowed to the least the operation needs (one repository and `contents: read` for source), lives for one operation and is stored nowhere.
- Every request to GitHub connects through `GuardedConnector` from the one client; the only redirect followed is an archive's, once, to `CodeloadHost`, without credentials.
- A build from GitHub gets exactly what an upload gives the executor: a checked tar, no token, no secret, no environment (spec 0055, AC-11).
- For each function, builds from pushes are created in push order: no push older than a built one makes a build.
- A link names a repository by GitHub's ID; one link per function.

### Security model

- **Who**: admins create, check and remove the App; any member reads its status and lists installations and repositories; developers (and agents with `functions.write`) link, deploy now and see links; only developers and up unlink. No key, user or guest reaches any of it. The webhook takes no credential; the signature is its only authority.
- **Blast radius of the App**: it can read (never write) the contents and metadata of the repositories its installations select, and receives their pushes. The installing GitHub admin decides which repositories it sees; inside Orvano, any developer of any project may link any of them (one organization per instance, spec 0010), and anyone who can push to a linked branch can deploy that function. The docs say both.
- **Secrets at rest**: sealed with the instance data key under the master key (spec 0009), bound to purpose and the App's ID. Removing the App deletes them; the admin is told to delete the App on GitHub too, which revokes the key there.
- **In transit and in logs**: GitHub over TLS through the guard; the private key, JWTs, tokens, the manifest code, the state and the codeload URL never reach a log, trace, event, audit row, job payload, idempotency record, build log or answer (AC-18's scan). The callback is left out of request traces.
- **Webhook abuse**: size capped before reading, rate limited per address, verified before parsing, deduplicated, stale pushes refused; a forged or replayed push does nothing.
- **Callback**: the state is single use, lives one hour (GitHub's code lifetime), is stored only hashed, is bound to the browser that started it (the `__Host-` nonce cookie) and to an account that must still be an admin; an organization flow must come back owned by that organization. GitHub's protocol puts `code` in the redirect URL; Orvano uses it at once, so a copy left in a browser history or a proxy log is already spent.
- **Source**: the archive is unpacked by the same checked code as uploads (`SourcePaths`, entry types, caps, an inflated budget for bombs); only the linked folder becomes the build.
- **Residual**: GitHub (or anyone holding the webhook secret) can trigger builds of linked branches; a compromised GitHub account with push access deploys code, as with any CI. Each push link downloads the whole commit archive, so a monorepo with many linked functions downloads it once per link.

### Configuration required

`orvano` (`GitHub:`, `GitHubOptions`, `ValidateOnStart`, exit 1 naming the setting):

| Setting | Default | Purpose |
|---|---|---|
| `ApiUrl` | `https://api.github.com` | GitHub's API; `https` unless `AllowLocal` |
| `WebUrl` | `https://github.com` | Where the manifest form posts and install links point; `https` unless `AllowLocal` |
| `CodeloadHost` | `codeload.github.com` | The only host an archive may redirect to |
| `AllowLocal` | `false` | Only with a loopback `Api:PublicUrl`: lifts the outbound ranges, allows `http`, skips the `unreachable` refusal (tests, a developer's machine) |
| `MaxWebhookKb` | `5120` | Largest delivery body, 64 to 25,600 |
| `WebhookRateLimit` | `600` | Webhook requests a minute per address, 10 to 10,000 |
| `CallbackRateLimit` | `30` | Callback requests a minute per address, 5 to 1,000 |
| `MaxPushAge` | `3.00:00:00` | Older pushes are stale, 1 hour to 7 days |
| `DeliveryRetention` | `7.00:00:00` | How long delivery IDs are kept; at least `MaxPushAge` plus 1 day, at most 30 days |
| `RequestTimeout` | `00:00:30` | One API call, 5 seconds to 2 minutes |
| `ArchiveTimeout` | `00:10:00` | One archive download, 1 to 30 minutes |

`Functions:GitHub:` (`FunctionsOptions`):

| Setting | Default | Purpose |
|---|---|---|
| `MaxArchiveMb` | `100` | Largest downloaded archive, 1 to 1,024 |
| `MaxArchiveInflatedMb` | `1024` | Inflated bytes of the whole archive, at least `Builds:MaxSourceMb`, at most 8,192 |
| `MaxArchiveEntries` | `100000` | Entries in the whole archive, kept or not, 1,000 to 1,000,000 |
| `MaxLinksPerPush` | `200` | Links one push queues, 1 to 10,000 |

No Compose variable: a self hoster needs nothing beyond `ORVANO_PUBLIC_URL`. GitHub Enterprise Server is not supported in v1 (Follow-up); the URL settings exist for tests.

### Observability

AC-18's meters, tenant log entries and log rules.

### Critical test scenarios

- Manifest flow: start answers the manifest and action URL; the stub's conversion answer through the callback stores the App sealed (the stored bytes are not the plaintext), writes `github_app.created` and redirects to `?github=created`; a second callback with the same state, an expired state, a missing or wrong nonce cookie, a demoted admin, an organization flow answered for another owner, a key under 2,048 bits, an App already set up and a failed exchange each redirect with their `github_error`, and no call reaches the stub before the state checks pass, verifies **AC-2**, **AC-3**
- App status and removal: `github_app.get` with and without an App, `install_url` and `settings_url` per owner type, removal and its event, links surviving removal and serving a new App on the same repositories, verifies **AC-4**, **AC-8**
- Webhook checks: a correct signature accepted; a wrong one, a missing header, a wrong target ID, a body one byte over the cap, the rate limit, no App; a duplicate delivery does nothing; a routing failure answers `500` and a redelivery of the same ID is then acted on; a `pushed_at` past `MaxPushAge` is stale, as an integer and as text; tags, deletions and zero commits ignored, verifies **AC-6**, **AC-7**
- Push routing: links in two projects on the same repository and branch both get a job; a link whose folder no changed path touches is skipped with a tenant log entry; a forced push, 20 commits or an unknown path list builds; the root folder always builds; the fan out cap skips the rest, verifies **AC-7**, **AC-18**
- Push deploy happy path: the stub serves the archive through a codeload redirect; the job unpacks only the folder, the build carries the git fields, deploys on success and `last_build` names it, verifies **AC-9**, **AC-8**
- Order and races: two pushes whose jobs run out of order leave the newer commit's build and no build for the older; a link changed while a job runs ends it `link_changed`; a branch head moved past the commit ends it `superseded`; the same commit pushed twice ends the second `duplicate_commit`; a function deleted under a job leaves nothing, verifies **AC-9**, **AC-17**
- Failures: installation removed (`404`) and archive over the cap make `failed` builds with their reasons and log lines; a `5xx`, a timeout and a rate limit retry; a full active build cap retries, then fails `queue_timeout` on the last attempt; a `5xx` on the last attempt fails `source_unavailable`, verifies **AC-9**, **AC-11**
- Hostile archives: two top folders, `..` paths, device entries, a gzip bomb past the inflated budget, too many entries outside the folder, a missing folder, verifies **AC-9**
- Tokens: every access token request the stub receives is narrowed as AC-11 says, each token is revoked, no redirect but the archive's is followed and that one carries no `Authorization`, a redirect to another host fails `unavailable`, verifies **AC-11**
- Links API: validation of each field, the repository check against the stub, same values write nothing, dry runs, viewer `403` on set, an agent with `functions.write` and `admin` allowed on set and deploy, without `admin` refused as an upload with `deploy=true` is, and refused on delete, another project's function `404`, verifies **AC-8**, **AC-14**
- Deploy now: builds the branch head, unknown branch `422`, moved repository `422`, idempotent replay, dry run, verifies **AC-10**
- Reachability: `localhost`, a private address and a `.internal` name refuse the start (unless `AllowLocal`); a name resolving to a private address is `unlikely`; deliveries from the stub with only failures give `reachable` false, verifies **AC-12**
- Leak scan over the whole flow, verifies **AC-18**; events and audit rows, verifies **AC-13**
- CLI commands against the integration host, verifies **AC-15**; console states and accessibility, verifies **AC-16**

## Build plan

Tracer bullet: one App, one link and one push through every layer against a GitHub stub first, then each part thickened.

1. Module skeleton: `Orvano.Modules.GitHub` (project, Host wiring, `.slnx`, Dockerfile restore list, `ReferenceRules`), `GitHubOptions`, the `github` schema and `InitialGitHub`; the Contracts interfaces; the wire types; the Functions schema change (links, build git columns, checks, `find_github_links`) by regenerating `InitialFunctions`; the GitHub stub, satisfies **AC-1**
2. The tracer: `GitHubClient` on the guard with the JWT and narrowed tokens; the manifest start and callback with sealing and `github_app.created`; link set against the stub; the webhook with the signature and the delivery record; `FunctionPushTarget`; `functions.deploy_push` with the GitHub mode of `SourcePackage`; one integration test from manifest to a deployed build, satisfies **AC-2**, **AC-3**, **AC-6**, **AC-7**, **AC-8**, **AC-9**, **AC-11**
3. Webhook in full: every refusal, rate limits, stale and duplicate, ignored events, path filtering, the metrics, satisfies **AC-6**, **AC-7**, **AC-18**
4. Deploy job in full: order and races, failed builds by reason, retries and the cap, hostile archives, token revocation, tenant log entries, satisfies **AC-9**, **AC-11**, **AC-18**
5. App and links APIs in full: get, delete, installations, repositories, deliveries, public URL check, link get and delete, deploy now, dry runs, events and audit, satisfies **AC-4**, **AC-5**, **AC-8**, **AC-10**, **AC-12**, **AC-13**
6. Cleanup and the trim job, satisfies **AC-17**
7. Surfaces: marks, MCP tools, contract export, `ContractCases`, SDK regeneration, the pinned lists and counts (10 operations, 3 MCP tools, 5 event types, 1 walled table, the new schema's grants, the new errors, `SchedulerTests`); the CLI commands, satisfies **AC-14**, **AC-15**
8. Leak scan, satisfies **AC-18**
9. Console GitHub section and its tests, satisfies **AC-16**
10. Docs page, CLI reference, sidebar test, smoke test steps, satisfies **AC-19**, **AC-20**

## Consequences

**Positive**:
- A push deploys with the same checks, caps and deploy rule as an upload, so there is one build path to trust.
- No shared Orvano app and no pasted keys: each instance owns its App, and the keys pass from GitHub to sealed storage without a person seeing them.
- A leaked installation token reads one repository for under an hour; a replayed or forged delivery does nothing.
- Sites (M8) reuse the App, the webhook and the source fetch through two Contracts interfaces.

**Negative / tradeoffs**:
- A new module and schema: one more project to wire, test and keep in the image's restore list.
- Instances GitHub cannot reach get no push deploys at all; they deploy from CI instead.
- Each linked function downloads the whole commit archive, so a monorepo with many linked functions downloads it once per function.
- Installations and repositories are read live from GitHub, so the console's lists need GitHub to be up and count against its rate limit.
- GitHub's own redelivery reuses the delivery ID, so it never redeploys; deploy now is the retry.
- Any developer can link any repository the App sees; tighter mapping waits for a need.

**Neutral**:
- `InitialFunctions` is regenerated and `InitialGitHub` is new, so contributors recreate their dev databases.
- The App asks only for `contents: read` and `metadata: read`; Sites' pull request comments (M8) will add permissions, which each installation then approves on GitHub.

## Follow-up

- [ ] Feature 61: the console's per function GitHub link page (pick an installation, repository, branch and folder; show `last_build`), on `github_repository.list` and the link operations
- [ ] Sites (M8): a site link table and an `IGitHubPushTarget` in the Sites module; the App's added permissions for pull request comments
- [ ] Report build results back to GitHub as commit statuses (needs `statuses: write`)
- [ ] Rotate the webhook secret from the console (`PATCH /app/hook/config`)
- [ ] GitHub Enterprise Server (a configurable GitHub host reached through the guard's allowed ranges)
- [ ] Download one archive per push and commit for all links of a repository, if monorepos with many linked functions show up
- [ ] A public App option, for repositories spread across GitHub accounts
