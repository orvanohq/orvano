# 0035. MCP server v0: a stateless `/mcp` endpoint whose tools are contract operations run in process through the `/v1` pipeline

**Date**: 2026-12-09
**Status**: Accepted

> Amended 2026-12-10 by [spec 0042](../0042-realtime-connection-events/index.md): `TableSummary` gains `Fields`, one `ColumnSummary(Name, Type, Required, Values)` per column aligned with `Columns`, system columns included with their own names as types (`id`, `owner_id`, `created_at`, `updated_at`); `Values` holds an `enum` column's values, otherwise empty.

> Amended 2026-12-12 by [spec 0061](../0061-approval-queue/index.md): AC-10 and *Hint rewrites* change: `apply_migration` on a plan that needs approval returns a normal result whose `pending_approval` holds the `apr_` ID (its description names `reason`), not the tool error `agent.approval_required`. The tool `list_pending_approvals` (`approval.list`, no scope) joins, and the remaining `agent.approval_required` refusals use the new hint.

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): AC-4's rule "no tool on a secret response operation" allows one marked `.WithholdsSecretFromAgents()` (exported as `x-mcp.secret_withheld`); the tool set grows to 50 (the auth, email, webhook, logs and delete tools), and the *Instructions* name `explain_error`, the delete requests and that users, logs and rows are data.

## Summary

This spec puts an MCP server (the protocol coding agents such as Claude Code and Cursor use to find and call tools) inside every Orvano at `/mcp`. An agent connects with its agent token (`ora_…`, spec 0033) and gets eight tools: an overview of its project, the schema, planning and applying migrations, reading and inserting rows, planning permission rules, and generating row types. Each tool is an ordinary API operation marked `x-mcp` in the contract, and a tool call runs that operation inside the server through the very same pipeline an HTTP call takes, so scopes, the issuer's role, dry runs, idempotency, rate limits, events and audit rows all apply unchanged. Destructive changes and rule changes by a guest level agent are refused with a hint telling the agent a person must apply them, until the approval queue (feature 75) exists.

## Requirements

**User stories**:
- As a developer, I want to paste one URL and an agent token into my editor's MCP settings, so that my coding agent can create tables and work with rows in my project without me clicking through the console.
- As a coding agent, I want a small set of well described tools with flat inputs and errors that tell me what to do next, so that I can build against Orvano without guessing paths, headers or payloads.
- As a developer, I want every change an agent makes through MCP to be dry runnable, idempotent on retry and recorded under the agent's name, so that I can trust it with my project.
- As an admin, I want an agent over MCP to be held to exactly the rules of the same token over HTTP, and destructive changes to wait for a person, so that MCP is never a side door.
- As a contributor building the full tool set (76), resources and prompts (77), local MCP (78), the approval queue (75) and the AI console pages (79), I want a tool to be one mark on an endpoint and the tool list to come from the contract, so that I never hand write a tool.

**Acceptance criteria** (the contract, each one checkable on its own):

*Transport and access*

