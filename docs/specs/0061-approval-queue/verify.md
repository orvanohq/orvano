# Verify: approval queue · spec 0061

You can run these against a real Orvano from `tools/Orvano.SdkTestServer`, started with the console build served:

```bash
Console__RootPath=$PWD/console/out dotnet run --project tools/Orvano.SdkTestServer -- --out /tmp/sdk.json
```

`M` below is a request with the file's `cli_token` (an admin) and `Orvano-Project`; `A` is a request with an agent token (`ora_…`, scopes `database.read` and `database.write`, no `admin`) issued in that project. Each agent plans `drop_column` or `set_rules` on a table of its own, then applies it. Each step names the acceptance criteria it exercises. A script of these calls ran 36 checks, all passing. Steps the automated suites prove (a runtime run cannot reach them without a clock, a held row lock or two requests at the same moment) are listed at the end.

## The agent asks

- [x] `A POST /v1/db/migrations/{id}/apply` with the wrong `confirm` → `422` first, as before; with the right `confirm` → `200`, the migration still `planned` with `pending_approval: {id: apr_…, status: pending, expires_at}`; the table still has its column → AC-1
- [x] A non admin agent's `set_rules` apply waits the same way; an agent token holding `admin` applies its rules plan directly → AC-1
- [x] The same apply again from the same token answers the same `apr_` ID; a second token gets its own; after a reject, a new apply asks again → AC-2
- [x] `reason` of 501 characters, or holding a tab → `400` `request.validation_failed`; a dry run apply answers the `pending_approval` envelope and stores no approval row → AC-2, AC-13
- [x] The approval reads "Drop column slug from …" (rules: "Change permission rules of …"), with `affects`, `via: "api"`, the trimmed reason and no digest in the answer → AC-3

## People decide

- [x] `M GET /v1/approvals` names the agent and the issuer for a person, newest first; `?status=later` → `400`; the decided list filters by status; a second real project asking for the approval → `404` `approval.not_found` → AC-4
- [x] `M GET /v1/approvals/count` answers `{pending: n}` and follows each decision → AC-5
- [x] `A GET /v1/approvals` lists only its own token's approvals, with `null` names and emails; another token's approval → `404` → AC-6
- [x] `M POST /v1/approvals/{id}/approve` → `200`; the migration is `applied` with `applied_by` the approving account, and the column is gone → AC-7
- [x] A second approve → `409` `approval.decided` ("was approved by SDK tests"); a reject after it → `409` `approval.decided` → AC-8
- [x] A person applies the same plan directly: the other token's approval is voided `plan_applied`; the schema moved on under a rules approval: the recheck job voids it `plan_stale`, and its approve answers `409` → AC-9, AC-15
- [x] Revoking the agent token voids its pending approval `agent_revoked`, and the agent reads its own status `revoked` → AC-10, AC-15
- [x] `M POST /v1/approvals/{id}/reject` with a note → `200`; the agent sees the note with `decided_by` name `null`; the plan stays `planned` → AC-12
- [x] A dry run approve → `200` with `result: approved` and the effects holding `migration.applied` with `approval_id`; the stored approval stays `pending` → AC-13
- [x] `A POST /v1/approvals/{id}/approve` → `403` `auth.forbidden` → AC-14
- [x] A discarded plan: the recheck job voids its approval `plan_missing` → AC-15

## Audit and logs

- [x] `/v1/audit_events` holds `approval.requested` (actor agent), `approval.approved` and `approval.rejected` (actor account, diff before `{status: pending}`, after `{note, status, decided_by}`), `approval.voided` (actor system, with the reason) and `migration.applied` (actor account) → AC-7, AC-12, AC-15
- [x] The host log has one `Information` line per request and decision, and no reason, note or SQL text (0 hits for the reason strings and `DROP COLUMN`) → AC-22

## MCP

- [x] `/mcp` `tools/list` holds `list_pending_approvals`, and `apply_migration` has a `reason` argument; `tools/call apply_migration` on a drop answers (not as an error) with `pending_approval`; `list_pending_approvals` returns it with `via: "mcp"` → AC-17

## CLI

- [x] An agent token, three files: `orvano db migrate up` applies the first, stops at the drop with `pending_approval: apr_…` and "A person must approve this in the console (AI, Approvals). Files after it were not applied." on stderr, then `cli.approval_pending` with its hint, and exits `10`; the plan is kept → AC-20

