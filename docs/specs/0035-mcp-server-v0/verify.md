# Verify: MCP server v0 · spec 0035 · updated 2026-12-09

_Steps derived from spec 0035 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once: start a real Orvano with `dotnet run --project tools/Orvano.SdkTestServer` (it claims the instance, makes a project and issues three agent tokens into `.sdk-test-server.json`: `agent_token` with `database.read`, `agent_token_cli` with `database.read` and `database.write`, and `agent_token_mcp` with those two and `admin`). Talk MCP with `curl -X POST <url>/mcp -H 'Authorization: Bearer ora_…' -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream'`; each answer is one event stream message, so the JSON is the `data:` line (read it with `printf '%s'`, not zsh's `echo`, which rewrites the `"` escapes).

## The endpoint and who gets in

- [x] `POST /mcp` with no `Authorization` → `401` `mcp.agent_token_required`; the server key (`ork_…`) → the same; `GET /mcp` with a live token → `405` → AC-1, AC-2
- [x] `POST /mcp` with `Origin: https://evil.example.com` → `403` `mcp.origin_forbidden`, before the token is read → AC-3
- [x] `initialize` → `serverInfo` `{ "name": "orvano", "title": "Orvano", "version": "0.3.0-dev" }`, and no `Mcp-Session-Id` header → AC-1
- [x] Revoked, expired and unknown `ora_` tokens answer their own `401`s with a `Bearer` challenge and the outer request ID: covered by `McpAccessTests` against a real host and Postgres, not driven by hand → AC-2

## The tools

- [x] `tools/list` with the read token → `describe_schema`, `generate_types`, `get_project_overview`, `query_rows`; with the write token and the admin token → all eight (`admin` adds none) → AC-4, AC-6
- [x] An unknown tool → JSON-RPC error `-32602` "Unknown tool: nope" → AC-8
- [x] `apply_migration` with `migration_id: ""` → tool error `mcp.argument_invalid` with the field line, nothing sent → AC-5
- [x] `get_project_overview` with the write token → `caller.type: agent`, its two scopes, `urls.mcp` the server's `/mcp`, the tables `notes` and `todos` → AC-11

## A real client creates a table and queries it

- [x] `ORVANO_URL=<url> ORVANO_TOKEN=<agent_token_mcp> node website/samples/typescript/mcp-client.ts` (the official TypeScript MCP client, the docs sample) → lists the tools, reads the overview, plans and applies `todos`, inserts two rows and reads back "Ship the MCP server" and "Write the docs" with `done.eq.false` → AC-14
- [ ] The same thread with Claude Code in headless mode: not run, because the local Claude Code login had expired (`Failed to authenticate`). After `claude auth login`, run it from an empty folder with a config holding the URL and the admin token:

  ```bash
  claude -p --strict-mcp-config --mcp-config mcp-config.json --allowedTools mcp__orvano "Using only the orvano tools: read the project overview, create a table todos (title text required, done boolean default false) with a dry run first, insert two rows, query them with filter done.eq.false, then describe the schema."
  ```

  → AC-14 (the C# client thread in `McpThreadTests` and the TypeScript client above already prove it with real MCP clients)

## Safety

- [x] The write token plans `set_table_permissions` on `todos` → `201` plan; its `apply_migration` → tool error `agent.approval_required` naming the plan and "changes permission rules (set_rules)", with the hint "A person must apply this plan…" and a `Request ID` line → AC-10, AC-12
- [x] The admin token plans `drop_table todos` and applies it with the plan's `confirm` → tool error `agent.approval_required` "drops data (todos)"; the table stays → AC-10
- [x] `insert_rows` with `dry_run: true` → `isError: false`, `structuredContent.dry_run: true`; `query_rows` afterwards shows no new row → AC-9
- [x] `insert_rows` twice with `idempotency_key: live-1` → the second text ends "Replayed: this is the answer of an earlier call with the same idempotency_key."; one row → AC-8
- [ ] The 180 second timeout, the result cap, the client going away and the connection given back: covered by `McpIsolationTests` and `McpToolTests` (a held table lock past a 30 second `ToolTimeout`; 150 rows of 2,000 characters), not driven by hand → AC-10a, AC-8

## Observability

- [x] The server log holds one `MCP tool <name> answered <ok|refused> (status, code, inner request req_…)` line per call (18 in the live run) and no `ora_`, `orl_` or `ork_` value → AC-15
- [ ] The meter `orvano.ai.mcp.tool_calls` and `tool_duration`, the `orvano.mcp.tool_call` span under the outer request and the `mcp_tool` log scope: covered by `McpIsolationTests`, not read by hand → AC-15

## Contract, SDKs, docs and smoke

- [x] `contract export --check` and `Orvano.SdkGen -- generate --check` pass; `@orvano/management` has `project.getOverview` and `table.planRules` → AC-16
- [x] `/docs/start/mcp/` builds with its sample; the docs Playwright suite passes with "MCP server" after "Agent tokens" in the sidebar → AC-16
- [ ] `deploy/smoke-test.sh` (initialize, tools/list and `get_project_overview` through Caddy): runs in CI's Compose smoke job, not locally → AC-16
- [x] After the rebase onto feature 37: `generate_types` with the read token and `lang: ts` → `orvano-types.ts` for schema version 1 holding `notes`; `lang: dart` → `orvano_types.dart`; `lang: rust` → tool error `request.validation_failed` → AC-13

## Acceptance-criteria coverage

- AC-1 endpoint · AC-2 token only · AC-3 origin · AC-4 marks · AC-5 input schema · AC-6 scope filter · AC-7 in process (tests) · AC-8 results · AC-9 dry run · AC-10 approval · AC-10a timeout (tests) · AC-11 overview · AC-12 plan rules · AC-13 generate_types (feature 37) · AC-14 real client · AC-15 telemetry · AC-16 contract, docs, smoke (CI)
