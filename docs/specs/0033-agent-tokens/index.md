# 0033. Agent tokens: a project bound, scoped, expiring `ora_` token that a person issues and that never acts beyond that person

**Date**: 2026-12-08
**Status**: Accepted

> Amended 2026-12-09 on rebasing onto [spec 0032](../0032-rows-api/index.md): the seven management row twins (`table_row.list`, `table_row.get`, `table_row.count` with `database.read`; `table_row.create`, `table_row.create_many`, `table_row.update`, `table_row.delete` with `database.write`) also carry `.AllowsAgents(...)`, so AC-10's list is fifteen operations and `orvano db rows` works with an agent token. An agent on a twin runs under the rules unless it holds `admin`, exactly as on the client row endpoints.

> Amended 2026-12-09 by [spec 0036](../0036-typed-models-sdk-queries/index.md): `schema.types` carries `.AllowsAgents(ApiScopes.DatabaseRead)`, so AC-10's list grows by one operation and an agent (or the MCP `generate_types` tool) can generate types.

> Amended 2026-12-09 by [spec 0035](../0035-mcp-server-v0/index.md): nineteen operations carry `.AllowsAgents`: with spec 0037's `schema.stats` and spec 0036's `schema.types`, `project.get_overview` (none) and `table.plan_rules` (`database.write`) join. `AgentCaller` gains `ExpiresAt`. The feature 39 follow up is done.

> Amended 2026-12-10 by [spec 0042](../0042-realtime-connection-events/index.md): `AgentTokenIdentifyStage`'s checks move into one method the stage and the socket's `ICredentialCheck` share; behaviour unchanged. `agent_token.revoked` and an expiry close the token's realtime connections.

> Amended 2026-12-12 by [spec 0061](../0061-approval-queue/index.md): AC-15 and *Apply refusal* change: an agent's apply of a destructive plan, or of a `set_rules` plan without `admin`, answers `200` with `pending_approval` and waits for a developer or admin to approve it (it then runs as that person, after the token, its scope and its issuer's role are checked again). `agent.approval_required` stays for the other modules' admin gates, with the hint "A person must make this change in the console, or give the agent a token with the admin scope where that is enough." `approval.list` and `approval.get` carry `.AllowsAgents()` and show an agent only its own token's approvals.

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): agent tokens may hold `logs.read`, and AC-10's list grows by the agent marks on `log.list`, `log.explain`, `sign_in_methods.get` and `.update`, `email_template.test`, `bucket.request_delete` and `function.request_delete`; `webhook.rotate_secret` loses its agent mark.

## Summary

This spec gives coding agents their own credential, so an agent never holds a server key or a person's CLI login. A person (a developer or admin) issues an agent token (`ora_…`) for one project, with a name (the agent's name), a list of scopes (named permissions such as `database.write`), an expiry (8 hours by default, 30 days at most) and an optional "dry run only" flag. The token is shown once, stored only as a hash, and can be revoked at any time. Every call it makes is checked twice: against its own scopes, and against the issuing person's current role, so it never does more than that person could do today. Without the `admin` scope it obeys the table permission rules like a signed out visitor. Every change it makes is written to the audit log under the agent's name. Building it means a new `Ai` module with one table, one pipeline stage, a few changes to the `Authorize` stage, seven endpoints, a console section, CLI commands, SDK support and a docs page.

## Requirements

**User stories**:
- As a developer, I want to hand my coding agent a token that works in one project, for a few hours, with only the scopes it needs, so that a leaked or misbehaving agent cannot reach anything else.
- As a developer, I want to give an agent a dry run only token first, so that I can watch what it would do before it can change anything.
- As an admin, I want every agent action in the audit log under the agent's name, and to see who issued each token, so that I can answer "who did this" after the fact.
- As an admin, I want an agent token to stop working when its issuer is removed, demoted, signs out everywhere or changes their password, so that a person's delegations never outlive their own access.
- As a coding agent, I want to read my own token's details and the audit events I caused, and to revoke my own token when I finish, so that I can check my work and clean up.
- As a contributor building the MCP server (39), OAuth for agents (74) and the approval queue (75), I want one identify stage, one mark that opens a `management` endpoint to agents, and one issuing service, so that I never write my own agent check.

**Acceptance criteria** (the contract, each one checkable on its own):

*Issuing and managing*

- **AC-1**: `POST /v1/agent_tokens` (`agent_token.create`) with `Orvano-Project`, a `name`, `scopes`, an optional `expires_in_seconds` and an optional `dry_run_only` (default `false`), from a developer or admin (console session or CLI login), answers `201` with `Location: /v1/agent_tokens/<id>`, the token body and `token`. The token matches `^ora_[0-9a-hjkmnp-tv-z]{48}$` and is made from 30 bytes of `RandomNumberGenerator`. The row holds the SHA-256 of the token's text, its last four characters and the issuing account (`issued_by`), never the token. One `agent_token.created` event and one audit row (actor the issuing account) are written in the same transaction.
- **AC-2**: A token appears only in the answer of the create that made it. With logs at `Debug`, across a create, a valid call, each kind of refused call and a revoke, no token and no token hash appears in a log line, another response body, `core.outbox_events`, `core.events`, `core.audit_events` or `core.idempotency_keys`. A retry of a create with the same `Idempotency-Key` answers `409` `idempotency.response_unavailable` and makes no second token. A dry run of a create answers the dry run envelope with `token: null` and leaves no row.
- **AC-3**: `name` follows the `DisplayName` rule (1 to 63 characters after trimming, no control characters), else `400` `request.validation_failed` on `name`. `scopes` holds 1 to 17 values, each from `AgentScopes.All` (the sixteen `ApiScopes` plus `admin`; `auth.forward_client_ip` is not among them); an empty list or an unknown value answers `400` on `scopes`, and the `detail` names each unknown value. Repeats are dropped and the list is stored in `AgentScopes.All` order. `expires_in_seconds` left out means `Ai:AgentTokens:DefaultLifetime` (8 hours); a value under 300 or over `Ai:AgentTokens:MaxLifetime` (30 days) answers `400` on `expires_in_seconds`; there is no "no expiry". One more live token than `Ai:AgentTokens:MaxLivePerProject` (100) answers `409` `agent_token.limit_reached`; revoked and expired tokens do not count.
- **AC-4**: `GET /v1/agent_tokens` answers a page of the project's live tokens, newest first, to any member; with `status=all` it also holds revoked and expired ones. `GET /v1/agent_tokens/{agent_token_id}` answers one token in any state. Each body carries `status` (`revoked` when `revoked_at` is set, else `expired` when `expires_at` is not later than now, else `live`), `revoked_reason`, and `issued_by` as `{id, name}`, where `name` is the account's current name, or `null` when the account no longer exists. A token of project A asked for with project B in the header answers `404` `agent_token.not_found`.
- **AC-5**: `DELETE /v1/agent_tokens/{agent_token_id}` (`agent_token.revoke`), from a developer or admin, answers `204`, sets `revoked_at` and `revoked_reason = 'person'`, and writes `agent_token.revoked` and its audit row. The very next request with that token, in any `orvano` process, answers `401` `agent_token.revoked`. A second revoke answers `204` and writes nothing. The row stays and is listed with `status=all` until the trim (AC-21).
- **AC-6**: The four `/v1/agent_tokens` operations are tagged `management`, carry `.RequiresProject()` and one role mark (reads `viewer`, changes `developer`), and carry no agent mark, so an agent token can never issue, list or revoke tokens there (`403` `auth.forbidden`). A viewer who sends a create or revoke gets `403` `auth.role_required`. Every `POST` and `DELETE` honors `Idempotency-Key` and `Orvano-Dry-Run`, and the create carries `.WithSecretResponse()`. `RoleCoverageTests` passes and `RoleMatrixTests` covers each operation.

*Calling with a token*

