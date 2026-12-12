# 0061. Approval queue: rationale

## Context

Orvano is agent first: an agent token (spec 0033) can plan and apply migrations, and the MCP server (spec 0035) hands that power to coding agents. Two kinds of apply are too dangerous to leave to an agent alone: a plan that drops a table or column (data that cannot come back except from a backup), and a plan that changes permission rules while the agent itself runs under those rules (it could open a table to `any` and read past its own limits). Spec 0033 made both refuse with `403` `agent.approval_required`, which stops the damage but also stops the agent's work: it must tell a person to go apply the plan by hand, and nothing records that it asked.

`docs/design/spec.md` settles the product: destructive changes from an agent go to an approval queue; the agent gets a `pending_approval` result with a plan ID; a person approves or rejects in the dashboard; the agent can poll `list_pending_approvals`; every agent action is tagged in the audit log. The console design has an Approvals page and a top bar badge (`docs/design/mockups/Approvals.png`). The scope row (feature 75) adds that an approved plan runs exactly once and every decision is audited, and the task for this build adds three security requirements at the Beta tier: an approved plan runs exactly once under the approver's rights and the issuing agent's live cap; a stale or changed plan never runs; every decision is audited.

The forces: one transaction never spans two modules (the plan lives in Database, the queue in Ai); a migration plan already has a strong freshness rule (spec 0028: the apply re-plans under the schema lock and refuses `db.plan_stale` unless the SQL is identical); the SDK generator allows no body on a `202`; `Orvano.Contracts` references only `Orvano.Wire`; every endpoint keeps idempotency and dry runs; the agent's own text must never be confused with facts the server vouches for. Without a decision, agents stay blocked on every destructive step, and people apply plans with no trail that an agent asked.

## Interview answers (asked of myself, settled from the design spec, earlier specs and AGENTS.md)

| Question | Answer | Source |
|---|---|---|
| Which changes wait? | Every agent apply the apply refusal names today: a drop, or `set_rules` without `admin`. That is the only destructive change an agent can reach: bucket, function and site deletes and key rotation carry no agent mark yet | spec 0033 AC-15, `docs/design/spec.md` safety model, a scan of the endpoints |
| Do the other `agent.approval_required` refusals queue too? | No. Room rules, bucket rules and `public`, webhook changes, and email sends and topics are admin scope gates, not destructive changes; queuing arbitrary requests would need a replay of any endpoint. They keep the direct refusal | specs 0043, 0044, 0054, 0057 |
| How does the agent hear "pending"? | A normal `200` with the plan still `planned` and `pending_approval`; the SDK generator refuses a `202` with a body | spec 0058 rationale, spec 0035 follow up ("a normal result with the plan ID") |
| Who may approve? | A developer or admin, as for applying a migration; reads are viewer | spec 0011 (changes developer), spec 0028 |
| Under whose identity does it run? | The approving person: the run happens inside their approve request, so `Authorize` checked their live role and the audit names them. The agent's token, issuer and scope are checked again on top | task brief, spec 0033's issuer cap |
| How long does a request live? | Until the plan or the token expires, whichever is first: past either, nothing could run anyway | spec 0028 (24 hour plans), spec 0033 (token expiry) |
| What does the person see? | A server built title and the plan's SQL, warnings and what it drops, plus the agent's reason labelled as the agent's | mockup; prompt injection concern |
| Who sees approvals? | Members, all of the project's; an agent, only its own | spec 0033 (an agent reads only its own audit events) |
| Notifications? | The badge and page only in this feature | scope row, mockup; the rest is a follow up |
| CLI? | `db migrate up` must not misreport a waiting apply as done, so it gains exit `10`; approving from the CLI is a follow up | spec 0031 AC-8, `AGENTS.md` (anything a human clicks, the CLI can do, over time) |
| MCP confirm prompt? | Not now; few clients support elicitation and it adds a second decision path | `docs/design/spec.md` "where supported" |

No question needed the engineer: the design spec, the mockup and the earlier specs settle each product choice above.

## Options considered

### Option 1: Replay a captured request

Store the agent's refused HTTP request (method, path, body, headers) as the approval, and on approval replay it in process through `InProcessApi` as the approver.

**Pros**:
- One mechanism for every refused endpoint, migrations and admin gates alike.
- No per kind code in the owning modules.

