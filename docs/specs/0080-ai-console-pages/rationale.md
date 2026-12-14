# 0080 rationale: AI console pages

## Context

Feature 79 (scope `docs/scope/ai.md`, M7) is the console area where people see and manage what agents do. The server already has every building block: agent tokens (spec 0033), the MCP server (specs 0035, 0067, 0069), the approval queue (spec 0061), OAuth sign in for agents with the consent page (spec 0063), `orvano mcp` over stdio (spec 0072), the audit log (spec 0014) and the tenant log stream (spec 0065). The console has an Approvals page under `/project/ai/approvals/` and an Agent tokens section in project Settings; the AI sidebar item opens Approvals.

The row's done line asks for four things: a list of connected agents and tokens, an agent activity timeline, an MCP setup guide per editor with a "Connect your AI" card, and every agent action carrying its name and a "via MCP" tag. The last one has no data today: the audit row records the actor (type, ID, name) but not whether an agent's change came through `/mcp` or straight to `/v1`. Spec 0035 planned for this: the in process request carries `McpToolCallFeature`, which request logs record, and its follow up says feature 79 stores it with each audit row.

Two constraints shape the answer. The audit table is append only and only `Orvano.Infrastructure/Audit/` may read it (spec 0014), and `audit_events.list` is admin only and instance wide. And the console is the new Vite shell (spec 0074) with its page list, tab strip, states and time helper.

Mode: FEATURE on the existing stack (web console plus a small server change). The build approach is the project default, Tracer Bullet.

## Options considered

### Option 1: one AI area, a stored mark, two small reads (chosen)

Four tabs under the AI item. The token list moves from Settings into the area. A nullable `mcp_tool` column on the audit row, written from the in process feature. A viewer read of the project's agent rows, and a read of the MCP setup facts.

**Pros**: the tag is a stored fact no client can forge; the timeline is fast (a partial index) and open to the people who issue and review agents; one place for agents; the card and Setup use the server's real address and flags.

**Cons**: a core baseline change (dev databases recreated); two operations join every pinned list.

### Option 2: console only, reuse `audit_events.list`

Filter the instance audit log by project and actor type `agent`, guess "via MCP" from the tenant log stream by request ID.

**Pros**: no server change.

**Cons**: admin only, so developers who issue agents could not see what they did; the tenant log is trimmed sooner than the audit log and is a second read per row, so the tag would vanish or cost a query per entry; a guess is not a record.

### Option 3: record the mark on the event, not the audit row

Add `via` to the outbox event and its body.

**Pros**: webhooks and realtime would see it too.

**Cons**: changes the event contract every consumer and SDK reads, and `AuditCoverage` compares events and rows; nobody asked for it on events. It can follow later from the same tenant context value.

## Rationale

Option 1 is the only one that meets the done line honestly. "Via MCP" must be a record, and the seam for it exists: the feature is a server object set only by the MCP runner, so reading it in stage 2 and writing it in the same insert as the rest of the row keeps the append only rule and cannot be forged by a header. The check constraint ties it to agent rows, so a bug cannot stamp a person's row.

The timeline needs its own read because the instance audit log is rightly admin only: it holds member, invitation and instance changes. A project's agent activity is a project read, and spec 0011 gives reads to viewers; viewers already read the token list and every approval's plan. It is an operator view, so no agent mark (an agent has `agent_token.list_audit_events` for its own rows), and it leaves out the caller's IP address, which only the admin view shows.

The setup read exists because the console cannot know the public address (the Vite dev server and a proxy differ from `Api:PublicUrl`, which OAuth's issuer uses) or whether MCP and OAuth are on; a card that shows a command for a server that is off is worse than none.

## Design answers

Decided without a question (the parent session's brief and the existing specs settle each):

- **Placement**: the AI item opens Agents; four tabs through the shared `SectionNav`, like Email; no secondary panel (there is no list to pick from). Runner up: a panel listing agents, rejected because one agent's page would hold only its activity, which the filter already gives.
- **Move, not copy, the token list**: one place to issue and revoke; the old address redirects. Runner up: a read only copy in AI, rejected as two lists to keep in step.
- **Connected agents are agent tokens**: an OAuth client with no live token is not connected, and `ai.oauth_clients` holds nothing a person acts on; every connected agent, OAuth or local, is a token, already carrying `oauth_client`. So no new client list and no OAuth handle near the console.
- **Local detection by the name suffix**: spec 0072 always appends ` (orvano mcp)`; a person could type that suffix by hand, and then the row says Local, which is a label only.
- **Mark name and value**: the tool name (`delete_bucket`) rather than a boolean, since the sheet can say which tool and the tag needs only "set or not". Resource reads carry a marker too but are reads and write no audit row.
- **Timeline scope**: rows whose actor is an agent. Approved changes run as the person (spec 0061) and stay in Approvals' recent decisions; the timeline's `approval.requested` rows link there.
- **Role**: viewer for both reads (spec 0011: reads viewer).
- **Default range** 7 days, up to 90 (the audit log keeps at least 90 days).
- **The card's command**: the remote OAuth command for Claude Code first, because it needs no CLI install and no token; the local `orvano mcp` command when OAuth is off. `orvano init --agent` (feature 71, running in parallel) joins once it exists.
- **Remote setup only for Claude Code, Cursor and VS Code**: the docs page lists those (VS Code added here); the other three editors are shown with `orvano mcp`, which the local MCP docs cover.

## Cross check

A read only pass on another model (Sonnet) found 25 items; the fixes are in the spec: the real error codes (`request.validation_failed`, `audit_event.query_timeout`, `pagination.limit_invalid`) and the standard page size (up to 200); a CLI login at viewer role may read the activity (the CLI sample needs it), only keys and agent tokens are refused; the diff goes only to developers and admins, since a diff can hold settings a viewer reads nowhere else; `SetMcpTool` checks the value's form at stage 2, so a bad marker can never fail the audit insert and roll a change back; the forgery tests name the real surface (the outer `/mcp` headers) plus an allow list of the feature's makers; the card no longer claims the remote address names the project; the token select is capped at the newest 200; the range is relative and resolved again on Refresh and Back; focus has a place to go when a row is gone; one live region per page; a drift test between the console snippets and the docs; the exact pinned list changes. Not adopted: marking an OAuth client's self given name as unverified in the list, since spec 0063 AC-23 already settled that column (the consent page is where the warning matters), and nullable setup addresses, since `Api:PublicUrl` is required at startup.

## References

- Spec 0014 audit log, spec 0033 agent tokens, spec 0035 MCP server v0 (the `via MCP` seam and its follow up), spec 0061 approvals, spec 0063 OAuth for agents (AC-23 Source column), spec 0072 local MCP (the session token name and its follow up), spec 0074 console on Vite.
- `docs/design/spec.md`, the console area table (AI and Overview rows).