- **AC-7**: A request with `Authorization: Bearer <token>` of a live token whose issuer is still a member of the token's organization runs as that agent: the actor has type `agent`, the token's ID and its `name`; `ITenantContext` holds the token's organization and project; `CallerScopes` holds its scopes; `CallerRole` holds the issuer's role read on this request; every event and audit row the request writes names the agent as actor (`actor_type` `agent`, `actor_id` `agt_…`, `actor_name` the token's name); and the request counts in the `Api:RateLimits:Server` tier under `agent:<token ID>`.
- **AC-8**: A token that is not usable sets no caller. On an endpoint that is not anonymous: a value that breaks the format or matches no row answers `401` `agent_token.invalid`; a revoked token `401` `agent_token.revoked`; an expired one `401` `agent_token.expired` (its `detail` says when); a token whose issuer has no membership, or a membership in another organization, `401` `agent_token.issuer_inactive`. Each carries `WWW-Authenticate: Bearer error="invalid_token"`, the handler does not run, and the request counts against the anonymous rate limit of its address. After 60 lookups that found no token from one address (an IPv6 address counted by its `/64`) within one minute, a further token is not looked up and answers `429` `agent_token.lookups_limited` with `Retry-After`; only "no such token" counts. When the database cannot be reached during the lookup, the request answers `503` `service.unavailable` with `Retry-After: 5`. On an anonymous endpoint the token is not read.
- **AC-9**: An agent caller may call a `client` or `server` endpoint when it holds that endpoint's scope (spec 0013's marks, unchanged), and a `management` endpoint only when that endpoint carries the new mark `.AllowsAgents(<scope>)` or `.AllowsAgents()` and the agent holds that scope. Any other `management` endpoint answers `403` `auth.forbidden` ("An agent token may not call this endpoint. A person must do it in the console or the CLI."). A missing scope answers `403` `auth.scope_required` naming the scope. A caller of type `agent` with no `CallerScopes` is refused with `403` `auth.forbidden` on every endpoint that is not anonymous (fails closed).
- **AC-10**: This feature puts `.AllowsAgents(...)` on exactly these operations: `project.get` (none), `schema.get`, `table.get`, `migration.list`, `migration.get` (`database.read`), and `migration.plan`, `migration.discard`, `migration.apply` (`database.write`). `AgentCoverageTests` fails the build when an `.AllowsAgents` mark sits on an endpoint that is not `management`, has no role mark, is marked `.RequiresSession()`, has neither `.RequiresProject()` nor a `{project_id}` route parameter, or carries a `read` scope on `POST`, `PATCH` or `DELETE`.
- **AC-11**: The issuer caps the agent on every request. On a `management` endpoint the role mark is checked against the issuer's current role, and a refusal's `detail` says so ("This call needs the developer role or higher, and the person who issued this agent token is a viewer."). On any endpoint, a `POST`, `PATCH` or `DELETE` from an agent whose issuer is now a viewer answers `403` `auth.role_required`, except the self revoke (`agent_token.revoke_current`), which always works. Demoting the issuer takes effect on the token's next request; removing the issuer or deleting the account answers `401` `agent_token.issuer_inactive` on the next request. An agent on a `.RequiresSession()` endpoint answers `403` `auth.forbidden` ("An agent token may not call this endpoint. A person must do it in the console or the CLI.").
- **AC-12**: An agent caller with a `{project_id}` route value other than its own project answers `404` `project.not_found`; with an `Orvano-Project` header naming another project it answers `403` `project.mismatch` (spec 0013); with no header it runs in its own project. When both the route and the header are wrong, the route check answers (it runs first, in `Authorize` order 100, before the project stage at 200); the header is judged after the role and scope steps, as for keys today.
- **AC-13**: Permission rules: an agent without `admin` opens tenant SQL under rules with claims `{"type":"agent"}`, so it matches `any` and `guests` and no user principal; an agent with `admin` runs under bypass (spec 0030, `PermissionScopes.Admin` in `CallerScopes`). A test proves an agent without `admin` cannot read a row closed to guests, and one with `admin` can.
- **AC-14**: A token with `dry_run_only` refuses every `POST`, `PATCH` and `DELETE` (`ApiPaths.IsMutating`) that does not carry `Orvano-Dry-Run: true` (read exactly as the dry run stage reads it: one value, `true` in any case; `false`, any other value or a repeated header count as not set) with `403` `agent_token.dry_run_only` and the hint "Resend the request with the header Orvano-Dry-Run: true, or ask the person who issued this token for one that may make changes."; the same request with the header runs as a dry run and answers the dry run envelope. `GET` requests and the self revoke (`DELETE /v1/agent_token`) are never refused for it. A test proves a dry run only token with the header changes nothing through `migration.apply`, a Rows API write (the probe rows endpoint until feature 31 lands) and `agent_token.revoke_current` is the one real change it can make.
- **AC-15**: `POST /v1/db/migrations/{migration_id}/apply` from an agent caller answers `403` `agent.approval_required`, with the hint "A person must apply this plan from the console or with orvano db migrate up. The approval queue will let agents request it." and nothing runs, when the plan has `destructive: true`, or when the agent does not hold `admin` and the plan holds any `set_rules` operation (otherwise an agent under rules could open a table to `any` and read past its own rules). Planning either is allowed. Any other plan applies as for anyone else, and its `applied_by` shows the agent. (Amended by [spec 0044](../0044-presence-broadcast/index.md): room rule changes join `set_rules`: `room_rule.create`, `room_rule.update` and `room_rule.delete` from an agent without `admin` answer `403` `agent.approval_required` before anything is read.)

*The agent's own endpoints*

- **AC-16**: `GET /v1/agent_token` (`agent_token.get_current`), tagged `server`, `.RequiresNoScope()`, answers the calling token's own body to any live agent token, with no `token`, and with `project` as `{id, name}`. `DELETE /v1/agent_token` (`agent_token.revoke_current`), tagged `server`, `.RequiresNoScope()`, revokes the calling token with `revoked_reason = 'agent'` and answers `204`; the actor of its event and audit row is the agent. Any other caller of either answers `403` `auth.forbidden` ("Only an agent token may call this.").
- **AC-17**: `GET /v1/agent_token/audit_events` (`agent_token.list_audit_events`), tagged `server`, `.RequiresNoScope()`, answers a page (`limit`, `cursor`, newest first) of the audit events whose actor is the calling token and whose project is the token's project (`actor_type = 'agent' AND actor_id = <id> AND project_id = <project>`), in the `AuditEvent` shape of spec 0014, read through the same `AuditQuery` that `audit_events.list` uses. It never answers another actor's event. Any other caller answers `403` `auth.forbidden`.

*Ending tokens*

- **AC-18**: When `account.signed_out` with `all: true`, `account.password_changed`, `account.password_reset`, `account.deleted` or `member.removed` arrives, every live token the account issued is revoked, each with `agent_token.revoked` and its audit row (actor `system`), and `revoked_reason` `issuer_signed_out`, `issuer_password_changed`, `issuer_password_reset`, `issuer_deleted` or `issuer_removed`. Only tokens created at or before the event's `occurred_at` are revoked, so a token the person issues after signing in again survives. Running it twice writes nothing the second time.
- **AC-19**: When `project.deleted` arrives, the project's tokens are deleted with no event, and afterwards a token of that project answers `401` `agent_token.invalid`. Until then a call with it reaches no data: whatever the handler opens for the project (`ICallerDatabase`, `IProjectDirectory`, a walled module table) finds the project gone and answers `404` `project.not_found` (`ProjectNotProvisionedException`, spec 0030 AC-7); no project existence read is added to the agent path.
- **AC-20**: `ai.agent_tokens` sits behind the project wall. The one read across projects for a token is `ai.find_agent_token(bytea)`, and for an issuer `ai.find_issuer_tokens(uuid)`; both are revoked from `PUBLIC` and named only in `Modules/Orvano.Modules.Ai/AgentTokens/Identify/` (the first), `Modules/Orvano.Modules.Ai/AgentTokens/Ending/` (the second) and `Modules/Orvano.Modules.Ai/Persistence/` (a source scan test).
- **AC-21**: A token passing its lookup sets `last_used_at` when it is empty or older than `Ai:AgentTokens:LastUsedInterval` (5 minutes), with no event, never waiting on a lock, and a failure only logs a warning; a refused token (any AC-8 reason) never writes it. A daily trim (`ai.agent_tokens.trim`, 03:50 UTC) deletes tokens revoked or expired more than `Ai:AgentTokens:KeepEnded` (30 days) ago, with no event. Both are named exceptions to the outbox rule.