**Cons**:
- A request is not a plan: replaying "apply mig_X" is safe only because the plan is immutable, and replaying a bucket update or an email send has no fingerprint of what the person saw.
- Storing request bodies (an email send's content, a webhook secret rotation's answer) keeps data the queue has no business holding.
- `InProcessApi` is limited to MCP on purpose (`InProcessApiAllowListTests`); widening it to replays of any endpoint widens the attack surface.

### Option 2: A typed approval of a stored plan through a Contracts seam (chosen)

The owning module, at the point it would refuse, asks `IApprovalRequests` (Ai) for an approval with a server built title, a display snapshot and a digest of the plan; approving runs it back through the module's `IApprovalTarget`, which re-checks the plan under its own locks.

**Pros**:
- What runs is bound to what was shown (digest plus the re-plan check), and the plan's own status makes the run one shot.
- Each module keeps its tables; Ai keeps the queue; they meet only through Contracts.
- New kinds (feature 76) add a target, not a queue.

**Cons**:
- Each new kind needs a target with a real fingerprint and check.
- The approve request holds a lock while the target runs.

### Option 3: An explicit request operation

Keep the apply refusal, and add `POST /v1/approvals {migration_id, reason}` that the agent calls after being refused.

**Pros**:
- `migration.apply` keeps its "200 means applied" meaning.
- The request is an explicit act with its own idempotency.

**Cons**:
- Two calls for every destructive step, and the design spec's "returns `pending_approval`" is not met.
- An agent that ignores the hint never asks, so the person never hears.

### Option 4: Approve then run later in a job

Record the decision, then apply the plan in a background job as `system`.

**Pros**:
- The approve request returns at once and holds no lock.

**Cons**:
- The run is no longer the approver's request, so their rights at run time are not checked, and the audit row says `system`.
- A crash between decision and run leaves an approved plan that never ran, which a person reads as done.

## Rationale

Option 2 meets the three security requirements with the mechanisms Orvano already trusts. Exactly once comes from two independent one shot gates: the approval row lock with `status = 'pending'`, and the plan's own `applied` status under the schema lock (spec 0028). "Never stale or changed" comes from the apply's existing re-plan check plus the digest, compared inside the same lock, so there is no window between check and run. "Under the approver's rights" holds because the run is the approver's own request through the normal pipeline, and "the agent's live cap" is the same check spec 0033 runs on every agent request, applied again at decision time. Option 1 cannot fingerprint a general request and would widen `InProcessApi`; Option 4 loses the approver's rights at run time; Option 3 breaks the design spec's promise and depends on agent discipline.

Answering `200` with `pending_approval` follows a common pattern for actions that need a further step (a payment intent answering `requires_action`) and works with the SDK generator. The plan's `status` stays `planned`, which is the truth, and both first party clients (MCP and the CLI) read the new field.

Ordering the run before recording the outcome, inside the held lock, trades a held row lock for never showing "approved" on something that did not run. The one crash window left (migration committed, approval not) cannot double apply; the applied migration carries the approval's ID, so the recheck job marks the approval approved afterwards instead of reading it as voided `plan_applied`. A failed run leaving the approval pending lets a person retry after a transient lock timeout, while the plan's immutability keeps the retry identical.

## Notes

- One pending approval per plan per token, not per plan: two agents asking for the same plan each get a request, and when one runs the recheck job voids the other as `plan_applied`.
- The preview is `jsonb` because it is display only and never replanned; spec 0028's rule that planning input is `json` does not apply.
- `agent_name` and `issued_by` are copied onto the approval because agent tokens are trimmed 30 days after they end and approvals live 90 days.
- Cross check (another model, 2026-12-12) changed: the approve and reject lock take `NOWAIT` (`approval.in_progress`), the recheck and trim skip locked rows; `migration.applied` carries `approval_id` so the crash window heals; the digest covers operations and `confirm` too; the applier answers a typed outcome; the agent's facts come from `AgentCaller` in the Database handler, not a token read in the queue; `confirm` is checked before an agent waits; the recheck uses only cheap checks; an agent reads no names or emails; `required_scope` is not stored; the decided list uses a two key cursor; failed attempts are not audited, like a failed direct apply. Not taken: rechecking on `member.role_changed` (the job is per project and the approvals table is walled; an approve voids with `issuer_role` anyway).
