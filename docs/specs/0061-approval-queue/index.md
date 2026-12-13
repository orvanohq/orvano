# 0061. Approval queue: an agent's destructive or rules changing plan waits as an `apr_` approval that a person approves once, under their own rights and the agent's live cap

**Date**: 2026-12-12
**Status**: Accepted

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): the queue gains the kinds `bucket_delete` and `function_delete` (`ApprovalKinds` moves to `Orvano.Contracts`), the void reasons `target_missing` and `target_changed` (thirteen in all), and `bucket.deleted` and `function.deleted` on the `ai_approvals` consumer; the approval meters gain a `kind` tag.

## Summary

Today an agent that tries to apply a migration that drops data (or, without the `admin` scope, changes permission rules) is simply refused with `agent.approval_required`. This spec turns that refusal into a request a person decides. The apply answers normally with the plan still unapplied and a `pending_approval` holding an approval ID (`apr_…`); the approval stores a snapshot of exactly what would run and a fingerprint (digest) of the plan. A developer or admin sees it on the console's new Approvals page (and a count in the top bar), and approves or rejects it. Approving runs that very plan once, as the approving person, and only while the agent's token is still live and its issuer still a developer; a plan that went stale, changed, or whose agent lost its rights never runs. Every request and decision is an event with an audit row. Building it means one new table and four endpoints in the `Ai` module, a small seam in `Orvano.Contracts` that the Database module plugs migrations into, an MCP tool, a console page and badge, a CLI exit code and a docs page.

## Requirements

**User stories**:
- As a developer, I want my coding agent's request to drop a column to wait for me instead of failing, so that the agent can carry on and I decide with the exact SQL in front of me.
- As a developer or admin, I want to approve or reject from one page, and see a count of what waits in the top bar, so that nothing an agent asked for sits unnoticed.
- As an admin, I want an approved plan to run exactly once, as the person who approved it, and never when the plan or the agent changed since the request, so that an approval cannot be replayed or stretched.
- As an admin, I want every request and decision in the audit log, so that I can answer who asked for what and who allowed it.
- As a coding agent, I want the apply to answer a normal result with an approval ID and a tool to poll, so that I can tell the person why and learn the outcome.
- As a contributor adding agent reach to buckets, functions, sites or keys (feature 76), I want one seam to plug a new kind of approval into, so that I never write a second queue.

**Acceptance criteria** (the contract, each one checkable on its own):

*Requesting*

