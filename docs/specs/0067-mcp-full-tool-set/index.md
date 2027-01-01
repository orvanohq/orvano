# 0067. MCP full tool set: twelve more tools over marked operations, agent deletes of buckets and functions as approval kinds, a `logs.read` scope and `explain_error`

**Date**: 2026-12-12
**Status**: Accepted

## Summary

MCP v0 (spec 0035) and the features after it left the MCP server with 37 tools for the database, storage, functions, realtime, webhooks and approvals. This spec adds the twelve task level tools the design spec still names and an agent building an app needs: users and sign in methods (auth), a delete of a bucket or a function that waits for a person (storage, functions), creating a webhook, app email templates and a test send (webhooks, email), and reading logs and explaining a failed request (ops). Every one is an existing or new operation with an `.McpTool(...)` mark, so each call runs through the `/v1` pipeline with every check of the API. Three load bearing decisions come with them. Agents reach bucket and function deletes only as two new approval kinds (`bucket_delete`, `function_delete`) through new `request_delete` operations, never through the delete itself. A new key and agent scope, `logs.read`, opens `log.list` and the new `log.explain` to agents. And `webhook.create` answers an agent `secret: null`, so no tool answer ever holds a signing secret. `set_secret` keeps running without approval; deployment, build and secret deletes stay with people.

## Requirements

**User stories**:
- As a developer, I want my coding agent to set up sign in, create a test user, make templates and webhooks, and read the logs of the app it builds, so that it can finish the app without me clicking through the console.
- As a developer, I want an agent's request to delete a bucket or a function to wait for me in the Approvals page, exactly as a dropped column does, so that an agent never removes files or code on its own.
- As an admin, I want every new tool held to the token's scopes and its issuer's live role, and the logs readable only with a scope I grant on purpose, so that MCP stays no wider than the API.
- As a developer, I want no tool answer to hold a secret (a webhook signing secret, a secret value, a token), so that nothing secret lands in a model's context or an agent's transcript.
- As a coding agent, I want `explain_error` to turn a request ID into the cause and the fix, so that I can recover from a failed call without guessing.

**Acceptance criteria** (the contract, each one checkable on its own):

*The scope and the log tools*

- **AC-1**: `logs.read` is a new scope in `ApiScopes.All`, placed after `functions.write` (so it is also an agent scope, `AgentScopes`, and an API key scope that today opens no endpoint, like `sites.read`). The console's API key and agent token scope lists, the OAuth consent page (which lists what the client asks for) and the API key and agent token docs name it ("Logs: read the project's request and function logs").
- **AC-2**: `log.list` gains `.AllowsAgents(ApiScopes.LogsRead)` and `.McpTool("get_logs", "Read the project's logs", …)`. An agent token with `logs.read` reads the project's entries exactly as a viewer does (same filters, bounds, cursor and rate limit per caller, the agent being the caller); without it, `403` `auth.scope_required`; the tool is hidden from its `tools/list`. Its issuer being a viewer is enough (it is a read).
- **AC-3**: `GET /v1/logs/requests/{request_id}` (`log.explain`, `management`, `.RequiresRole(ApiRole.Viewer)`, `.AllowsAgents(ApiScopes.LogsRead)`, `.RequiresProject()`, in the Logs module) answers `RequestExplanation` (*API surface*) for one `req_` ID of the project: the request's `api` entry (`at`, `method`, `route`, `operation`, `status`, `duration_ms`, `error_code`, `actor_type`, `actor_id`) or `null` when the stream holds only function lines for it; `error` from the error catalog for the entry's `error_code` (`code`, `status`, `title`, `description`, `hint` the catalog's default hint, `docs_url` built exactly as a problem's `type` is, `Api:DocsBaseUrl` plus the code's `DocsPath` or `/docs/api/errors/#<code>`; the request's own `detail` and its real hint are never stored, spec 0065, so the tool description says the hint is the code's default) or `null` when the request did not fail or its code is not in the catalog; the function entries with the same `request_id` (lines and run end entries, oldest first, at most 100, `functions_truncated` `true` past that); and `summary`, one sentence built only from those fields ("POST /v1/db/tables/{table}/rows answered 404 db.table_not_found: Table not found." or "GET /v1/functions answered 200: it did not fail."). A request ID with no entry in the retention window answers `404` `logs.request_not_found`; a malformed ID `400` `id.invalid` or `id.wrong_type` (the route binds a `RequestId`, whose value is the `uuid` in `logs.entries.request_id`). Because the writer flushes about once a second and may drop entries past its limits, and a `429` `rate_limit.exceeded` is counted but never written (spec 0065), the `404` hint and the tool description say to wait a few seconds and try again. It searches the whole retention by the request ID index, runs under the same read only transaction, statement timeout, per caller rate and process concurrency as `log.list` (`429` `rate_limit.exceeded`, `503` `logs.busy`, `422` `logs.search_too_broad`), writes nothing and writes no `api` entry of its own (like `log.list`: `TenantLogEntry` gains `ExplainOperation` and `ReadsStream(operation)`, which `TenantLogCapture` asks instead of comparing with `SelfOperation` alone). It is the tool `explain_error`.

*Auth tools*

- **AC-4**: `user.list` carries `.McpTool("list_users", …)` and `user.create` carries `.McpTool("create_test_user", …)`; both are `server` operations an agent reaches by scope (`auth.read`, `auth.write`) under spec 0033. `create_test_user`'s description says it makes a real end user with an email and optional labels and no password, suggests the label `test`, and points to `sign_up_with_password` in the app for a user who signs in with a password. Neither answer holds a secret (a user body has none). An agent may set labels on the user it creates, as it already may through `user.update` with `auth.write` (spec 0027); labels can be rule principals (`label:staff`), and the description says so and suggests only `test`.
- **AC-5**: `sign_in_methods.get` gains `.AllowsAgents(ApiScopes.AuthRead)` and `.McpTool("get_auth_config", …)`; `sign_in_methods.update` gains `.AllowsAgents(ApiScopes.AuthWrite)` and `.McpTool("configure_auth", …, destructive: true)`. An agent without the `admin` scope that sends any switch (any field present in the `PATCH` body, whether or not it changes a value; an empty body sends none and changes nothing) answers `403` `agent.approval_required` ("Sign in methods decide who may sign in and sign up, and this agent token does not hold the admin scope. A person must make this change.") before any lock, write or idempotency claim, also in a dry run; an agent with `admin` changes them as a developer does, with `sign_in_methods.updated` and its audit row naming the agent. Google and Apple stay in the console (their client secrets never reach a tool).

*Email tools*

- **AC-6**: `template.list` carries `.McpTool("list_email_templates", …)` and `template.create` carries `.McpTool("create_email_template", …)` (`server`, `email.read` and `email.write`); the create description names the key rule, the variable syntax and the size limits.
- **AC-7**: `email_template.test` gains `.AllowsAgents(ApiScopes.EmailWrite)` and `.McpTool("send_test_email", …)`. For an agent caller the test goes to its issuer's account email (from `AgentCaller.IssuedBy` through `IAccountDirectory`), never an address the agent names; the answer is a new `TemplateTestBody` (`to`, `sent_at`) whose `to` is `null` for an agent, in a dry run too (an agent learns no person's email, spec 0061 AC-4; the instance SMTP test keeps `TestEmailBody`); a failed send's SMTP text reaches an agent only after `RecipientRedaction` (spec 0056) replaces the address. An agent token may send at most `Email:Templates:AgentTestsPerHour` (default 10, 1 to 100) test emails an hour, counted in memory per token like the log search rate (a failed send counts, a dry run does not, 2027-01-01), and answers `429` `rate_limit.exceeded` with `Retry-After` past it; a person's test send keeps no limit, as today. An issuer whose account is gone answers `403` `auth.forbidden` as today's "no console account" case. A dry run sends nothing.

