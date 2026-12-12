# Orvano

Self hosted, AI native backend as a service. What to build: `docs/design/spec.md`. Order: `docs/scope/`. Stack, layout and module rules: [spec 0001](docs/specs/0001-stack-architecture/index.md), which wins wherever it disagrees with `docs/design/spec.md` or `docs/design/agent-rules.md`.

## Stack

- **Language / Runtime**: C# 14 on .NET 10 (server, executor, CLI); TypeScript on Node 26 (console, docs site)
- **Framework**: ASP.NET Core minimal APIs in one modular monolith (`orvano`) plus `orvano-executor`; Next.js static export console; Astro Starlight docs
- **Key dependencies**: PostgreSQL 17, EF Core 10 (platform data, one `DbContext` per module), Npgsql (tenant SQL under row level security), Orvano's own Postgres outbox and job queue (no Valkey in v1), Aspire 13 for contributors, Caddy and Docker Compose for self hosters
- **Package manager**: NuGet with central versions (`Directory.Packages.props`); pnpm workspace at the root

## Build approach

Tracer Bullet: prove the whole pipe end to end first, then thicken one strand at a time.

## Commands

```bash
dotnet restore Orvano.slnx && pnpm install       # install
dotnet run --project server/src/Orvano.AppHost   # run Postgres, orvano and the executor (needs Docker)
dotnet build Orvano.slnx && pnpm -r build        # build everything
dotnet test --solution Orvano.slnx               # test (Microsoft.Testing.Platform; plain `dotnet test` also works)
pnpm --filter @orvano/console test:e2e           # console Playwright and axe tests (build the console first)
pnpm --filter @orvano/website test:e2e           # docs Playwright and axe tests (build the docs site first)
pnpm --filter @orvano/example-next test:e2e      # the Next.js sample against the shared SDK test server (start tools/Orvano.SdkTestServer first)
cd sdks/dart/orvano_flutter && flutter analyze --fatal-infos && flutter test   # the Flutter package (Flutter 3.44 or newer)
dotnet publish cli/Orvano.Cli -c Release -r <rid> # native CLI binary
dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export   # regenerate contract/ (add --check to compare only)
dotnet run --project tools/Orvano.SdkGen -- generate   # then regenerate the SDKs from contract/ (add --check to compare only)
tools/alpha-gate/local.sh up                      # the private alpha gate against this checkout (spec 0040, needs Docker); tools/alpha-gate/README.md has the live run
dotnet run --project tools/Orvano.SdkTestServer   # a real Orvano for the SDK integration tests (needs Docker); then `dart test -P integration`, `pnpm --filter orvano test:integration` or the CLI's `Integration` test class
```

## Specs

Stored in `docs/specs/`. Format: `docs/specs/NNNN-title.md`, or a folder with `index.md` for larger specs.

## Rules

