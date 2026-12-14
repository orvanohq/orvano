# 0072. Local MCP: rationale

## Context

The design spec promises two ways in for agents: `https://<your-server>/mcp` over Streamable HTTP, and "Local: `orvano mcp` (stdio) using the CLI's stored credentials". Some editors and agent hosts (Claude Desktop, older Cursor and Windsurf setups, many scripts) only start MCP servers as local programs that speak JSON-RPC over standard input and output. Feature 78 gives them the same tools.

Two rules shape the answer. First, `/mcp` takes only agent tokens (spec 0035), and an agent is always capped: its scopes, its issuer's live role, the table rules without `admin`, dry run only, and approvals for every destructive change (spec 0061). The CLI's stored credential is usually a person's CLI login (`orl_`, spec 0031), which management endpoints accept as that person, with no approval step. Sending a model's calls with it would give the agent a person's full power and skip every approval: the identity of a local session is load bearing. Second, every tool runs through the `/v1` pipeline in process, with no second code path (spec 0035), and resources and prompts read the same way (spec 0069). The server's tool runner also does things only it can do: it withholds secrets from agents (spec 0067), marks every call "via MCP" for the audit log, applies `Ai:Mcp:ToolTimeout`, and logs without the agent's values.

Specs 0035 and 0069 expected the CLI to rebuild the tool list from `McpTools` in `Orvano.Wire` and send each call over HTTP. Those were follow up notes, not decisions, and they predate spec 0067's withheld secrets and spec 0069's resource reader, both of which live in the server.

## Options considered

### Option 1: Relay to `/mcp` with a session agent token (chosen)

`orvano mcp` reads each JSON-RPC line, posts it unchanged to `<instance>/mcp` with an agent token, and writes the answer back. With a CLI login it issues an agent token for the session through `agent_token.create`, renews it before it ends, and revokes it at exit; with an agent token it uses that.

**Pros**:
- Exactly the same tools, resources, prompts, instructions, errors and checks as `/mcp`, by construction; nothing to keep in step.
- No second code path at all: the CLI never interprets a tool.
- The agent is an ordinary agent token, so caps, approvals, the console list, revocation and the "via MCP" audit tag all apply with no server change.
- Small: one command and its tests, no new package in the AOT binary, no contract change.

**Cons**:
- Needs `/mcp` turned on and reachable (an instance that turned MCP off gets no local MCP either, which is the right answer).
- Each session writes token events, and a pending approval ends with the session.

### Option 2: Rebuild the MCP server in the CLI from `Orvano.Wire`

The CLI fetches the contract, derives the tools with `McpTools`, serves `tools/list`, and turns each `tools/call` into a `/v1` request with `McpToolRequest`, mapping answers with `McpToolOutcome`; resources and prompts from `McpResources` and `McpPrompts`.

**Pros**:
- Works with `/mcp` turned off.
- Was the plan noted in specs 0035 and 0069.

**Cons**:
- A second code path for every tool: secret withholding, the issuer only test send, timeouts, the resource reads and their scrub, the "via MCP" tag (which a remote HTTP call could only claim with a header anyone can send) would all have to be repeated in the CLI and kept in step forever.
- Bypasses an operator's `Ai:Mcp:Enabled: false`.
- Needs an MCP protocol implementation in the Native AOT binary.
- Still needs an agent identity, so it does not avoid the token question.

### Option 3: Let `/mcp` accept a CLI login

The CLI relays with its own `orl_` login, and `/mcp` treats it as an agent of that person.

**Pros**:
- No token to issue.

**Cons**:
- Breaks "only agent tokens reach `/mcp`" (AGENTS.md, spec 0035); a login has no scopes and no approval step, so the model would act as the person.
- Needs server changes to the gate, the caps and the audit, and makes revoking an agent mean signing the person out.

### Option 4: Relay with an OAuth sign in (spec 0063)

The CLI acts as an OAuth client against the instance's own authorization server, opening the browser for consent at each new session.

**Pros**:
- A person picks scopes in the consent page each time.

**Cons**:
- A browser round trip every time the editor starts the server, which editors start often and without a terminal; spec 0063 also refuses consent from a CLI login.
- The CLI already holds a credential that may issue agent tokens directly (spec 0033 AC-23).

## Rationale

The force that decides it is "no second code path": the server's tool runner, resource reader and prompt runner are where the rules live, and a relay reaches them unchanged, so local MCP can never drift from or be wider than remote MCP. Option 2 trades that for offline serving that has no use, since every tool acts on the server. Identity then has one safe shape: the agent must be an agent token, and the person's login may issue one (that is what `orvano agent-tokens create` does), so the session issues its own. Option 3 would erase the line between a person and their agent that specs 0033 and 0061 draw; Option 4 adds a browser to a flow that already has a credential.

Within Option 1 the smaller calls go as follows. Issue at the first message, not at start, so the token can be named after the editor (`clientInfo`), which feature 79 and the console list want; a start failure that needs no network (no login, no project) still fails before stdin is read. Default scopes are every agent scope except `admin`, so the agent sees every tool `/mcp` offers ("the same tools") while still obeying the table rules; runner up was `OAuthScopes.McpDefault` (`database.read database.write`), which would hide storage, functions, email and logs tools and so fail the scope row's promise; a person narrows with `--scope`. The lifetime is the server's default (8 hours), renewed before it ends without revoking the old one, so approvals asked under it stay decidable until it ends; runner up was one hour, which doubles the events without a real gain, since the token never leaves the process. Revoke at exit so closed sessions do not pile up toward `MaxLivePerProject` and the console shows only live ones; the cost is that a pending approval ends with the session, which matches what a person expects ("the agent that asked is gone"). A revoked session never issues a new token: otherwise revoking in the console would last only until the next message. No retries, because a `tools/call` may have run; the one exception, a `401` `agent_token.expired`, was refused by the gate before anything ran.

## References

**Project sources**:
- Design spec, "AI native layer", MCP server: the local `orvano mcp` line and "both produce an agent token"
- Spec 0031 (CLI core: credentials, exit codes, stdout and stderr), spec 0033 (agent tokens, self revoke), spec 0035 (the `/mcp` gate, stateless Streamable HTTP, no second code path), spec 0061 (approvals and the live cap), spec 0063 (OAuth sign in), spec 0067 (withheld secrets), spec 0069 (resources and prompts)
- `cli/AGENTS.md`: `Orvano.Wire` only, AOT safe, stdio through `CliHost`

**Practices & standards**:
- MCP stdio transport: newline delimited JSON-RPC on stdin and stdout, logs on stderr
- JSON-RPC 2.0 error codes (`-32700`, `-32600`, `-32000` to `-32099` for implementation defined errors)
- Least privilege by default, with the person widening it explicitly (`--scope admin`)