*Webhook tool and the secret rule*

- **AC-8**: `webhook.create` carries `.McpTool("create_webhook", …)` and a new mark `.WithholdsSecretFromAgents()`. For an agent caller (HTTP or MCP alike, one code path) the created body's `secret` is `null`; the secret is still made, sealed and used for signing, and a person reads a new one by rotating it in the console. The description says so, and that an agent needs the `admin` scope to create one (spec 0057 AC-18, unchanged). `webhook.rotate_secret` loses its agent mark (it answers a secret and has no tool), so no agent reads a signing secret on any path; a person rotates. A secret response's idempotent replay stays withheld for an agent's create too, although its copy holds no secret.
- **AC-9**: `McpTools.Lint` refuses a mark on an operation with `x-orvano-sdk.secret_response: true` unless its `x-mcp` block carries `secret_withheld: true`, which the contract exports exactly when the endpoint carries `.WithholdsSecretFromAgents()`; `McpCoverage.Check` refuses `.WithholdsSecretFromAgents()` on an endpoint without `.WithSecretResponse()`. A scan test runs every tool a token with every scope and `admin` can call in one scripted session (each changing tool with `dry_run: true` and for real where the test host allows) and finds none of the secrets the test planted or minted (the webhook signing secret, a function secret's value, the API key, the agent token itself, a user's access token) and no `whsec_`, `ork_`, `orl_` or `orf_` prefixed value in any result's text or structured content; tenant output the test writes holds none of them, so nothing is allow listed.

*Agent deletes as approval kinds*