*Surfaces and close*

- **AC-22**: `/console/project/settings/?project=<id>` gains an "Agent tokens" section after API keys: a table (name; `ora_…<hint>`; scopes, with `admin` and "Dry run only" shown as badges; issued by; created; last used; expires; status), a switch that also shows revoked and expired tokens, and for a developer or admin create and revoke. The create dialog offers the sixteen scopes grouped by service with "Select all", a separate `admin` checkbox with the warning "Skips every table permission rule", a lifetime choice (1 hour, 8 hours chosen first, 24 hours, 7 days, 30 days) and a "Dry run only" switch. After a create the token is shown once with a copy button and is held in the dialog's state only. An admin also sees "View activity" per token, linking to the audit log filtered by its `agt_` ID. A viewer sees the table and no controls. Every control works by keyboard and the section passes the axe checks.
- **AC-23**: The CLI accepts an `ora_` token in `ORVANO_TOKEN` and `login --token`; `whoami` shows the agent (name, project, scopes, dry run only, issuer, expiry) from `GET /v1/agent_token`; `logout` revokes it with `DELETE /v1/agent_token`; `link` links the token's own project and refuses another with exit `2` `cli.project_mismatch`; a command acting in a project uses the token's project when none is given; `db migrate status` and `up` work with `database` scopes, and a refused apply exits `4`. A command an agent token may not run (`agent-tokens`, or one needing `/v1/account`) exits `4` (any `403`, spec 0031) with `cli.agent_token_not_allowed` and the hint "This command needs a person's CLI login (orvano login). Agent tokens cannot run it."; an expired or revoked saved `ora_` exits `3` like any `401`. `orvano agent-tokens create --name <name> --scope <scope>... [--expires-in <30m|8h|7d>] [--dry-run-only]` prints the token once, `agent-tokens list [--all]` and `agent-tokens revoke <agt_id>` manage tokens, each following spec 0031's rules (`--json`, `--dry-run`, exit codes).
- **AC-24**: The TypeScript SDK's `createAdminClient` takes `agentToken` (exactly one of `apiKey` and `agentToken`) and the Dart `OrvanoServer` takes `agentToken:` (exactly one of the two; an `ora_` value is checked against the token format, never repeated in an error). Both server SDKs gain `agentToken.getCurrent()`, `agentToken.revokeCurrent()` and `agentToken.listAuditEvents()` from the regenerated contract; `@orvano/management` gains the four management operations. The SDK test server mints an agent token, and the TS and Dart integration suites call `getCurrent` and `listAuditEvents` with it.
- **AC-25**: `contract/` is regenerated: the seven operations; an `agentToken` bearer security scheme added as one more alternative (beside `session` and `cliLogin`) only on each `.AllowsAgents` operation, with `x-orvano-agent-scope` (the scope, or `none`); on `client` and `server` operations the existing `bearer` scheme stays the only bearer entry and its description names agent tokens beside API keys; the agent refusal codes declared on every operation that is not anonymous, the two events and the new error codes. `contract export --check` and `generate --check` pass, and each new operation has a contract test case.
- **AC-26**: The docs site gains `/docs/start/agent-tokens/` with one compiled sample (`website/samples/typescript/agent-token.ts`), the CLI reference gains the new commands and the `ora_` rules, and `deploy/smoke-test.sh`, reusing its existing admin sign in and project, issues a token through Caddy, calls `GET /v1/agent_token`, revokes it and sees `401` `agent_token.revoked`. `orvano.ai.agent_tokens.*` metrics are recorded as *Observability* says, and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: an opaque `ora_` token owned by a new `Ai` module, looked up by its hash on every request, limited by its scopes and by its issuer's live role, and let into `management` endpoints only through an explicit agent mark.

A token is 30 random bytes behind `ora_`, stored as SHA-256 in `ai.agent_tokens` and found through one narrow database function; a stage in `Identify` turns it into an `agent` caller carrying its project, scopes, the issuer's role and its dry run flag; Auth's `Authorize` applies surfaces, the agent mark, role, scope and dry run only rules; and people's security events end the tokens they issued.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) · `dart-add-unit-test` (`.claude/skills/dart-add-unit-test/`)

Your answers, fixed as requirements:
- **Reach**: `client` and `server` endpoints by scope, plus only the schema, migration and project overview `management` endpoints through `.AllowsAgents`. Members, invitations, keys, agent tokens, settings and the audit log stay with people.
- **Issuer cap**: scopes and the issuer's live role, both checked on every call.
- **Dry run only**: refused with `agent_token.dry_run_only` and a hint, never forced.
- **Module**: a new `Ai` module and schema `ai`.
- **Lifetime**: 5 minutes to 30 days, 8 hours by default, never unlimited.
- **CLI**: manage tokens, and accept `ora_` for `whoami`, `logout`, `link` and `db migrate`.
- **Issuer ends**: sign out everywhere, a password change or reset, account deletion and removal revoke the issuer's tokens.
- **Audit read**: an agent reads only its own actions.

