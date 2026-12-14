# Verify: AI console pages · spec 0080

You can run these against the contributor AppHost from this checkout: `dotnet run --project server/src/Orvano.AppHost --launch-profile http` (needs Docker). It starts Postgres, `orvano`, the executor and the console's Vite dev server, which proxies `/v1`, `/mcp`, `/oauth` and `/.well-known` to `orvano`, so one origin serves everything. Find the console's address with `aspire describe console` and the setup token with `aspire logs orvano | grep "setup token"`. A fresh Postgres container starts each run, so the regenerated core baseline applies cleanly.

The API steps ran from a small Node script (`fetch` only, no SDK): it claims the instance as an admin, makes a project, issues an agent token by hand, registers an OAuth client and signs it in (authorize, approve with the admin's session, exchange with the PKCE verifier), then makes changes through `/mcp` (`initialize`, then `tools/call`) and straight to `/v1`. 25 of its 27 checks passed on the first run; the 2 that failed looked for the action `storage.bucket.created`, which is really `bucket.created` (the script, the new docs page and `tests/ai.spec.ts` had the wrong name and were fixed). The browser steps ran in a real browser against the same server, signed in as that admin.

## Server

- [x] `GET /v1/mcp_setup` → `200` `{"enabled":true,"oauth_enabled":true,"server_url":"<origin>","url":"<origin>/mcp"}` → AC-6
- [x] The hand issued token (`Verify agent`) calls `create_bucket` on `/mcp` → the row reads `mcp_tool` `create_bucket`; the same token `POST /v1/storage/buckets` → the row reads `mcp_tool: null` → AC-1, AC-2, AC-3
- [x] Its `delete_bucket` on `/mcp` answers `pending_approval`; the `approval.requested` row reads `mcp_tool` `delete_bucket` → AC-3
- [x] The OAuth client's token (`Verify OAuth client`, from `/oauth/token`) calls `create_bucket` on `/mcp` → its row carries the client's token name and `create_bucket` → AC-3, AC-5
- [x] `GET /v1/agent_activity` as the admin → the four rows newest first, each with `agent {id, name}`, the tool or null, the target and a `diff`; no `ip`, no `organization_id`, no token value anywhere in the answer → AC-5
- [x] `?via=mcp` → 3 rows, all with a tool; `?via=api` → 1 row, none; `?agent_token_id=<the hand token>` → only its 3 rows; `?via=email` → `400` `request.validation_failed` (amendment of 2026-12-14) → AC-5
- [x] The agent token itself on `GET /v1/agent_activity` → `403` `auth.forbidden` → AC-5
- [x] `GET /v1/audit_events?actor_type=agent` answers `mcp_tool` on each row → AC-4

## CLI and sample

- [x] With a CLI login token: `orvano agent-activity list` prints the four rows with an `MCP TOOL` column (`-` for the API row); `--via api --json` prints the API's page unchanged → AC-7
- [x] `node website/samples/typescript/agent-activity.ts` in the same environment prints the three MCP rows: time, agent, tool, action and target → AC-20
- [x] `mcp_setup.get` has no CLI command (`none` in `cli/commands.yaml`), so `orvano mcp-setup` is an unknown command → AC-7

## Console

- [x] The AI item opens `/console/project/ai/`: the header "AI", the strip Agents, Activity, Approvals, Setup with Agents current; the top bar badge reads "1 pending approval" and opens the Approvals tab → AC-8
- [x] **Connect your AI** shows `claude mcp add --transport http orvano <origin>/mcp` with Copy, and "See the setup for your editor" → AC-11
- [x] **Connected agents** lists both tokens: `Verify OAuth client` with Source "OAuth: Verify OAuth client", `Verify agent` with "Console or CLI", each with an Activity link → AC-9
- [x] **Activity** shows the four changes with "via MCP" (three) and "via API" (one) after the agent's name; the address `?via=api&agent=<id>` opens with "Verify agent" and "Straight to the API" chosen and one row, "1 change shown." → AC-12, AC-13
- [x] **Details** on the `approval.requested` row: the time with its UTC form, the agent with "via MCP" and its ID, MCP tool `delete_bucket`, the target, the request with Open in Logs, the event ID, "Created with" with the approval's fields, and **Open Approvals** → AC-14
- [x] Closing the sheet with Escape or Close puts focus back on that row's Details button (checked in headless Chromium; the browser pane, hidden during the run, never had focus, so it showed focus on the body) → AC-17
- [x] **Setup** shows the Claude Code sign in command with the server's own `/mcp` address → AC-15
- [x] The instance Audit log tags the agent rows "via MCP" (3) and "via API" (1) → AC-13

## Covered by tests, not by hand

- The stored check, the partial index, the writer, the in process feature only from `McpToolRunner` and `McpResourceReader`, a client header that cannot set the tool, the viewer's `diff: null`, a token of another project, the time and paging rules: `AgentActivityTests`, `McpToolFeatureAllowListTests`, `AuditImmutabilityTests` → AC-1 to AC-5, AC-19
- The contract, the SDKs and the CLI map: `ContractDocumentTests`, `ContractCases`, SdkGen `ReaderTests`, `McpConventionTests`, `contract export --check`, SdkGen `--check` → AC-7
- The MCP off and OAuth off states of the card and the Setup tab, a refused clipboard, the dropped address value notice, Load more, the empty states, a viewer, the settings redirect, the docs drift test and axe on all four tabs and the open sheet in light and dark: `console/tests/ai.spec.ts` (20 tests), with `agent-tokens.spec.ts`, `approvals.spec.ts` and `audit-log.spec.ts` → AC-8 to AC-18
- The docs page and its sidebar place: `website/tests/docs.spec.ts` → AC-20