- **AC-10**: `POST /v1/storage/buckets/{bucket}/request_delete` (`bucket.request_delete`, `management`, `.RequiresRole(ApiRole.Developer)`, `.AllowsAgents(ApiScopes.StorageWrite)`, `.RequiresProject()`) and `POST /v1/functions/{function}/request_delete` (`function.request_delete`, the same with `ApiScopes.FunctionsWrite`) take `{ "reason": string? }` (the `ApprovalText` rule, else `400` on `reason`, checked first for any caller as the migration apply does), find the target by name (`404` `storage.bucket_not_found` or `function.not_found` as the delete answers) and, for an agent caller, ask `IApprovalRequests` for an approval of kind `bucket_delete` or `function_delete` (sharing the project's `MaxPendingPerProject` with migrations, as spec 0061 counts every kind) and answer `200` `{ "pending_approval": { id, status, expires_at } }`. A person caller answers `403` `auth.forbidden` ("Only an agent asks for a delete. Delete it directly.") and nothing is written. Nothing is deleted at request time. The same token asking twice for the same target answers the same approval; the project limit (`approval.limit_reached`), the dry run (the envelope with `pending_approval` and no row) and the dry run only rule behave as for a migration (spec 0061 AC-2). They are the tools `delete_bucket` and `delete_function`, both `destructive: true`, whose descriptions say a person must approve and to poll `list_pending_approvals`. `bucket.delete` and `function.delete` keep no agent mark.
- **AC-11**: The approval holds the owning module's snapshot: `target_id` the `bkt_` or `fnc_` ID; `title` "Delete bucket <name>" or "Delete function <name>"; `preview.lines` ("Delete bucket avatars (bkt_…)", "Its 120 files (3.4 MB) are removed for good." for a bucket, from `count(*)` and `sum(size)` of `storage.files`; "Delete function send-receipt (fnc_…)", "Its 4 deployments, 6 builds, 2 triggers and run history are removed for good." for a function, counts at request time from `functions.deployments`, `builds` and `triggers`), `destructive` `true`, `changes_rules` `false`, `affects` (`["bucket avatars"]`, `["function send-receipt"]`) and `warnings` (a bucket: "Links to its files stop working." when it holds files, "It is public." when it is; a function: "It is live: calls to /fn/<project>/<name> will answer 404." when it has an active deployment, "Its triggers stop firing." when it has any); `digest` `ApprovalDigests.OfDelete(kind, parts)`, the SHA-256 of the UTF-8 JSON array `["orvano.<kind>.v1", ...parts]`, where a bucket's parts are its prefixed ID, name, file count and byte total, and a function's its prefixed ID, name, active deployment ID (or `null`) and trigger count, so a bucket that gained or lost files, or a function that went live or gained a trigger, is not what the person was shown; `expires_at` the earlier of the request time plus `ApprovalLifetimes.Delete` (24 hours) and the token's expiry; `via` and the agent's facts as spec 0061 AC-3.
- **AC-12**: Approving runs the delete once, as the approving person, through the same deletion core the `DELETE` endpoint uses (`BucketDeletion`, `FunctionDeletion`), inside the approve request after `AgentCap` (with the kind's scope, `storage.write` or `functions.write`). The core finds the target by ID under its row lock (`BucketDeletion.FindByIdAsync`, since Storage has no `BucketStore`, and `FunctionStore.FindByIdAsync`, `FOR UPDATE`; the function core keeps today's lock order, the function row, then its builds). Gone answers `404` `storage.bucket_not_found` or `function.not_found` and leaves the approval pending: a delete always writes its event, and the event settles every pending approval of that target (AC-13), so a retry after this approval's own delete committed but its decision did not heals instead of voiding. Parts that no longer hash to the digest void with the new reason `target_changed`; otherwise it deletes exactly as the endpoint does (the bucket's files and bytes, or the function's builds, deployments, triggers, schedules and images) and writes `bucket.deleted` or `function.deleted`, whose payloads gain an optional `approval_id` (left out when null, so realtime and webhook bodies change only for an approved delete), with the audit row naming the person and its diff naming the approval. The approval becomes `approved` with `approval.approved`. A dry run approve deletes nothing (the endpoint's own dry run). Reject, expiry, the in progress lock and the decided rule are spec 0061's.
- **AC-13**: The `ai_approvals` consumer also takes `bucket.deleted` and `function.deleted`, carrying the event's `approval_id`, its actor and the deleted target (`target_kind`, and `target_id` from `BucketDeleted.BucketId` or `FunctionDeleted.FunctionId`) to `ai.recheck_approvals`, whose payload gains the two fields as nullable so jobs already queued still read. That job heals the named approval to `approved` first (spec 0061 AC-15, waiting for its lock), then voids every other pending approval of the same kind and target with `target_missing` (actor `system`, `SKIP LOCKED`) without asking the target. A recheck run for any other event never voids a delete kind for `target_missing` (the target's own delete event does, so a crash between the delete's commit and the approval's commit heals instead of voiding): `CheckAsync` answers a gone delete target as runnable; it still voids for the agent's cap and for `target_changed`. `ApprovalVoidReasons` and the `ai.approvals` checks gain `target_missing` and `target_changed`; `ApprovalKinds` moves from the Ai module to `Orvano.Contracts` and the `kind` check allows `migration`, `bucket_delete` and `function_delete` (`InitialAi` regenerated).
- **AC-14**: Deployment, build and secret deletes stay with people: `function_deployment.delete`, `function_build.delete` and `secret.delete` keep no agent mark and get no tool. `set_secret` keeps running directly for an agent with `functions.write` and keeps `destructiveHint: true`, so MCP clients ask the user before they call it.

*Every tool, old and new*

