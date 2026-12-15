# Scope: AI layer

What makes Orvano agent first: the MCP server, agent tokens, the approval queue, the skills pack and the gate that proves an agent can build an app alone. Part of the [Orvano scope](index.md).

## M3 (Phase 1: Foundation)

### 38. Agent tokens · done · Beta
Scoped, expiring tokens for agents, so an agent never holds a root key.
**Done when:** an agent token (`ora_…`) is bound to one project, scoped, expires (8 hours by default), can be marked dry run only and records the person who issued it; it never bypasses permission rules without the `admin` scope; every action it takes is tagged with the agent's name in the audit log; it can be revoked.
Spec [0033](../specs/0033-agent-tokens/index.md)
- [x] Design it (spec): `/architect agent tokens`
- [x] Build it: `/develop agent tokens`
  - [x] The thread: the Ai module, issue a token, call with it, see the agent in the audit log (AC-1, AC-3, AC-7, AC-9, AC-16, AC-20)
  - [x] Manage and refuse: list, get, revoke, limits, refusal codes, the touch, `.AllowsAgents` and coverage (AC-4 to AC-6, AC-8, AC-10, AC-12, AC-21)
  - [x] The safety rules: issuer cap, permission rules, dry run only, apply refusals, own audit events, ending (AC-11, AC-13 to AC-15, AC-17 to AC-19)
  - [x] Surfaces: contract and SDKs, console section, CLI (AC-2, AC-22 to AC-25)
  - [x] Close: docs page and sample, smoke test, amendments, metrics (AC-26)
- [x] Verify it: `/check verify agent tokens`
- [x] Test it: `/test agent tokens`

### 39. MCP server v0 · done
The first agent thread: an MCP server inside the API with the discover and database tools.
**Done when:** `/mcp` answers over stateless Streamable HTTP inside the API with agent token auth; the discover and database tools (`get_project_overview`, `describe_schema`, `plan_migration`, `apply_migration`, `query_rows`, `insert_rows`, `set_table_permissions`, `generate_types`) are generated from operations tagged `x-mcp`; every mutating tool supports dry run; destructive changes are refused with a hint until the approval queue exists; a coding agent can create a table and query it.
Spec [0035](../specs/0035-mcp-server-v0/index.md)
- [x] Design it (spec): `/architect mcp server v0`
- [x] Build it: `/develop mcp server v0`
  - [x] The thread: `/mcp` with the token check, the in process `/v1` branch, tool shapes from the contract, `describe_schema` end to end (AC-1, AC-2, AC-4, AC-5, AC-7, AC-8)
  - [x] The database tools, dry run, idempotency and the destructive refusal, with the create and query thread (AC-9, AC-10, AC-14)
  - [x] The two new operations: `table.plan_rules` and `project.get_overview` (AC-11, AC-12)
  - [x] Hardening: scopes, origin, size, argument rules, result cap, hints, timeout, coverage checks; then `generate_types` on feature 37's operation (AC-3, AC-6, AC-10a, AC-13)
  - [x] Close: metrics and logs, contract and SDKs, docs page and sample, smoke test, amendments (AC-15, AC-16)
- [x] Verify it: `/check verify mcp server v0`
- [x] Test it: `/test mcp server v0`

## M6 (Phase 2: Core services)

### 70. Skills pack · done · Alpha
The 11 starter skills that teach an agent how to use Orvano correctly.
**Done when:** the public `skills` repo holds the 11 starter skills, each stating when to use it, the exact SDK calls, common mistakes and a finishing checklist; `orvano skills install|update` copies them into the right place for each agent; the MCP tool `get_skill` serves the same content.
Spec [0078](../specs/0078-skills-pack/index.md)
- [x] Design it (spec): `/architect skills pack`
- [x] Build it: `/develop skills pack`
  - [x] The thread: `skills/` with `orvano-quickstart`, the Wire reader, both embeds, the format and sample checks (AC-1 to AC-5, AC-7 to AC-9)
  - [x] The CLI: `orvano skills install|update`, detection, stamps, sync rules, the `AGENTS.md` block, the shared entry point (AC-6, AC-10 to AC-17)
  - [x] The server: `skill.list`, `skill.get` with `get_skill`, the resources, instructions and prompt, the generated CLI commands, contract and SDKs (AC-18 to AC-23)
  - [x] The other ten skills, the docs page and sample, the Dockerfile and CI paths (AC-1 to AC-6, AC-24)
  - [x] The mirror to `orvanohq/skills` as a release step, dry run safe (AC-25, AC-26)
- [x] Verify it: `/check verify skills pack`
- [x] Test it: `/test skills pack`