- Domain driven design: each module is a bounded context with its own model, schema and ubiquitous language. Modules never share domain objects; they talk through `Orvano.Contracts` interfaces and past tense domain events (`ProjectCreated`), never each other's tables.
- Aggregates are the consistency boundary and are referenced across modules by ID only. Value objects (`ProjectId`, `Email`) are immutable and validated on construction. Endpoints and application services orchestrate; domain logic lives in aggregates and domain services.
- Folder by feature: inside a module (and in the console) each feature folder holds its endpoint, request and response types, handler and validation together.
- Every state change writes its outbox event in the same transaction. Tenant SQL is parameterized and runs under the project's role with RLS, never through EF Core.
- Tenant SQL for a request opens through `ICallerDatabase` (spec 0030), which picks rules or bypass and the claims for the caller; only `MigrationApplier` calls `ITenantDatabase` directly (`TenantAccessAllowListTests`). The one exception is the SQL console (spec 0039), which runs on the project's own read only login `prj_<s>_sql` through `ProjectSqlLogin` (`ProjectSqlLoginAllowListTests`). Table rules change only through the `set_rules` migration operation.
- Named exceptions to the outbox rule (spec 0010), which write no event: the session touch (`last_seen_at`), the sign in throttle counter, and a password hash upgrade on sign in; spec 0011 adds clearing `auth.accounts.pending_role` when `member.added` arrives, and the trim of invitations expired over 30 days; spec 0013 adds the API key touch (`last_used_at`); spec 0016 adds a refresh token rotation and the trim of expired user sessions; spec 0017 adds recording, updating and trimming `email.messages` rows; spec 0018 adds the end user sign in failure counter (`auth.user_sign_in_failures`) and its trim; spec 0021 adds the passcode failure counter (`auth.sign_in_tokens.failed_attempts`) and the trim of expired sign in tokens; spec 0022 adds the OAuth flow rows (`auth.oauth_flows`: written by the start and the callback, deleted by the sign in, a refusal, a failed callback or the trim) and the identity refresh at sign in, which rides on that sign in's `user_session.created`; spec 0024 adds recording, updating and trimming `email.account_messages` rows, and the trim of expired `auth.account_password_resets`; spec 0025 adds the used ID token rows (`auth.used_id_tokens`: written by a native ID token sign in, riding on its `user_session.created`, and deleted by the trim); spec 0028 adds the trim of expired migration plans (`db.migrations.trim`); spec 0027 adds `auth.users.last_sign_in_at`, set by every session start and riding on its `user_session.created`, and deleting a user's `email.messages` rows when `user.deleted` arrives; spec 0031 adds the CLI login rows (`auth.cli_logins`: written by the start and the polls, deleted by the exchange, a denied request's exchange, ending an account's sessions or the trim); spec 0033 adds the agent token touch (`ai.agent_tokens.last_used_at`), the trim of agent tokens ended over 30 days, and deleting a project's agent tokens when `project.deleted` arrives; spec 0039 adds the SQL console's `sql_query.ran` audit row, written with no event because a query changes nothing; spec 0045 adds the resumable upload rows (`storage.uploads`: written by the create and every append, deleted by a cancel, a refusal or the trim; the only event is the finish's `storage.file.created`); spec 0050 adds the live event inspector's `realtime_inspector.opened` audit row, written with no event because opening an inspector changes nothing. Spec 0054 adds recording, updating and trimming `email.sends` rows (the fan out's progress and counts) and their `email.messages` rows, and deleting a user's `email.topic_subscriptions` rows when `user.deleted` arrives. Spec 0056 adds recording a send's dispatch (`email.sends.dispatched_at` and the recounted `estimated`), part of the fan out's progress. Spec 0057 adds recording, updating and trimming `webhooks.messages` rows (each delivery's status and outcome). Add no other exception without a spec.
- Until v1.0 (feature 101) each schema keeps one baseline migration, `Initial<Schema>`: a schema change deletes and regenerates it, carries the hand written SQL across, and recreates dev databases (`server/AGENTS.md`).
- Errors are problem+json with a stable `code` and a `hint`. Every mutating endpoint supports `Idempotency-Key` and `Orvano-Dry-Run`, except that refresh (`.IgnoresIdempotencyKey()`, spec 0016), the CLI login start and exchange (spec 0031), `sql_query.run` (spec 0039) and the tus create, append and cancel (spec 0045, where the offset is the retry safety) accept and ignore the key. The contract in `contract/` is generated from code and committed (feature 9 onward).
- Every `management` endpoint carries exactly one access mark: `.AllowAnonymous()`, `.RequiresSession()` (the caller's own account) or `.RequiresRole(...)` naming the lowest role that may call it (spec 0011: reads viewer, changes developer; instance settings, members, invitations, deleting a project and the audit log admin). `RoleCoverageTests` fails the build otherwise, and the server checks the role on every request.
- Every `client` and `server` endpoint that needs a caller carries exactly one scope mark (spec 0013): `.RequiresScope(ApiScopes.<Scope>)` (a change takes a `write` scope) or `.RequiresNoScope()`; an anonymous one carries none. `ScopeCoverageTests` fails the build otherwise, and a key without the scope gets `403` `auth.scope_required`.
- An agent token (`ora_…`, spec 0033) reaches `client` and `server` endpoints by scope, but a `management` endpoint only when it carries `.AllowsAgents(ApiScopes.<Scope>)` or `.AllowsAgents()` beside its role mark and `.RequiresProject()` (a change takes a `write` scope). `AgentCoverage.Check` refuses any other placement (`AgentTokenScenarioTests`); every agent call is also capped by its issuer's live role, and an agent never applies a destructive or rules plan (`agent.approval_required`).
- A tool on `/mcp` (spec 0035) is an operation marked `.McpTool(name, title, description, destructive)`, exported as `x-mcp`; its input schema comes from the served contract through `McpTools` in `Orvano.Wire`, and each call runs through the `/v1` pipeline in process, so every check of the API applies. Only agent tokens reach `/mcp`; a tool never gets a second code path.
- Storage (spec 0043) decides every file action with `StorageAccess` on the bucket's stored rules, the same `PermissionRules` tables use; a signed link (`file.sign_url`) is an `IKeyedHash` over the file's current blob and expiry, so only replace, delete, expiry or a master key rotation voids it, and only `file.serve` serves it. A resumable upload (spec 0045, tus) is bound to the caller that created it (actor type and ID): any other caller, and every guest, gets `404` on it, and every chunk runs `StorageAccess` and the bucket's limits again. File bytes live on disk or, with `Storage:Backend: s3`, in an S3 compatible bucket (spec 0047); both backends behave the same, no store call runs inside an open database transaction, and startup refuses a bucket whose `orvano-store.json` names another database or a store missing the newest files' bytes.
- An image transform (spec 0049) runs only after the same `StorageAccess` decision as the plain download, so a caller who may not read a file gets the same `404` with or without parameters. It decodes nothing before the header's size passes `Storage:Transforms:` caps, writes no metadata, and caches only under ID and hash paths keyed by the blob and the canonical transform, so a replace or delete invalidates it. A signed link with a transform is `v2` and covers exactly that transform.
- A `file` column (spec 0051) names one bucket and holds a `fil_` ID; the Database module reaches Storage only through `IFileReferences`. A write takes an ID only after `StorageAccess` says the writer may read that file in the column's bucket (a missing, hidden, other bucket or other project file all answer the same `422` `db.file_not_found`), and every row answer turns the ID into `{id, url, expires_at}` signed for that reader, with `url: null` when the reader may not read the file or Storage cannot answer. Only a row delete of the table itself deletes files, for `on_row_delete: "delete"` columns, through the `storage.delete_row_files` job under the deleting caller's rules when it runs; cascades, drops and updates never do.
- Realtime (spec 0042) sends a row or file event to a subscriber only after the same `PermissionRules.CanRead` the REST API answers with, for that subscriber, at the event's place in the log; it holds no bookmark and writes nothing. Each credential kind has one check method that its identify stage and the socket share (`ICredentialCheck`, `CredentialCheckParityTests`), so a credential change goes there.
- Presence and broadcast (spec 0044) live only in the memory of the process that holds the socket and write nothing. A room's `join` and `send` rights come from the project's room rules (the longest matching prefix, then `*`, then the default `users`), which change only through the `room_rule.*` endpoints and take effect in log order.
- A realtime resume (spec 0046) replays from `core.events` through the same matcher as live delivery, with the caller and rules of now, never those of the dropped socket. Its `cursor` binds the project and the credential (`ResumeCursor`, an `IKeyedHash` tag), it never crosses a rules change, an ending, a signing key revocation or a change to the user's own record (`resume_changed`), and it writes nothing.
- The SDK realtime clients (spec 0048) are hand written, one per SDK, and each checks its protocol lists against `contract/realtime.yaml` in a drift test, so a protocol change updates the server and both clients together.
- Topic email (spec 0054) reaches only users subscribed when the send was made and still subscribed when their email goes out; an opt out is the user's alone (the unsubscribe link or their own call), and no key, member or agent can subscribe an opted out user again. Every topic email carries the user's own `UnsubscribeToken` link (an `IKeyedHash` over project, topic and user) in its footer and `List-Unsubscribe`, and the link's `GET` changes nothing. Only a key, a member or a dry run agent sends; a user never can.
- A send (spec 0056) acts later for whoever made it: the fan out dispatches it first through `SendDispatch`, which asks `IActorStanding` whether the creating key or member may still send and checks the daily limit by `send_at` again for a grown topic, and cancels it with `email_send.canceled` otherwise. A send copies its template's content when made; a variable's value is rendered once, HTML encoded in the HTML part and never read as a template, and a send message's SMTP error has its recipient's address replaced (`RecipientRedaction`) before it is stored or logged.
- The live event inspector (spec 0050) is an operator view past every table and bucket rule, so it stays `management` only, developer and up, with no agent mark and no MCP tool; every open writes its fail closed `realtime_inspector.opened` audit row, every read checks the role again, its `ins_` cursor binds the project and the account, and it reads `core.events` through `EventDelivery`'s body code, never a second shape. The connection count (`realtime_stats.get`) is the answering process's memory only.
- Code Orvano did not write runs only in containers `orvano-executor` creates (spec 0053): Docker only through `docker-socket-proxy`, every create body from `SandboxPolicy` and checked against the canonical one, each project on its own internal network with no DNS, and egress only through the executor's proxy with its allowlist and denied ranges. Any change that widens that wall needs a spec and a test in `Orvano.Executor.Tests` that proves the new edge.
- A webhook (spec 0057) reaches only its own project's events, through the same body realtime sends a server key (`EventBodies`), signed in the Standard Webhooks format. Every outbound request to a tenant's URL goes through `GuardedConnector` (`Orvano.Infrastructure/Outbound/`): one lookup, every address checked by `OutboundAddressRule`, a connect only to a checked address, no proxy and no redirect; in the Webhooks module only `WebhookSender` makes an `HttpClient` (`OutboundGuardAllowListTests`). A change that widens what the guard allows needs a spec.
- An endpoint that acts in a project carries `.RequiresProject()` (the project comes from the `Orvano-Project` header; the exceptions are `file.serve`, spec 0043, a link that names its project in its path and carries `.ServedByUrl()`, and the two `email_unsubscribe` operations, spec 0054, anonymous `client` operations whose signed token names the project); a module with project rows removes them when `project.deleted` arrives, and a job that works for one project calls `IProjectDirectory.HoldAsync` first so the project cannot be deleted under it (spec 0012).
- Every event needs its audit row (spec 0014): write it in the event's transaction with the same `action` (the event type) and the same `occurred_at`, and build its `diff` only with `AuditDiff` (`Orvano.Infrastructure/Audit/`). Every test host checks this on dispose (`AuditCoverage`); a test only event type goes on `AuditCoverage.ProbeTypes`, or the test calls `AuditCoverage.Skip(reason)`.
- `core.audit_events` is append only (triggers refuse every update, truncate and delete, for every role) and only `Orvano.Infrastructure/Audit/`, the audit writer, `CoreDbContext.cs` and the core migrations may name it (`AuditTableAllowListTests`, spec 0014). Old rows leave only through `core.trim_audit_events`, never younger than 90 days.
- Strict: nullable on and all warnings as errors in C#; TypeScript `strict` with no `any`.
- Document public APIs: XML docs on public types in `Orvano.Wire` and `Orvano.Contracts` and on every endpoint. Validate every options class at startup (`ValidateOnStart`).
- Console screens meet WCAG AA. Conventional commits (`feat(auth): add sign in`).
- Done means: unit and integration tests pass against real Postgres (Testcontainers), new endpoints have contract tests, SDKs regenerated, a docs page with a compiling sample, no secrets in code, no TODO without an issue link.

## Tooling (installed by `/develop tooling`, feature 2)

- Lint and format: `.editorconfig`, built in .NET analyzers at the latest recommended level, `dotnet format`; ESLint (Next config) and Prettier for `console/` and `website/`.
- Before each commit: format and lint the staged files only. The full build, typecheck and tests run in CI.
- CI: GitHub Actions in `.github/workflows/` on every push to main and every pull request: build, the contract check (`contract export --check`), lint, test, `pnpm -r build`, both container images (amd64 and arm64, not pushed), the Compose smoke test (`deploy/smoke-test.sh`) and the sandbox isolation and escape suites again under gVisor (`sandbox-gvisor`, spec 0053). A pull request runs only the jobs its changed files need: `.github/scripts/ci-changes.sh` maps paths to jobs, so a new input of a job (a file a build or test reads) goes in its list there. A skipped job counts as passed, so the job names stay the required checks' names.
- Releases (spec 0029): a `vX.Y.Z[-pre]` tag runs `.github/workflows/release.yml`, which builds everything with that one version and publishes only after approval in the `release` environment; a manual run or a pull request touching the release files is a dry run. The scripts are `.github/scripts/release-*.sh` (tests: `bash .github/scripts/release-test.sh`), the CI job `release-check` lints every workflow with `actionlint`, and `RELEASING.md` is the maintainer runbook. The repo keeps `0.3.0-dev` and the SDK manifests `0.0.0`; released numbers live only in tags and registries.

## Git

- integration: on
- branch prefix: feat/
- commit: per-milestone
- sign off: every commit carries `Signed-off-by` (`git commit -s`); the DCO check in CI fails the pull request otherwise

## Agent skills

Installed skills are area specific and listed in each area's AGENTS.md below.
MCP servers: Aspire (recommended, `aspire agent init --mcp`), Playwright (recommended, `claude mcp add playwright npx @playwright/mcp@latest`)
Candidates found by `/architect`, not installed (read before trusting): `aaronontheweb/dotnet-skills@efcore-patterns`, `astrolicious/agent-skills@astro`

## Context files

- [server/AGENTS.md](server/AGENTS.md): .NET server, module and reference rules, Aspire, tests
- [cli/AGENTS.md](cli/AGENTS.md): Native AOT CLI, MIT, `Orvano.Wire` only
- [console/AGENTS.md](console/AGENTS.md): Next.js static export dashboard, design system and mockups
- [website/AGENTS.md](website/AGENTS.md): Astro Starlight docs site
- [deploy/AGENTS.md](deploy/AGENTS.md): Compose, Caddy and Dockerfiles for self hosters
- [tools/AGENTS.md](tools/AGENTS.md): the SDK generator (`Orvano.SdkGen`), its templates and fixture contract, the SDK test server and the private alpha gate (`tools/alpha-gate/`)
- [sdks/AGENTS.md](sdks/AGENTS.md): the TypeScript and Dart SDK packages, hand written seam plus generated folders
- [examples/next/AGENTS.md](examples/next/AGENTS.md): the Next.js sample app for the `orvano/next` helpers, and its Playwright suite
- [examples/flutter/AGENTS.md](examples/flutter/AGENTS.md): the Flutter sample app for `orvano_flutter` on iOS and Android

_Drafted by /audit from the repo, worth a quick human pass. Edit freely: once a line stops matching this draft, later runs treat it as curated and will flag rather than overwrite it._