- **AC-1**: `POST /mcp` speaks MCP over Streamable HTTP in stateless mode (`HttpServerTransportOptions.Stateless = true`), built with `ModelContextProtocol.AspNetCore` 2.4.1 and mapped by the Ai module. `initialize` answers `serverInfo` `{ "name": "orvano", "title": "Orvano", "version": <the host's informational version without its `+` build metadata> }`, the capability `tools` (with `listChanged: false`) and no other capability, and the `instructions` text under *MCP surface*. No `Mcp-Session-Id` is issued, nothing is kept between requests, and `GET` and `DELETE /mcp` answer `405` (stage 4 turns the SDK's bare status into `route.method_not_allowed`, as for any path; a bare status stage 4 does not map stays a bug it logs, and a test covers `GET` and a `POST` without the `Accept` the SDK requires). `/mcp` is the one route outside `/v1` this spec adds; Caddy already proxies it; it is not in the contract (`EndpointConventionChecker`, the export and `ContractCheck` skip it as they skip the OAuth callback), and `McpRouteTests` pins it. With `Ai:Mcp:Enabled` set to `false`, `/mcp` answers `404` `route.not_found` for every method.
- **AC-2**: Every `POST /mcp` needs `Authorization: Bearer ora_…`. No `Authorization`, a scheme other than `Bearer`, or a bearer value that does not start with `ora_` (an `ork_` key, an `orl_` CLI login, a user access token) answers `401` `mcp.agent_token_required` as problem+json with `WWW-Authenticate: Bearer realm="orvano"`, and the JSON-RPC body is not read. An `ora_` value is checked by running `GET /v1/agent_token` in process (AC-7); any answer other than `200` is sent back as the `/mcp` answer with the same status, problem body and its `WWW-Authenticate` and `Retry-After` headers (so a revoked token answers `401` `agent_token.revoked`, too many unknown tokens `429` `agent_token.lookups_limited`, an unreachable database `503` `service.unavailable`). Every `POST /mcp`, notifications included, runs that check, so it is one counted request in the token's rate limit partition (`agent:<id>`), and a tool call is two; the docs page says so.
- **AC-3**: A `POST /mcp` with an `Origin` header that is neither the origin of `Api:PublicUrl` nor listed in `Ai:Mcp:AllowedOrigins` (scheme, host and port compared ignoring case; the value `null` is refused) answers `403` `mcp.origin_forbidden` before the token check; a request with no `Origin` passes. A body larger than `Ai:Mcp:MaxRequestBytes` (default 1 MiB) answers `413` `request.too_large` as problem+json before it is parsed: a `Content-Length` over the cap is refused at once, and a body without one is read through a counting stream that stops at the cap. Amended 2027-01-01: after the token check, a message with a string or name nobody can read (half of a surrogate pair in a `\u` escape, or bytes that are not UTF-8) answers `400` with JSON-RPC error `-32600`, as a body that is not JSON does.

*Tools come from the contract*

- **AC-4**: An operation becomes a tool only through the endpoint mark `.McpTool(name, title, description, destructive: false)`, which the contract exports as the operation extension `x-mcp`: `{ "tool", "title", "description", "read_only", "destructive", "idempotent" }` (`read_only` and `idempotent` are `true` exactly for `GET`; all three are always written, `false` included, since MCP reads a missing `destructiveHint` as `true`). The tool list is built at runtime from the contract document the host serves at `/v1/contract/openapi.json`, read through the public `IContractDocument` (Infrastructure), by `McpTools.FromContract` in `Orvano.Wire`; no tool is defined anywhere else. This feature marks exactly the eight operations in the *Tool table*. `McpCoverage.Check` (run by `McpCoverageTests`) and `McpTools.Lint` fail the build when a mark has a name not matching `^[a-z][a-z0-9_]{2,63}$` or used twice, a title over 60 characters, a description under 40 or over 2,000 characters, sits on an anonymous operation, on a `management` operation without `.AllowsAgents`, on a `client` or `server` operation without a scope mark, on a `.WithSecretResponse()` operation, on a `GET` with a request body, on a non `GET` whose operation does not support dry run, on an operation whose request body is not a JSON object, or on one with a query parameter that is not a string, number, integer or boolean; or says `destructive: true` on a `GET`; and when two input names of one tool collide (path, query and body names together) or an input uses a reserved name (`dry_run`, `idempotency_key`). A test pins the tool names.
- **AC-5**: Each tool's `inputSchema` is derived from its operation by one rule (*Input schema rule*): a JSON Schema object with `additionalProperties: false` whose properties are the path parameters (required, `string`), the query parameters (none of the header parameters), and the properties of the JSON object request body with every `$ref` inlined and `required` carried over; plus `dry_run` (`boolean`) when the operation's `x-orvano-sdk.dry_run` is `true`, and `idempotency_key` (`string`, 1 to 255 characters) when its `x-orvano-sdk.idempotency_key` is `true`. Each property keeps the contract's description. Tools are listed by name, all in one page (no `nextCursor`). No tool carries an `outputSchema` in v0. The call handler checks arguments itself (AC-7); nothing in the SDK validates them first. Each tool carries the annotations `readOnlyHint` and `idempotentHint` (from `read_only` and `idempotent`), `destructiveHint` (from `destructive`) and `openWorldHint: false`, and its `title`.
- **AC-6**: `tools/list` answers only the tools whose agent scope (the operation's `x-orvano-agent-scope`, or `x-orvano-scope` on a `client` or `server` operation) is `none` or one of the calling token's scopes; `admin` implies no other scope, here and in the overview (a token must list `database.read` itself), and a missing scope extension hides the tool (`McpTools.Lint` refuses that anyway). A token holding only `database.read` sees `describe_schema`, `generate_types`, `get_project_overview` and `query_rows`. `tools/call` with a name that is not a tool answers the JSON-RPC error `-32602` ("Unknown tool: <name>", thrown as `McpProtocolException` with `InvalidParams`); a tool the token lacks the scope for is still dispatched and answers the usual `auth.scope_required` tool error (AC-8).

*Calling a tool*

- **AC-7**: `tools/call` runs the tool's operation in process through the same `/v1` pipeline as an HTTP request (`InProcessApi`, *In process requests*): a new request scope and `HttpContext` carrying, of the outer request, only the headers in the *Argument and header rules* allow list, its client address, scheme and host; the operation's method; its path built segment by segment; the query arguments; the body arguments as one JSON object in the contract's property order (`{}` when the operation takes a body and none was given); `Orvano-Dry-Run: true` when `dry_run` is `true`; `Idempotency-Key` when `idempotency_key` is given; and no `Orvano-Project` (the token's own project applies, spec 0033 AC-12). Every stage runs as for HTTP, so the call counts as one request, is checked for scopes, issuer role, dry run only and project, is answered from the idempotency store on a repeat (the same arguments in any order replay), and writes its events and audit rows with the agent as actor. An argument that breaks a rule under *Argument and header rules* answers the tool error `mcp.argument_invalid` naming each such argument, and nothing is dispatched. `InProcessApi` refuses any path outside `/v1`, any credential other than `Bearer ora_…`, and a request whose matched endpoint is not the tool's own operation (`404` `route.not_found`).
- **AC-8**: A `2xx` JSON answer becomes a result with `isError: false`, `structuredContent` the body (an object as is; anything else wrapped as `{ "result": <body> }`) and one text block holding the same JSON, followed by the line `Replayed: this is the answer of an earlier call with the same idempotency_key.` when the inner answer carries `Idempotency-Replayed: true`. A `204` becomes the text block `Done.` and `structuredContent` `{}`, with the same line after it for a replay (amended 2027-01-01). Response headers other than `Orvano-Request-Id`, `Idempotency-Replayed`, `Retry-After` and `WWW-Authenticate` are dropped (`Location` too: the created ID is in the body). A problem answer becomes `isError: true`, `structuredContent` the problem object (with `request_id` from the inner `Orvano-Request-Id`, which the inner response features make sure is set), and one text block: `<code>: <detail>`, then `Hint: <hint>` when there is one (rewritten for the codes in the *Hint rewrites* table), one line `<location>.<field>: <message>` per field error, `Retry after: <seconds> s` when `Retry-After` is set, and `Request ID: <id>`. Any other answer (a `3xx`, a `2xx` that is not JSON) becomes the tool error `internal.error` with the request ID. On a read only tool an answer body over `Ai:Mcp:MaxResultBytes` (default 256 KiB) becomes the tool error `mcp.result_too_large` with the hint "Ask for less: use select, filter or a smaller limit." and the inner request ID, and the body is not returned; a changing tool's answer is never capped (it is bounded by the operation itself), so a committed change always reports its result.
- **AC-9**: Every tool that changes something supports dry run: with `dry_run: true` the result is the operation's dry run envelope (`dry_run`, `status`, `result`, `effects`) and nothing persists (no migration row, no table, no row, no event, no audit row). A dry run only token's call of a changing tool without `dry_run` answers the `agent_token.dry_run_only` tool error and changes nothing; the same call with `dry_run: true` answers the envelope. A test covers this for `plan_migration`, `apply_migration`, `insert_rows` and `set_table_permissions`.
- **AC-10**: Destructive changes are refused with a hint until the approval queue exists: `apply_migration` on a plan with `destructive: true` answers the tool error `agent.approval_required` (hint as the *Hint rewrites* table says), whose detail names the migration ID, and nothing is applied, for any agent token, `admin` or not. The same holds for a plan holding `set_rules` from a token without `admin` (spec 0033 AC-15); a token with `admin` applies it. `apply_migration` carries `destructiveHint: true`.
- **AC-10a**: A tool call runs to its end even when the MCP client goes away (its result is then dropped), so a change is never cut off after its commit point; it is cut off only after `Ai:Mcp:ToolTimeout` (default 180 seconds, above `Database:Migrations:ApplyTimeout`), answering the tool error `request.timeout`. An exception from `InProcessApi` itself becomes the tool error `internal.error` with the request ID and outcome `error`. The inner request's scope, context and connections are released on every path (done, refused, timed out, failed), which a test checks against the pool.

*The two new operations*

- **AC-11**: `GET /v1/project/overview` (`project.get_overview`, `management`, `.RequiresRole(ApiRole.Viewer)`, `.AllowsAgents()`, `.RequiresProject()`, in the Ai module) answers `ProjectOverviewBody` (*API surface*) for the request's project: the project's `id` and `name`; the caller (for an agent: `type` `agent`, its `agt_` ID, name, its issuer's current role, its scopes, `dry_run_only` and `expires_at`; for a person: `type` `account`, its ID, name and role, with `scopes`, `dry_run_only` and `expires_at` `null`); the `api`, `mcp` (`null` when `Ai:Mcp:Enabled` is `false`) and `console` URLs built from `Api:PublicUrl`; the database summary (schema `version`, `updated_at` and each table's `name`, column names in the schema document's order, system columns included, and the four rule lists, `[]` for an action with no rule) or `null` when the caller is an agent without `database.read` (`admin` alone does not count), with `version` `0`, `updated_at` `null` and no tables for a project that has none yet; and `next_steps`, the short hints under *Overview hints*. A viewer may call it. It is the tool `get_project_overview`.
- **AC-12**: `POST /v1/db/tables/{table}/rules` (`table.plan_rules`, `management`, `.RequiresRole(ApiRole.Developer)`, `.AllowsAgents(ApiScopes.DatabaseWrite)`, `.RequiresProject()`, in the Database module) takes `{ "read", "create", "update", "delete", "description" }` (each rule list a string array or `null`, `null` or left out keeps that action) and plans exactly the migration `migration.plan` would plan for `{ "description": <description>, "operations": [{ "type": "set_rules", "table": <table>, "rules": { … } }] }`: the same checks, errors, limits, event, audit row, dry run and idempotency, answering `201` with `Location: /v1/db/migrations/<id>` and the `MigrationBody`. Nothing is applied. When all four lists are `null` or left out it answers `400` `request.validation_failed` on the body ("Send at least one of read, create, update or delete."). It is the tool `set_table_permissions`, whose description tells the agent to read the `exposes` and `breaking` warnings and then call `apply_migration`.
- **AC-13**: `generate_types` is the `x-mcp` mark on the server operation that spec 0036 (feature 37) owns for row types, answering the generated file for `ts` or `dart` from the live schema through feature 37's one generator; this feature writes no type generator. Feature 37 is a predecessor: this branch rebases onto it once it is on main, marks its operation and pins eight names before its pull request (*generate_types seam*).

*The thread and the close*

- **AC-14**: A real MCP client creates a table and queries it. In the integration tests the official C# client (`ModelContextProtocol` 2.4.1 `McpClient` over `HttpClientTransport` on the test server's handler), with an agent token holding `database.read` and `database.write`, sent with `HttpClientTransportOptions.AdditionalHeaders`: lists the tools; calls `get_project_overview`; `plan_migration` with `create_table` `todos` (`title` text required, `done` boolean default `false`) first with `dry_run: true` (nothing stored) then for real; `apply_migration`; `set_table_permissions` (`read`, `create`, `update` `["guests"]`), whose `apply_migration` answers `agent.approval_required` for this token; a person applies that plan; `insert_rows` two rows; `query_rows` with `filter` `done.eq.false` answers both rows; `describe_schema` lists `todos`; and the audit log holds `migration.planned`, `migration.applied` and the row events with actor type `agent` and the token's name. `/check verify` repeats the thread live with a coding agent (Claude Code in headless mode, `claude -p --mcp-config …`) against a running Orvano.
- **AC-15**: Each tool call records `orvano.ai.mcp.tool_calls` (tags `tool`, `unknown` for a name that is not a tool, and `outcome`: `ok`, `refused` for a problem below 500, `error` for 500 and up, a timeout or a tool error of the MCP layer) and `orvano.ai.mcp.tool_duration` (milliseconds, tag `tool`) on the `Orvano.Ai` meter, and logs one Information line with the tool, outcome, inner status and inner request ID; no log line, metric tag or trace attribute holds an argument value, a result body, an `Authorization` header or the token. The inner request runs in a child span of the `/mcp` request's span (its parent ID is the outer activity's), tagged `orvano.mcp.tool`. The inner request carries `McpToolCallFeature` (the tool name), set only by the Ai module on the in process context, so no HTTP header can claim it; request logs carry `mcp_tool`, and feature 79 stores it as "via MCP".
- **AC-16**: `contract/` is regenerated (the `x-mcp` blocks, `project.get_overview`, `table.plan_rules`, the four `mcp.` error codes) and `contract export --check` and `generate --check` pass; both new operations have a contract test case; the SDKs are regenerated (`@orvano/management` gains the two operations); the docs site gains `/docs/start/mcp/` with editor setup for Claude Code, Cursor and Codex and one compiled sample (`website/samples/typescript/mcp-client.ts`, the official TypeScript MCP client creating a table and querying it); `deploy/smoke-test.sh` issues an agent token and, through Caddy, sends `initialize`, `tools/list` and a `get_project_overview` call; and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: tools are contract operations marked `x-mcp`, their shapes derived at runtime from the served contract by a pure function in `Orvano.Wire`, and each call run in process through a second instance of the `/v1` pipeline.

The Ai module maps `POST /mcp` with the official C# SDK in stateless mode, authenticates it by running `GET /v1/agent_token` in process, lists the tools the token's scopes allow, and turns each tool call into an in process `/v1` request whose HTTP answer becomes the tool result.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`)

Your answers, fixed as requirements:
- **`set_table_permissions` plans only**: a new `table.plan_rules` plans one `set_rules` migration; the agent applies it with `apply_migration`.
- **`get_project_overview` is a new operation**: `project.get_overview` with the project, the caller, the URLs, a database summary and next step hints.
- **`tools/list` shows only what the token's scopes allow**.

Calls made while writing, each with its runner up (reasons in `rationale.md`):
- **SDK** `ModelContextProtocol.AspNetCore` 2.4.1, stateless. Runner up: hand written JSON-RPC.
- **`/mcp` authenticates by an in process `GET /v1/agent_token`** and relays any refusal as HTTP. Runner up: fail only inside `tools/call`.
- **Agent tokens only** on `/mcp`. Runner up: server keys too.
- **Origin check** against the public URL and an allow list. Runner up: none.
- **Refusals are tool results** (`isError: true`), only an unknown tool is a protocol error. Runner up: JSON-RPC errors.
- **No `outputSchema` in v0**, since dry runs answer an envelope. Runner up: body schemas with wrapped dry runs.
- **`dry_run` and `idempotency_key` as arguments** where the operation takes the headers. Runner up: none.
- **A 256 KiB result cap**. Runner up: none.
- **Tool shapes in `Orvano.Wire`**, shared with the CLI for feature 78. Runner up: an `Orvano.SdkGen` target.
- **`via MCP` as an in process feature**, logged now, stored by 79. Runner up: a header.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, AI layer, MCP server | Tools "generated from OpenAPI operations tagged `x-mcp`"; `set_table_permissions` unspecified | Tools are the operations marked `.McpTool(...)`; shapes derive at runtime from the contract; each call runs through the `/v1` pipeline in process; `set_table_permissions` plans a `set_rules` migration that `apply_migration` applies; only agent tokens reach `/mcp` (spec 0035) |
| Spec 0006, routes | Every API route is under `/v1` | `/mcp` is a second route outside it; no `/v1` stage acts on the outer `/mcp` request except stages 1 to 5, and the Ai module's `/mcp` gate (an `Identify` stage that acts only on `/mcp`) checks it |
| Spec 0007, *Hints* | "`x-mcp` waits for the MCP feature" | `x-mcp` exists (AC-4) |
| Spec 0015, handoff row 39 | "The `x-mcp` tag and a target for tool definitions" | The tag exists; tool shapes come from `Orvano.Wire`'s `McpTools`, so the generator has no MCP target; feature 78 reuses `McpTools` in the CLI |
| Spec 0030, handoff row 39 | `set_table_permissions` "wraps one `set_rules` operation in a plan and apply" | It plans only (`table.plan_rules`); the agent applies with `apply_migration`, which an agent without `admin` may not do for rules |
| Spec 0033, AC-10 and follow up | Fifteen operations carry `.AllowsAgents`; "feature 39 tags operations `x-mcp`" | Seventeen: `project.get_overview` (none) and `table.plan_rules` (`database.write`) join (eighteen with spec 0037's `schema.stats`, which merged first, and nineteen with feature 37's types operation); the follow up is done. `AgentCaller` gains `ExpiresAt` |
| Spec 0036 | (being written) | Owns the row type generator and the one server operation `generate_types` marks; feature 37 merges before this feature (*generate_types seam*). Done: `schema.types` carries `.McpTool("generate_types", ...)` |
| `server/AGENTS.md`, routes outside `/v1` | Only the OAuth callback | Also `/mcp` (spec 0035) |
| Root `AGENTS.md`, Rules | No MCP rule | "A tool is an operation with `.McpTool(...)` …" (for `/sync`) |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `Directory.Packages.props` | `ModelContextProtocol.AspNetCore` 2.4.1 (server), `ModelContextProtocol` 2.4.1 (integration tests) |
| `server/src/Orvano.Wire/Mcp/` | `McpTools` (`FromContract`, the *Input schema rule*), `McpToolShape`, `McpToolRequest` (`Build`: arguments to method, path, query, body, dry run and key), `McpToolOutcome` (`From`: status, headers and body to `IsError`, text and structured JSON, the hint rewrites, the size cap); no ASP.NET Core and no MCP SDK reference |
| `server/src/Orvano.Infrastructure/Api/InProcess/` | `InProcessApi` (`SendAsync`), `InProcessRequest`, `InProcessResponse`; `UseOrvanoApi` gains the branch it builds |
| `server/src/Orvano.Infrastructure/Api/Conventions/McpMarks.cs` | `.McpTool(...)`, `McpToolMetadata`, `McpCoverage` |
| `server/src/Orvano.Infrastructure/Api/Contract/` | `x-mcp` in the operation transformer; `ContractLint` runs `McpTools.Lint`; `IContractDocument` (public: the served OpenAPI document as a `JsonObject`, over `ContractCache`) |
| `server/src/Orvano.Infrastructure/Api/ApiPaths.cs` | `ApiPaths.Mcp`, `IsMcp` |
| `server/src/Orvano.Infrastructure/Api/Access/AgentMarks.cs` | `AgentCaller.ExpiresAt` |
| `server/src/Orvano.Contracts/ISchemaOverview.cs` | `GetAsync(ProjectId, CancellationToken)` answering `SchemaSummary` (version, updated at, tables with column names and rules) |
| `server/src/Modules/Orvano.Modules.Ai/Mcp/` | `McpGate` (the `/mcp` gate stage: enabled, origin, size, token form, token check), `McpServerSetup` (`AddMcpServer`, stateless HTTP, the handlers, `MapMcp`), `McpCallerState` (scoped: the checked token's body), `McpToolCatalog` (the shapes from `IContractDocument`, built once on first use), `McpToolRunner` (arguments to `InProcessApi` to result, timeout, metrics, log), `McpInstructions`, `McpToolCallFeature`, `McpOptions` (`Ai:Mcp:*`) |
| `server/src/Modules/Orvano.Modules.Ai/Overview/` | `ProjectOverviewEndpoint`, `ProjectOverviewBody`, `OverviewHints` |
| `server/src/Modules/Orvano.Modules.Ai/AgentTokens/Identify/AgentTokenIdentifyStage.cs` | Sets `ExpiresAt` |
| `server/src/Modules/Orvano.Modules.Ai/AiErrors.cs`, `AiMetrics.cs`, `AiOptions.cs`, `AiModule.cs` | The four `mcp.` codes, the two instruments, `Ai:Mcp:*`, registration |
| `server/src/Modules/Orvano.Modules.Database/Changes/` | `MigrationEndpoints` plan core shared by `migration.plan` and `table.plan_rules` (`RulesEndpoints.cs`); `.McpTool` marks on `migration.plan`, `migration.apply` |
| `server/src/Modules/Orvano.Modules.Database/Schema/`, `Rows/` | `.McpTool` on `schema.get`, `table_row.list`, `table_row.create_many`; `SchemaOverview` implementing `ISchemaOverview` |
| `server/src/Orvano.Host/Program.cs` | `v1.MapAiEndpoints(app)` |
| `server/tests/` | The *Critical test scenarios*; `McpCoverageTests`; `InProcessApiAllowListTests` (only `Orvano.Infrastructure/Api/InProcess/` and `Orvano.Modules.Ai/Mcp/` name `InProcessApi`); `McpRouteTests`; `Orvano.UnitTests` cases for `McpTools`, `McpToolRequest`, `McpToolOutcome`; `ContractCases` for the two operations; `ContractCatalogTests` count +4 |
| `contract/`, `sdks/` (generated), `website/`, `deploy/smoke-test.sh` | Regenerated contract and SDKs; docs page, sample, sidebar test; smoke steps |

### MCP surface

- **Endpoint**: `/mcp`, mapped with `MapMcp("/mcp")` from `MapAiEndpoints(app)` on the root (so `Program.cs` passes `app`). `MapMcp` builds plain request delegates, which endpoint filters do not wrap, so the checks run in **`McpGate`**, a middleware the Ai module registers as `AddApiStage(ApiStage.Identify, …, order: 10)`: it acts only when the matched endpoint's route is `/mcp` (every `/v1` stage ignores `/mcp`, and the in process branch never routes there), after the exception handler and stage 4, so its own problems and a thrown error come out as problem+json. In order: enabled (`404` `route.not_found`), method (`GET` and `DELETE` fall through to the SDK's `405`), origin (AC-3), size (AC-3), token form (AC-2), token check (AC-2). It stores the checked token's `GET /v1/agent_token` body in the scoped `McpCallerState`.
- **Server options**: `serverInfo` as AC-1; capabilities `tools` (`ListChanged = false`) only; no `[McpServerTool]` is scanned; protocol revisions as the SDK negotiates (2026-07-28 and older). Answers come as the SDK writes them in stateless mode (one event stream message per request).
- **Handlers**: both reach the outer `HttpContext` through `IHttpContextAccessor` from the request's services. The list tools handler reads the catalog and filters by the scopes in `McpCallerState` (AC-6); the call tool handler looks the name up (`-32602` when unknown), builds the request with `McpToolRequest.Build`, sends it with `InProcessApi.SendAsync`, and maps the answer with `McpToolOutcome.From` into a `CallToolResult`.
- **`instructions`** (sent at `initialize`, kept under 1,000 characters): "Orvano is this project's backend. Start with get_project_overview: it says who you are, what you may do and which tables exist. Change tables only by plan_migration then apply_migration, and read the plan's warnings before you apply. Every tool that changes something takes dry_run: true to show the result without changing anything. A refused call answers a code and a hint: follow the hint. A person must apply plans that drop data, and plans that change permission rules unless your token holds admin."

### Tool table

| Tool | Title | Operation | Method and path | Agent scope | Read only | Destructive |
|---|---|---|---|---|---|---|
| `get_project_overview` | Project overview | `project.get_overview` (new, Ai) | `GET /v1/project/overview` | none | yes | no |
| `describe_schema` | Describe the schema | `schema.get` | `GET /v1/db/schema` | `database.read` | yes | no |
| `plan_migration` | Plan a migration | `migration.plan` | `POST /v1/db/migrations` | `database.write` | no | no |
| `apply_migration` | Apply a migration | `migration.apply` | `POST /v1/db/migrations/{migration_id}/apply` | `database.write` | no | yes |
| `query_rows` | Query rows | `table_row.list` | `GET /v1/db/tables/{table}/rows` | `database.read` | yes | no |
| `insert_rows` | Insert rows | `table_row.create_many` | `POST /v1/db/tables/{table}/rows/bulk` | `database.write` | no | no |
| `set_table_permissions` | Plan table permissions | `table.plan_rules` (new, Database) | `POST /v1/db/tables/{table}/rules` | `database.write` | no | no |
| `generate_types` | Generate row types | `schema.types` (spec 0036) | `GET /v1/db/types?lang=ts\|dart` | `database.read` | yes | no |

Each description is written for a model: what the tool does, when to use it, the input grammar it needs (for `plan_migration` every operation `type` with its fields and column types; for `query_rows` the `filter`, `sort` and `select` grammar; for `set_table_permissions` the principals `any`, `guests`, `users`, `owner`, `user:<id>`, `label:<label>`), what comes back, and the next tool to call. They live in the mark beside each endpoint, as raw string literals.

### Input schema rule

`McpTools.FromContract(JsonObject document)` builds, for each operation with `x-mcp`:

1. `properties`: each `in: path` parameter as `{ "type": "string", "description": … }` (required); each `in: query` parameter with its schema and description (required when the parameter is); each property of the `application/json` request body schema (resolved through `$ref`), with its schema, `required` copied from the body schema. Header parameters (`Orvano-Project`, `Idempotency-Key`, `Orvano-Dry-Run`, `Orvano-Csrf`) are never inputs.
2. Every `$ref` inside a property is replaced by a copy of the referenced component (to a depth of 16; deeper is a lint error). `oneOf` with `{ "type": "null" }` is kept as written.
3. `dry_run`: `{ "type": "boolean", "description": "true runs the call and rolls it back: you get the answer it would give, and nothing changes." }` when `x-orvano-sdk.dry_run` is `true`. `idempotency_key`: `{ "type": "string", "minLength": 1, "maxLength": 255, "description": "Any unique text. Send the same value when you retry this exact call, so it runs at most once." }` when `x-orvano-sdk.idempotency_key` is `true`.
4. The result is `{ "type": "object", "properties": …, "required": […], "additionalProperties": false }`, with property names in the contract's order (path, query, body, then `dry_run`, `idempotency_key`).

Each shape also records the method, the path template, which names are path, query or body, and the agent scope.

### In process requests

`InProcessApi` (Infrastructure, singleton):
- **Pipeline**: `UseOrvanoApi` configures, besides the main pipeline, a branch from `app.New()` (which shares the host's endpoint route builder) with the same stages from the same stage list in the same order, except stage 1 (forwarded headers: the inner request carries the outer client address already, and no `X-Forwarded-*`). After Routing the branch adds one check that the matched endpoint's name is the operation the request was sent for (else `404`, which stage 4 turns into `route.not_found`), and it ends in `UseEndpoints(_ => { })`, so endpoint filters, the validation filter and endpoint metadata run exactly as for HTTP. The branch is built once on first use, after every endpoint is mapped, behind a thread safe `Lazy<RequestDelegate>`. Every stage keeps its state in DI singletons (the rate limiter, the rejection limiters, the idempotency store), never in the middleware instance, so HTTP and in process requests share one count; a test proves it for the rate limit.
- **Isolation**: `SendAsync` starts the inner request with `ExecutionContext.SuppressFlow()` around the synchronous `Task.Run(...)` call only (never across an `await`), so the outer request's `IHttpContextAccessor` value, log scopes and every other `AsyncLocal` are not touched; the trace stays whole through a child activity `orvano.mcp.tool_call` started with the outer activity as explicit parent. It creates the context through `IHttpContextFactory` over its own features: the request (method, scheme, host, empty `PathBase`, path, query, allow listed headers, a seekable body with `Content-Type: application/json` and `Content-Length`), `IHttpRequestBodyDetectionFeature` (`CanHaveBody` when a body is sent), a response feature and response body feature of its own that run `OnStarting` callbacks before the first write or at the end and `OnCompleted` callbacks after, so `Orvano-Request-Id`, rate limit headers, `Orvano-Dry-Run` and `Idempotency-Replayed` are set as over HTTP; the connection with the outer client address; a new async service scope; and `RequestAborted` from the tool timeout only (AC-10a). For a read only tool the response body keeps at most `MaxResultBytes` bytes and discards the rest without throwing, marking the answer truncated. Context and scope are disposed in `finally`.
- **Answer**: `InProcessResponse(Status, Headers, Body, Truncated)`.
- **Guards**: a path outside `/v1`, or an `Authorization` that is not `Bearer ora_…`, throws `InvalidOperationException`. Only `Api/InProcess/` and the Ai module's `Mcp/` may name the type (`InProcessApiAllowListTests`).

### Argument and header rules

`McpToolRequest.Build` refuses with `mcp.argument_invalid`, naming each argument, and dispatches nothing when any rule fails:

| Argument | Rule |
|---|---|
| Any | Unknown names are refused; a required argument missing or `null` is missing |
| Path | A non empty JSON string; not `.` or `..`; no `/`, `\`, `?`, `#`, `%` or control character. Escaped with `Uri.EscapeDataString` and added as one segment (`PathString.Add`), never parsed as a URI |
| Query | A string, number or boolean (`null` refused); a number as its JSON text, so no culture applies; the query string is built with `QueryString.Create`, which encodes each name and value once |
| Body | Any JSON value its schema allows, `null` passed as JSON `null`; the object is written in the contract's property order, so the same arguments in any order hash the same for idempotency |
| `dry_run` | A boolean |
| `idempotency_key` | 1 to 255 printable ASCII characters (`0x20` to `0x7E`) |

The inner request carries only these headers: `Authorization` (the outer value, `Bearer ora_…`), `User-Agent` (the outer value), `Accept: application/json`, `Content-Type` and `Content-Length` (with a body), `Orvano-Dry-Run`, `Idempotency-Key`. Never a cookie, `Origin`, `Sec-Fetch-Site`, `Orvano-Csrf`, `Orvano-Project`, `Orvano-Forwarding-Key`, `Orvano-Client-Ip` or `X-Forwarded-*`, so the inner caller is always the agent; a test sends an outer session cookie and proves it is not forwarded.

### Hint rewrites

`McpToolOutcome` replaces a problem's hint where the HTTP hint names a header or a command the agent does not use; every other hint passes as written.

| Code | Hint over MCP |
|---|---|
| `agent_token.dry_run_only` | Call the tool again with dry_run set to true. |
| `agent.approval_required` | A person must apply this plan from the console or with orvano db migrate up. The approval queue will let agents request it. |
| `idempotency.key_reused` | This idempotency_key was used with other arguments. Send a new key for a new call. |
| `idempotency.in_progress` | The first call with this idempotency_key is still running. Call again with the same key in a moment. |
| `db.plan_stale` | The schema changed after this plan. Call plan_migration again and apply the new plan. |
| `project.mismatch` | Leave out the project: this token works only in its own project. |

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/mcp` | POST | JSON-RPC message; `Authorization: Bearer ora_…` | JSON-RPC answer (`initialize`, `tools/list`, `tools/call`) | agent token | `401` `mcp.agent_token_required` or the token's own codes, `403` `mcp.origin_forbidden`, `413` `request.too_large`, `429`, `503` |
| `/v1/project/overview` | GET | `Orvano-Project` (people) | `ProjectOverviewBody` | viewer, agent (none) | `400` `project.required`, `404` `project.not_found` |
| `/v1/db/tables/{table}/rules` | POST | `read`, `create`, `update`, `delete` (string arrays or null), `description` | `201` `MigrationBody`, `Location` | developer, agent (`database.write`) | `400` `request.validation_failed`, `422` `db.migration_invalid` (`table_not_found`, `no_change`, `needs_read`), `409` `db.limit_reached` |

`ProjectOverviewBody`:
```json
{
  "project": { "id": "prj_…", "name": "…" },
  "caller": { "type": "agent", "id": "agt_…", "name": "…", "role": "developer", "scopes": ["database.read"], "dry_run_only": false, "expires_at": "…" },
  "urls": { "api": "https://…/v1", "mcp": "https://…/mcp", "console": "https://…/console/project/overview/?project=prj_…" },
  "database": { "version": 3, "updated_at": "…", "tables": [{ "name": "todos", "columns": ["id", "owner_id", "created_at", "updated_at", "title", "done"], "rules": { "read": [], "create": [], "update": [], "delete": [] } }] },
  "next_steps": ["…"]
}
```

Tool level codes (in `errors.yaml`, never an HTTP status of a `/v1` operation): `mcp.argument_invalid` ("The tool call has arguments the tool does not take, lacks a required one, or has one of the wrong type."), `mcp.result_too_large`. HTTP codes of `/mcp`: `mcp.agent_token_required` (401), `mcp.origin_forbidden` (403).

### Overview hints

`next_steps`, in this order, each when its condition holds:
1. No tables: "Create your first table with plan_migration (operation create_table), then apply_migration."
2. Tables and the caller may read them: "Call describe_schema for column types, then query_rows to read rows."
3. An agent without `admin`: "You read and write rows under each table's permission rules, as a guest. A table with no rules is closed to you; a person applies rule changes, or plan them with set_table_permissions."
4. `dry_run_only`: "This token is dry run only: pass dry_run: true to every tool that changes something."
5. An agent without `database.write`: "This token cannot change tables or rows."

### generate_types seam

Spec 0036 owns the row type generator (one function over the schema document, shared by `orvano types` and the server) and one server operation answering a generated file for `lang` `ts` or `dart`, agreed with the feature 37 session: `schema.types`, `GET /v1/db/types?lang=ts|dart`, `management`, viewer, `.AllowsAgents(ApiScopes.DatabaseRead)`, `.RequiresProject()`, answering `200` `DbTypes` `{ lang, schema_version, file_name, content }`. This feature adds only `.McpTool("generate_types", "Generate row types", …)` to that operation and the name to the pinned list. Feature 37 merges first: this branch rebases onto it, marks the operation and pins eight names before its pull request. If feature 37 is far from merging when everything else here is done, the parent session decides whether to wait. No second generator exists.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| `/mcp` check | The token's project and scopes | `GET /v1/agent_token` run in process (spec 0033 AC-16) |
| `/mcp` origin check | Allowed origins | `Api:PublicUrl`'s origin plus `Ai:Mcp:AllowedOrigins` |
| `initialize` | `serverInfo.version` | The host assembly's informational version |
| `tools/list` | Tool names, titles, descriptions, annotations | The `x-mcp` blocks of the served contract (`ContractCache`) |
| `tools/list` | Input schemas | `McpTools.FromContract` over the same document (*Input schema rule*) |
| `tools/list` | Which tools show | The stored scopes against each operation's `x-orvano-agent-scope` or `x-orvano-scope` |
| `tools/call` | Method, path, query, body | The shape and the call's `arguments` |
| `tools/call` | Caller identity, project | The outer `Authorization` header, read again by the inner `Identify` |
| `tools/call` | Client address, user agent | The outer request (after the forwarded headers stage) |
| `tools/call` | Dry run, idempotency | The `dry_run` and `idempotency_key` arguments |
| `tools/call` | Result | The inner status, `Orvano-Request-Id` and body |
| Overview | Project ID and name | `IProjectDirectory.FindAsync` (`ProjectSummary`) |
| Overview | Caller type, ID, name | `ITenantContext.Actor` (`Name` is the account's name or the token's name) |
| Overview | Role | `CallerRole` (the issuer's live role for an agent) |
| Overview | Scopes | `CallerScopes` for an agent, else `null` |
| Overview | `dry_run_only`, `expires_at` | `AgentCaller` (gains `ExpiresAt`, set by the identify stage from the token row) |
| Overview | URLs | `PublicUrl.Origin` + `/v1` and `/mcp` (`mcp` `null` when `Ai:Mcp:Enabled` is `false`); `PublicUrl.Console("/console/project/overview/?project=<id>")`, the console's own `projectHref` shape |
| Overview | Database summary | `ISchemaOverview.GetAsync` (Database: the schema document under the project wall; tables and columns in the document's order; `[]` for an action with no rule) |
| Overview | Whether to include it | The caller is a person, or an agent whose `CallerScopes` lists `database.read` |
| `initialize` | Version text | `AssemblyInformationalVersionAttribute` of the host assembly, cut at the first `+` |
| `tools/call` | Hint text | The problem's hint, or the *Hint rewrites* table |
| `tools/call` | Timeout | `Ai:Mcp:ToolTimeout` |
| Plan rules | The operation | The route `table` and the body's four lists, as one `set_rules` |
| Metrics, logs | Tool, outcome | The tool name and the inner status |

### Key invariants

- Every tool call is a `/v1` request through every stage; nothing in `Mcp/` reads or writes a module's tables, opens tenant SQL or checks a scope itself.
- A tool exists only as an `x-mcp` operation; the runtime list equals the contract's.
- Only agent tokens reach `/mcp`, and a tool call carries the outer credential unchanged; no MCP code adds `admin`, a scope or a project.
- Nothing returned, logged or traced by the MCP layer holds a token or its hash; no `x-mcp` operation has a secret response.
- The outer request's `HttpContext` accessor value is the same after a tool call as before it.

### Security model

`/mcp` accepts only a live agent token, checked exactly as on `/v1` (format, lookup, revocation, expiry, issuer membership, rejection limiter). A tool call is that token calling one operation: its scopes, its issuer's live role, its dry run only flag, its project binding and the table rules (guest level without `admin`) all apply, and destructive or (without `admin`) rule changing applies are refused with `agent.approval_required`. The tool list hides tools outside the token's scopes, but the server never relies on that: a hidden tool called by name is refused by `Authorize`. The origin check stops a web page in a browser from driving a local Orvano with a token it obtained. Requests and answers are capped in size. No new data is stored.

### Configuration required

- `Ai:Mcp:Enabled`: `true` by default; `false` answers `404` at `/mcp`. Compose passes `ORVANO_MCP_ENABLED`.
- `Ai:Mcp:AllowedOrigins`: extra browser origins allowed to call `/mcp` (default none), an array (`Ai:Mcp:AllowedOrigins:0`); each must be an origin (scheme, host, optional port; no path, no wildcard), checked at startup. Compose passes none; a self hoster who needs one sets `Ai__Mcp__AllowedOrigins__0`.
- `Ai:Mcp:ToolTimeout`: 30 seconds to 10 minutes, default 180 seconds (above the 2 minute apply timeout).
- `Ai:Mcp:MaxRequestBytes`: 64 KiB to 16 MiB, default 1 MiB.
- `Ai:Mcp:MaxResultBytes`: 16 KiB to 4 MiB, default 256 KiB.

All under `McpOptions` with `ValidateOnStart`; the defaults are valid, so `contract export` (cleared configuration) starts. The MCP server is registered and mapped whatever `Enabled` says; the gate answers `404` when it is off.

### Critical test scenarios

- Thread: the C# MCP client against the test host creates `todos`, is refused applying its rules, a person applies, it inserts and queries, and the audit log shows the agent, verifies **AC-1**, **AC-4**, **AC-7**, **AC-8**, **AC-10**, **AC-12**, **AC-14**
- Access: no header, `ork_`, `orl_`, a user token, a revoked, an expired and an unknown `ora_` each answer their `401` with `WWW-Authenticate`; a bad `Origin` `403`; an allow listed `Origin` passes; a 2 MiB body `413`; `Ai:Mcp:Enabled=false` `404`, verifies **AC-1**, **AC-2**, **AC-3**
- Shapes: `McpTools.FromContract` on the committed contract gives the eight tools with the exact input schemas (snapshot), annotations and no `outputSchema`; a body `$ref` is inlined; `McpCoverage` refuses each bad mark on probe endpoints, verifies **AC-4**, **AC-5**
- Scopes: a `database.read` token lists four tools and its `insert_rows` call answers `auth.scope_required`; an unknown tool answers `-32602`, verifies **AC-6**
- Arguments and results: unknown, missing and wrongly typed arguments answer `mcp.argument_invalid` and dispatch nothing; a field error lists its line; a 300 KiB page answers `mcp.result_too_large`; a `204` answers `Done.`, verifies **AC-7**, **AC-8**
- Dry run and idempotency: each changing tool with `dry_run: true` leaves no row, event or audit row; a dry run only token without it is refused with the MCP hint; the same `idempotency_key` twice, with the arguments in another order, plans one migration and the second result says `Replayed`; the same key with other arguments answers `idempotency.key_reused` with its rewritten hint, verifies **AC-7**, **AC-8**, **AC-9**
- Destructive: a `drop_column` plan applied through the tool by an `admin` token answers `agent.approval_required` with the migration ID, nothing dropped; an `admin` token applies a `set_rules` plan, verifies **AC-10**
- Isolation: during a tool call the outer `IHttpContextAccessor.HttpContext` is unchanged afterwards; the inner request sees its own `CallerScopes`; the inner answer carries `Orvano-Request-Id`; the inner activity's parent is the outer one; an outer session cookie is not forwarded; HTTP and in process calls share one rate limit count; a validation filter failure answers `request.validation_failed` through the tool; `..`, `%2e%2e` and `a/b` as a table answer `mcp.argument_invalid`; the pool's connection count returns to its baseline after a done, a refused and a timed out call, verifies **AC-7**, **AC-10a**
- Overview: an agent with and without `database.read`, a dry run only token and a viewer each get the right caller, database and hints; another project's header answers `project.mismatch`, verifies **AC-11**
- Plan rules: plans a normalized `set_rules`, all four `null` answers `400`, an unknown table `422` `table_not_found`, a viewer `403` `auth.role_required`, dry run stores nothing, verifies **AC-12**
- Observability: a meter listener hears both instruments with the right tags; the recorded logs hold no argument value, result or token, verifies **AC-15**
- Surfaces: contract cases, the docs sample compiles, the smoke test passes through Caddy, verifies **AC-16**

## Build plan

Tracer Bullet: one tool end to end first, then the database tools, then the new operations, then the hardening and the surfaces.

1. The thread: add the packages; `ApiPaths.Mcp`; `IContractDocument`; `InProcessApi` and the branch in `UseOrvanoApi` (the response and body detection features, the operation check, `UseEndpoints`); `.McpTool` and the `x-mcp` export; `McpTools`, `McpToolRequest` and `McpToolOutcome` in `Orvano.Wire`; `McpOptions`, the `/mcp` endpoint with the token check, `initialize` and the two handlers; mark `schema.get`; an integration test where the C# client lists and calls `describe_schema`, satisfies **AC-1**, **AC-2**, **AC-4**, **AC-5**, **AC-7**, **AC-8**
2. The database tools: mark `migration.plan`, `migration.apply`, `table_row.list`, `table_row.create_many` with their model descriptions; dry run and idempotency through the tools; the destructive refusal; the create and query thread test, satisfies **AC-9**, **AC-10**, **AC-14**
3. `table.plan_rules` over the shared plan core, its contract case, and the `set_table_permissions` mark, satisfies **AC-12**
4. `ISchemaOverview`, `AgentCaller.ExpiresAt`, `project.get_overview` with its hints and contract case, and the `get_project_overview` mark, satisfies **AC-11**
5. Hardening: scope filtering, the origin and size checks, `Ai:Mcp:Enabled`, the argument and header rules, the result cap on read tools, the hint rewrites, the tool timeout, `McpCoverage` with its tests and the pinned names, `InProcessApiAllowListTests`, `McpRouteTests`, the isolation tests, satisfies **AC-1**, **AC-3**, **AC-4**, **AC-6**, **AC-7**, **AC-8**, **AC-10a**
6. `generate_types`: once feature 37 is on main, rebase, mark its operation and pin eight names (if it is far behind, ask before waiting), satisfies **AC-13**
7. Close: metrics, logs and the span; the `via MCP` feature; contract export and SDK regeneration; the error catalog count; the docs page and sample; the smoke test; the Compose variable; the amendments in *Where this spec changes earlier documents*, satisfies **AC-15**, **AC-16**

## Consequences

**Positive**:
- An agent reaches Orvano from any MCP client with one URL and one token, and the private alpha gate's "an agent adds a column through MCP" becomes possible.
- MCP can never be looser than HTTP: it is HTTP, run in process.
- Features 76 to 79 add tools by marking endpoints; feature 78 reuses the same shapes in the CLI; feature 75 changes one API answer and MCP follows.

**Negative / tradeoffs**:
- Each MCP POST costs an extra in process request for the token check, so a tool call is two counted requests and two token lookups, and a client's `initialize`, `notifications/initialized` and `tools/list` cost one each. The docs page says so; checking notifications too keeps one rule for every POST.
- The in process pipeline branch and the clean execution context are new infrastructure that must be kept in step with `UseOrvanoApi` (it is built from the same stage list, so it cannot drift silently, but it is one more thing to understand).
- Tool inputs are only as good as the contract's descriptions; a weak parameter description becomes a weak tool.
- Without `outputSchema`, clients get structured results but no declared shape.

**Neutral**:
- `/mcp` is a second route outside `/v1`.
- The contract grows an `x-mcp` block on eight operations and two new operations.
- This feature waits for feature 37 before its pull request.
- A token without `admin` still cannot open its own new table; the overview hints and the refusal's hint say so.

## Follow-up

- [ ] Feature 75 (approval queue) turns `agent.approval_required` into a `pending_approval` answer; `apply_migration` then returns it as a normal result with the plan ID, and `list_pending_approvals` is one more marked operation.
- [x] Feature 74 (OAuth for agents) adds `resource_metadata` to the `/mcp` `WWW-Authenticate` header and the protected resource metadata document ([spec 0063](../0063-oauth-sign-in-for-agents/index.md), AC-1 and AC-3).
- [x] Feature 78 (local MCP) builds `orvano mcp` on `McpTools`, `McpToolRequest` and `McpToolOutcome` from `Orvano.Wire`, sending each request over HTTP with the stored credential. Done by [spec 0072](../0072-local-mcp/index.md) as a relay instead: `orvano mcp` sends each stdio message to `/mcp` unchanged with a session agent token issued from the stored CLI login, so the tool list and schemas are the ones `McpTools` serves there, and the CLI keeps no catalog of its own.
- [ ] Feature 79 (AI console pages) stores `McpToolCallFeature` with each audit row as "via MCP" and shows the MCP setup per editor.
- [ ] Feature 76 adds `outputSchema` if the dry run envelope gets a per tool shape.
- [ ] Look again for `mcp-csharp-create` and `mcp-csharp-test` agent skills in `dotnet/skills` (spec 0001 follow up); they were not there when spec 0001 was written.