Calls made while writing, each with its runner up (reasons in `rationale.md`):
- **Token format**: `ora_` and 48 lowercase Crockford base32 characters over 30 random bytes, hashed with plain SHA-256, like `ork_` and `orl_`. Runner up: a signed JWT, which cannot be revoked without a lookup anyway.
- **No cache**: one indexed read plus the membership read per request, so a revoke or a removal applies at once in every process. Runner up: a short in memory cache.
- **Lifetime as `expires_in_seconds`**: a duration, so a client with a wrong clock still gets the lifetime it asked for; the body answers `expires_at`. Runner up: `expires_at` like API keys.
- **The agent's name is the token's `name`**: one field, shown as `actor_name` in every audit row. Runner up: a separate `agent_name` and token label.
- **Where the issuer lives**: `issued_by` on the token row, and the `agent_token.created` audit row (actor the issuer, target the token) keeps the link for ever, after the row is trimmed. No audit column is added. Runner up: an `on_behalf_of` column on `core.audit_events`.
- **Write calls need a developer issuer**, on every surface, so a demoted issuer's token loses writes at once even on `client` endpoints that carry no role mark. Runner up: role marks only, which leaves Rows API writes open.
- **Destructive applies, and rule changes by an agent without `admin`, refused for agents now** (`agent.approval_required`, found by the cross check: a `set_rules` opening a table to `any` would let a guest level agent read past its own rules), because this feature is what opens `migration.apply` to agents; the approval queue (75) later turns the refusal into a request. Runner up: leave it to the MCP layer (39), which a direct HTTP call skips.
- **Ending on issuer events through a consumer and a job**, revoking with real events. Removal and deletion also refuse at once through the live membership read; sign out everywhere and password changes take effect when the job runs (seconds). Runner up: a column on accounts compared on every request, which reaches into Auth's tables.
- **A trim after 30 days**: agent tokens are short lived and many, unlike keys. Runner up: keep rows until the project is deleted.
- **Errors in `CredentialErrors`** (`agent_token.invalid`, `revoked`, `expired`, `issuer_inactive`, `lookups_limited`), declared on every operation that is not anonymous, like the key codes. Runner up: one code for every refusal.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, core platform model | Agent token: "Issued to MCP clients via OAuth" | Issued by a developer or admin in the console, the CLI or the API now; OAuth (74) issues the same token later. Bound to one project, 5 minutes to 30 days, scopes plus `admin`, capped by the issuer's live role |
| Design spec, module layout | `Orvano.Modules.Ai/` holds MCP tools, agent tokens, approvals | Unchanged; this feature creates the module |
| Spec 0005, ID prefixes and tables | `agt` owned by Auth; `auth.agent_tokens` (`account_id`, …) | `agt` owned by Ai; the table is `ai.agent_tokens` with the columns under *Data model* (`issued_by`, `organization_id`, `secret_hint`, `revoked_at`, `revoked_reason`, `last_used_at`, `created_at`, `updated_at`) |
| Spec 0006, surface table and handoff | A dry run only token "must turn `IDryRunContext.Active` on from `Identify`"; `management` callable by an agent token | A dry run only token is refused without the header (AC-14). An agent token calls a `management` endpoint only through `.AllowsAgents` |
| Spec 0010, `Authorize` | Steps for sessions, keys, CLI logins | Adds the agent steps under *Request pipeline* |
| Spec 0013, scope check | The last step runs on `client` and `server` endpoints; detail says "this key" | It also runs for an agent on a `management` endpoint with `.AllowsAgents`; the detail says "this credential" |
| Spec 0014, follow up | The agent read path is undecided | `GET /v1/agent_token/audit_events`, own actions only. Rows written by an agent show `actor_name` the token's name |
| Spec 0028, apply | Anyone with the developer role applies | An agent's apply of a `destructive` plan, or of a plan with `set_rules` when the agent lacks `admin`, answers `403` `agent.approval_required` |
| Spec 0030, handoff row 38 | Put `admin` in `CallerScopes`; actor type `agent` | Done by this spec |
| Spec 0031, token check | `ora_` exits `2` `cli.token_unsupported` | `ora_` is accepted (AC-23); `cli.token_unsupported` stays for every other prefix |
| `deploy/orvano.Dockerfile` | Four module projects in the restore layer | Adds `Orvano.Modules.Ai` |
| Root `AGENTS.md`, Rules | Named outbox exceptions; access marks | Adds the agent token touch and trim, and the `.AllowsAgents` rule. For `/sync` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Ai/` | The new module: `AiModule`, `AiOptions` (`Ai:AgentTokens:*`, `ValidateOnStart`), `AiErrors`, `AiMetrics`, `Persistence/` (`AiDbContext`, `InitialAi` with the two functions) |
| `.../Orvano.Modules.Ai/AgentTokens/` | `AgentToken` (the aggregate), `AgentTokenSecret`, `AgentScopes` use, `AgentTokenBodies`, `AgentTokenEndpoints` (four management operations), `CurrentAgentTokenEndpoints` (the three `server` operations) |
| `.../Orvano.Modules.Ai/AgentTokens/Identify/` | `AgentTokenIdentifyStage` (order 160), `AgentTokenLookup` (the only caller of `ai.find_agent_token`), `AgentTokenTouch` |
| `.../Orvano.Modules.Ai/AgentTokens/Ending/` | `AiIssuersConsumer`, `RevokeIssuerTokensJob` (the only caller of `ai.find_issuer_tokens`), `AiProjectsConsumer`, `ForgetProjectJob`, `TrimAgentTokensJob` |
| `server/src/Orvano.Wire/Api/AgentScopes.cs` | `All` (the sixteen `ApiScopes` in order, then `admin`), `IsKnown` |
| `server/src/Orvano.Wire/Events/` | `AgentTokenCreated`, `AgentTokenRevoked` |
| `server/src/Orvano.Infrastructure/Api/Access/` | `AgentMarks.cs` (`.AllowsAgents()`, `.AllowsAgents(scope)`, `AllowsAgentsMetadata`, `AgentSelfRevokeMetadata`, `AgentCoverage`), `AgentCaller` (the feature: token ID, issuer, dry run only), `BearerCredential`, `DatabaseFailures`, `DryRunHeader` (the shared parser), `CredentialErrors` gains the five agent codes, `AccessErrors` gains `agent.approval_required` and `agent_token.dry_run_only`, `RejectionLimiter.AgentTokens` |
| `server/src/Orvano.Infrastructure/Api/Contract/` | The `agentToken` scheme, `x-orvano-agent-scope`, the agent codes in the post pass |
| `server/src/Orvano.Infrastructure/Audit/AuditEndpoints.cs` | `agent_token.list_audit_events` (only `Audit/` reads the table) |
| `server/src/Modules/Orvano.Modules.Auth/Sessions/AuthStages.cs` | The agent steps in `Authorize`; `auth.scope_required` detail wording |
| `server/src/Modules/Orvano.Modules.Projects/Projects/ProjectEndpoints.cs`, `.../Orvano.Modules.Database/` (schema, table, migration endpoints, apply) | `.AllowsAgents(...)` marks; the destructive apply refusal |
| `server/src/Orvano.Host/`, `deploy/orvano.Dockerfile`, `Orvano.slnx`, test projects | Register and reference the module |
| `server/tests/` | The classes in *Critical test scenarios*; `AgentCoverageTests`; `AgentTokenFunctionAllowListTests` (like `FindApiKeyAllowListTests`: `find_agent_token` only in `AgentTokens/Identify/` and `Persistence/`, `find_issuer_tokens` only in `AgentTokens/Ending/` and `Persistence/`); `ReferenceRules.cs` and the module list in the architecture tests gain `Orvano.Modules.Ai` (Wire, Contracts and Infrastructure only); a grant test (the app login can run both functions but sees no row of another project in the table); `EventConsumerTests` gains two bookmarks |
| `console/src/project-settings/` | `agent-tokens-section.tsx`, `agent-token-dialog.tsx`, `agent-tokens.ts` (types, the scope list, lifetimes), reusing the API key secret view |
| `cli/Orvano.Cli/` | `ora_` in the token check, `Commands/AgentTokens/` (create, list, revoke), agent branches in `whoami`, `logout`, `link` and project resolution |
| `sdks/ts/orvano/src/core/create-admin-client.ts`, `sdks/dart/orvano/lib/src/client/` | The `agentToken` option and its validation; generated folders regenerated |
| `tools/Orvano.SdkTestServer/` | Mints `agent_token` and `agent_token_cli` into `.sdk-test-server.json` |
| `contract/`, `website/`, `deploy/smoke-test.sh` | Regenerated contract; docs page, sample, CLI reference, sidebar test; smoke steps |

### Data model

Schema `ai` (Ai module, baseline migration `InitialAi`), table `ai.agent_tokens`:

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`agt`) | no | Primary key |
| `project_id` | `uuid` | no | The token's project. No foreign key (another module's table); removed on `project.deleted` |
| `organization_id` | `uuid` | no | The project's organization, from `ITenantContext` at issue, so the lookup needs no join across modules |
| `name` | `text` | no | The agent's name. `DisplayName` rule. Need not be unique |
| `secret_hash` | `bytea` | no | `SHA256(UTF8(token))`. Check `octet_length = 32`. Unique index `ix_agent_tokens_secret_hash` |
| `secret_hint` | `text` | no | Last four characters. Check `char_length = 4` |
| `scopes` | `text[]` | no | Check `cardinality >= 1`. Known names, no repeats, in `AgentScopes.All` order (the aggregate) |
| `dry_run_only` | `boolean` | no | Default `false` |
| `issued_by` | `uuid` | no | The issuing account (`acc`). No foreign key |
| `expires_at` | `timestamptz` | no | `created_at + expires_in_seconds` |
| `revoked_at` | `timestamptz` | yes | Set once, never cleared |
| `revoked_reason` | `text` | yes | Check: `null` exactly when `revoked_at` is `null`; else one of `person`, `agent`, `issuer_signed_out`, `issuer_password_changed`, `issuer_password_reset`, `issuer_deleted`, `issuer_removed` |
| `last_used_at` | `timestamptz` | yes | Written only by the touch |
| `created_at`, `updated_at` | `timestamptz` | no | From `TimeProvider`. The touch does not change `updated_at` |

- Index `ix_agent_tokens_project_id_id` on `(project_id, id)` for the list; index `ix_agent_tokens_issued_by` on `(issued_by) WHERE revoked_at IS NULL` for ending; index `ix_agent_tokens_ended` on `(coalesce(revoked_at, expires_at))` for the trim.
- Project wall through `EnableProjectWall("ai", "agent_tokens")`.

Two functions in `InitialAi`, both `LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog`, revoked from `PUBLIC`, listed under `functions` so startup grants `EXECUTE` to the app login:

```sql
CREATE FUNCTION ai.find_agent_token(p_secret_hash bytea)
  RETURNS TABLE (id uuid, project_id uuid, organization_id uuid, name text, scopes text[], dry_run_only boolean,
                 issued_by uuid, expires_at timestamptz, revoked_at timestamptz, last_used_at timestamptz)
  AS $$ SELECT id, project_id, organization_id, name, scopes, dry_run_only, issued_by, expires_at, revoked_at, last_used_at
        FROM ai.agent_tokens WHERE secret_hash = p_secret_hash $$;