### 72. Skills eval harness · done · Beta
Proof in CI that each skill still leads an agent to a working app.
**Done when:** CI runs a coding agent against each skill and checks that the resulting app builds; results are readable per skill; a failing skill blocks its release.
Spec [0081](../specs/0081-skills-eval-harness/index.md). Decided: Claude Code (pinned) on Sonnet 5.5, run by hand before a release in its own `skills-eval` workflow (the only holder of the model key), against the SDK test server with a fresh project per attempt; a no agent and a golden self test before any paid run; 12 USD a run, 30 USD a month; `release.yml`'s `prepare` refuses a tag unless the newest eval run on that commit passed every skill.
- [x] Design it (spec): `/architect skills eval harness`
- [x] Build it: `/develop skills eval harness`
  - [x] The thread: the package, scenario reader and coverage, provisioning, work folder, agent launcher, checks, report, redaction with shared cases, `quickstart` with its seed and solution, the test server's eval login (AC-1 to AC-11, AC-14, AC-15)
  - [x] The gate and the workflow: `release-eval-gate.sh`, the `prepare` step, `skills-eval.yml`, the missing key path (AC-16 to AC-20)
  - [x] The other ten scenarios with seeds and solutions, the sites host, Playwright, Mailpit, the `node22` loader check (AC-11, AC-12)
  - [x] Hardening: retries, error classes, budget and wall time, leak scan, approvals (AC-7, AC-13, AC-15, AC-18, AC-21)
  - [x] Docs and close: README, `RELEASING.md`, context files, CI paths, calibrated caps (AC-17, AC-18)
- [x] Verify it: `/check verify skills eval harness`
- [x] Test it: `/test skills eval harness`

## M7 (Phase 2: Core services)

### 74. OAuth sign in for agents · done · Beta
Remote MCP clients sign in through standard OAuth instead of a pasted token.
**Done when:** a remote MCP client can register itself, send the person through an OAuth 2.1 sign in and consent screen, and receive an agent token bound to one project with an expiry; the person can see and revoke it in the console.
Spec [0063](../specs/0063-oauth-sign-in-for-agents/index.md)
- [x] Design it (spec): `/architect oauth sign in for agents`
- [x] Build it: `/develop oauth sign in for agents`
  - [x] The thread: `oac_` IDs, the three tables, register, authorize with the request cookie, the three consent operations, the token exchange, a call to `/mcp` with the token (AC-5, AC-9 to AC-11, AC-14, AC-19)
  - [x] Discovery and hardening: both metadata documents, the `/mcp` challenge, CORS, redirect rules, the authorize order, PKCE, the token refusal order, `HttpsGuard` (AC-1 to AC-3, AC-6 to AC-8, AC-15)
  - [x] Consent and single use rules: deny, decided, CLI refusal, dry run, idempotency, reuse revoke, the cap at exchange, CIMD with its limits (AC-4, AC-12, AC-13, AC-16, AC-17)
  - [x] Lifecycle: limits, the ending job's code burn and `authorized_at`, forget project, the trim, secret hygiene, metrics, real client tests (AC-18, AC-20, AC-21, AC-24)
  - [x] Surfaces and close: contract and SDKs, the consent page, the Source column, the CLI column, the dev proxy, docs page and sample, smoke test, amendments (AC-22, AC-23, AC-25)
- [x] Verify it: `/check verify oauth sign in for agents`
- [x] Test it: `/test oauth sign in for agents`

### 75. Approval queue · done · Beta
Destructive changes from an agent wait for a person. This is the core of the safety model.
**Done when:** a destructive change from an agent (drop a column or table, delete a bucket, function or site, rotate keys) returns `pending_approval` with a plan id and does nothing until a person approves it; the console Approvals page shows the plan as a diff with Approve and Reject, matching the `Approvals` mockup; the top bar badge counts pending items; the agent can poll `list_pending_approvals`; an approved plan runs exactly once; every decision is in the audit log.
Spec [0061](../specs/0061-approval-queue/index.md). Today only migrations reach an agent (drop a column or table, change rules without `admin`); bucket, function and site deletes and key rotation join as new approval kinds with feature 76.
- [x] Design it (spec): `/architect approval queue`
- [x] Build it: `/develop approval queue`
  - [x] The thread: `apr_` IDs, `ai.approvals`, an agent's drop waits, a person lists and approves, the audit log shows both (AC-1, AC-3, AC-4, AC-7, AC-21)
  - [x] Exactly once and never stale: locks, stale and changed plans, the agent's live cap, failures that stay pending, get, count, reject, limits, dry runs, access (AC-2, AC-5, AC-6, AC-8 to AC-14)
  - [x] Lifecycle and MCP: recheck consumer and job with the heal step, trim, forget project, `list_pending_approvals` and hints (AC-15 to AC-17)
  - [x] Surfaces: contract and SDKs, console page and badge, CLI exit 10 (AC-18 to AC-20, AC-22)
  - [x] Close: docs page and sample, metrics, amendments (AC-22)
