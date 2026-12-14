# 0080. AI console pages: one AI area with Agents, Activity, Approvals and Setup, a "Connect your AI" card, and a stored "via MCP" mark on every audit row an agent's MCP call writes

**Date**: 2026-12-14
**Status**: Accepted

## Summary

The project's AI item in the console becomes a real area with four tabs. **Agents** lists every agent that can reach the project (each agent token, whether a person issued it, an editor got it by signing in with OAuth, or `orvano mcp` issued it for a local session), with issue, revoke and a link to what it did, under a **Connect your AI** card that shows the one command to run. **Activity** is a timeline of every change agents made in the project. **Approvals** is the existing queue. **Setup** shows the MCP setup for each editor, filled in with this server's address and this project.

To tell an agent's MCP call from its direct API call, every audit row now stores the MCP tool that made it (`mcp_tool`), taken from the in process marker the MCP server already puts on its inner request and no client can send. The audit log page and the new timeline show the agent's name and a **via MCP** tag from it. Two small reads join the API: the project's agent activity (viewers and up) and the MCP setup facts the card needs.

## Requirements

**User stories**:

- As a developer, I want to see every agent connected to my project, where it came from and when it last acted, and stop any of them, so that I stay in control of what agents can do.
- As a developer or viewer, I want a timeline of everything agents changed in my project, each entry naming the agent and whether it came through MCP, so that I can review an agent's work without reading the whole instance audit log.
- As a new user, I want one command I can copy to connect my editor to this project, and the setup for my own editor, so that I can start working with an agent in a minute.
- As an admin, I want the instance audit log to tell an agent's MCP call apart from its direct API call, so that the record says how a change was made, not only who made it.

**Acceptance criteria**:

Server