- **AC-1**: `POST /v1/db/migrations/{migration_id}/apply` (`migration.apply`) from an agent caller, on a plan that passes every existing check (found, planned, not expired, `confirm` matching exactly as today) and that holds a drop (`confirm` not empty), or a `set_rules` operation while the agent lacks `admin`, answers `200` with the migration body, `status` still `planned`, and `pending_approval: {id, status: "pending", expires_at}`. Nothing in the project's schema changes. In one Ai transaction an `ai.approvals` row is written with `status = 'pending'`, plus one `approval.requested` event and its audit row whose actor is the agent (`actor_type` `agent`, the token's ID and name). An agent with `admin` applying a `set_rules` plan with no drop applies it as today. The answer no longer uses `agent.approval_required` for migrations. The apply checks in this order: the body (`reason`, AC-2), the plan (`RefusalFor`), `confirm`, then whether an agent must wait. So an agent that sends a wrong or empty `confirm` on a drop gets `422` `db.confirmation_required` as a person would, not an approval (today it gets `agent.approval_required` first).
- **AC-2**: The apply request gains an optional `reason` (1 to 500 characters after trimming; no control character except a line feed), else `400` `request.validation_failed` on `reason`, for any caller, before any other check. It is stored only when an approval is made and is ignored otherwise. A second apply of the same plan by the same token while its approval is pending answers the same `pending_approval` (same ID) and writes no row, event or audit row (the reason is not updated; the claim of its `Idempotency-Key` is marked committed). After a reject or a void, the same token applying the same plan makes a new approval with its new reason. Another agent token applying the same plan gets its own approval. With `Ai:Approvals:MaxPendingPerProject` (100) live pending approvals in the project, a new one answers `409` `approval.limit_reached`. A dry run of the apply answers the dry run envelope whose `result` holds `pending_approval` and leaves no row. A dry run only token can therefore never create an approval.
- **AC-3**: The approval holds a snapshot made by the Database module at request time: `kind` `migration`; `target_id` the `mig_` ID; `title` built from the operations (one operation: "Drop column legacy_slug from recipes", "Drop table notes", "Change permission rules of notes", and so on; more: the first one's title plus " and N more changes"); `preview` with `lines` (the plan's SQL statements in run order), `destructive`, `changes_rules`, `affects` (the `confirm` names, or for a rules only plan the tables whose rules change), `warnings` (each plan warning's message); `digest`, the SHA-256 of the plan's canonical text (AC-21); `expires_at` the earlier of the plan's `expires_at` and the token's `expires_at`; `via` `mcp` when the apply came through `/mcp` (the in process request carries `InProcessOperationFeature`), else `api`; the agent token's ID and name, and its issuer's account ID (all from the request's `AgentCaller` and actor, passed in `ApprovalRequest`).

*Reading*

- **AC-4**: `GET /v1/approvals` (`approval.list`) answers a standard page (`limit` 1 to 200, default 50, `cursor`) of the project's approvals. `status` is `pending` (default: pending and not past `expires_at`, newest first by `id`), `decided` (approved, rejected, voided, or pending past `expires_at`, newest decision first by `coalesce(decided_at, expires_at)` then `id`, a two key cursor) or `all` (newest first by `id`); any other value answers `400` on `status`. `GET /v1/approvals/{approval_id}` (`approval.get`) answers one approval in any state. Each body carries `id`, `project_id`, `kind`, `target_id`, `status` (`expired` when stored `pending` and `expires_at` is not later than now), `title`, `reason`, `preview`, `agent: {id, name, status}` (the token's `live`, `revoked` or `expired`, or `ended` when its row is gone, which happens 30 days after it ends or when the project's tokens are deleted), `issued_by: {id, name, email}` (current account values, `null` name and email when the account is gone), `via`, `created_at`, `expires_at`, `decided_at`, `decided_by: {id, name} | null`, `note`, `void_reason`. No body holds the digest. To an agent caller `issued_by.name`, `issued_by.email` and `decided_by.name` are always `null` (IDs only), so a prompt injected agent learns no person's name or email. An approval of project A asked for with project B answers `404` `approval.not_found`.
- **AC-5**: `GET /v1/approvals/count` (`approval.count_pending`) answers `{pending: n}`, the live pending approvals of the project (not past `expires_at`).
- **AC-6**: An agent caller of `approval.list` or `approval.get` sees only approvals its own token requested: the list filters by token, and another token's approval answers `404` `approval.not_found`. Both carry `.AllowsAgents()` (no scope, on purpose: an agent may always read its own requests, even with only `database.read`) and `approval.list` carries `.McpTool("list_pending_approvals", …)`.

*Deciding*

- **AC-7**: `POST /v1/approvals/{approval_id}/approve` (`approval.approve`), from a developer or admin (console session or CLI login), with an optional `note` (as `reason`'s rule, at most 500 characters), locks the approval row without waiting (`FOR NO KEY UPDATE NOWAIT`), and when it is pending, not past `expires_at`, the agent's cap holds (AC-10) and the target runs, answers `200` with the approval, `status` `approved`, `decided_by` the caller, `decided_at` now. The plan is applied by the same code a person's apply uses, inside the approve request, so `migration.applied` and its audit row name the approving person as actor and `applied_by` shows that person. One `approval.approved` event and its audit row (actor the approver, diff `before` `{status: pending}`, `after` `{status: approved, note}`) are written in the Ai transaction after the run.
- **AC-8**: An approved plan runs exactly once. Two approves sent at the same moment answer one `200` and one `409`: `approval.in_progress` (with `Retry-After: 5`) while the first still holds the row, `approval.decided` after; the migration is applied once. A reject during an approve's run answers `approval.in_progress` the same way. Any approve or reject of an approval that is not pending answers `409` `approval.decided` (the `detail` names its status and who decided). A retry with the same `Idempotency-Key` replays the first answer. If a person applies the plan directly while the approval is pending, a later approve never applies it a second time (AC-9, `plan_applied`).
- **AC-9**: A stale or changed plan never runs. When at approve time the plan is gone (discarded or trimmed: `plan_missing`), applied (`plan_applied`), expired (`plan_expired`), planned on an older schema version or no longer planning to the same SQL (`plan_stale`), refused by its bucket check (`plan_invalid`), or its canonical text (operations, `confirm`, base version and statements, AC-21) no longer hashes to the stored `digest` (`plan_changed`, checked inside the apply's schema and row lock), nothing runs: the approve answers `409` `approval.stale` whose `detail` names the reason, the approval becomes `voided` with that `void_reason`, and one `approval.voided` event and its audit row (actor the approver) are written. A pending approval past its `expires_at` answers `409` `approval.expired` and changes nothing.
- **AC-10**: The agent's live cap is checked at approve time, before the target runs: the token still exists, is not revoked (`agent_revoked`) and not expired (`agent_expired`); its issuer still has a membership in the token's organization (`issuer_inactive`) with the developer role or higher (`issuer_role`); the token still holds the kind's required scope, `database.write` for migrations (`scope_missing`). A failure voids the approval exactly as AC-9 says, with that reason.
- **AC-11**: A run that fails without the plan being at fault changes no approval: `db.migration_failed` (a statement failed and rolled back) and `db.apply_in_progress` (with its `Retry-After`) and `project.not_found` answer as the apply answers them, the approval stays `pending`, and no approval event or audit row is written. A later approve can still run it. A failed or refused attempt is not a decision, so it is not audited, exactly as a direct apply that fails writes no audit row today; the metric and the log line record it.
- **AC-12**: `POST /v1/approvals/{approval_id}/reject` (`approval.reject`), from a developer or admin, with an optional `note`, on a pending approval not past `expires_at`, answers `200` with `status` `rejected`, `decided_by`, `decided_at` and `note`, and writes `approval.rejected` and its audit row (actor the person). The plan stays planned. An agent polling sees the status and the note.
- **AC-13**: `approve` and `reject` honor `Orvano-Dry-Run` and `Idempotency-Key`. A dry run approve runs every check and the target as a dry run (the apply's own dry run: SQL recorded, rolled back) and answers the envelope; no approval, schema, event or audit row changes, and a check that would void answers `409` `approval.stale` without voiding (the void's event and audit row are written and rolled back with the rest). Errors are never wrapped in the envelope, and a dry run claims no `Idempotency-Key` (the middleware skips the claim).
- **AC-14**: Access: `approve`, `reject` and `count_pending` carry `.RequiresRole(ApiRole.Developer)` (count: `Viewer`) and no agent mark, so an agent token gets `403` `auth.forbidden` there; a viewer's approve or reject answers `403` `auth.role_required`; `list` and `get` are `viewer`. Every operation is `management` and `.RequiresProject()`. `RoleCoverageTests`, `AgentCoverageTests` and `RoleMatrixTests` pass.

*Lifecycle*

- **AC-15**: An `ai_approvals` consumer on `migration.applied`, `migration.discarded` and `agent_token.revoked` enqueues `ai.recheck_approvals` for the event's project (dedupe key per event), carrying the event's `approval_id` and actor when a `migration.applied` holds one. The job holds the project (`IProjectDirectory.HoldAsync`). First, when it carries an `approval_id`, it waits for that row's lock (`FOR NO KEY UPDATE`) and, if the row is still `pending`, marks it `approved` with `decided_by` the event's actor and `decided_at` the event's time, writing `approval.approved` and its audit row (actor `system`): this heals an approve whose migration committed but whose Ai transaction did not. Then, for each other pending approval not past `expires_at` (`FOR NO KEY UPDATE SKIP LOCKED`, so a row an approve holds is skipped), it asks the target first: a migration applied under this very approval (`db_meta.migrations.approval_id`, written by the apply in its own transaction) heals the approval to `approved` exactly as above, with `decided_by` the migration's `applied_by` and `decided_at` its `applied_at`, so a recheck for another event that runs before the heal job never voids it; otherwise it checks the agent's cap (AC-10) and the target's cheap checks only (plan missing, applied by anyone else, expired, base version behind the schema, digest), and voids each that cannot run with `approval.voided` and its audit row (actor `system`, organization from the row). `plan_stale` by a fresh re-plan and `plan_invalid` are found only by an approve. Running it twice writes nothing the second time. An approve of a pending approval whose migration already ran under it answers `200` `approved` (decided by that person) and runs nothing.
- **AC-16**: A daily trim (`ai.approvals.trim`, 03:55 UTC) deletes approvals whose `coalesce(decided_at, expires_at)` is older than `Ai:Approvals:KeepDecided` (90 days), with no event (a named exception to the outbox rule). The existing `ai.forget_project` job also deletes the project's approvals when `project.deleted` arrives. `ai.approvals` sits behind the project wall.

*Surfaces*

- **AC-17**: MCP: `list_pending_approvals` lists the calling agent's approvals (default `pending`; `status: "all"` shows outcomes). `apply_migration` on a plan needing approval returns a normal result (not a tool error) whose `pending_approval` holds the ID, and its description says so and names `reason`. The `agent.approval_required` hint (still used by room rules, buckets, webhooks and email) no longer promises a queue: "A person must make this change in the console, or give the agent a token with the admin scope where that is enough." The pinned tool lists (`McpUnitTests`, `McpConventionTests`) gain `list_pending_approvals`.
- **AC-18**: The console page `/console/project/ai/approvals/?project=<id>` matches the `Approvals` mockup (`docs/design/mockups/Approvals.png`): eyebrow "AI", heading "Approvals", the line "Destructive changes requested by AI agents wait here until a person approves them."; one card per pending approval with the amber header (icon, "Pending approval", the agent's name and the issuer's email, a "via MCP" or "via API" badge, the relative time as a `<time>` with the exact time in its title), the title as a heading, the reason under the label "Reason given by the agent", the preview lines in a monospaced block, a "Destructive" badge (or "Changes rules") with the consequence line, the expiry, and for a developer or admin "Reject" and "Approve change". Approve asks for confirmation in a dialog naming what it drops; Reject opens a dialog with an optional note. An approval whose agent is not `live` shows "This agent's token has ended, so this change can no longer run. Reject it." and no Approve. Below, "Recent decisions" is a table (Change, Agent, Decision with a dot and the word, By, When) of the `decided` list with "Load more". Empty, loading and error states exist; a `409` from approve shows its detail in the card and refreshes the list. A viewer sees everything but the two buttons. Every control works by keyboard, focus returns after each dialog, status never relies on colour alone, and the page passes the axe checks in light and dark.
- **AC-19**: The top bar shows, inside a project, a link "N pending approval(s)" in the mockup's amber style (shield icon) to the Approvals page when `count_pending` is above zero, and nothing otherwise. It refreshes every 30 seconds, on window focus and after each decision. The AI rail entry opens the Approvals page.
- **AC-20**: The CLI `orvano db migrate up` with an agent token stops at a file whose apply answers `pending_approval`, prints `pending_approval: apr_…` and the line "A person must approve this in the console (AI, Approvals). Files after it were not applied." on stderr, and exits `10` with `cli.approval_pending` (JSON: the file's entry carries `pending_approval`, and the error object). `--reason <text>` passes `reason` on each apply. The exit code and code join the CLI reference.
- **AC-21**: The digest is the SHA-256 of the UTF-8 JSON array `["orvano.migration.v1", "<mig_ id>", <base_version>, "<operations JSON text, as stored>", ["<confirm names, sorted ordinally>", …], "<statement 1>", …]` written with the default `System.Text.Json` escaping (`MigrationDigest.Of`, one function, unit tested with a fixed vector). The digest never leaves the server.
- **AC-22**: `contract/` is regenerated: the five operations, `pending_approval` on the migration body and `reason` on the apply request, the four events, the new error codes, the optional `approval_id` on `migration.applied`; `contract export --check` and `generate --check` pass, each operation has a contract case, and `@orvano/management` gains the `approval` service. The docs site gains `/docs/start/approvals/` with a compiled sample (`website/samples/typescript/approvals.ts`, an agent polling with `fetch`), the MCP page and the CLI reference are updated, and `orvano.ai.approvals.*` metrics are recorded as *Observability* says. Every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 2: a typed approval of a stored plan, owned by the `Ai` module, created by the owning module through `IApprovalRequests` and run back through `IApprovalTarget`, bound to the plan by a digest checked inside the apply's own lock.

The apply that would have been refused asks the queue for an approval and answers normally; approving runs the stored plan once through the same apply code under the approving person, after rechecking the agent's token and issuer; the plan's own one shot status, the approval's row lock and the digest together make it run exactly once and never in a changed form.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Answers fixed as requirements (from `docs/design/spec.md`, specs 0028, 0033, 0035 and `AGENTS.md`; the reasoning is in `rationale.md`):
- **What waits**: a migration apply by an agent that drops data, or changes rules without `admin` (the only destructive change an agent can reach today). Bucket, function and site deletes and key rotation have no agent path yet; feature 76 adds each as a new `IApprovalTarget` kind.
- **Other `agent.approval_required` refusals stay refusals** (room rules, bucket rules and `public`, webhook changes, email sends and topics): they are admin only gates, not destructive changes, and keep their direct refusal.
- **How the agent learns**: a normal `200` with `pending_approval` (Stripe's `requires_action` pattern), because the SDK generator allows no body on `202`.
- **Who decides**: a developer or admin, as for applying a migration directly (spec 0011: changes need developer). The agent never decides.
- **Whose rights**: the run is the approving person's request, so their role is checked by `Authorize` and they are the actor; the agent's cap is checked on top.
- **Lifetime**: until the plan or the token expires, whichever is first.
- **Visibility**: members see every approval of the project; an agent only its own.
- **Notifications**: the badge and page only; email or webhooks on a request are a follow up.

Calls made while writing, each with its runner up (reasons in `rationale.md`):
- **One pending approval per plan per token** (partial unique index). Runner up: one per plan, which makes an expired token's request block a new agent.
- **Run inside the approve request, holding the approval row lock taken with `NOWAIT`**, then record the outcome; a second decision while one runs answers `approval.in_progress` at once instead of waiting minutes. Runner up: mark approved first and run in a job, which can leave an approved plan that never ran.
- **The applied migration names its approval** (`approval_id` on `migration.applied`), so the recheck job can mark an approval approved when the process died between the migration's commit and the approval's. Runner up: accept a voided `plan_applied` there, which tells the person their own approved change was refused.
- **Snapshot plus digest**, both stored. Runner up: show the live plan only, which loses the record after the plan trim and lets what was shown drift from what runs.
- **A failed run leaves the approval pending.** Runner up: mark it failed, which forces the agent to plan again after a lock timeout.
- **Voiding through a consumer and a job** as well as at approve time, so the page and the agent's poll do not show dead requests. Runner up: void only at approve time.
- **Title built by the owning module from the operations**, never by the agent; the agent's words go only in `reason`, shown under its own label.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0033, AC-15 and *Apply refusal* | An agent's apply of a destructive plan, or of a `set_rules` plan without `admin`, answers `403` `agent.approval_required` | It answers `200` with `pending_approval` (this spec, AC-1); the error code stays for the other modules' admin gates |
| Spec 0035, AC-10 and *Hint rewrites* | `apply_migration` answers the tool error `agent.approval_required` | A normal result with `pending_approval`; the hint for the remaining refusals changes (AC-17); `list_pending_approvals` joins |
| Spec 0028, apply | The request body is `confirm`; an agent's refusal comes before the `confirm` check | Adds the optional `reason`; the migration body adds `pending_approval` (set only in an apply's answer that waits); `confirm` is checked before an agent waits; `migration.applied` adds an optional `approval_id`; `migration.apply` drops `agent.approval_required` from its errors and adds `approval.limit_reached` |
| Spec 0005, ID prefixes | No approval ID | `apr` `ApprovalId`, owned by Ai |
| Spec 0031, exit codes | `0` to `9`, `130` | Adds `10` `cli.approval_pending` |
| `docs/design/spec.md`, AI layer | "the human approves or rejects in the dashboard (or the MCP client's confirm prompt where supported)" | The dashboard and the API; the MCP confirm prompt is a follow up |
| Root `AGENTS.md`, Rules | Named outbox exceptions | Adds the approval trim; adds the approval rule. For `/sync` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Wire/Ids/ApprovalId.cs` | `apr` |
| `server/src/Orvano.Wire/Errors/ApprovalErrors.cs` | The six `approval.*` codes, in Wire because the Database module answers `approval.limit_reached` |
| `server/src/Orvano.Wire/Events/` | `ApprovalRequested`, `ApprovalDecided` (for `approval.approved` and `approval.rejected`), `ApprovalVoided`; `MigrationApplied` gains an optional `ApprovalId` |
| `server/src/Orvano.Contracts/IApprovalRequests.cs` | `IApprovalRequests.RequestAsync`, `ApprovalRequest`, `ApprovalPreview`, `ApprovalTicket`; `IApprovalTarget` (`Kind`, `RequiredScope`, `CheckAsync`, `RunAsync`), `ApprovalRun`, `ApprovalTargetCheck` (runnable, or a void reason and detail), `ApprovalRunResult` (ran, void reason and detail, or refused with an `ErrorDefinition`, detail and optional `Retry-After`); `ApprovalAgent`; `ApprovalVoidReasons` and `ApprovalText` (the reason and note rule), shared by both modules |
| `server/src/Modules/Orvano.Modules.Ai/Approvals/` | `Approval` (the aggregate: request, approve, reject, void, the derived status, the reason and note rules), `ApprovalRequests` (behind `IApprovalRequests`), `ApprovalEndpoints` (five operations), `ApprovalBodies`, `AgentCap` (the AC-10 check on the token row by ID and `IMembershipDirectory.FindByAccountAsync`, reusing `AgentTokenStatuses` so revoked and expired mean what they mean to `AgentTokenCheck`), `ApprovalDecisions` (approve and reject), `ApprovalWrites` (the decision update with its event and audit row) |
| `.../Orvano.Modules.Ai/Approvals/Lifecycle/` | `AiApprovalsConsumer`, `RecheckApprovalsJob`, `TrimApprovalsJob`; `ForgetProjectJob` (existing) also deletes approvals |
| `.../Orvano.Modules.Ai/Persistence/` | `ai.approvals` in a regenerated `InitialAi` (the wall, indexes, checks) |
| `.../Orvano.Modules.Ai/AiOptions.cs`, `AiErrors.cs`, `AiMetrics.cs`, `AiModule.cs` | `Ai:Approvals:*`, the six codes (registered from `ApprovalErrors`), the meters, registration |
| `server/src/Modules/Orvano.Modules.Database/Changes/` | `MigrationDigest`, `MigrationTitles` (`MigrationApprovalText.cs`), `MigrationApprovals` and `MigrationApprovalTarget` (behind `IApprovalTarget`, `MigrationApprovals.cs`); `MigrationEndpoints` apply asks the queue instead of refusing and takes `reason`; `MigrationApplier.ApplyAsync` takes an optional expected digest and approval ID, checks the digest after the locks and answers a typed `ApplyOutcome` (`Applied`, `Stale` with the void reason, `Refused` with the problem), which the endpoint and `MigrationApprovalTarget` both map; `MigrationBody` gains `PendingApproval` |
| `server/src/Orvano.Infrastructure/Api/Access/AccessMarks.cs`, `server/src/Orvano.Wire/Mcp/McpToolOutcome.cs` | The `agent.approval_required` hint and its MCP rewrite |
| `console/src/ai/approvals/` | `approvals-page.tsx`, `approval-card.tsx`, `decision-dialogs.tsx`, `recent-decisions.tsx`, `approvals.ts` (queries, keys, types) |
| `console/src/shell/approvals-badge.tsx`, `top-bar.tsx`, `nav.ts`, `console/src/app/(console)/project/ai/approvals/page.tsx` | The badge, the rail route and sub nav, the page route (the `/project/ai/` stub goes) |
| `cli/Orvano.Cli/Commands/Db/` | `pending_approval` handling, `--reason`, `cli.approval_pending` exit `10` |
| `contract/`, `sdks/`, `website/`, tests | Regenerated contract and SDKs; docs page and sample; the scenarios below |

### Data model

Schema `ai`, table `ai.approvals` (baseline `InitialAi` regenerated):

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`apr`) | no | Primary key |
| `project_id` | `uuid` | no | No foreign key; removed with the project |
| `organization_id` | `uuid` | no | From `ITenantContext` |
| `kind` | `text` | no | Check `kind IN ('migration')` (a new kind widens it) |
| `target_id` | `uuid` | no | The plan's ID (`mig`) |
| `agent_token_id` | `uuid` | no | The requesting token (`agt`). No foreign key: the token row may be trimmed first |
| `agent_name` | `text` | no | The token's name at request time |
| `issued_by` | `uuid` | no | The token's issuer (`acc`) |
| `via` | `text` | no | Check `via IN ('api', 'mcp')` |
| `title` | `text` | no | Check `char_length BETWEEN 1 AND 300` |
| `reason` | `text` | yes | At most 500 characters |
| `preview` | `jsonb` | no | `{lines, destructive, changes_rules, affects, warnings}`; display only, never run |
| `digest` | `bytea` | no | Check `octet_length = 32` |
| `status` | `text` | no | `pending`, `approved`, `rejected` or `voided` |
| `void_reason` | `text` | yes | Set exactly when `status = 'voided'`; one of the AC-9 and AC-10 reasons |
| `note` | `text` | yes | The decider's note, at most 500 characters |
| `decided_by` | `uuid` | yes | The deciding account; `null` for pending and for a void by the job |
| `decided_at` | `timestamptz` | yes | Set exactly when `status <> 'pending'` |
| `expires_at` | `timestamptz` | no | `min(plan.expires_at, token.expires_at)` |
| `created_at`, `updated_at` | `timestamptz` | no | From `TimeProvider` |

- Unique index `ux_approvals_pending_target` on `(project_id, kind, target_id, agent_token_id) WHERE status = 'pending'`.
- Index `ix_approvals_project_id_id` on `(project_id, id)` (the `all` list and the wall); index `ix_approvals_project_ended` on `(project_id, coalesce(decided_at, expires_at), id)` (the `decided` list and the trim). The pending list and the count use the unique index's partial rows.
- The kind's required scope is not stored: `IApprovalTarget.RequiredScope` answers it at decision time.
- `EnableProjectWall("ai", "approvals")`.

**State transitions**: `pending` to `approved` (approve ran), `rejected` (reject), or `voided` (an approve attempt or the recheck job found it cannot run). All three are final. `expired` is never stored: a `pending` row past `expires_at` reads as `expired`, and only the trim removes it.

### Flows

Every change reads `TimeProvider` once and uses that time for rows, events and audit rows.

**Request** (inside `migration.apply`, agent caller): after the body check, `RefusalFor` and the `confirm` check, when `AgentRefusalFor` names a reason (unchanged rule), the handler builds the `ApprovalRequest`: title, preview and digest from the record, `TargetExpiresAt` the plan's, and the agent's facts from the request (`AgentCaller` on `HttpContext.Features` for the token ID, issuer and expiry, `ITenantContext.Actor` for its name, `InProcessOperationFeature` for `via`, the body for `reason`). It calls `IApprovalRequests.RequestAsync`, which needs no `HttpContext`. The queue opens an Ai transaction under the project's wall, takes `pg_advisory_xact_lock(hashtext('ai.approvals:' || project_id))`, returns the existing pending row for `(project, kind, target, token)` when there is one (`Created: false`, then `IdempotencyClaim.MarkCommittedAsync`), counts live pending at the limit, inserts, writes `approval.requested` and its audit row, and commits through `ChangeCommitter`. The handler answers the migration body with `PendingApproval`. `orvano.db.agent_applies_refused` becomes `orvano.db.agent_applies_queued` (tag `reason`).

**Approve** (`approval.approve`): one Ai transaction under the wall: load the row `FOR NO KEY UPDATE NOWAIT` (missing `404`; a lock not available, SQLSTATE `55P03`, answers `409` `approval.in_progress` with `Retry-After: 5`); not pending `409` `approval.decided`; past `expires_at` `409` `approval.expired`; `AgentCap.CheckAsync` (AC-10); the target for `kind` (`IEnumerable<IApprovalTarget>`, unknown kind is a server error); `RunAsync(new ApprovalRun(projectId, organizationId, targetId, digest, approvalId))`, which for migrations calls `FindBucketsAsync` and `MigrationApplier.ApplyAsync(…, expectedDigest, approvalId)` in its own tenant transaction (the request's `ITenantContext` is the approver, so `applied_by` and `migration.applied` name them). On `Ran`: set `approved`, `decided_by`, `decided_at`, `note`; write `approval.approved` and its audit row; commit; `200`. On a void reason (from the cap or the run): set `voided` and `void_reason`; write `approval.voided` and its audit row; commit; `409` `approval.stale`. On `Refused`, or an `ApiException` from the run: the Ai transaction rolls back and the refusal is answered. In a dry run nothing commits (AC-13). The approve's `Idempotency-Key` claim lock (`Api:Idempotency:ClaimLock`, 1 minute) is shorter than the longest run (`ApplyTimeout`, 2 minutes), exactly as for a direct `migration.apply` today: a retry that takes the claim over makes the first request's commit fail and roll back (`IdempotencyClaimLostException`), which is safe; the retry then meets `approval.in_progress` or the decided approval.

The applier answers a typed `ApplyOutcome`, never error codes to parse; for an approved run it maps: `db.migration_not_found` to `plan_missing`; `db.migration_not_planned` to `plan_applied`; `db.migration_expired` to `plan_expired`; `db.plan_stale` to `plan_stale`; `db.migration_invalid` to `plan_invalid`; a digest mismatch (computed from the record read under `FOR UPDATE` and the schema lock, compared with `CryptographicOperations.FixedTimeEquals`) to `plan_changed`; `project.not_found` and `db.apply_in_progress` to `Refused`; `db.migration_failed` passes as its exception.

**Reject** (`approval.reject`): the same `NOWAIT` lock and pending and expiry checks; set `rejected`, `decided_by`, `decided_at`, `note`; write `approval.rejected`; commit; `200`.

**Recheck** (`ai_approvals` consumer, `ai.recheck_approvals` job with `{project_id, approval_id?, decided_by?, decided_at?}`): `HoldAsync`; the heal step of AC-15 for `approval_id`; then per live pending row (`FOR NO KEY UPDATE SKIP LOCKED`, status checked again): `AgentCap.CheckAsync`, then `IApprovalTarget.CheckAsync(project, target, digest)` (the migration side reads the record and the schema version on the app login: missing, applied, expired, base version behind, digest mismatch; no re-plan); void each failing one with actor `system`, its `organization_id` read from the row. A demoted issuer (`member.role_changed`) is not a trigger: their approvals stay pending until an approve voids them with `issuer_role`, which is safe.

**Trim** (`ai.approvals.trim`, daily 03:55 UTC, `MaxConcurrency = 1`): project by project under the wall, deletes rows with `coalesce(decided_at, expires_at) < now - KeepDecided` (`FOR UPDATE SKIP LOCKED` in the selecting subquery), no event.

### API surface

All under `/v1`, tagged `management`, `.RequiresProject()`.

| Endpoint (operation) | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/db/migrations/{migration_id}/apply` (`migration.apply`, changed) | POST | `confirm`, `reason` (opt) | `200` migration body, `pending_approval` when queued | as today | `400` on `reason`, `409` `approval.limit_reached` (`agent.approval_required` no longer listed) |
| `/approvals` (`approval.list`) | GET | `status`, `limit`, `cursor` | `200` page of approvals | viewer, `.AllowsAgents()`, MCP `list_pending_approvals` | `400` on `status`, `page.invalid_cursor` |
| `/approvals/count` (`approval.count_pending`) | GET | none | `200` `{pending}` | viewer | none |
| `/approvals/{approval_id}` (`approval.get`) | GET | `approval_id` | `200` approval | viewer, `.AllowsAgents()` | `404` `approval.not_found`, `id.invalid`, `id.wrong_type` |
| `/approvals/{approval_id}/approve` (`approval.approve`) | POST | `note` (opt) | `200` approval | developer | `404`, `409` `approval.decided`, `approval.expired`, `approval.stale`, `approval.in_progress`; plus `db.migration_failed` (`422`), `db.apply_in_progress` (`409`), `project.not_found` |
| `/approvals/{approval_id}/reject` (`approval.reject`) | POST | `note` (opt) | `200` approval | developer | `404`, `409` `approval.decided`, `approval.expired`, `approval.in_progress` |

**Approval body** as AC-4; `preview` is `{lines: string[], destructive: boolean, changes_rules: boolean, affects: string[], warnings: string[]}`. **`pending_approval`** is `{id, status, expires_at}`.

**Errors** (docs link `/docs/start/approvals/`):

| Code | Status | Title | Hint |
|---|---|---|---|
| `approval.not_found` | 404 | Approval not found | List the project's approvals. An ID starts with `apr_` |
| `approval.decided` | 409 | Approval already decided | Refresh the list: someone approved, rejected or voided it |
| `approval.expired` | 409 | Approval expired | The plan or the agent's token expired. The agent can plan and ask again |
| `approval.stale` | 409 | This approval can no longer run | The plan changed or the agent lost its rights since the request, so it was voided. The agent can plan and ask again |
| `approval.in_progress` | 409 | Approval being decided | Someone is deciding it right now. Wait a few seconds and refresh |
| `approval.limit_reached` | 409 | Too many pending approvals | Approve or reject the pending ones first. A project holds at most <n> |

### Events

Registered by the Ai module, resource `approval`, each with its audit row (target `approval`, the ID). No payload or audit row holds the preview lines or the digest.

| Event | Written by | Payload | Audit diff |
|---|---|---|---|
| `approval.requested` | request (actor the agent) | `approval_id`, `kind`, `target_id`, `agent_token_id`, `title`, `expires_at` | `before` null; `after` `{kind, target_id, title, status: pending, expires_at}` |
| `approval.approved` | approve (actor the person), or the recheck's heal step (`system`, `decided_by` the person) | `approval_id`, `kind`, `target_id`, `agent_token_id` | `{status: pending}` to `{status: approved, note}` |
| `approval.rejected` | reject (actor the person) | same | `{status: pending}` to `{status: rejected, note}` |
| `approval.voided` | approve attempt (the person) or recheck (`system`) | same plus `reason` | `{status: pending}` to `{status: voided, reason}` |

### Console

Folder `console/src/ai/approvals/`, TanStack Query with keys `["approvals", projectId, status]` and `["approvals-count", projectId]`; every decision invalidates `["approvals", projectId]` and `["approvals-count", projectId]` and, on approve, `["migrations", projectId]` and `["schema", projectId]`. Tokens only (the amber pending header uses the warning tokens, the badge the same, the Destructive badge the danger tokens). Cards use `<article aria-labelledby>`; Approve's confirm dialog: title "Apply this change now?", body "It runs as you and cannot be undone. It drops: <affects>." (rules: "It changes who may read or write rows in: <affects>."), buttons "Cancel" and "Approve and apply". Reject dialog: title "Reject this change?", an optional note (textarea, zod mirrors the 500 character rule), "Reject". Errors from a decision show in the card's alert region (`role="alert"`). Relative times by `Intl.RelativeTimeFormat`. The page is `export const metadata` from its `nav.ts` entry.

### CLI

`db migrate up`: an apply answer with `pending_approval` ends the loop as AC-20 says; `--reason` (at most 500 characters, checked locally) is sent on every apply. `cli.approval_pending` exit `10`, hint "Ask a person to approve <apr_…> in the console, then run orvano db migrate up again."

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| request | `id` | `ApprovalId.New()` |
| request | `kind`, `target_id` | `"migration"`; the route's `migration_id` |
| request | `title` | `MigrationTitles.Of(operations)` from the stored record |
| request | `preview.lines`, `affects`, `warnings`, `destructive`, `changes_rules` | The record's `Statements`, `Confirm` (or the `set_rules` tables), warning messages, `Confirm.Count > 0`, any `set_rules` |
| request | `digest` | `MigrationDigest.Of(id, BaseVersion, Statements)` |
| request | `reason` | The apply body, trimmed |
| request | `agent_token_id`, `agent_name` | `AgentCaller.Id`; `ITenantContext.Actor.Name` |
| request | `issued_by`, token expiry | `AgentCaller.IssuedBy`, `AgentCaller.ExpiresAt` (checked against the database by this request's identify stage) |
| request | `expires_at` | `min(record.ExpiresAt, token.expires_at)` |
| request | `via` | `InProcessOperationFeature` present on the request: `mcp`, else `api` |
| request | the limit and count | `Ai:Approvals:MaxPendingPerProject`; the count under the project's approval lock |
| list, get | `status` `expired` | stored `pending` and `expires_at <= now` |
| list, get | `agent.status` | The token row (`revoked_at`, `expires_at`), `ended` when missing |
| list, get | `issued_by.name`, `email`; `decided_by.name` | `IAccountDirectory.GetManyAsync` for the page; `null` for an agent caller |
| list | `cursor` | `PageRequest` with one key (`id`) for `pending` and `all`, two (`coalesce(decided_at, expires_at)`, `id`) for `decided` |
| approve | approver's rights | `Authorize` with the caller's live role (`.RequiresRole(Developer)`) |
| approve | the agent's cap | The token row; `IMembershipDirectory.FindByAccountAsync(issued_by)` (organization and role); the token's `scopes` contain `IApprovalTarget.RequiredScope` |
| approve | whether the plan still runs as shown | The applier under its locks: status, expiry, base version, re-planned SQL, and `MigrationDigest` against `digest` |
| approve | `applied_by`, the migration event's actor | The approve request's `ITenantContext.Actor` |
| approve | `migration.applied.approval_id` | `ApprovalRun.ApprovalId` |
| recheck heal | `decided_by`, `decided_at` | The `migration.applied` event's actor ID and `occurred_at` |
| approve, reject | `decided_by`, `decided_at`, `note` | The caller; the clock; the body |
| recheck | which approvals | Pending rows of the event's project, not past `expires_at` |
| trim | which rows | `coalesce(decided_at, expires_at) < now - Ai:Approvals:KeepDecided` |
| badge | `n` | `approval.count_pending` |
| console card | issuer email, agent name, via, time | The approval body |
| CLI | exit code | `pending_approval` present on the apply answer |

### Key invariants

- An approval runs at most once: the row lock and `status = 'pending'` admit one decision, and the plan's own `applied` status under the schema lock admits one apply.
- What runs is what was shown: the run re-plans under the lock and compares the SQL (spec 0028), and the digest binds the stored operations, `confirm` and statements to the snapshot.
- Two decisions never wait on each other: the second answers `approval.in_progress` at once; the recheck and the trim skip a locked row.
- Nothing runs for an agent that lost its token, its issuer or its scope, or past `expires_at`.
- The agent never approves, rejects or counts; a person always decides, with at least the developer role at that moment.
- Every request and decision writes its event and audit row in the transaction that changes the approval; the applied migration is attributed to the approving person.
- The title and preview come from the server; the agent's words appear only as `reason`, labelled as the agent's.

### Security model

- **Request**: only an agent caller reaches the queue, only through an apply its token may call (`database.write`, issuer a developer, not dry run only).
- **Decide**: developer or admin, live role, console session (with `Orvano-Csrf`) or CLI login; agents `403`.
- **Read**: any member reads every approval of the project (they can read the plans already); an agent reads only its own.
- **Prompt injection**: `reason` is plain text rendered escaped and labelled; the approve dialog repeats the server built facts (what it drops), not the agent's text. An agent reads no person's name or email (AC-4).
- **Abuse**: pending approvals per project are capped; the normal rate limits apply.

### Configuration required

No new environment variable. New settings (`ValidateOnStart`; the errors are `approval.not_found`, `decided`, `expired`, `stale`, `in_progress` and `limit_reached`): `Ai:Approvals:MaxPendingPerProject` (100; 1 to 10,000), `Ai:Approvals:KeepDecided` (90 days; 1 to 365 days).

### Observability

Meter `Orvano.Ai`: `orvano.ai.approvals.requested`, `orvano.ai.approvals.decided` (tag `decision`: `approved`, `rejected`, `voided`), `orvano.ai.approvals.voided` (tag `reason`). `Orvano.Database`: `orvano.db.agent_applies_queued` (tag `reason`: `destructive`, `rules`). Logs: `Information` per request and decision (approval ID, migration ID, decision, reason), never the SQL, reason or note text.

### Critical test scenarios

- Thread: an agent plans a `drop_column`, applies with a `reason`, gets `pending_approval`; a developer lists, approves; the column is gone; `migration.applied` names the person, `approval.requested` the agent, `approval.approved` the person, verifies **AC-1**, **AC-3**, **AC-4**, **AC-7**
- Requests: same token twice gives one approval; a second token its own; `reason` matrix; limit at 101; dry run leaves no row; an `admin` agent's rules only plan applies directly, verifies **AC-2**
- Exactly once: two approves in parallel, one `200` and one `409` (`approval.in_progress` or `approval.decided`); reject during an approve's run; idempotent retry replays; a person applies first, then approve voids `plan_applied`; approve against a discard in flight; approve against the recheck job (the job skips the locked row); approve against a project delete (`project.not_found`, the approval stays, the forget job deletes it), verifies **AC-8**
- Heal: a `migration.applied` with an `approval_id` whose approval is still pending (the Ai commit lost) makes the job mark it approved with the person as `decided_by`, verifies **AC-15**
- Stale: discard, expire, another migration applied (schema moved on), bucket deleted, digest altered in the row: each `409` `approval.stale`, voided with the reason, nothing changed, verifies **AC-9**
- Cap: token revoked, token expired (clock), issuer removed, issuer demoted to viewer: each voids with its reason, verifies **AC-10**
- Failure: a statement that fails (a `NOT NULL` column on rows with nulls in a combined plan) answers `db.migration_failed` and the approval stays pending; `db.apply_in_progress` likewise, verifies **AC-11**
- Reject with a note; the agent sees it; plan still planned, verifies **AC-12**
- Dry runs of approve and reject change nothing, verifies **AC-13**
- Access: agent on approve, reject, count `403`; viewer approve `403` `auth.role_required`; agent reading another token's approval `404`; an agent's body has no names or emails; other project `404`, verifies **AC-4**, **AC-6**, **AC-14**
- Order: an agent's drop with a wrong `confirm` answers `db.confirmation_required`; a person's bad `reason` answers `400`, verifies **AC-1**, **AC-2**
- Recheck job on each event type; twice is a no op; trim and project delete, verifies **AC-15**, **AC-16**
- MCP: `apply_migration` result carries `pending_approval`; `list_pending_approvals` shows it, verifies **AC-17**
- Digest vector unit test; title unit tests per operation type, verifies **AC-3**, **AC-21**
- Console Playwright and axe: cards, approve with confirm, reject with note, `409` in card, viewer view, empty, badge counts and hides, verifies **AC-18**, **AC-19**
- CLI unit and integration: pending approval exits `10` with the JSON entry, verifies **AC-20**
- Contract cases for the five operations, verifies **AC-22**

## Build plan

Tracer Bullet: one thin thread first (an agent's destructive apply waits, a person approves, the column is dropped, the audit log shows both), then thicken.

1. Wire `ApprovalId` and the four events; the Contracts seam; `ai.approvals` in a regenerated `InitialAi`; the `Approval` aggregate and `Ai:Approvals` options, satisfies **AC-1**, **AC-16**
2. Thread: `MigrationDigest`, `MigrationTitles`, the apply asking `IApprovalRequests`; `ApprovalRequests`; `approval.list` and `approval.approve` with `MigrationApprovalTarget` and the applier's expected digest; an integration test of the thread, satisfies **AC-1**, **AC-3**, **AC-4**, **AC-7**, **AC-21**
3. Exactly once, stale reasons, the agent cap, failures that leave it pending, satisfies **AC-8**, **AC-9**, **AC-10**, **AC-11**
4. `approval.get`, `count_pending`, `reject`, `reason` and `note` rules, the limit, dry runs, the agent's own view, access marks, satisfies **AC-2**, **AC-4**, **AC-5**, **AC-6**, **AC-12**, **AC-13**, **AC-14**
5. Lifecycle: consumer, recheck job, trim, forget project, `EventConsumerTests` and `SchedulerTests`, satisfies **AC-15**, **AC-16**
6. MCP tool, descriptions and hints, satisfies **AC-17**
7. Contract export, contract cases, SDK regeneration, the pinned lists, satisfies **AC-22**
8. Console page, badge, rail, with Playwright and axe tests, satisfies **AC-18**, **AC-19**
9. CLI `pending_approval`, `--reason`, exit `10`, tests, satisfies **AC-20**
10. Docs page and sample, MCP and CLI reference updates, metrics, earlier documents, satisfies **AC-22**

## Consequences

**Positive**:
- An agent can ask for a destructive change instead of failing, and a person decides with the exact SQL in view.
- One seam (`IApprovalTarget`) carries every later destructive kind (feature 76) without a second queue.
- The audit log tells who asked and who allowed, and the applied migration is attributed to the person.

**Negative / tradeoffs**:
- The approve request holds an approval row lock while the migration runs (up to `Database:Migrations:ApplyTimeout`).
- If the process dies after the migration commits but before the approval does, the approval stays pending until the recheck job sees `migration.applied` with its `approval_id` and marks it approved (actor `system`, `decided_by` the person); the migration ran once either way.
- A second person deciding while an approve runs is told to wait (`approval.in_progress`), not queued.
- `migration.apply` now answers `200` for a plan that did not apply; clients must read `status` or `pending_approval` (the CLI and MCP do).
- A new consumer, two jobs and a trim to run and test.

**Neutral**:
- `agent.approval_required` stays for the admin only gates of other modules.
- Approvals disappear 90 days after they end; the audit log keeps their story.

## Follow-up

- [ ] Feature 76 (MCP full tool set) adds bucket, function and site deletes and key rotation for agents only as new `IApprovalTarget` kinds.
- [ ] Notify people of a new request (email to developers, a webhook event type, realtime for the badge).
- [ ] The MCP client's confirm prompt (elicitation) as a second place to decide, where clients support it.
- [ ] An agent withdrawing its own pending request, and `orvano approvals list|approve|reject` in the CLI.
- [x] `/sync`: the approval trim as a named outbox exception, the approval rule in root `AGENTS.md`, the `Approvals/` folder in `server/AGENTS.md`, the console page in `console/AGENTS.md`, exit `10` in `cli/AGENTS.md`.