- [x] Verify it: `/check verify approval queue`
- [x] Test it: `/test approval queue`

### 76. MCP full tool set · done · Beta
The rest of the roughly 20 task level tools.
**Done when:** the tools for auth, storage, functions, webhooks, email and ops (including `explain_error` and `get_logs`) join the v0 set; all are generated from the contract with descriptions written for models; each mutating tool supports dry run. The two site tools arrive with M8.
**From spec 0060:** `function_deployment.delete`, `function_build.delete` and `secret.delete` have no agent mark today; give agents reach to them only as new `IApprovalTarget` kinds (spec 0061), never as a direct delete. `set_secret` is an agent tool marked destructive (it replaces a value) and does not wait for approval; decide here whether it should.
**From spec 0065:** `log.list` carries no agent mark yet; `get_logs` adds `.AllowsAgents(<scope>)` (pick the scope here) and the MCP tool over it, and `explain_error` looks a request up with `log.list?request_id=` (its `api` entry's `error_code`, then the function lines with the same `request_id`).
Spec [0067](../specs/0067-mcp-full-tool-set/index.md). Decided: a `logs.read` scope; `explain_error` is the operation `log.explain`; agents delete buckets and functions only as the approval kinds `bucket_delete` and `function_delete`; deployment, build and secret deletes stay with people and `set_secret` does not wait; `create_webhook` withholds the secret from agents.
- [x] Design it (spec): `/architect mcp full tool set`
- [x] Build it: `/develop mcp full tool set`
  - [x] The thread: `logs.read`, `get_logs`, `log.explain` and `explain_error` through a real MCP client (AC-1 to AC-3)
  - [x] Auth, email and webhooks: the marks, the sign in methods admin rule, the test send to the issuer, the withheld secret and its lint (AC-4 to AC-9)
  - [x] Delete kinds: `request_delete` for buckets and functions, the targets, the recheck rule (AC-10 to AC-14)
  - [x] Every tool and the surfaces: descriptions, the matrix and scan tests, contract and SDKs, console, docs and sample (AC-15 to AC-17)
- [x] Verify it: `/check verify mcp full tool set`
- [x] Test it: `/test mcp full tool set`

### 77. MCP resources & prompts · done · Beta
Context an agent can read, and ready made prompts for common jobs.
**Done when:** the resources `orvano://project/config`, `orvano://schema`, `orvano://docs/{slug}` and `orvano://events`, and the prompts `scaffold_app`, `add_auth`, `design_schema` and `debug_request`, work in a real MCP client; `search_docs` returns useful pages.
Spec [0069](../specs/0069-mcp-resources-prompts/index.md). Decided: resources read only through in process `/v1` requests and pass a value only scrub; prompts are fixed text and read nothing; `orvano://project/config` is a preview snapshot until feature 66; `orvano://events` is the deliverable event catalog; the docs are the website's `.mdx` built into the server and searched with BM25; `search_docs` and `get_doc` are tools over `doc.search` and `doc.get`.
- [x] Design it (spec): `/architect mcp resources & prompts`
- [x] Build it: `/develop mcp resources & prompts`
  - [x] The thread: docs pack, `doc.list`, `doc.get`, the resources capability and `orvano://docs/{slug}` through a real MCP client (AC-1, AC-2, AC-6 to AC-10)
  - [x] Search: `doc.search`, `search_docs`, `get_doc` and the golden set (AC-11, AC-12)
  - [x] The other resources: schema, events and project config, the scrub (AC-3 to AC-5, AC-23)
  - [x] Prompts: the catalog, argument rules, texts and scope line (AC-13 to AC-19)
  - [x] Safety and surfaces: logs, metrics, the scope and issuer matrix, the secret scan, contract and SDKs, docs page, Dockerfile, CI, smoke test (AC-20 to AC-25)
- [x] Verify it: `/check verify mcp resources & prompts`
- [x] Test it: `/test mcp resources & prompts`

### 78. Local MCP · done · Beta
The same tools over stdio, for editors that run a local server.
**Done when:** `orvano mcp` serves the same tools over stdio using the CLI's stored credentials.
Spec [0072](../specs/0072-local-mcp/index.md). Decided: `orvano mcp` relays each stdio line unchanged to the instance's `/mcp` (no second code path); a CLI login issues a session agent token (named after the editor, every scope but `admin` by default, kept in memory, renewed lazily, revoked at exit), a stored agent token is used as it is; a revoked session ends the process.
- [x] Design it (spec): `/architect local mcp`
- [x] Build it: `/develop local mcp`
  - [x] The thread: the stdin seam, the session token issue and revoke, JSON answers, a real MCP client over stdio against the SDK test server (AC-1, AC-4, AC-5, AC-10 to AC-12, AC-15)
  - [x] The relay in full: line rules and ids, event streams, errors, the writer queue, in flight and cancel (AC-11 to AC-14, AC-16)
  - [x] Identity in full: the name rule, renewal, the ended session, the `ora_` path, the start failure answer, dry run, shutdown budgets (AC-1 to AC-3, AC-6 to AC-10, AC-17)
  - [x] The same surface proof and the docs: equality with HTTP, approvals, MCP off, the docs page and sample (AC-15, AC-18)
- [x] Verify it: `/check verify local mcp` (the native binary against the SDK test server: 17 of 18 criteria live; AC-8 by its unit test, since a live run needs clock skew)
- [x] Test it: `/test local mcp`

### 79. AI console pages · done · Beta
The console area where people see and manage what agents are doing.
**Done when:** the AI area lists connected agents and tokens, shows an agent activity timeline and an MCP setup guide per editor; a "Connect your AI" card shows the setup command; everything an agent did carries its name and a "via MCP" tag.
Spec [0080](../specs/0080-ai-console-pages/index.md). Decided: the AI item opens an area of four tabs (Agents, Activity, Approvals, Setup); the agent token list moves there from Settings; every audit row an agent's MCP call writes stores `mcp_tool` from the in process marker no client can send; two `management` reads join, `agent_activity.list` (viewers, the diff only for developers and up, no agent mark) and `mcp_setup.get`. Code: `console/src/ai/`, `server/src/Orvano.Infrastructure/Audit/` (`agent_activity.list`), `server/src/Modules/Orvano.Modules.Ai/Mcp/McpSetupEndpoint.cs`.
- [x] Design it (spec): `/architect ai console pages`
- [x] Build it: `/develop ai console pages`
  - [x] The thread: the `mcp_tool` column, the tenant context and writer, `AuditEvent.mcp_tool`, `agent_activity.list`, the AI tabs with the tag (AC-1 to AC-5, AC-8, AC-12, AC-13)
  - [x] The server in full: filters, paging, the role based diff, `mcp_setup.get`, CLI homes, pinned lists, integration tests (AC-5 to AC-7, AC-19)
  - [x] Agents, the Connect your AI card and Setup (AC-9 to AC-11, AC-15)
  - [x] Activity in full, the Audit log tag, roles, accessibility, the Playwright and axe suite, docs (AC-12 to AC-18, AC-20)
- [x] Verify it: `/check verify ai console pages`
- [x] Test it: `/test ai console pages`

### 80. Gate: agent build test · in-progress · Beta
The gate that closes Phase 2: an agent builds the reference app on its own.
**Done when:** a coding agent, given only the skills and the MCP server, builds a reference app with auth, a table with permissions, uploads and live updates, with no human edits; the run can be repeated. Site deploy joins this test at the v1.0 gate.
Spec [0086](../specs/0086-agent-build-gate/index.md). Decided: the reference app is a Next.js shared board (sign up and in, posts with an image, everyone signed in reads, only the author changes, live across users) built from the bare seed on an empty project; it is a gate scenario of the skills eval (`scenarios/reference-app/`, `gate: {runs: 3, passes: 2}`), run three times per eval run with the pinned Claude Code and Sonnet 5.5 at 3 USD per run (run budget 20 USD); the prompt names no skill; each run must pass `isolation` (never names the checkout or reaches the web) and `inputs_used` (a skill load and an MCP call) and keeps a redacted copy of the app; the release gate requires two of three.
- [x] Design it (spec): `/architect agent build test`
- [x] Build it: `/develop agent build test`
  - [x] The thread: `gate` in the reader, gate runs and status, budget reservation, leftover process sweep, the reference app scenario with its check and golden solution (AC-1 to AC-7b, AC-12)
  - [x] The proof: isolation, inputs used, the source evidence, `--no-skills` (AC-8 to AC-11)
  - [x] The gate: `release-eval-gate.sh` and its tests, `skills-eval.yml`, the budget, `RELEASING.md` and README (AC-13, AC-14)
  - [x] The real runs: calibration, then two of three on the final commit (AC-15)
- [x] Verify it: `/check verify agent build test`
- [x] Test it: `/test agent build test`

## Deferred
- **Console assistant**: a chat panel in the console using the same MCP tools
- **AI gateway**: a managed route to model providers
- **Evals for apps**: evaluation tools for user projects
- **Migration skills**: skills that move a project from Firebase or Supabase
- **Shared MCP endpoint**: one hosted MCP address, tied to the cloud