- **AC-1** (the stored mark): `core.audit_events` gains `mcp_tool text NULL`, with the check `ck_audit_events_mcp_tool`: `mcp_tool IS NULL OR (actor_type = 'agent' AND char_length(mcp_tool) BETWEEN 1 AND 100)`, and the partial index (declared in `CoreDbContext.cs` with its own name and `HasFilter`, so EF keeps it apart from `ix_audit_events_project_id_occurred_at_id`; it serves the agent read without walking a project's user and key rows, which far outnumber agent rows) `ix_audit_events_agent_project` on `(project_id, occurred_at DESC, id DESC) WHERE actor_type = 'agent'`. Both live in the regenerated `InitialCore` baseline (root `AGENTS.md`, one baseline per schema); the append only triggers, `core.trim_audit_events` and the app login's rights are unchanged, so a row is still only inserted, never updated.
- **AC-2** (where the mark comes from): `ITenantContext` gains `string? McpTool => null` (a default member, as `CallChain` is). `TenantContextHolder` gets `SetMcpTool(string tool)`, settable once per scope (a second call throws, and a value that does not match `^[a-z][a-z0-9_:.-]{0,99}$` throws, so a bad marker fails at stage 2 before any change, never at the audit insert), and `RequestContextMiddleware` calls it, right after `SetRequest`, only when the request carries `McpToolCallFeature`. That feature is a server object put on `InProcessRequest.Features` only by `McpToolRunner` (the tool's name) and `McpResourceReader` (its `resource:<name>` marker, on reads that write no audit row); `McpToolFeatureAllowListTests` pins those two files as its only makers. The outer `/mcp` request never carries it, and the inner request's headers (`McpHeaders.For`) carry nothing that sets it. No other code sets it; jobs, consumers and every ordinary HTTP request leave it null.
- **AC-3** (writing the mark): `AuditWriter.WriteAsync` and `WriteManyAsync` write `mcp_tool` as `tenant.McpTool` when the row's actor (always the tenant context's actor; `AuditEntry` names none of its own) is of type `agent` and the entry is not `Anonymous`, and `NULL` otherwise (an anonymous row, a person, a key, a function, the system), so the check of AC-1 never fails on a write. `WriteManyAsync` passes it as a per row `text[]` (`$14`), beside the per row columns. The outbox writer and the event body are unchanged: the mark lives on the audit row only. A change an agent asked for that a person approved (spec 0061) runs in the approver's request and carries no mark, since its actor is the person.
- **AC-4** (reading the mark): the wire `AuditEvent` gains `mcp_tool` (string or null, required, last field), read by `AuditQuery` from the new column (`AuditQuery.Columns` gains `mcp_tool` and `Read` its index), so `audit_events.list`, `audit_events.get` and `agent_token.list_audit_events` all answer it. `audit_events.list` gains no `via` filter: the instance log keeps its filters, and `via` lives only on the agent read (AC-5). Its XML doc says: "The MCP tool whose call wrote this row (`delete_bucket`), or null for a call straight to the API and for every caller but an agent (spec 0080)."
- **AC-5** (`agent_activity.list`): `GET /v1/agent_activity`, `management`, `.RequiresRole(ApiRole.Viewer)`, `.RequiresProject()`, no agent mark and no MCP tool (an agent reads its own rows through `agent_token.list_audit_events`), mapped in `Orvano.Infrastructure/Audit/AuditEndpoints.cs` (the only folder that may read the table) and read through `AuditQuery`. It answers the project's audit rows whose actor type is `agent`, newest first (`occurred_at`, then `id`, both descending), with the standard `PageRequest` (`limit` 1 to 200, default 50, else `400` `pagination.limit_invalid`; `cursor`, else `400` `pagination.cursor_invalid`), keyed as `audit_events.list` keys it. Optional filters: `agent_token_id` (an `agt_` ID; a token of another project, or one that does not exist, gives an empty page, never an error), `via` (`mcp`: `mcp_tool IS NOT NULL`; `api`: `mcp_tool IS NULL`), `occurred_from` and `occurred_until` (RFC 3339 with an offset; `until` after `from`, else `400` `request.validation_failed` as `audit_events.list` answers; an unknown `via` or a malformed ID answers the same). Each item is an `AgentActivity`: `id`, `occurred_at`, `agent` (`{id, name}`: the `agt_` ID and the token name stored on the row), `mcp_tool`, `action`, `target` (`{type, id}`), `diff` and `request_id`; never `ip` or `organization_id`. `diff` is the stored `{before, after}` (or null) only for a caller whose role is developer or admin; a viewer always gets `diff: null`, because a diff can hold settings a viewer cannot read elsewhere. The answer is `Page<AgentActivity>` (exported as `AgentActivityPage`). A person's session and a CLI login (`orl_`, at the same role) reach it; an API key and an agent token are refused as on every `management` read without an agent mark. The query keeps `AuditQuery`'s read only transaction and statement timeout (`503` `audit_event.query_timeout`). Reading writes no audit row and no event.
- **AC-6** (`mcp_setup.get`): `GET /v1/mcp_setup`, `management`, `.RequiresRole(ApiRole.Viewer)`, no project, no agent mark, no MCP tool, in the Ai module (`Mcp/McpSetupEndpoint.cs`). It answers `McpSetup`: `enabled` (`Ai:Mcp:Enabled`), `oauth_enabled` (`OAuthEndpoints.IsEnabled`, false whenever `enabled` is false), `server_url` (`Api:PublicUrl`'s origin, never ending in `/`; the setting is required at startup, spec 0024, so it is always set where this runs) and `url` (`server_url` plus `/mcp`), read live from the options monitor. It holds no token, key or secret.
- **AC-7** (the contract and its users): `contract export` writes both operations and the two bodies, the new `AuditEvent` field and the `via` values; `Orvano.SdkGen generate` regenerates the SDKs and the CLI; `cli/commands.yaml` gives `agent_activity` the generated group `agent-activity` ("What agents changed in the project in use.") and `mcp_setup.get` the home `none: "the console's Connect your AI card; orvano mcp and the docs set an editor up"`. Every pinned count and list is updated for exactly: two new operations (both `management`, both `GET`, both `viewer`, no agent mark), two new bodies (`AgentActivity` with `AgentActivityAgent`, `McpSetup`), one new field (`AuditEvent.mcp_tool`) and zero new MCP tools: ContractCatalogTests, ContractDocumentTests, ApiStartupTests, RoleCoverageTests, SdkGen ReaderTests, McpUnitTests and McpConventionTests (where they list operations that are not tools), AgentTokenScenarioTests' placement check, CliMapTests, `contract export --check` and the SdkGen `--check`; the numbers are read from main at build time, since features 70 and 71 change some of them too.

Console

- **AC-8** (the area and its tabs): the sidebar's AI item (`serviceNav.ai`) is labelled **AI**, keeps its icon and opens `/console/project/ai/` (description "Agents connected to this project, what they changed, their approvals and how to connect one."). The area's pages are joined by one `SectionNav` from `aiTabs` in `src/shell/nav.ts`, in this order: **Agents** (`/project/ai/`, page title "AI agents"), **Activity** (`/project/ai/activity/`, "Agent activity"), **Approvals** (`/project/ai/approvals/`, "Approvals", the existing page, now under the strip) and **Setup** (`/project/ai/setup/`, "MCP setup"). Each is a `pages.ts` entry with `area: "ai"`, no panel and no stub, under the keys `ai`, `aiActivity`, `approvals` (kept) and `aiSetup`; `serviceNav.ai.route` becomes `pages.ai.path`, so the AI item is current on all four and the project switcher opens Agents. The header follows the Email area: one `PageHeader` with the area's `h1` "AI" and the description, then the strip, then the tab's content under its own `h2` (the Approvals page's eyebrow and `h1` become this header, and its own heading an `h2` "Pending approvals", which keeps the focus target its decisions use). Every tab uses `Page width="full"`; Setup keeps its text to a readable width inside it.
- **AC-9** (the agents list): the Agents page shows the project's agent tokens as the settings section of spec 0033 and 0063 does today (moved, not copied: the component goes from `src/project-settings/` to `src/ai/agents/`), with its switch "Show revoked and expired", issue (developers and up), revoke with its confirm (developers and up), the masked token, scopes, issued by, created, last used and expires (each through `<When>`), and the revoked reason. Its heading is "Connected agents". The **Source** column reads, in this order: "OAuth: `<client name>`" (or "OAuth: client removed") when `oauth_client` is set; "Local: `<editor>`" when the name ends in ` (orvano mcp)` (the editor is the name without that ending, "orvano mcp" when nothing is left; spec 0072's follow up); else "Console or CLI". The OAuth form stays exactly as spec 0063 AC-23 built it (the client's own name, with its `client_id` in the tooltip). Every row, for every role, has an **Activity** link to `/console/project/ai/activity/?project=<id>&agent=<agt_ID>`, replacing the admin only "View activity" link to the audit log. The empty list says "No agents yet. Connect your editor with the command above, or issue a token by hand." and offers no second button.
- **AC-10** (the old address): `/console/project/settings/agent-tokens/` stays in `pages.ts` (so old links keep working) and renders nothing but a redirect, with `replace`, to `/console/project/ai/` with the same query string (the project layout's guard has already checked `?project=`, so a missing or bad one goes to `/console/` as on every project page); it leaves `settingsNav` and the Settings panel, whose tests drop it.
- **AC-11** (Connect your AI): above the list, a card headed **Connect your AI** reads `mcp_setup.get` and shows:
  - with `enabled` and `oauth_enabled`: "Run this to add Orvano's MCP server to Claude Code. When your browser opens, sign in and choose this project; there is no token to copy." and the command `claude mcp add --transport http orvano <url>` (the address names no project: the person picks it on the consent page);
  - with `enabled` and not `oauth_enabled`: "Run this in a folder you linked with `orvano link`. It signs in with your CLI login." and `claude mcp add orvano -- orvano mcp`;
  - with `enabled` false: "The MCP server is turned off on this instance. An admin turns it on with `ORVANO_MCP_ENABLED=true`." and no command.
  The command sits in a read only code block (`CopyBlock`: a `pre` with `tabIndex={0}`, named by `aria-label`, so it can be focused and its text selected) with a **Copy** button (the clipboard, and on refusal the block's text selected programmatically with "Press Ctrl+C or ⌘C to copy"; "Copied" through the page's one polite status region), followed by "Using another editor? **See the setup for your editor**" linking to the Setup tab. While the read loads the card shows `Loading`, on failure `LoadError compact` with Try again. The card is a `section` named by its heading, and `ConnectYourAiCard` takes only `project`, so the Overview page (a stub today) can show it later.
- **AC-12** (the timeline): the Activity page lists `agent_activity.list` with `limit` 50 and **Load more** (the next `cursor`, the same filters), in a table with: **When** (`<When>`), **Agent** (the stored name, else the `agt_` ID, then the tag of AC-13), **Action** (the action string in monospace) and **Target** (type and ID, monospace, truncated with the full text as `title`), and a **Details** button per row. Filters, kept in the address through `useRouter().replace` with `scroll: false` (`src/ai/activity/filters.ts`, a Zod grammar like `src/logs/filters.ts`): `agent` (an `agt_` ID; the select lists the project's newest 200 tokens, revoked and expired included, from the first four pages of `agent_token.list?status=all`, and an ID it does not hold shows as its own choice), `via` (`mcp` or `api`; left out means all) and `range` (`24h`, `30d`, `90d`; `7d` is the default and left out). `range` is relative: it is resolved to `occurred_from` from the browser clock when the list starts, kept for every Load more, and resolved again on any filter change, a Refresh, a reload or a Back move. A value the page cannot read (an unknown `via` or `range`, a malformed `agent`) is dropped with one notice, as the Logs page does. Empty: `EmptyState` "No agent activity", "Changes agents make in this project show here.", with one action **Connect your AI** to the Setup tab; a filtered empty list says "No agent activity matches these filters." with **Clear filters**.
- **AC-13** (the tag): wherever the console shows an audit row whose actor is an agent (the Activity table and sheet, the Audit log table and sheet), it shows the agent's name and then a `Badge` reading **via MCP** when `mcp_tool` is set, or **via API** when it is null. The tag's text is inline in the table cell, and the tool name is visible text in the sheet (a tooltip only repeats it, never holds it alone). The tag is words, never colour alone. No stored row predates the mark: before v1.0 a core baseline change recreates the database, so a null `mcp_tool` on an agent row always means a direct API call. The Audit log sheet adds a **Via** row: "MCP, tool `<name>`" or "API" for agent rows, nothing for other actors.
- **AC-14** (the details sheet): **Details** opens a sheet (title "Agent activity", the action as its description) with the time (`<When>` and the ISO tooltip), the agent (name, ID with Copy), the tag, the MCP tool, the target, the request ID with **Open in Logs** (`/console/project/logs/?project=<id>&request_id=<req_ID>`), and the diff rendered with the Audit log sheet's diff view (moved to `src/components/audit/diff-view.tsx` and shared), or for a viewer "Changes are shown to developers and admins." An `approval.requested` row also links **Open Approvals**. Focus returns to the row's Details button on close, or to the page's `h1` when that row is gone (a filter change or a refetch removed it). The sheet's data comes from the loaded page only; nothing about it is written to the address.
- **AC-15** (Setup): the Setup page reads `mcp_setup.get` and the project, and shows one tab per editor (Radix `Tabs`, a view inside one page): Claude Code, Cursor, VS Code, Windsurf, Codex, Claude Desktop. Each tab shows, when `oauth_enabled`, **Sign in with your browser** (Claude Code, Cursor and VS Code only: the exact command or file the `/docs/start/mcp-oauth/` page gives, with `<url>` in place of the example address; VS Code's `.vscode/mcp.json` is `{"servers": {"orvano": {"type": "http", "url": "<url>"}}}`), then always **Local, with `orvano mcp`** (the exact text the `/docs/start/local-mcp/` page gives for that editor; Claude Desktop's filled in with `<server_url>` and the project's `prj_` ID), each with its file name, a Copy button (AC-11's behaviour) and a link to the docs page. A Playwright test reads both `.mdx` files from disk and fails when a command or file text of `snippets.ts` (with the example address and project put back) is not found in them, so the console and the docs cannot drift. Windsurf, Codex and Claude Desktop say "This editor connects with `orvano mcp` here; any client that supports MCP sign in can also use `<url>`.". Below the tabs: "Before you start" (install the CLI and `orvano login`, `orvano link` the folder, check with `orvano mcp --dry-run`) and "Prefer a token?" pointing to issuing one on the Agents tab and to `/docs/start/mcp/`. With `enabled` false the page shows AC-11's off note instead of the tabs. No setup ever holds a token value.
- **AC-16** (roles): every role reads all four tabs and every card; issue, revoke and the approval decisions stay developer and up as today; Setup and the card are the same for every role. The console shows nothing these endpoints and the existing ones do not answer, and writes nothing to browser storage.
- **AC-17** (accessibility): the four pages meet WCAG AA in light and dark: the strip with `aria-current` (from `SectionNav`), every filter labelled, the tables with captions, the code blocks focusable and named ("Setup command", "Cursor configuration"), Copy buttons named after what they copy, one polite status region per page for Copied and the list's load totals, focus on the page's `h1` after a tab move (the page effects already do this on a path change; no new code), focus returned from the sheet and dialogs as AC-14 says.
- **AC-18** (tests): Playwright tests on the API mock cover AC-8 to AC-17: the tabs and the AI item, the moved list with all three Source forms and the Activity link, the settings redirect, the card in its three states and Copy, the timeline's filters, address, notices, Load more, empty states and sheet, the tag on the Audit log page, and Setup in both OAuth states and with MCP off; axe scans of Agents, Activity (with the sheet open), Approvals and Setup in both themes. `tests/fixtures.ts` answers `GET /v1/mcp_setup` (`sampleMcpSetup`, enabled with OAuth) and `GET /v1/agent_activity` (empty) by default, and every fixture `AuditEvent` gains `mcp_tool: null`. The existing approvals, agent token and audit log tests pass after moving to the new addresses.
- **AC-19** (server tests): integration tests against real Postgres prove: a tool call through `/mcp` that changes something writes its audit row with the tool's name; the same change by the same token straight on `/v1` writes `mcp_tool` null; a header or body named like the feature (`mcp_tool`, `Orvano-Mcp-Tool`) never sets it; a person's, a key's and a job's rows are null; the check refuses `mcp_tool` on a non agent row and the append only triggers still refuse an update; `agent_activity.list` returns only agent rows of the header's project, honours every filter and the paging, answers a viewer with `diff: null` and a developer with the diff, lets a CLI login at viewer role read it, refuses a caller with no membership (`403` `auth.forbidden`), an agent token and an API key, and never answers `ip`; a `/mcp` call whose outer request sends a header named `Orvano-Mcp-Tool` or `mcp_tool` writes the tool's real name, and a `/v1` call sending them writes null; the app login inserts the new column, the check refuses `mcp_tool` on a non agent row, and the append only triggers still refuse an update; `mcp_setup.get` answers each options state. `AuditCoverage` passes on every host, and `AuditTableAllowListTests` still passes (the new code stays in `Audit/`, `Core/Writers.cs`, `CoreDbContext.cs` and the core migrations).
- **AC-20** (docs): a new page `/docs/start/ai-console/` ("The AI area", sidebar after "Approvals") explains the four tabs, the Source forms, the timeline and its filters, the via MCP and via API tags, the Connect your AI command in each server state, and who may do what, with one compiled sample, `website/samples/typescript/agent-activity.ts`, which runs `orvano agent-activity list --json --via mcp` and prints each entry's time, agent, tool and action (as `local-dev-inbox.ts` runs the CLI). `/docs/start/agent-tokens/`, `/docs/start/mcp-oauth/` and `/docs/start/local-mcp/` say the list is on the AI area's **Agents** tab; `/docs/start/audit-log/` documents `mcp_tool` and the tag; `/docs/start/mcp-oauth/` gains the VS Code entry that AC-15 shows; `/docs/start/known-gaps/` drops the AI console pages if listed.

## Decision

**Chosen option**: Option 1: a console AI area of four tabs over the existing agent token, approval and OAuth endpoints, plus one stored column on the audit row set from the in process MCP marker, and two small `management` reads (`agent_activity.list` for viewers, `mcp_setup.get`).

The "via MCP" mark is stored, not guessed: the marker the MCP server already attaches to its inner request (spec 0035's seam, logged since then) becomes `mcp_tool` on the audit row in the same insert, so it is append only like the rest of the row and no caller can forge it.

**Implementation skills**: `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) · `postgresql-best-practices` (`.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`.claude/skills/testcontainers-dotnet/`)

## Rationale

Reasoning, options and the answers to the design questions: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0014 (audit log) | `core.audit_events` gains `mcp_tool` (AC-1), written by the writer (AC-3) and answered on `AuditEvent` (AC-4) |
| Spec 0033 (agent tokens) | The console list moves from project Settings to the AI area's Agents tab (AC-9, AC-10); the admin only "View activity" link becomes the Activity link for every role |
| Spec 0035 (MCP server v0) | Its follow up "feature 79 stores `McpToolCallFeature` with each audit row" is done (AC-2, AC-3) |
| Spec 0061 (approvals) | The Approvals page sits under the AI tab strip (AC-8); the AI item is labelled AI and opens Agents |
| Spec 0063 (OAuth for agents) | The Source column of AC-23 gains the "Local" form and moves with the list (AC-9) |
| Spec 0072 (local MCP) | Its follow up "show a session token's editor and local in the agents list" is done (AC-9) |
| Spec 0074 (console on Vite) | AC-18's AI item label changes from Approvals to AI now that the area has a landing page |
| `docs/design/spec.md` | None: the AI row of the console table is what this builds; the Overview row's card is built here as a component for the Overview feature |

### Files this feature creates or changes

| File | Change |
|---|---|
| `server/src/Orvano.Infrastructure/Core/Migrations/*InitialCore*`, `CoreDbContext.cs`, `AuditEventRecord` | The column, check and partial index (AC-1); baseline regenerated, hand written SQL carried across |
| `server/src/Orvano.Contracts/ITenantContext.cs`, `Orvano.Infrastructure/Tenancy/TenantContextHolder.cs`, `Api/Requests/RequestContextMiddleware.cs` | `McpTool`, `SetMcpTool`, set from the feature (AC-2) |
| `server/src/Orvano.Infrastructure/Core/Writers.cs` | `AuditWriter` writes the column (AC-3) |
| `server/src/Orvano.Wire/Audit/AuditEvent.cs` (and the new `AgentActivity`, `AgentActivityAgent`) | The field and the body (AC-4, AC-5) |
| `server/src/Orvano.Infrastructure/Audit/AuditEndpoints.cs`, `AuditFilters.cs`, `AuditQuery.cs` | `agent_activity.list`, its filters (`ForAgentActivity`, `via`), the role based `diff`, and the column read (`Columns`, `Read`) (AC-4, AC-5) |
| `server/tests/Orvano.ArchitectureTests/McpToolFeatureAllowListTests.cs` | Only `McpToolRunner` and `McpResourceReader` make `McpToolCallFeature` (AC-2) |
| `server/src/Modules/Orvano.Modules.Ai/Mcp/McpSetupEndpoint.cs`, `Orvano.Wire/Mcp/McpSetup.cs` | `mcp_setup.get` (AC-6) |
| `contract/`, `sdks/*/generated`, `cli/commands.yaml`, `cli/` generated commands, `website/src/content/docs/docs/cli/commands/index.md` | Regenerated (AC-7) |
| `console/src/router/pages.ts`, `routes.tsx`, `src/shell/nav.ts` | The AI pages, `aiTabs`, the AI item, the settings redirect (AC-8, AC-10) |
| `console/src/ai/ai-header.tsx` | The shared header and strip of the four pages (AC-8) |
| `console/src/ai/agents/` | The moved list (`agents-page.tsx`, `agent-tokens-table.tsx`, `agent-token-dialog.tsx`, `agent-token-fields.tsx`, `agent-tokens.ts` with `tokenSource`), `connect-card.tsx`, `mcp-setup.ts` (AC-9, AC-11) |
| `console/src/ai/activity/` | `activity-page.tsx`, `activity.ts` (the infinite query), `filters.ts` (the address grammar), `activity-sheet.tsx` (AC-12, AC-14) |
| `console/src/ai/setup/` | `setup-page.tsx`, `snippets.ts` (every editor's text, one place) (AC-15) |
| `console/src/components/audit/via-tag.tsx`, `diff-view.tsx` | The tag and the shared diff view (AC-13, AC-14) |
| `console/src/components/copy-block.tsx` | The read only code block with Copy (AC-11, AC-15) |
| `console/src/audit-log/` | The tag in the table and the Via row in the sheet (AC-13) |
| `console/src/project-settings/` | The agent token files leave; `settings-pages.tsx` renders the redirect (AC-10) |
| `console/tests/` | `ai.spec.ts` (new), fixtures, the moved agent token and approvals tests (AC-18) |
| `website/` | The new page, its sample, the sidebar entry and the edits of AC-20 |

### Data model sketch

`core.audit_events` (existing, append only) gains one column:

| Column | Type | Null | Rule |
|---|---|---|---|
| `mcp_tool` | `text` | yes | Set only on an agent's row, 1 to 100 characters, the tool name from `McpToolCallFeature` (`ck_audit_events_mcp_tool`) |

New index: `ix_audit_events_agent_project (project_id, occurred_at DESC, id DESC) WHERE actor_type = 'agent'`. No new table, no new event type, no outbox change.

### State transitions

None. Rows are inserted once and never change.

### API surface

| Operation | Method and path | Surface and marks | Inputs | Answer | Key errors |
|---|---|---|---|---|---|
| `agent_activity.list` | `GET /v1/agent_activity` | `management`, `.RequiresRole(Viewer)`, `.RequiresProject()` | `Orvano-Project`; `agent_token_id`, `via` (`mcp`, `api`), `occurred_from`, `occurred_until`, `limit`, `cursor` | `Page<AgentActivity>` (`AgentActivityPage`; `diff` null below developer) | `400` `pagination.limit_invalid`, `pagination.cursor_invalid`, `403` `auth.role_required`, `auth.forbidden`, `400` `request.validation_failed`, `503` `audit_event.query_timeout` |
| `mcp_setup.get` | `GET /v1/mcp_setup` | `management`, `.RequiresRole(Viewer)` | none | `McpSetup {enabled, oauth_enabled, server_url, url}` | `403` `auth.role_required` |
| `audit_events.list`, `audit_events.get`, `agent_token.list_audit_events` | unchanged | unchanged | unchanged | `AuditEvent` gains `mcp_tool` | unchanged |

Both new operations accept `GET` only, so the idempotency and dry run rules do not apply.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Audit insert | `mcp_tool` | `ITenantContext.McpTool`, from `McpToolCallFeature.Tool` on the in process request (AC-2), only for actor type `agent` |
| `agent_activity.list` | the project | the `Orvano-Project` header (`.RequiresProject()`) |
| `agent_activity.list` | `agent.name` | `core.audit_events.actor_name`, the token's name when the row was written |
| `mcp_setup.get` | `url`, `server_url` | `Api:PublicUrl` origin (the same origin OAuth's issuer uses, spec 0063 AC-1) |
| `mcp_setup.get` | `enabled`, `oauth_enabled` | `Ai:Mcp:Enabled`, `OAuthEndpoints.IsEnabled` |
| Connect card, Setup | the commands' address | `mcp_setup.url` (remote), `mcp_setup.server_url` (Claude Desktop's `--url`) |
| Setup (Claude Desktop) | `--project` | the page's guarded project ID (`useGuardedProjectId()`) |
| Agents list | Source | `oauth_client` (OAuth), the name's ` (orvano mcp)` ending (Local, the suffix spec 0072 always appends), else Console or CLI |
| Activity filters | the token choices | every page of `agent_token.list` with `status=all` |
| Activity range | `occurred_from` | the browser clock when the list starts, minus the range |
| Tag | via MCP or via API | `mcp_tool` set or null |
| Details | Open in Logs | `request_id` of the row |

### Key invariants

- `mcp_tool` is set only from the in process feature, only on agent rows, in the row's own insert; nothing ever updates it.
- No HTTP request from outside sets the mark: `McpToolCallFeature` is a server object, and the middleware reads nothing else.
- `agent_activity.list` reads only rows of the caller's project with actor type `agent`, never `ip`, answers `diff` only to developers and admins, and writes nothing.
- No token value, OAuth handle, code or secret reaches the console beyond what `agent_token.list` already answers; `mcp_setup.get` answers only flags and the public address.
- The console builds every snippet from `mcp_setup` and the project ID, in one file (`snippets.ts`), matching the two docs pages word for word in their commands.

### Security model

`agent_activity.list` is a project read for viewers and up, the role spec 0011 gives reads: a viewer already reads the token list and the approvals with their plans. A diff can hold settings a viewer reads nowhere else, so the diff goes only to developers and admins. It is a `management` operator view, so it has no agent mark and no MCP tool, and it never answers the caller's IP address or another project's rows; the instance audit log stays admin only. `mcp_setup.get` answers the public address the browser already uses and two flags. Issue, revoke and decisions keep their existing roles.

### Configuration required

None. `ORVANO_MCP_ENABLED` and `ORVANO_MCP_OAUTH_ENABLED` already exist; the card and Setup read them through `mcp_setup.get`.

### Critical test scenarios

- Happy path: issue a token, call a changing tool through `/mcp`, read `agent_activity.list` and see the row with `mcp_tool`; the console's Activity page shows the agent's name and **via MCP**. Verifies **AC-1** to **AC-5**, **AC-12**, **AC-13**
- Direct call: the same token on `/v1` writes `mcp_tool` null and shows **via API**. Verifies **AC-3**, **AC-13**
- Forgery: a header or body field named like the mark leaves it null. Verifies **AC-2**, **AC-19**
- Role: a viewer reads the activity; an API key, an agent token and a member of another project are refused. Verifies **AC-5**, **AC-16**
- Card: OAuth on, OAuth off, MCP off. Verifies **AC-11**, **AC-15**
- Old address: the settings Agent tokens link lands on the Agents tab. Verifies **AC-10**

## Build plan

The project's approach is Tracer Bullet: the thinnest thread through every layer first, then thicken.

1. The thread: the column, check and index in the regenerated `InitialCore`; `McpTool` on the tenant context, set by the middleware; the writer; `AuditEvent.mcp_tool`; `agent_activity.list` with no filters; contract export and SDK regeneration; the console's AI pages with the strip, and an Activity table showing names and the tag; one integration test of a tool call's row and one Playwright test of the tag. Satisfies **AC-1** to **AC-5**, **AC-8**, **AC-12**, **AC-13**
2. The server in full: every `agent_activity.list` filter and the paging, `mcp_setup.get`, `cli/commands.yaml` homes and the pinned lists, the full integration suite. Satisfies **AC-5** to **AC-7**, **AC-19**
3. Agents: move the token list, the Source forms, the Activity link, the settings redirect, the Connect your AI card. Satisfies **AC-9** to **AC-11**
4. Activity in full: filters in the address, notices, Load more, empty states, the sheet with the shared diff view and its links; the Audit log page's tag and Via row. Satisfies **AC-12** to **AC-14**
5. Setup: `snippets.ts`, the editor tabs, the OAuth and off states, Copy. Satisfies **AC-15**
6. Roles, accessibility and the Playwright and axe suite in both themes. Satisfies **AC-16** to **AC-18**
7. Docs page and sample, the docs edits, AGENTS.md lines through `/sync`. Satisfies **AC-20**

## Consequences

- The instance audit log can say how an agent made a change, and every later surface (exports, an Overview card, the agent build gate of feature 80) reads one stored column instead of guessing.
- Dev databases are recreated once (the core baseline changes), as every schema change before v1.0 does.
- The agent token list now lives in the AI area; Settings loses one entry. The old address keeps working.
- A change an approval ran shows the approver, not the agent, in the timeline: the timeline lists what agents did themselves, and the Approvals tab lists what people approved for them.
- Two new operations join every pinned list, and the parallel features 70 and 71 may add their own; whichever merges second keeps both.

## Amendments

- 2026-12-14, during the build: `request.validation_failed` answers `400`, not `422` (AC-5 and the API table): it is the platform's one validation code, and `audit_events.list` already answers it with `400`.
- 2026-12-14, during the build: `McpConventionTests` refused any contract path containing `mcp`, which `/v1/mcp_setup` does. It now refuses `/mcp` and paths under it, and checks that `/v1/mcp_setup` is in the contract; the MCP route itself still stays out.
- 2026-12-14, during the build: the top bar's "N pending approvals" badge opens the Approvals tab (`pages.approvals.path`), not the AI item's route, which now opens Agents (AC-8 left the badge unnamed).
- 2026-12-14, during the build: `McpSetup` lives in `Orvano.Wire/Mcp/McpSetup.cs` as the file table says; the shared tag is `ViaTag` in `src/components/audit/via-tag.tsx`; each AI page owns one polite region through `StatusRegion` (`src/components/status-region.tsx`), which `CopyBlock` and the timeline's totals speak through.
- 2026-12-14, during the Beta tests: a token named exactly `orvano mcp` is a local session too (AC-9): that is the name `orvano mcp` gives its token when the editor sends no name (`SessionToken.DefaultName`, spec 0072), so the Source column reads "Local: orvano mcp" for it, not "Console or CLI".
- 2026-12-14, during the Beta tests: the timeline asks for nothing while its time anchor belongs to other filters than the address holds (AC-12), so a filter change sends one request; before, the moment between the change and its address move sent the old filters with the new anchor first.
- 2026-12-14, closing the `orvano init --agent` follow up (features 70 and 71 merged): the Connect your AI card (AC-11) leads, while MCP is on, with "Run this in your app's folder. It links the folder to this project, writes the MCP settings for each editor it finds there and installs the Orvano skills." and `orvano init --agent --url <server_url> --project <prj_ID>` in the `CopyBlock` "Setup command" (`--url` and `--project` pick this server and project, so the command never prompts or links the folder elsewhere); the AC-11 command follows under an `h3` "Or add it to Claude Code by hand", its block now named "Claude Code command". On Setup (AC-15) each editor `init` sets up (Claude Code `claude`, Cursor `cursor`, VS Code `copilot`, Codex `codex`; spec 0079 AC-13) shows first **Set up with `orvano init`**, the same command with `--editor <value>` and the settings file it writes, then "Or set it up by hand:" and the existing blocks. Windsurf, whose settings are user wide, adds **Add the skills** with `orvano skills install --agent windsurf` (spec 0078); Claude Desktop reads no skills folder, so it says it reads the skills through `get_skill` and shows no install. "Before you start" says `orvano init` links the folder. The text stays in `snippets.ts` (`initCommand`, `Editor.init`, `Editor.skills`, `Editor.skillsNote`): `mcp_setup.get` answers only flags and addresses, so the contract does not change. The drift test also finds the card's and a tab's `init` command in `/docs/start/ai-console/`, each `--editor` value and settings file in `/docs/cli/init/` and the Windsurf command in `/docs/start/skills/`.

## Follow-up

- [x] When feature 71 ships `orvano init --agent`, the Connect your AI card and the Setup page show it as the first step (amendment of 2026-12-14, closing the follow up).
- [ ] The Overview page (its own feature) shows `ConnectYourAiCard` as `docs/design/spec.md` places it there.
