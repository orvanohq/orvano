# 0067. MCP full tool set: rationale

## Context

Scope feature 76 (`docs/scope/ai.md`, milestone M7) closes the MCP tool set: "the tools for auth, storage, functions, webhooks, email and ops (including `explain_error` and `get_logs`) join the v0 set; all are generated from the contract with descriptions written for models; each mutating tool supports dry run." Spec 0035 fixed how a tool exists (an `.McpTool(...)` mark on a `/v1` operation, run in process through the pipeline). Features 42 to 75 already marked 29 more operations as they landed, so by this spec the server has 37 tools. What the design spec's table still lacks is auth (`configure_auth`, `create_test_user`, `list_users`), `create_webhook`, `send_test_email`, `get_logs` and `explain_error`, plus the destructive kinds the safety model names (delete bucket, delete function) that spec 0061 left for this feature. Two scope rows carried notes here: spec 0060 asked whether agents reach deployment, build and secret deletes (only as approval kinds) and whether `set_secret` should wait; spec 0065 asked which scope opens `log.list` to agents.

The parent brief made this security critical (Beta): prove every new tool is capped by scope and live role, that destructive ones go through approval, and that no secret value reaches a tool answer. That last requirement decides `create_webhook`.

## Options considered

### The scope for `get_logs` and `explain_error`

1. **A new `logs.read` scope** (chosen). The stream spans every area: API entries name callers and error codes for auth, storage and database calls, and function lines hold whatever user code printed. A scope granted on purpose keeps least privilege, and it costs one entry in a list (`sites.read` already exists before its endpoints).
2. **No scope (`.AllowsAgents()`)**, like `list_pending_approvals`. Rejected: that tool reads only the agent's own requests; the stream is everyone's.
3. **`functions.read`**. Covers function output but not API entries of other areas; the wrong name for a cross cutting read.

### `explain_error`

1. **A new operation `log.explain`** (chosen): one query by the request ID index, the catalog lookup on the server, an answer shaped for the job. The tool stays one mark.
2. **The tool over `log.list?request_id=`**: no new code, but the cause and fix would be left to the model, and the catalog's title, description, hint and docs link are server facts.

### Agent deletes of buckets and functions

1. **`request_delete` operations per kind** (chosen). The delete endpoints answer `204` and an operation has one success answer (`ContractReader`), so an agent's `200` with `pending_approval` cannot share them. A per kind operation keeps the scope mark on the endpoint, so `Authorize` checks it and `tools/list` filters by it, and names the tool after the job (`delete_bucket`).
2. **One generic `POST /v1/approvals` taking a kind and target**: fewer operations, but the scope would depend on a body value and be checked in a handler, outside `Authorize` and invisible to `tools/list`.
3. **Open the delete endpoints with a second success answer**: breaks the SDK generator's one answer rule and the `204` contract every client relies on.

The digest binds kind, prefixed ID and name only. A bucket's files and a function's deployments change all the time in a live app, and binding counts would void every approval; what a person approves is "delete this bucket", and the preview says the counts are as of the request.

The heal race: the target row is gone after a delete, so unlike a migration (`db_meta.migrations.approval_id`) nothing in the owning module says which approval ran it. The delete events carry `approval_id`, and only the recheck run for the target's own delete event may void for `target_missing`; other runs skip that reason. So a crash between the delete's commit and the approval's commit heals to `approved` when the event arrives, and a person's direct delete voids every pending request for it.

### Deployment, build and secret deletes

1. **Stay with people** (chosen). Nothing an agent builds needs them: builds trim themselves (`KeepSucceeded`), an inactive deployment costs nothing, and `function_delete` covers whole cleanup. A secret is keyed by name with no ID, so an approval (a `uuid` target) could not hold it without a schema change.
2. **Three more kinds**: more surface and tests for no job an agent does.

### `set_secret`

1. **Runs directly** (chosen). An agent with `functions.write` can deploy code that reads, ignores or replaces any secret in practice, so a gate on the value adds no wall, and setting keys is a routine step of wiring a function. `destructiveHint: true` makes MCP clients confirm with the user.
2. **Wait for approval when it replaces a value**: would need a sealed pending value stored beside the approval and buys nothing over option 1's reasoning.

### `configure_auth`

1. **Needs `admin`, refused otherwise** (chosen): switching sign up or a method decides who may get into the app, the same class as room and bucket rules, which spec 0061 kept as direct refusals.
2. **A new approval kind**: consistent with deletes, but these are not destructive and spec 0061 deliberately kept admin gates as refusals.

### `create_webhook`

1. **Withhold the secret from agents on every path** (chosen). One code path, and no tool answer ever carries a signing secret. A person rotates in the console to read one.
2. **No tool**: an agent building webhooks would have to fall back to HTTP, where it would get the secret anyway.
3. **Redact only in `McpToolOutcome`**: two answers for one call (HTTP and MCP differ), which the "no second code path" rule forbids in spirit.

### `send_test_email`

The test send already goes to the caller's own account email. For an agent the natural owner is its issuer, so the agent picks no recipient and cannot mail anyone else; the recipient is hidden from the agent because spec 0061 keeps people's emails from agents.

## Rationale

The design keeps every promise of specs 0035 and 0061: a tool is a mark, the pipeline checks everything, destructive changes wait for a person and run under that person. The new operations exist only where the API had nothing to mark. Each decision the scope notes left open is closed with the smaller surface.

## References

None; sources are the repository's own specs (0013, 0027, 0033, 0035, 0041, 0055, 0056, 0057, 0060, 0061, 0063, 0064, 0065) and `docs/design/spec.md`.

### Cross check (2026-12-12)

A read only review on another model raised twenty items. Applied: the approve of a gone delete target answers `404` and leaves the approval pending rather than voiding (a retry after a lost decision commit would otherwise void an approval whose delete ran; the target's own delete event settles it instead, which needs no tombstone table); the digest covers the file and byte counts or the live deployment and trigger count, so a person never approves a bigger delete than shown; `webhook.rotate_secret` loses its agent mark; the agent's test send gets `TemplateTestBody` with `to` null, redacted SMTP text and an hourly per token limit; `ErrorCatalog.Find`, `TenantLogEntry.ReadsStream`, the docs URL rule, the explain query, the recheck payload fields, `ApprovalKinds` in Contracts, the targets' registration and read rule, the labels note, the scan test's planted secrets and the console preview for delete kinds. Accepted as is: the shared pending approval limit, and tenant data in tool results (the descriptions say it is data).