## Console (signed in on the real host as the admin)

- [x] Inside the project the top bar shows "2 pending approvals" linking to `/console/project/ai/approvals/?project=…` → AC-19
- [x] The page matches the mockup in the dark theme: eyebrow, cards with agent, via, relative time, reason, What it runs, the Destructive tag, consequence line, Expires, then Recent decisions → AC-18
- [x] Approve opens "Apply this change now?" naming the dropped column; confirming applies it, the badge drops to 1, the status reads "Approved. Drop column legacy_slug from recipes_yagn8 ran." and focus moves to the heading → AC-18, AC-19
- [x] Rejecting the rules approval the job had just voided shows the `409` at page level with its detail and refreshes the list → AC-9, AC-18
- [x] A keyboard only reject with a note: "Rejected. … did not run.", the note in Recent decisions, focus on the heading, the badge gone at 0 → AC-18, AC-19
- [x] No console errors except the earlier `401`/`403` probes and the expected `409` → AC-18

## Docs

- [x] `pnpm --filter @orvano/website build`, then the Playwright suite on a free port (another checkout's preview holds 3200): 82 passed, the sidebar with Approvals after MCP server; `samples:check` compiles `approvals.ts` → AC-22

## Proved by the automated suites (not reachable at runtime without a clock, a held lock or two requests at once)

- `ApprovalQueueTests`: the agent's wait to the approve that runs once as that person, the digest stored and checked (AC-1, AC-3, AC-4, AC-7, AC-21); a stale plan voided on approve (AC-5, AC-9, AC-10, AC-12); a reject keeping the plan, a repeat apply reusing the approval, a revoked agent (AC-2, AC-6, AC-11, AC-13)
- `ApprovalScenarioTests`: a held row answering `approval.in_progress` and two approves at once applying the plan once (AC-8); applied, changed and expired plans (AC-8, AC-9); a demoted issuer (AC-10); a busy schema leaving the approval pending (AC-11); dry run and retried keys (AC-8, AC-13); each token's own approvals and another project (AC-2, AC-4, AC-6); the meter, counted only on this host's meters, with nothing on dry runs (AC-22)
- `ApprovalUnitTests`: the reason and note rule, the digest pinned to its documented JSON array, the titles and the void reasons (AC-2, AC-3, AC-7, AC-21); `ApprovalScenarioTests` also runs a non admin agent's rules change through its wait and approve (AC-1, AC-3)
- `ApprovalLifecycleTests`: the consumer and recheck job voiding as the system, the heal of an applied plan still marked pending (AC-15), the trim and a deleted project (AC-16)
- `console/tests/approvals.spec.ts` (11 tests): the mockup render, both dialogs, validation, conflicts, the viewer, empty and failed states, axe in light and dark, the badge (AC-18, AC-19); `MigrateTests` and `CliIntegrationTests` (AC-20)
- `ContractCatalogTests`, `ContractDocumentTests`, `McpUnitTests`, `contract export --check` and `generate --check` (AC-17, AC-22)

## Findings (fixed)

- AC-20 (wording): after an approval stop the CLI said "Applied before this failure", and the error detail repeated "Files after it were not applied." It now says "Applied before it, and still applied: …", and the detail is only "… waits for a person's approval (apr_…)."
- AC-22: no test proved the approval metrics; `ApprovalScenarioTests` now checks each one.

## Observations (not required by the spec)

- Recent decisions shows "Voided" without the void reason. The reason is in the API answer and the audit log; a later console pass could show it.

## Acceptance criteria coverage

AC-1 ✅ · AC-2 ✅ · AC-3 ✅ · AC-4 ✅ · AC-5 ✅ · AC-6 ✅ · AC-7 ✅ · AC-8 ✅ (concurrency by suites) · AC-9 ✅ · AC-10 ✅ (demotion by suites) · AC-11 suites · AC-12 ✅ · AC-13 ✅ · AC-14 ✅ · AC-15 ✅ · AC-16 suites · AC-17 ✅ · AC-18 ✅ · AC-19 ✅ · AC-20 ✅ · AC-21 suites · AC-22 ✅ (contract checks before push)

Verdict: PASS.