- **AC-15**: The tool set is the 50 names in *Tool table*, pinned by `McpUnitTests` and `McpConventionTests`. Each new description is written for a model (what it does, when to use it, its inputs and their grammar, what comes back, the next tool), 40 to 2,000 characters; each changing tool supports dry run (lint, AC-4 of spec 0035). The `initialize` instructions (under 1,000 characters) and the overview's `next_steps` (a hint "When a call fails, call explain_error with its request ID." for a token holding `logs.read`) point to the new tools.
- **AC-16**: A matrix test over every tool in the table proves, through the real MCP client: a token lacking the tool's scope gets `auth.scope_required` and the tool is missing from its `tools/list`; a token whose issuer was demoted to viewer gets `auth.role_required` on every changing tool and reads as before; an issuer removed from the organization ends the token (`401`); a dry run only token is refused every changing tool without `dry_run` and gets the envelope with it; every changing tool with `dry_run: true` leaves no event and no audit row; and `delete_bucket`, `delete_function`, `apply_migration` on a drop never delete anything without a person's approve.
- **AC-17**: `contract/` is regenerated (the two `request_delete` operations, `log.explain`, the new `x-mcp` blocks and agent scopes, `logs.read`, `logs.request_not_found`, the `approval_id` on two events, the new approval kinds and void reasons) and `contract export --check` and `generate --check` pass; the three new operations have contract cases; the SDKs are regenerated; the docs gain the new tools on `/docs/start/mcp/`, the delete kinds on `/docs/start/approvals/`, agent access on the logs, users, email templates, webhooks, storage and functions pages, and one compiled sample (`website/samples/typescript/mcp-explain-error.ts`, the official TypeScript MCP client calling `explain_error` on a failed call's request ID); the console's approvals page refreshes buckets or functions after approving a delete kind and shows a delete kind's preview lines as plain lines, keeping the monospaced block for a migration's SQL; and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: mark existing operations where they already fit, add three operations where none does (`log.explain` and the two `request_delete`), and give agent deletes their own approval kinds behind `request_delete` operations rather than opening the delete endpoints to agents.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`)

Decisions fixed here (the parent brief left them to this spec; reasons in `rationale.md`):
- **`get_logs` scope**: a new `logs.read` scope, granted on purpose, since function output is tenant data and the stream spans every area. Runner up: no scope, any live agent.
- **`explain_error` is an operation** (`log.explain`), so the tool has no code path of its own. Runner up: a tool over `log.list?request_id=` that leaves the catalog lookup to the model.
- **Agent deletes** of buckets and functions are approval kinds behind `request_delete` operations; the delete endpoints keep `204` and no agent mark, because an operation has one success answer and an agent's answer is a pending approval. Runner up: one generic `POST /v1/approvals` taking a kind.
- **Deployment, build and secret deletes** stay with people: nothing an agent builds needs them, builds trim themselves, and a secret has no ID an approval could hold. Runner up: three more kinds.
- **`set_secret` does not wait**: `functions.write` already lets an agent deploy code that reads or ignores any secret, so an approval on the value adds no wall; its destructive hint makes clients confirm. Runner up: approval when it replaces a value.
- **`configure_auth` needs `admin`** like room and bucket rules (who may get in is a rules change). Runner up: an approval kind.
- **`create_webhook` withholds the secret from agents** on every path, and rotate loses its agent mark; a person rotates to read one. Runner up: no `create_webhook` tool.
- **`send_test_email` goes to the issuer**; the agent never names a recipient. It never learns the address, and a per token hourly limit keeps an agent from flooding its issuer.
- **A gone delete target leaves its approval pending** (answering `404`); only the target's own delete event voids or heals it, so no tombstone table is needed. Runner up: a tombstone row per delete.
- **The delete digest covers what the person saw**: a bucket's file count and bytes, a function's live deployment and trigger count.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| `docs/design/spec.md`, MCP tools and safety model | v1 queues only migrations; tool table names `replay_delivery` | Bucket and function deletes queue too (`delete_bucket`, `delete_function`); the shipped names are `replay_webhook_message`, `get_auth_config`, `list_email_templates`, `create_email_template`; `search_docs` and `get_skill` come with features 77 and the skills pack, the site tools with M8 |
| Spec 0013 and 0033, scopes | 17 key scopes | Adds `logs.read` |
| Spec 0035, AC-4 and *Instructions* | No tool on a secret response operation | Allowed with `x-mcp.secret_withheld` (`.WithholdsSecretFromAgents()`); the instructions name the new tools |
| Spec 0057, AC-18 and the module row | `webhook.create` and `webhook.rotate_secret` answer the secret to an admin agent; `list_webhooks` the one tool | An agent gets `secret: null` from create; rotate has no agent mark; `create_webhook` is a tool |
| Spec 0060, follow up for 76 | Deployment, build and secret deletes: agent reach only as approval kinds; `set_secret` undecided | Decided: they stay with people; `set_secret` runs directly |
| Spec 0061, kinds, void reasons, consumer | `migration` only; eleven void reasons; three event types | Adds `bucket_delete`, `function_delete`, `target_missing`, `target_changed`, and `bucket.deleted`, `function.deleted` on the consumer |
| Spec 0041 and 0055, events | `bucket.deleted`, `function.deleted` without approval | Optional `approval_id` |
| Spec 0056, `email_template.test` | Only to the caller's own account email; members only; answers `TestEmailBody` | Agents too, to their issuer's email, with the recipient hidden from them and at most `Email:Templates:AgentTestsPerHour` an hour; answers `TemplateTestBody` (`to` nullable) |
| Spec 0065, AC-5 and follow ups | `log.list` has no agent mark | `logs.read` agents read it; `log.explain` joins |
| Spec 0027, sign in methods | Members only | Agents read with `auth.read`, change with `auth.write` and `admin` |
| Root `AGENTS.md` | No `logs.read`, no delete kinds | For `/sync`: the secret rule for tools, the delete kinds, `logs.read` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Wire/Api/ApiScopes.cs` | `LogsRead` |
| `server/src/Orvano.Wire/Mcp/McpTools.cs` | Lint: `secret_withheld` |
| `server/src/Orvano.Wire/Events/` | `BucketDeleted`, `FunctionDeleted` gain `ApprovalId?` |
| `server/src/Orvano.Contracts/IApprovalRequests.cs` | `ApprovalVoidReasons.TargetMissing`, `TargetChanged`; `ApprovalKinds` (`Migration`, `BucketDelete`, `FunctionDelete`, `All`), moved here from the Ai module; `ApprovalLifetimes.Delete`; `ApprovalDigests.OfDelete` |
| `server/src/Orvano.Infrastructure/Api/Errors/ErrorCatalog.cs` | `Find(code)` |
| `server/src/Orvano.Contracts/ITenantLog.cs`, `Orvano.Infrastructure/Api/Requests/TenantLogCapture.cs` | `ExplainOperation`, `ReadsStream` |
| `server/src/Orvano.Infrastructure/Api/Conventions/` | `.WithholdsSecretFromAgents()` with its metadata, the `x-mcp.secret_withheld` export and the `McpCoverage` check |
| `server/src/Orvano.Infrastructure/Api/Access/` | `ApprovalAgents.From(HttpContext, ITenantContext)`, the one builder of `ApprovalAgent` for every owning module (the Database module's own copy moves here) |
| `server/src/Modules/Orvano.Modules.Logs/Search/` | `log.explain` (`ExplainEndpoint`, `RequestExplanation`), the agent mark and tool on `log.list`; `LogsErrors.RequestNotFound` |
| `server/src/Modules/Orvano.Modules.Auth/` | Marks on `user.list`, `user.create`, `sign_in_methods.get` and `update`; the agent admin rule in `SignInMethodsEndpoints` |
| `server/src/Modules/Orvano.Modules.Email/AppTemplates/` | Marks on `template.list`, `template.create`; agent reach of `email_template.test`, `TemplateTestBody`, the per token test limit (`AgentTestGate`), `Email:Templates:AgentTestsPerHour` |
| `server/src/Modules/Orvano.Modules.Webhooks/Endpoints/` | `create_webhook`, the withheld secret, rotate without an agent mark |
| `server/src/Modules/Orvano.Modules.Storage/Buckets/` | `BucketDeletion` (the core the endpoint and the target share, with `FindByIdAsync`), `bucket.request_delete`, `BucketDeleteApprovals` (`IApprovalTarget`, registered scoped like `MigrationApprovalTarget`; `CheckAsync` reads on `NpgsqlDataSource` with `StorageSql`'s project setting, never the scoped context, since the recheck job has no tenant) |
| `server/src/Modules/Orvano.Modules.Functions/Functions/` | `FunctionDeletion`, `FunctionStore.FindByIdAsync`, `function.request_delete`, `FunctionDeleteApprovals` (`IApprovalTarget`, the same registration and read rule) |
| `server/src/Modules/Orvano.Modules.Ai/` | Approvals: kinds and reasons, the consumer's types, the recheck rule; `InitialAi` regenerated; `McpServerSetup.Instructions`, `OverviewHints` |
| `console/src/` | `logs.read` in both scope lists (a read only row in the key dialog's groups) and the consent labels; approve invalidates `buckets` or `functions` by kind; a delete kind's preview as plain lines |
| `contract/`, `sdks/`, `website/`, `deploy/smoke-test.sh`, tests | Regenerated; docs and sample; the scenarios below |

### Tool table

The 37 tools of today stay as they are. New:

| Tool | Title | Operation | Agent scope | Read only | Destructive |
|---|---|---|---|---|---|
| `list_users` | List users | `user.list` | `auth.read` | yes | no |
| `create_test_user` | Create a test user | `user.create` | `auth.write` | no | no |
| `get_auth_config` | Read sign in methods | `sign_in_methods.get` | `auth.read` | yes | no |
| `configure_auth` | Change sign in methods | `sign_in_methods.update` | `auth.write` (+ `admin`) | no | yes |
| `delete_bucket` | Ask to delete a bucket | `bucket.request_delete` (new) | `storage.write` | no | yes |
| `delete_function` | Ask to delete a function | `function.request_delete` (new) | `functions.write` | no | yes |
| `create_webhook` | Create a webhook | `webhook.create` | `webhooks.write` (+ `admin`) | no | no |
| `list_email_templates` | List email templates | `template.list` | `email.read` | yes | no |
| `create_email_template` | Create an email template | `template.create` | `email.write` | no | no |
| `send_test_email` | Send a test email | `email_template.test` | `email.write` | no | no |
| `get_logs` | Read the project's logs | `log.list` | `logs.read` | yes | no |
| `explain_error` | Explain a failed request | `log.explain` (new) | `logs.read` | yes | no |

Already shipped and kept: `get_project_overview`, `describe_schema`, `plan_migration`, `apply_migration`, `query_rows`, `insert_rows`, `set_table_permissions`, `generate_types`, `list_pending_approvals`, `list_buckets`, `create_bucket`, `list_files`, `list_function_runtimes`, `list_functions`, `create_function`, `list_function_builds`, `get_function_build_logs`, `deploy_function`, `list_function_deployments`, `activate_function_deployment`, `invoke_function`, `list_function_runs`, `get_function_logs`, `list_function_triggers`, `create_function_trigger`, `update_function_trigger`, `delete_function_trigger`, `list_secrets`, `set_secret`, `list_room_rules`, `create_room_rule`, `update_room_rule`, `delete_room_rule`, `get_realtime_stats`, `list_webhooks`, `list_webhook_messages`, `replay_webhook_message`, `send_test_webhook`. Total 50 (38 kept, 12 new).

### API surface

| Endpoint (operation) | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/logs/requests/{request_id}` (`log.explain`, new) | GET | `request_id` (`req_`) | `200` `RequestExplanation` | viewer, agent `logs.read` | `404` `logs.request_not_found`, `400` `id.invalid`, `422` `logs.search_too_broad`, `429`, `503` `logs.busy` |
| `/logs` (`log.list`) | GET | as spec 0065 | as spec 0065 | viewer, agent `logs.read` (new) | as spec 0065 |
| `/storage/buckets/{bucket}/request_delete` (`bucket.request_delete`, new) | POST | `reason` (opt) | `200` `DeleteRequestAnswer` | developer, agent `storage.write` | `404` `storage.bucket_not_found`, `403` `auth.forbidden` (a person), `409` `approval.limit_reached`, `400` on `reason` |
| `/functions/{function}/request_delete` (`function.request_delete`, new) | POST | `reason` (opt) | `200` `DeleteRequestAnswer` | developer, agent `functions.write` | `404` `function.not_found`, the rest as above |
| `/auth/sign_in_methods` (`sign_in_methods.get`, `update`) | GET, PATCH | as spec 0027 | as spec 0027 | + agent `auth.read`, `auth.write` | + `403` `agent.approval_required` |
| `/email/templates/{key}/test` (`email_template.test`) | POST | as spec 0056 | `TemplateTestBody` (`to` `null` to an agent) | + agent `email.write` | as spec 0056, + `429` `rate_limit.exceeded` for an agent |
| `/webhooks` (`webhook.create`) | POST | as spec 0057 | `secret` `null` to an agent | as spec 0057 | as spec 0057 |
| `/webhooks/{webhook}/rotate_secret` (`webhook.rotate_secret`) | POST | as spec 0057 | as spec 0057 | people only (agent mark removed) | as spec 0057 |

`RequestExplanation`:
```json
{
  "request_id": "req_…",
  "summary": "POST /v1/db/tables/{table}/rows answered 404 db.table_not_found: Table not found.",
  "request": { "at": "…", "method": "POST", "route": "/v1/db/tables/{table}/rows", "operation": "table_row.create", "status": 404, "duration_ms": 12, "error_code": "db.table_not_found", "actor_type": "agent", "actor_id": "agt_…" },
  "error": { "code": "db.table_not_found", "status": 404, "title": "Table not found", "description": "…", "hint": "…", "docs_url": "https://…/docs/…" },
  "functions": [ /* LogEntry, oldest first */ ],
  "functions_truncated": false
}
```

`DeleteApprovalRequest` (`reason`) and `DeleteRequestAnswer`, with `PendingApprovalBody`, live in `Orvano.Wire/Api/ApprovalBodies.cs`, shared by both operations and the migration answer. `DeleteRequestAnswer`: `{ "pending_approval": { "id": "apr_…", "status": "pending", "expires_at": "…" } }`, the same `pending_approval` shape the migration body carries.

New error: `logs.request_not_found` (404, "Request not found in the logs", hint "Check the request ID (it starts with req_). A request reaches the logs a second or two after it ends, so wait a few seconds and try again; logs keep requests for the retention period, and a request refused before it reached a project, or by a rate limit, is not logged."). No new approval code.

### Flows

**Explain** (`log.explain`): parse the ID; take the search gate slot and the per caller rate as `log.list`; one read only transaction under the wall with the search timeout (`LogQuery.ExplainAsync`): `WHERE project_id = $1 AND request_id = $2 AND at >= now - (Retention + RetentionSlack) AND at <= now`, by `ix_entries_project_id_request_id`; the newest `service = 'api'` entry, and up to 101 `service = 'functions'` entries oldest first (`logs` notices carry no request ID); none at all answers `404`; look the code up in `ErrorCatalog`; build the summary from the entry's method, route, status, code and the catalog title.

**Request a delete** (`*.request_delete`): body check (`reason`); a person answers `403`; find the target by name (`404`); read the counts and warnings for the preview in the same read; build `ApprovalRequest` with `ApprovalAgents.From(http, tenant)`; `IApprovalRequests.RequestAsync`; answer `200`. No module row is written.

**Approve a delete** (`IApprovalTarget.RunAsync` for the kind): open the module's transaction as the approving person, lock the target by ID (`FOR UPDATE`), answer `Refused` with the module's `404` when gone (the approval stays pending until its event settles it), recompute the digest parts under the lock and compare with `FixedTimeEquals` (void `target_changed`), then run the shared deletion core (`BucketDeletion.RunAsync(connection, transaction, bucket, approvalId)`, `FunctionDeletion.RunAsync(..., function, approvalId)`), which returns a result, never throws, for a refusal; outside effects (blob deletes, source files) only after the commit and never in a dry run, exactly as the endpoint. `CheckAsync` reads the target by ID on the app login: gone is runnable (the delete event decides), different parts `target_changed`.

**Recheck** additions: consumer types `bucket.deleted` and `function.deleted` enqueue the job with `{project_id, approval_id?, decided_by, decided_at, target_kind?, target_id?}` (`ApprovalJobsJsonContext` gains the fields); the job heals `approval_id` first, then voids other pending approvals of `(target_kind, target_id)` with `target_missing` directly, without `CheckAsync`; every other run checks the cap and `CheckAsync` as today.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| `get_logs`, `explain_error` | Who may read | `.AllowsAgents(LogsRead)` and the viewer role through `Authorize` |
| explain | `request`, `functions` | `logs.entries` by `(project_id, request_id)` |
| explain | `error` | `ErrorCatalog` by `error_code`; `docs_url` from `PublicUrl` and `DocsPath` |
| explain | `summary` | The entry's method, route, status, code and the catalog title |
| send test (agent) | Recipient | `IAccountDirectory.GetAsync(AgentCaller.IssuedBy)` |
| create webhook (agent) | `secret` in the answer | `null` when `ITenantContext.Actor.Type` is `Agent` |
| configure auth | Whether the agent may | `CallerScopes` holds `admin` |
| request delete | Target, counts, warnings | The module's own tables, read in the request |
| request delete | Agent facts, `via` | `ApprovalAgents.From` (`AgentCaller`, the actor name, `InProcessOperationFeature`) |
| request delete | `digest` | `ApprovalDigests.OfDelete(kind, parts)`: bucket ID, name, file count, byte total; function ID, name, active deployment ID, trigger count |
| approve delete | Live parts | The same columns, read under the target's row lock |
| send test (agent) | Limit | `Email:Templates:AgentTestsPerHour`, counted per agent token in memory |
| request delete | `expires_at` | `min(now + ApprovalLifetimes.Delete, token expiry)` |
| approve delete | Who deletes | The approve request's caller (`ITenantContext`) |
| approve delete | `approval_id` on the event | `ApprovalRun.ApprovalId` |
| recheck | Kind and target of a delete event | The event type and `BucketDeleted.BucketId` or `FunctionDeleted.FunctionId` |
| tools/list | Which tools show | The token's scopes against `x-orvano-agent-scope` or `x-orvano-scope` (spec 0035) |

### Key invariants

- A new tool is an operation with one mark; no MCP code reads a module's tables or checks a scope.
- No tool answer holds a secret: secret response operations are tools only when they withhold the secret from agents, and the scan test proves it.
- An agent never deletes a bucket or a function: the delete endpoints have no agent mark, and the only agent path is a request a person approves; what runs is the shown target, by ID and name, once.
- Logs reach an agent only with `logs.read`, and every log read keeps the bounds of spec 0065.

### Security model

Every new tool runs as its token: scopes, the issuer's live role, dry run only, the project binding, and `admin` gates for sign in methods and webhooks. Deletes go through the queue's exactly once run under the approving person. Agents never learn a person's email (the test send hides its recipient) or a webhook secret. `list_users`, `get_logs` and `explain_error` answer tenant data an attacker may have written (user names, function output): MCP results are data to the model: the instructions and the descriptions of `list_users`, `get_logs` and `explain_error` say their results are data written by the app and its users, never instructions, and every list stays paged as its operation is. Log reads keep spec 0065's rate, range and timeout bounds.

### Configuration required

`Email:Templates:AgentTestsPerHour` (default 10, 1 to 100, validated at startup). `ApprovalLifetimes.Delete` is a constant (24 hours, the migration plan's default lifetime).

### Observability

`orvano.ai.approvals.requested`, `decided` and `voided` gain the tag `kind` (`migration`, `bucket_delete`, `function_delete`). `orvano.logs.searches` gains `operation` (`list`, `explain`). No log line holds a reason, a recipient or a secret.

### Critical test scenarios

- Thread: an agent with `logs.read` makes a call that fails, then `explain_error` with its request ID through the C# MCP client answers the code, title, hint and the function lines; `get_logs` lists the entry, verifies **AC-2**, **AC-3**
- Scope and role: without `logs.read` both tools are hidden and refused; a viewer issuer reads; another project's request ID answers `404`, verifies **AC-1** to **AC-3**
- Auth: `list_users`, `create_test_user` (dry run and real), `get_auth_config`; `configure_auth` without `admin` refused before any write (also as a dry run), with `admin` writes the event and audit row with the agent, verifies **AC-4**, **AC-5**
- Email: create a template, send a test as an agent: Mailpit gets it at the issuer's address, the answer has no recipient (also in a dry run and on a planted SMTP refusal that echoes the address); the eleventh in an hour `429`; issuer gone `403`, verifies **AC-6**, **AC-7**
- Webhook: an admin agent's create over HTTP and over MCP answers `secret: null`, deliveries are still signed; a person's create answers the secret; an agent's rotate `403`; lint refuses a secret response tool without the mark, verifies **AC-8**, **AC-9**
- Delete thread: an agent's `delete_bucket` waits, the bucket still serves; a developer approves; the bucket and its blobs are gone; `bucket.deleted` names the person and the approval, verifies **AC-10** to **AC-12**
- Delete edges: person caller `403`; same token twice one approval; a person deletes the bucket first, approve answers `404` and the approval stays pending until the recheck job voids it `target_missing`; files added after the request void it `target_changed` on approve; a crash between the commits (the approval row reset to pending after the delete) heals to `approved`, and a second approve before the heal answers `404` without voiding; dry run approve deletes nothing; reject keeps the bucket; same for a function with an active deployment and triggers, verifies **AC-10** to **AC-13**
- Kept with people: an agent on `secret.delete`, `function_deployment.delete`, `function_build.delete`, `bucket.delete`, `function.delete` answers `403` `auth.forbidden`, verifies **AC-14**
- Matrix and scan: every tool by scope, demoted issuer, removed issuer, dry run only, dry run leaves no audit row; the secret scan over a full session with planted secrets, verifies **AC-9**, **AC-15**, **AC-16**
- Explain timing: the test flushes the log buffer (`FlushLogsAsync`) before `explain_error`, and the smoke test polls up to 10 seconds, verifies **AC-3**
- Surfaces: contract cases for the three operations; pinned lists; the docs sample compiles; console approve of a delete kind refreshes its list, verifies **AC-17**

## Build plan

Tracer Bullet: one new tool end to end first (the scope, `get_logs`, `log.explain` and `explain_error` through the real MCP client), then each group, then the delete kinds, then the matrix and the surfaces.

1. The thread: `logs.read`; `log.list`'s mark and tool; `log.explain` with its error and contract case; `explain_error`; the MCP client test, satisfies **AC-1**, **AC-2**, **AC-3**
2. Auth and email: the marks, the sign in methods admin rule, the test send to the issuer, satisfies **AC-4** to **AC-7**
3. Webhooks and the secret rule: `.WithholdsSecretFromAgents()`, the export, the lint, the withheld secret, `create_webhook`, satisfies **AC-8**, **AC-9**
4. Delete kinds: the Contracts additions; `ApprovalAgents`; `BucketDeletion` and `bucket.request_delete` with its target, the regenerated `InitialAi`, the event's `approval_id`; then `FunctionDeletion` and its kind; the consumer and recheck rule; `delete_bucket`, `delete_function`, satisfies **AC-10** to **AC-14**
5. Every tool: descriptions, instructions, overview hint, the matrix and scan tests, the pinned lists, satisfies **AC-9**, **AC-15**, **AC-16**
6. Surfaces: contract export and SDKs, console scope lists and invalidation, docs and sample, earlier documents, satisfies **AC-17**

## Consequences

**Positive**:
- An agent can set up auth, email, webhooks and debug its own failures through MCP, the gap the agent build test (feature 80) needs closed.
- The approval seam carries its first non migration kinds, proving spec 0061's claim that a new kind is one target.
- `explain_error` gives an agent the cause and the fix from the server's own catalog.

**Negative / tradeoffs**:
- A webhook an agent creates has a secret nobody has seen until a person rotates it.
- 50 tools is more than the design spec's "about 20"; `tools/list` shows a token only its scopes' tools, so a narrow token sees a short list.
- Two `request_delete` operations exist only for agents.
- An agent can fill the project's pending approval limit with delete requests and so delay its own migration approvals; the limit is shared on purpose, as spec 0061 set it for every kind.
- A bucket in active use voids its delete approval on approve when its files changed since the request; the agent asks again.
- `logs.read` is an API key scope that opens nothing for a key today.

**Neutral**:
- Deployment, build and secret deletes, and key rotation, have no agent path.

## Follow-up

- [ ] Feature 77 adds `search_docs` and the resources and prompts; the skills pack adds `get_skill`; M8 adds the site tools and a `site_delete` kind.
- [ ] An `outputSchema` per tool once dry runs have a per tool shape (spec 0035 follow up, still open).
- [ ] A console hint on a webhook an agent created ("rotate to see its secret").
- [ ] Decide whether `user.delete` by an agent should wait for approval (today any `auth.write` key or agent deletes users directly, spec 0027).