CREATE FUNCTION ai.find_issuer_tokens(p_account_id uuid)
  RETURNS TABLE (id uuid, project_id uuid, organization_id uuid, created_at timestamptz)
  AS $$ SELECT id, project_id, organization_id, created_at FROM ai.agent_tokens
        WHERE issued_by = p_account_id AND revoked_at IS NULL $$;
```

**Relationships**: one project has 0 to 100 live tokens; one account issues any number. No relation is a foreign key (other modules' tables).

**State transitions** (derived from `revoked_at`, `expires_at` and the clock, never stored):
- `live` to `revoked`: a person, the agent itself, or an issuer event sets `revoked_at` and `revoked_reason`. Final.
- `live` to `expired`: time passes `expires_at`. Final; nothing moves `expires_at`.
- `expired` to `revoked`: allowed (a person revoking an expired token, or an issuer event); `revoked` wins when both hold.
- Any ended token is deleted by the trim 30 days after it ended, or with its project.

### Tokens and formats

- **Token**: `ora_` plus 30 bytes from `RandomNumberGenerator` as 48 lowercase Crockford base32 characters (the `ork_` encoder, shared). 52 characters.
- **Parsing** (`AgentTokenSecret.TryParse`): exactly `^ora_[0-9a-hjkmnp-tv-z]{48}$`. No trimming or case folding.
- **Hash**: `SHA256` of the UTF-8 bytes. **Hint**: the last four characters; the console shows `ora_…<hint>`.
- **Scopes** (`AgentScopes.All`): `auth.read`, `auth.write`, `database.read`, `database.write`, `email.read`, `email.write`, `functions.read`, `functions.write`, `realtime.read`, `realtime.write`, `sites.read`, `sites.write`, `storage.read`, `storage.write`, `webhooks.read`, `webhooks.write`, `admin`. `admin` grants no endpoint; it only switches tenant SQL to bypass (spec 0030).

### Request pipeline

**Marks** (`Orvano.Infrastructure/Api/Access/AgentMarks.cs`):
- `.AllowsAgents(string scope)` adds `AllowsAgentsMetadata(scope)` and declares `auth.scope_required`; it throws at startup when `ApiScopes.IsKnown(scope)` is false (`admin` is not an endpoint scope). `.AllowsAgents()` adds `AllowsAgentsMetadata(null)`: any live agent may call.
- `AgentCoverage.Check(sources)` returns one line per endpoint breaking AC-10. `AgentCoverageTests` runs it on the real host.
- `AgentCaller(AgentTokenId Id, AccountId IssuedBy, bool DryRunOnly)` on `HttpContext.Features`.

**Shared pieces** (moved or added in `Orvano.Infrastructure/Api/Access/`, public, so the Ai module never reaches into Auth's internals): `BearerCredential.Read(HttpRequest, string prefix)` (exactly one `Authorization` value, `Bearer` in any case, one token starting with the prefix; the CLI and key stages switch to it), `ApiPaths.MatchedV1Endpoint` (already shared) with the endpoint's anonymous test, and `DatabaseFailures.IsTransient(Exception)` (moved from Auth's `IdentifyStage.IsDatabaseFailure`, which then calls it). As for every bearer stage, an `.AllowsGuests()` endpoint still reads the token (spec 0030 AC-8); the cookie rules are unchanged.

**Agent identify** (`AgentTokenIdentifyStage`, Ai module, `ApiStage.Identify`, order 160):
1. No matched `/v1` endpoint, a caller already set, an anonymous endpoint, or no `BearerCredential.Read(request, "ora_")`: pass.
2. `AgentTokenSecret.TryParse` fails: `RejectedCredential(agent_token.invalid)`, count `invalid`, pass (no lookup, the limiter is not touched).
3. The `"agent_tokens"` limiter refuses the address: `RejectedCredential(agent_token.lookups_limited, Retry-After: SecondsToWindowEnd())`, pass.
4. `ai.find_agent_token($hash)` on the app login; then, for a found live token, `IMembershipDirectory.FindByAccountAsync(issued_by)`. A database failure throws `service.unavailable` with `Retry-After: 5`.
5. No row: `agent_token.invalid`, and the limiter counts it. `revoked_at` set: `agent_token.revoked`. `expires_at <= now`: `agent_token.expired` (the time in `detail`). No membership, or one in another organization than the row's: `agent_token.issuer_inactive`. Each sets `RejectedCredential`, counts its reason, passes.
6. Otherwise: `tenant.Set(new Actor(ActorType.Agent, id, name), organizationId, projectId)`; `Features.Set(new CallerScopes(scopes))`, `new CallerRole(issuer role)` and `new AgentCaller(id, issuedBy, dryRunOnly)`.
7. The touch, when due (`UPDATE … WHERE id = (SELECT … FOR UPDATE SKIP LOCKED)` under the project's wall setting, like `ApiKeyTouch`); a failure logs a warning.

**Authorize** (Auth's `AuthorizeStage`, which reads `AgentCaller` and `AllowsAgentsMetadata` from Infrastructure, never from the Ai module). Added right after the API key surface step, in this order, for `actorType == Agent`:
1. No `CallerScopes`: `403` `auth.forbidden`, `Error` log (fails closed).
2. An endpoint marked `.RequiresSession()`, or surface `management` without `AllowsAgentsMetadata`: `403` `auth.forbidden`, detail as in AC-9 (this runs before the existing session step, so an agent never gets its "Only a person signed in" wording).
3. A `{project_id}` route value that parses as a project ID other than `tenant.ProjectId`: `404` `project.not_found`.
4. The existing role step runs with the issuer's `CallerRole`; for an agent its detail names the issuer (AC-11). Then, on any surface, a mutating method with an issuer role of `viewer`: `403` `auth.role_required`, unless the endpoint is `agent_token.revoke_current` (matched by its `AgentSelfRevokeMetadata`, not by name).
5. The scope step runs for an agent on `client`, `server`, and on `management` with `AllowsAgentsMetadata` (its scope, or none).
6. Last: `AgentCaller.DryRunOnly`, `ApiPaths.IsMutating(method)`, and the request's `Orvano-Dry-Run` not set (`DryRunHeader.IsSet(request)`, the one parser the dry run stage also uses after this change): `403` `agent_token.dry_run_only`, unless the endpoint carries `AgentSelfRevokeMetadata`.

A console session, a CLI login, a user token and an API key behave exactly as before; spec 0010's CSRF and Origin steps never apply to an agent (no cookie).

**Rate limit and project**: unchanged code. An agent counts as `agent:<id>` in the `Server` tier (spec 0006); `ProjectIdentifyStage` already finds the caller's project without a header and answers `project.mismatch` for another (spec 0013).

**Apply refusal** (Database module, `migration.apply`): after loading the plan and before the confirm check, when `ITenantContext.Actor.Type == Agent` and either `destructive` is true, or the plan holds a `set_rules` operation and `CallerScopes` lacks `PermissionScopes.Admin`, throw `ApiException(AccessErrors.AgentApprovalRequired, …)` whose `detail` names the reason ("drops data" or "changes permission rules"). The Database module counts it on its own meter (`orvano.db.agent_applies_refused`), since it cannot reach `Orvano.Ai`.

### Flows

Every change reads `TimeProvider` once and uses that time for rows, events and audit rows, in one `AiDbContext` transaction under the project's wall.

**Create** (`agent_token.create`, developer): lock the project's token rows for counting with `pg_advisory_xact_lock(hashtext('ai.agent_tokens:' || project_id))`; count live tokens; at the limit `409`; `AgentTokenSecret.Generate()`; `AgentToken.Issue(projectId, organizationId, name, scopes, lifetime, dryRunOnly, issuedBy: actor's account, secret, now)` (AC-3, field errors collected); insert; write `agent_token.created` and its audit row; answer `201` with `token` (null in a dry run). The caller is an account (a session or a CLI login); any other actor type cannot reach the endpoint (AC-6).

**List and get** (viewer): `status` `live` (default) or `all`, else `400` on `status`. `id DESC`, cursor on `id` with `status` in its fingerprint. `issued_by.name` from `IAccountDirectory.GetManyAsync` for the page's issuers (one call per page).

**Revoke** (developer): load with `FOR NO KEY UPDATE` (missing `404`); already revoked `204` and nothing written; else set `revoked_at`, `revoked_reason = 'person'`, `updated_at`; write the event and audit row; `204`.

**Current** (`get_current`, `revoke_current`, `list_audit_events`): the actor must be `agent` (else `403`); load by `Actor.Id`. `revoke_current` (carries `AgentSelfRevokeMetadata`) is the revoke above with `revoked_reason = 'agent'`. `get_current` adds `project: {id, name}` from `IProjectDirectory`. `list_audit_events` lives in `Orvano.Infrastructure/Audit/AuditEndpoints.cs` (only `Audit/` reads the table); it builds `AuditFilters` with `actor_type = agent`, `actor_id = <id>` and `project_id = tenant.ProjectId` only, through `AuditQuery.ListAsync`, and pages like `audit_events.list` (`limit` 1 to 200, default 50). The SDK generator groups it with the other two by its operation name prefix `agent_token`.

**Issuer ending** (`ai_issuers` consumer on the five event types; `account.signed_out` only when `all` is true): enqueue `ai.revoke_issuer_tokens` with `{account_id, reason, before}` where `before` is the event's `occurred_at` (dedupe key `ai.revoke_issuer_tokens:<event id>`). The job reads `ai.find_issuer_tokens(account)`, keeps rows with `created_at <= before`, groups by project, and for each project calls `IProjectDirectory.HoldAsync` (skipping a project being deleted), then in one transaction under that project's wall revokes each token still live and created at or before `before` (checked again under `FOR NO KEY UPDATE`) and writes `agent_token.revoked` and its audit row with actor `system`.

**Project ending** (`ai_projects` consumer on `project.deleted`): enqueue `ai.forget_project` (dedupe per project); the job deletes the project's rows under its wall, no event.

**Trim** (`ai.agent_tokens.trim`, daily 03:50 UTC, `MaxConcurrency = 1`): deletes rows whose `coalesce(revoked_at, expires_at)` is older than `now - KeepEnded`, project by project under the wall, no event.

### API surface

All under `/v1`.

| Endpoint (operation) | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/agent_tokens` (`agent_token.create`) | POST | `name` (req), `scopes: string[]` (req), `expires_in_seconds: integer` (opt, 300 to max), `dry_run_only: boolean` (opt) | `201`, `Location`, body with `token` | `management`, developer, `.RequiresProject()` | `400` `request.validation_failed`, `409` `agent_token.limit_reached` |
| `/agent_tokens` (`agent_token.list`) | GET | `status`, `limit`, `cursor` | `200`, page of bodies | `management`, viewer, `.RequiresProject()` | `400` `page.invalid_cursor`, `400` on `status` |
| `/agent_tokens/{agent_token_id}` (`agent_token.get`) | GET | `agent_token_id` | `200`, body | `management`, viewer | `404` `agent_token.not_found`, `400` `id.invalid`, `id.wrong_type` |
| `/agent_tokens/{agent_token_id}` (`agent_token.revoke`) | DELETE | `agent_token_id` | `204` | `management`, developer | `404` `agent_token.not_found` |
| `/agent_token` (`agent_token.get_current`) | GET | none | `200`, body with `project` | `server`, `.RequiresNoScope()`, `.RequiresProject()` | `401` agent codes, `403` `auth.forbidden` |
| `/agent_token` (`agent_token.revoke_current`) | DELETE | none | `204` | `server`, `.RequiresNoScope()`, `.RequiresProject()` | `401` agent codes, `403` `auth.forbidden` |
| `/agent_token/audit_events` (`agent_token.list_audit_events`) | GET | `limit`, `cursor` | `200`, page of `AuditEvent` | `server`, `.RequiresNoScope()`, `.RequiresProject()` | `400` `page.invalid_cursor`, `403` `auth.forbidden` |

Every management operation can also answer `400` `project.required`, `404` `project.not_found`, `401` `auth.required` and `403` `auth.role_required`, `auth.csrf_failed` or `auth.forbidden`.

**Token body**: `id`, `project_id`, `name`, `scopes`, `dry_run_only`, `secret_hint`, `status`, `issued_by` (`{id, name}`), `expires_at`, `revoked_at`, `revoked_reason`, `last_used_at`, `created_at`, `updated_at`. The create adds `token` (null in a dry run); `get_current` adds `project` (`{id, name}`). No body holds the hash.

**Errors** (each with a docs link to `/docs/start/agent-tokens/`):

| Code | Status | Title | Hint |
|---|---|---|---|
| `agent_token.not_found` | 404 | Agent token not found | List the project's agent tokens. An ID starts with `agt_`, never `ora_` |
| `agent_token.limit_reached` | 409 | Too many agent tokens | Revoke tokens you no longer use. A project holds at most <n> live agent tokens |
| `agent_token.invalid` | 401 | Agent token not valid | Check that the whole token was copied and belongs to this server. Ask for a new one if it is lost |
| `agent_token.revoked` | 401 | Agent token revoked | This token was revoked. Ask the person who issued it for a new one |
| `agent_token.expired` | 401 | Agent token expired | Ask for a new token. Tokens last 8 hours unless issued for longer |
| `agent_token.issuer_inactive` | 401 | Issuer no longer a member | The person who issued this token left the organization. Ask a current member for a new one |
| `agent_token.lookups_limited` | 429 | Too many unknown tokens | Fix the token your agent sends, then wait `Retry-After` seconds |
| `agent_token.dry_run_only` | 403 | This token may only dry run | As in AC-14 |
| `agent.approval_required` | 403 | A person must approve this | As in AC-15 |

### Events

Payloads in `Orvano.Wire/Events/`, registered by the Ai module. Each writes an audit row with the same action. No payload or audit row holds a token or a hash.

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `agent_token.created` | create | `agent_token_id`, `project_id`, `name`, `scopes`, `dry_run_only`, `expires_at`, `issued_by` | `agent_token`; `before` null, `after` `{name, scopes, dry_run_only, expires_at, secret_hint, issued_by}` |
| `agent_token.revoked` | revoke, revoke current, issuer ending | `agent_token_id`, `project_id`, `name`, `reason` | `agent_token`; `before` `{revoked_at: null}`, `after` `{revoked_at, reason}` |

Every row carries the organization and project. Expiry, the touch, the trim and the project cleanup write nothing.

### Console

Follows the API keys section: TanStack Query, react-hook-form and zod, shadcn/ui parts, tokens only, `{ project: id }` on every call; query key `["agent-tokens", projectId, status]`; every change invalidates `["agent-tokens", projectId]`.
- **Table** as AC-22, scopes shown in `AgentScopes.All` order (the order the server stores); a token that is not live shows its status badge (and, when revoked, the reason in plain words: "Revoked by a person", "Revoked by the agent", "Ended when the issuer signed out everywhere", …) and no actions. "Last used is updated at most every 5 minutes." under the table.
- **Empty**: "No agent tokens yet. Issue one for a coding agent instead of giving it an API key." Loading skeleton rows; error block with "Try again"; 50 per page with "Load more".
- **Create dialog**: name (placeholder "Claude Code"); scopes as the API key dialog; `admin` apart with its warning; lifetime radio (sent as `expires_in_seconds`: 3600, 28800, 86400, 604800, 2592000); "Dry run only" switch with "The agent can preview changes but never make them"; zod mirrors AC-3; `agent_token.limit_reached` in the dialog alert. On `201` the shared secret view shows the token once (mutation `gcTime: 0`, nothing stored).
- **Revoke**: a confirm dialog naming the token: "The agent's next call fails."
- A viewer sees the table and switch only; "View activity" appears only for admins (the audit page is admin only).

### CLI

Follows spec 0031's rules. `Commands/AgentTokens/`:
- `orvano agent-tokens create --name <name> --scope <scope> [--scope …] [--expires-in <duration>] [--dry-run-only]`: needs a project (spec 0031's resolution); durations `<n>m`, `<n>h`, `<n>d`, sent as seconds; prints the token alone on stdout (JSON: the body with `token`), and the line "Shown once. Store it in your agent's MCP or environment settings." on stderr. Missing `--name` or `--scope` in non interactive mode exits `2` `cli.input_required`.
- `orvano agent-tokens list [--all]`: every page; columns name, ID, hint, scopes, dry run only, issuer, expires, status.
- `orvano agent-tokens revoke <agt_id>`: `204` prints `revoked: true`.
- Token check: `^(orl|ora)_[0-9a-hjkmnp-tv-z]{48}$`; the credential file stores either. For `ora_`: `login --token` checks with `GET /v1/agent_token`; `whoami` prints `kind: agent` and AC-23's fields; `logout` sends `DELETE /v1/agent_token`; `link` reads `GET /v1/agent_token` and `project.get` and writes the token's project; a project from `--project`, `ORVANO_PROJECT` or the link file that is not the token's exits `2` `cli.project_mismatch` (hint names the token's project); with none, the token's project is used.

### SDKs

- TS `createAdminClient({ url, project, agentToken })`: exactly one of `apiKey` and `agentToken`, else `TypeError`; a non empty string not matching the `ora_` format throws `TypeError("The agentToken option must be an agent token (ora_…).")`.
- Dart `OrvanoServer(endpoint:, project:, apiKey:, agentToken:)`: exactly one, else `ArgumentError`; `agentToken` checked against `^ora_[0-9a-hjkmnp-tv-z]{48}$`; the message never repeats the value.
- The three `server` operations are generated into `orvano/server` and `package:orvano/server.dart` as `agentToken.getCurrent()`, `agentToken.revokeCurrent()`, `agentToken.listAuditEvents()`; `@orvano/management` gains `agentTokens` (create, list, get, revoke).

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| create | `id` | `AgentTokenId.New()` |
| create | `token`, `secret_hash`, `secret_hint` | `AgentTokenSecret.Generate()` (30 bytes of `RandomNumberGenerator`); SHA-256 of its UTF-8 text; its last four characters |
| create | `name`, `scopes`, `dry_run_only` | The body, through `AgentToken.Issue` (trimmed name; scopes deduplicated in `AgentScopes.All` order; `dry_run_only` default `false`) |
| create | `expires_at` | `now + (expires_in_seconds ?? Ai:AgentTokens:DefaultLifetime)` |
| create | `issued_by` | `ITenantContext.Actor.Id` (an `account` actor: the session's or CLI login's person) |
| create | `project_id`, `organization_id` | `ITenantContext.ProjectId` (from `Orvano-Project`) and `ITenantContext.OrganizationId` |
| create | The limit and live count | `Ai:AgentTokens:MaxLivePerProject`; the count under the project's advisory lock |
| every change | `created_at`, `updated_at`, `revoked_at`, `occurred_at` | One `TimeProvider.GetUtcNow()` per change |
| revoke, revoke current, ending | `revoked_reason` | `person` (management revoke), `agent` (revoke current), the issuer event type mapped as in AC-18 |
| list, get | `status` | `revoked_at`, `expires_at` and the request's `now` |
| list, get | `issued_by.name` | `IAccountDirectory.GetManyAsync` (null when missing) |
| get current | `project.name` | `IProjectDirectory` |
| identify | The token | The one `Authorization` value after `Bearer ` |
| identify | Actor, organization, project, scopes, dry run flag, issuer | The `ai.find_agent_token` row |
| identify | The issuer's role and organization | `IMembershipDirectory.FindByAccountAsync(issued_by)` on this request |
| identify | The limiter key | `CallerKeys.ForAddress(TenantContextHolder.ClientIp)` |
| identify | Whether the touch is due | `last_used_at` and `Ai:AgentTokens:LastUsedInterval` |
| authorize | Whether the request is a dry run | The `Orvano-Dry-Run` header, by the dry run stage's parser |
| authorize | The scope an agent needs on `management` | `AllowsAgentsMetadata.Scope` |
| authorize | Another project in the route | The `project_id` route value parsed as `ProjectId` |
| apply refusal | Whether the plan is destructive | The plan's `destructive` (spec 0028) |
| audit events | Which events | `actor_type = 'agent'` and `actor_id` = the caller's token ID |
| every agent action | `actor_name` in audit rows | `Actor.Name`, the token's `name` |
| ending job | The tokens and their projects | `ai.find_issuer_tokens(account_id)` |
| trim | Which rows | `coalesce(revoked_at, expires_at) < now - Ai:AgentTokens:KeepEnded` |
| contract | `x-orvano-agent-scope` | The mark's scope, or `none` |
| CLI create | `expires_in_seconds` | `--expires-in` parsed as minutes, hours or days |
| console create | `expires_in_seconds` | The lifetime radio (fixed values above) |

### Key invariants

- A token is never stored, logged or answered after its create; only its hash and hint are kept.
- An agent never does more than its scopes allow, and never more than its issuer's current role allows; a write always needs a developer or admin issuer.
- An agent never reaches a `management` endpoint without `.AllowsAgents`, so it can never mint tokens, keys or invitations, change members or settings, or read the full audit log.
- An agent without `admin` never bypasses permission rules.
- Every token expires within 30 days of creation; `expires_at` never moves.
- A dry run only token never changes anything but its own revocation. This rests on spec 0006's rule that every mutating endpoint honors `IDryRunContext` (an effect Postgres cannot roll back checks it first); every endpoint an agent can reach must keep that rule.
- An agent without `admin` never changes permission rules or drops data on its own: those applies wait for a person.
- Every agent change is attributed to `agent` and its token ID and name in events and audit rows; the issuer is found through the token's `agent_token.created` row.

### Security model

- **Issue and revoke**: developer or admin of the token's organization, from a console session or CLI login, in that project. Read: any member.
- **Agent reach**: `client` and `server` by scope; `management` only where marked; never `/v1/account`, members, invitations, keys, agent tokens, settings, signing keys, SMTP, project create, update or delete, or the audit log list.
- **Rows**: rules as a guest without `admin`; bypass with `admin` (no more than a member already sees in the table editor).
- **Destructive schema changes, and rule changes by an agent without `admin`**: refused for agents until the approval queue (75). Without this, a `database.write` agent could apply `set_rules` with `read: ["any"]` and read past its own guest rules.
- **Revocation latency**: a person's revoke, an expiry and a removal or deletion apply on the next request; sign out everywhere and password changes apply when the ending job runs (seconds, through the event pipeline).
- **Abuse**: unknown tokens limited per address; refused tokens count against the anonymous rate limit; no HTTPS guard, like keys (a backend agent on a private network).

### Configuration required

No new environment variable. New settings, validated at startup (`ValidateOnStart`):
- `Ai:AgentTokens:DefaultLifetime` (8 hours; between 5 minutes and `MaxLifetime`)
- `Ai:AgentTokens:MaxLifetime` (30 days; at most 90 days)
- `Ai:AgentTokens:MaxLivePerProject` (100; 1 to 10,000)
- `Ai:AgentTokens:LastUsedInterval` (5 minutes; 1 second to 1 hour)
- `Ai:AgentTokens:KeepEnded` (30 days; 1 to 365 days)

### Observability

Meter `Orvano.Ai`: `orvano.ai.agent_tokens.created`, `orvano.ai.agent_tokens.revoked` (tag `reason`), `orvano.ai.agent_tokens.rejected` (tag `reason`: `invalid`, `revoked`, `expired`, `issuer_inactive`, `limited`), and, counted by Auth's `Authorize` on `Orvano.Auth`, `orvano.auth.agent_dry_run_refused`; the apply refusals count on `Orvano.Database` as `orvano.db.agent_applies_refused` (tag `reason`: `destructive`, `rules`). Logs: `Information` per refused dry run and approval refusal (path, token ID), `Warning` for lookup and touch failures, `Error` for an agent without scopes. Never the token.

### Critical test scenarios

- Happy path: a developer creates a `database.write` token; it plans and applies a non destructive migration and inserts a row through a probe; events and audit rows name the agent with the token's name, verifies **AC-1**, **AC-7**, **AC-10**, **AC-15**
- Secret hygiene: debug logs and every table checked after create, calls, refusals and revoke; idempotent retry `409`; dry run leaves no row, verifies **AC-2**
- Validation matrix: name, scopes (unknown, empty, `auth.forward_client_ip`, `admin`), lifetimes (299, default, max, max + 1), limit at 100, verifies **AC-3**
- Refusals: wrong format, unknown, revoked, expired, issuer removed, limiter at 61, database down, verifies **AC-8**
- Reach: an agent on every management operation without the mark gets `403`; with the mark and no scope `auth.scope_required`; an agent hitting `/v1/agent_tokens` gets `403`, verifies **AC-6**, **AC-9**, **AC-10**
- Issuer cap: demote the issuer to viewer, then a write (management and client) answers `role_required` and a read passes; remove the issuer, then `issuer_inactive`, verifies **AC-11**
- Project binding: route and header with another project, verifies **AC-12**
- RLS: an agent without `admin` cannot read a row closed to guests; with `admin` it can, verifies **AC-13**
- Dry run only: change without header `403`, `false` or a repeated header `403`, with header the envelope and nothing changed (apply, row probe), self revoke allowed, verifies **AC-14**
- Destructive apply by an agent `403` and nothing runs; a `set_rules` plan from an agent without `admin` `403`, with `admin` it applies; the same plans applied by a person work, verifies **AC-15**
- Issuer demoted to viewer can still self revoke; ending job spares a token created after the event, verifies **AC-11**, **AC-18**
- Own endpoints: get, revoke current, audit events show only this agent's rows; a key caller gets `403`, verifies **AC-16**, **AC-17**
- Ending: each of the five events revokes the issuer's live tokens with the right reason, twice is a no op; `project.deleted` removes rows; trim removes rows ended over 30 days, verifies **AC-18**, **AC-19**, **AC-21**
- Allow list scan for the two functions; project wall test across projects, verifies **AC-20**
- Console Playwright and axe: create with token shown once, revoke, viewer view, verifies **AC-22**
- CLI unit and integration: `ORVANO_TOKEN=ora_…` whoami, link, db migrate status, logout; agent-tokens create, list, revoke, verifies **AC-23**
- SDK unit tests for the option checks; integration `getCurrent` and `listAuditEvents`, verifies **AC-24**
- Contract cases for the seven operations, verifies **AC-25**

## Build plan

Tracer Bullet: one thin thread first (issue a token, call with it, see it in the audit log), then thicken.

1. Create the `Ai` module (csproj, `AiModule`, `AiOptions`, `AiDbContext`, `InitialAi` with the table, wall and both functions), register it in the host, solution, Dockerfile and test projects; add `AgentScopes`, the two events, `AgentTokenSecret`, the `AgentToken` aggregate, satisfies **AC-1**, **AC-3**, **AC-20**
2. Thread: `agent_token.create`, `AgentTokenIdentifyStage` and the agent steps in `Authorize` (fail closed, surface, scopes); `GET /v1/agent_token`; an integration test that issues, calls and finds the audit row under the agent's name, satisfies **AC-1**, **AC-7**, **AC-9**, **AC-16**
3. List, get, revoke, revoke current, the limit and the validation matrix, satisfies **AC-3**, **AC-4**, **AC-5**, **AC-6**
4. Refusal codes, the limiter, the touch, database failure, satisfies **AC-8**, **AC-21**
5. `.AllowsAgents`, `AgentCoverage` and its test, the marks on the eight operations, the project route check, satisfies **AC-10**, **AC-12**
6. Issuer cap (role step wording, viewer writes), permission rules tests, satisfies **AC-11**, **AC-13**
7. Dry run only and the destructive apply refusal, satisfies **AC-14**, **AC-15**
8. Own audit events endpoint in `Audit/`, satisfies **AC-17**
9. Ending: both consumers, the revoke job, forget project, the trim, `EventConsumerTests`, satisfies **AC-18**, **AC-19**, **AC-21**
10. Secret hygiene and idempotency tests, metrics, satisfies **AC-2**, **AC-26**
11. Contract: scheme, extension, codes, regenerate, contract cases; regenerate the SDKs, satisfies **AC-25**
12. SDK seams (TS `agentToken`, Dart `agentToken:`), unit tests, SDK test server tokens, integration tests, satisfies **AC-24**
13. Console section with Playwright and axe tests, satisfies **AC-22**
14. CLI: token check, agent branches, `agent-tokens` commands, unit and integration tests, satisfies **AC-23**
15. Docs page and sample, CLI reference, sidebar test, smoke test, earlier document changes, satisfies **AC-26**

## Consequences

**Positive**:
- An agent gets exactly the power a person chooses, for hours not forever, and never more than that person keeps.
- MCP (39), OAuth (74) and approvals (75) build on one identify stage, one mark and one issuing aggregate.
- The audit log answers "which agent, issued by whom" for every change.

**Negative / tradeoffs**:
- Every agent call reads its token and its issuer's membership: two indexed reads per request.
- A new module, schema, two consumers and three jobs to run and test.
- Sign out everywhere and password changes end tokens after seconds, not instantly.
- Opening a `management` endpoint to agents is a deliberate, per endpoint act; the MCP features must add marks as they go.
- Agents cannot apply destructive migrations until the approval queue exists.

**Neutral**:
- The contract gains five refusal codes on every operation that needs a caller, like the key codes.
- `ai.agent_tokens` rows disappear 30 days after they end; the audit log keeps their story.

## Follow-up

- [x] Feature 39 (MCP server v0) tags operations `x-mcp` and reuses `AgentTokenIdentifyStage`; any new `management` tool endpoint takes `.AllowsAgents`.
- [x] Feature 74 (OAuth for agents) issues through `AgentToken.Issue` with the consenting person as `issued_by`. Done inside the Ai module, with no `Orvano.Contracts` interface ([spec 0063](../0063-oauth-sign-in-for-agents/index.md)).
- [ ] Feature 75 (approval queue) replaces `agent.approval_required` on destructive applies with a pending approval.
- [x] `/sync`: the named outbox exceptions (agent token touch, trim, project cleanup), the `.AllowsAgents` rule and `AgentCoverageTests`, the `Ai` module in `server/AGENTS.md`, the CLI `ora_` rule in `cli/AGENTS.md`.
