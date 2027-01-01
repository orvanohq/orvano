# 0072. Local MCP: `orvano mcp` relays stdio to `/mcp` as a session agent token issued from the CLI login

**Date**: 2026-12-14
**Status**: Accepted

## Summary

Some editors run MCP servers as local programs that talk over standard input and output (stdio) instead of over HTTP. This spec adds `orvano mcp`, a CLI command an editor starts as such a program. It does not rebuild the MCP server in the CLI: it relays each message, unchanged, to the instance's own `/mcp` endpoint, so the agent sees exactly the tools, resources, prompts and checks a remote client sees, with no second code path. Because `/mcp` takes only agent tokens, the command uses your stored CLI login to issue a fresh agent token for the session (named after your editor, kept only in memory, renewed before it ends and revoked when the editor stops the program); a stored agent token is used as it is. Building it means one new CLI command, a stdin seam in `CliHost`, tests against a real server with a real MCP client over stdio, and a docs page with per editor setup.

## Requirements

**User stories**:
- As a developer signed in with `orvano login`, I want to add `orvano mcp` to my editor's MCP settings with no token to paste, so that my coding agent reaches my linked project right away.
- As a developer, I want the local server to offer exactly what `/mcp` offers (tools, resources, prompts, instructions) under exactly the same checks, so that local and remote agents behave the same and nothing is wider locally.
- As an admin, I want every local session to be an ordinary agent token, named after its editor, listed and revocable in the console, capped by its issuer's live role and audited "via MCP", so that I can see and stop what a local agent does.
- As a developer, I want no token or secret on standard output, in the editor's MCP log, in a docs command line or in an answer to the agent, so that nothing secret lands in a model's context or a screen share.
- As a CI job or a person holding an agent token (`ora_`), I want `orvano mcp` to use that token as it is, so that I control the scopes myself.

**Acceptance criteria** (the contract, each one checkable on its own):

*Start*

- **AC-1**: `orvano mcp [--scope <scope>]... [--name <name>] [--expires-in <30m|8h|7d>] [--dry-run-only]` with the global options (`--url`, `--project`, `--dry-run`, `--json`, `--no-input`) checks its flags before any call: every `--scope` is in `AgentScopes.All` (else `cli.usage`, exit `2`, the detail naming each unknown value); `--expires-in` passes `AgentTokenCommands.ParseLifetime` (else `cli.usage`); `--name` is 1 to 63 characters after trimming with no control characters (else `cli.usage`). Then it resolves the instance, the credential and the project by spec 0031's rules (`ResolveInstance`, which already refuses plain `http` off loopback, `ResolveCredential`, `ResolveProjectAsync`). Any failure here prints its error on stderr through `Output.Error` (one JSON object with `--json`) and exits with its spec 0031 code (`cli.no_instance` 2, `cli.not_signed_in` 3, `cli.token_unsupported` 2, `cli.not_linked` 2, `cli.project_mismatch` 2, `cli.project_not_found` 5, a `401` from `GET /v1/agent_token` 3). Before it exits, unless `--dry-run` is set or stdin is a terminal, it waits up to 10 seconds for the first line on stdin and, when that line is a request (AC-11), answers it with the JSON-RPC error of the same failure (*Errors*), so the editor shows why the server did not start; nothing else reaches stdout.
- **AC-2**: With an agent token credential (`ora_`, from `ORVANO_TOKEN` or saved), `--scope`, `--name`, `--expires-in` and `--dry-run-only` are refused with `cli.usage` (exit `2`), detail "These flags set up the agent token orvano mcp issues from a CLI login. You are signed in with an agent token, which orvano mcp uses as it is.", hint "Drop the flags, or sign in with orvano login.". The token's own project comes from `GET /v1/agent_token` as every CLI command does (AC-1's `ResolveProjectAsync`), and that read happens at start.
- **AC-3**: When stdin is a terminal (`CliHost.InputIsTerminal`), the command writes the line "orvano mcp talks MCP on standard input and output. Add it to your editor's MCP settings: https://orvano.dev/docs/start/local-mcp/" to stderr and serves anyway. It never prompts and never opens a browser, whatever the input. `--dry-run-only` (the issued token may only preview changes) and the global `--dry-run` (check the setup, serve nothing, AC-17) are described apart in the help text and the docs.

*Identity*

- **AC-4**: With a CLI login (`orl_`), the command issues one agent token through `agent_token.create` (`POST /v1/agent_tokens`, `Orvano-Project` the resolved project, a fresh `Idempotency-Key`, the CLI's usual retries) when it is about to send the first line it relays (AC-11), so a dropped, refused or cancel line never issues one. The request carries: `name` (*Session token name*), `scopes` (the `--scope` values, else every value of `AgentScopes.All` except `admin`, in that order), `expires_in_seconds` (from `--expires-in`, else left out so the server's `Ai:AgentTokens:DefaultLifetime`, 8 hours, applies) and `dry_run_only` (the flag). Issuing and renewing are single flight: one runs at a time, and every message that needs a token waits for it.
- **AC-5**: The issued token's value lives only in the process's memory: it is never written to stdout, stderr, a file (`credentials.json` included), an environment variable, a process argument or an exception message, and a top level catch turns any unexpected exception into one stderr line with its type name only. After a successful issue the command writes one stderr line: "Serving MCP for <project name, else ID> on <instance URL> as agent token <agt_ id> (<n> scopes<, dry run only>), until <expires_at as yyyy-MM-dd HH:mm> UTC." With an `ora_` credential it writes, at start, "Serving MCP for <project> on <instance URL> with your agent token <agt_ id>." Every value from the server in a stderr line has its control and format characters removed. Stderr lines are written with `CliHost.Error` directly, so `--json` does not hide them; `--json` changes only the start errors (AC-1) and the dry run (AC-17).
- **AC-6**: A refused or failed issue (an error answer, or no answer) answers the message that caused it, when that message is a request, with the JSON-RPC error of that failure (*Errors*; for example `403` `auth.role_required` for a viewer, `409` `agent_token.limit_reached` with the server's hint, `401` `auth.cli_token_invalid` for an ended CLI login, `cli.network`), writes one stderr line with the code and the hint, and relays nothing. The next message to relay tries the issue again. A notification that meets a failed issue is dropped. The CLI never revokes or cleans up other tokens to make room.
- **AC-7**: Renewal is lazy: before relaying a message with an issued token, if that token's `expires_at` is less than the smaller of 5 minutes and half its lifetime (`expires_at` minus `created_at`, both from the server) away by the CLI's clock, the command issues a new token exactly as AC-4 (same name, scopes, lifetime and dry run flag; a second `initialize` never renames it) and uses it for that message and every later one. An idle session issues nothing until its next message. The token it replaces is not revoked then: it ends at its own expiry, so approvals it asked for stay decidable until then. A stderr line names the new `agt_` ID. Clock skew between the CLI and the server is covered by AC-8.
- **AC-8**: When `/mcp` answers `401` `agent_token.expired` for an issued token, the command renews (single flight, AC-4: when the token that failed is still the current one it issues a new one, otherwise it takes the current one) and sends the same message once more; a second `401` is answered as AC-12. The message never ran the first time: the gate refused it before the MCP handler.
- **AC-9**: When `/mcp` answers `401` `agent_token.revoked` or `agent_token.issuer_inactive` (for an issued token or an `ora_` credential), or `401` `agent_token.expired` for an `ora_` credential, the session ends: that request is answered as AC-12, a stderr line says "This session's agent token was <revoked|ended>. Restart orvano mcp in your editor to start a new session.", the command stops reading, answers nothing more, and shuts down as AC-10 does with exit code `3` (no new token is ever issued, so revoking a session in the console stops it for good). Any other `401` (such as `mcp.agent_token_required`) is answered as AC-12 and the session goes on.
- **AC-10**: Shutdown. At the end of stdin, or when writing to stdout fails (a closed pipe), the command stops reading, waits up to 5 seconds for answers already in flight (writing those that arrive while stdout is open), then revokes, all at once, every token it issued that has not ended, each with its own self revoke (`DELETE /v1/agent_token`, `agent_token.revoke_current`, sent with that token, so it works even when the CLI login has ended), all within one 5 second budget. On an interrupt (`SIGINT`, or `SIGTERM` where the platform sends it, both through System.CommandLine's termination handling, whose grace is 2 seconds) it cancels the requests in flight and gives the revokes a 1.5 second budget. The revokes run in a `finally` with their own token, so no path skips them. _Amended 2027-01-01: the request for a token belongs to the session, so neither a canceled message nor the shutdown cancels it; the shutdown waits for one in flight within the same revoke budget and revokes what it answers, and when no answer comes in time a stderr line names `orvano agent-tokens list`._ A failed or late revoke writes a stderr line and the command still exits. It never revokes an `ora_` credential it was given. Exit code: `0` at the end of input or a closed stdout, `3` after AC-9, `130` on an interrupt. Revoking voids that token's pending approvals (spec 0061, AC-10 and AC-15), as the docs page says. On Windows an editor stops the server by closing stdin, which takes the first path; a forced kill leaves the token live until it ends.

*Relay*

- **AC-11**: Stdin is read as bytes (through a new `CliHost.OpenStandardInput` seam), on a background task the shutdown never waits for, one JSON-RPC message per line ending in `\n` (a `\r` before it and a UTF-8 byte order mark before the first line are dropped; empty lines are skipped). Per line, in order: longer than 16 MiB (the highest `Ai:Mcp:MaxRequestBytes`; the server's own lower limit then answers `request.too_large`): read to its end, dropped, answered `-32600` "Invalid request: a message may be at most 16 MiB." with `id` `null`. Not JSON (`JsonDocument` parse): `-32700` "Parse error", `id` `null`. Valid JSON but not an object (an array, a batch, a string, a number, `null`): `-32600` "Invalid request: send one JSON-RPC message object per line." with `id` `null` (MCP no longer has batches). An object with `result` or `error` and no `method` (a response): dropped, since the stateless server never asks the client anything and opens no `GET` stream. `notifications/cancelled`: handled by AC-14, never sent. An object with `method` and no `id` member: a notification. An object with `method` and an `id` that is a string or a number: a request, its `id` kept as its raw JSON text (so the string `"1"` and the number `1` are different ids, and large numbers keep every digit). An `id` of another kind (`null`, an object), or no `method`: `-32600` "Invalid request." with that `id` when it is a string or number, else `null`. A request whose `id` is already in flight: `-32600` "Invalid request: this id is already in flight." with that `id`. Every other line is sent as is (the exact bytes, without the line ending) as one `POST` to `<instance URL>/mcp` with `Authorization: Bearer <agent token>`, `Content-Type: application/json`, `Accept: application/json, text/event-stream`, `User-Agent` (`CliHost.UserAgent`), and `MCP-Protocol-Version: <version>` once a relayed `initialize` answer (JSON or event stream) carried `result.protocolVersion` (the last one seen; a failed `initialize` keeps the old value). A client of the stateless protocol (`2026-07-28` on) sends no `initialize` and carries its version in each message's `params._meta`, which the server reads from the body; the relay adds no header for it, since that protocol's HTTP binding would then also ask for headers that mirror the body (`Mcp-Method`), which a byte for byte relay does not write. It sends no `Origin`, no `Mcp-Session-Id`, no `Orvano-Project` and no `Idempotency-Key`, follows no redirect (the CLI's handler never does) and ignores an `Mcp-Session-Id` the server might answer. A client `ping` is relayed like any request.
- **AC-12**: Answers from `/mcp` reach stdout as follows. `202`, or `200` with an empty body: nothing. `200` `application/json`: the body (a leading byte order mark dropped) parsed and written as one line through `JsonElement.WriteTo` without indentation, so no newline inside it can split the line. `200` `text/event-stream`: each event's `data` (its `data:` lines joined with `\n`, the last event taken even when the stream ends without a blank line; `\r\n`, `\n` and `\r` all end a line) parsed and written as one line, in order, whatever it is (the response, or a progress or log notification before it); events with no `data`, comments and other fields are skipped, and an event whose data is not JSON is skipped with a stderr line. A request whose answer held no response for its `id` gets `-32000` with `data.code` `cli.unexpected`. Any other status for a request: one JSON-RPC error with the request's `id` (*Errors*), built from the problem body (`ApiClient`'s problem reading, `Retry-After` in seconds only); for a notification, nothing on stdout and one stderr line with the status and code. All stdout writes go through one bounded queue with one writer task, each line written whole and flushed, so no two lines interleave and a slow stdout never stops the reader; an `IOException` from stdout starts AC-10's shutdown.
- **AC-13**: A message is sent once and never retried, apart from AC-8. A network failure answers `-32000` with `data.code` `cli.network`; no answer within 11 minutes (the longest `Ai:Mcp:ToolTimeout` plus one) answers `data.code` `cli.timeout`; for a `tools/call` either message adds "The call may or may not have run: check before you call it again.". The relay sends through `ApiClient` with `Retry` and `Idempotent` off and its own timeout (`HttpClient.Timeout` is infinite there).
- **AC-14**: Up to 16 relayed requests are in flight at once; past that, a request waits for a slot, while the reader keeps reading (so a cancel always gets through), and the reader pauses only while the bytes of waiting lines pass 64 MiB. Answers are written in the order they arrive. A `notifications/cancelled` whose `params.requestId` (string or number, compared by raw JSON text) matches a request in flight or waiting cancels it: its `POST` is aborted or never sent, and no answer is ever written for it, as MCP allows. One that matches nothing (unknown or already answered) is ignored. The stateless server never sees a cancel, so a `tools/call` it already started may finish there; the docs page says so.

*The same surface*

- **AC-15**: Over stdio, an MCP client sees what `/mcp` serves for the same token: the `initialize` answer (server info, capabilities, instructions), `tools/list`, `resources/list`, `resources/templates/list` and `prompts/list` are equal, value for value, to the same requests made over HTTP with a hand issued token of the same scopes; a `tools/call`, `resources/read` and `prompts/get` run through `/mcp`, so the scopes, the issuer's live role, dry run only, the table rules, approvals (an agent's `delete_bucket` answers `pending_approval`), withheld secrets and the "via MCP" audit tag all apply exactly as for a remote client. With `Ai:Mcp:Enabled` set to `false` every request answers `-32000` with `data.code` `route.not_found` (the instance turned MCP off, and the CLI does not get round it).

*Output and dry run*

- **AC-16**: Stdout carries only JSON-RPC lines from AC-1 and AC-11 to AC-14: no notice, banner or log line ever reaches it (the expiry notice of `ResolveCredential` goes to stderr through `Output.Notice`). Stderr lines name codes, `agt_` IDs, the project, the instance, methods and statuses, never a message's content (no arguments, results, URIs or prompt text) and never a token.
- **AC-17**: `orvano mcp --dry-run` reads nothing from stdin and serves nothing. With a CLI login it sends `agent_token.create` as a dry run (`Orvano-Dry-Run: true`, the name from `--name`, else `orvano mcp`, since no client has introduced itself) and prints on stdout "Dry run: orvano mcp would serve <project> on <instance URL> as a new agent token with <scopes>, until <time> UTC. Nothing was issued."; with an `ora_` credential, "Dry run: orvano mcp would serve <project> on <instance URL> with your agent token <agt_ id>, until <time> UTC." With `--json` it prints one JSON document instead: `{ "dry_run": true, "instance": <url>, "project": { "id", "name" }, "agent_token": { "id" (null for one not issued), "name", "scopes", "dry_run_only", "expires_at" }, "issued": false }`. Errors follow AC-1 and AC-6 as a CLI error with its exit code, since there is no request to answer.

*Docs*

- **AC-18**: The docs site gains `/docs/start/local-mcp/` (sidebar after "MCP resources and prompts"): what `orvano mcp` does and when to use it rather than `/mcp` over HTTP; setup for Claude Code (`claude mcp add orvano -- orvano mcp`), Cursor (`.cursor/mcp.json`), VS Code (`.vscode/mcp.json` with `"type": "stdio"`), Windsurf, Codex (`~/.codex/config.toml`) and Claude Desktop (with `--url` and `--project`, and the full path to `orvano` on Windows, since it does not start in your project's folder), each the minimum of command and arguments, checked against the editor's docs when written; the flags, with `--dry-run-only` and `--dry-run` told apart; how the session token works (named after the editor, 17 scopes without `admin` unless `--scope` says otherwise, renewed, revoked at exit, so a pending approval ends when the editor stops the server; revoking it in the console ends the session; each editor window counts toward the project's live token limit); that a cancel does not stop a tool the server already started; checking the setup with `orvano mcp --dry-run`; where the editor shows stderr; and that an editor running as another user or in a sandbox does not see your CLI login. No page shows a token value or a command line with one. One compiled sample, `website/samples/typescript/local-mcp.ts`, starts `orvano mcp` with the TypeScript MCP SDK's `StdioClientTransport` and lists the tools. `/docs/cli/reference/` lists `orvano mcp`; `/docs/start/mcp/` points to the new page; `/docs/start/known-gaps/` drops the local MCP server from its list.

## Decision

**Chosen option**: Option 1: a stdio relay to the instance's `/mcp`, with a session agent token issued from the CLI login.

`orvano mcp` sends every stdio message unchanged to `/mcp` and writes back what `/mcp` answers; the agent's identity is always an agent token, issued per session from the stored CLI login (or the stored agent token itself), never the login.

**Implementation skills**: `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`)

## Rationale

See [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0035, follow up "Feature 78 (local MCP) builds `orvano mcp` on `McpTools`, `McpToolRequest` and `McpToolOutcome`" | The CLI rebuilds the tools from `Orvano.Wire` and sends each request over HTTP with the stored credential | Done by spec 0072 another way: the CLI relays to `/mcp`, where the server derives the tools with `McpTools`; tick it with that note |
| Spec 0069, follow up "Feature 78 (local MCP): serve the same resources and prompts from `McpResources` and `McpPrompts`" | The CLI serves resources and prompts from `Orvano.Wire` | Done by spec 0072 through the relay; tick it with that note |
| `cli/AGENTS.md`, Key files | No `Mcp/` command folder | Adds `Commands/Mcp/` (`McpCommand`, `McpRelay`, `SessionToken`, `SseReader`) and `CliHost.OpenStandardInput`. For `/sync` |
| `docs/scope/ai.md` row 78 | Build box only | Design box ticked and linked to this spec, milestones, verify and test boxes |

### Projects and files this feature creates or changes

| Path | Change |
|---|---|
| `cli/Orvano.Cli/Commands/Mcp/McpCommand.cs` | The command, its flags (AC-1, AC-2), the start and dry run (AC-17), the terminal notice (AC-3) |
| `cli/Orvano.Cli/Commands/Mcp/SessionToken.cs` | Issue, renew and revoke, single flight (AC-4 to AC-10); the *Session token name* rule; holds the token only in memory |
| `cli/Orvano.Cli/Commands/Mcp/McpRelay.cs` | The read loop, the line rules, sending, the in flight table and cancel, the stdout writer queue, the error lines, shutdown (AC-9 to AC-14, AC-16) |
| `cli/Orvano.Cli/Commands/Mcp/SseReader.cs` | Reads `text/event-stream` events from a response stream (AC-12) |
| `cli/Orvano.Cli/Core/CliHost.cs` | `OpenStandardInput` (`Func<Stream>`, default `Console.OpenStandardInput`) |
| `cli/Orvano.Cli/Core/CliJsonContext.cs` | `McpDryRunResult` and the JSON-RPC error shape for the source generator |
| `cli/Orvano.Cli/Cli.cs` | Adds `McpCommand.Create(host)` |
| `cli/Orvano.Cli.Tests/` | `McpCommandTests` (unit, over `FakeApi`, made safe for concurrent requests, and a piped stdin), `Integration/LocalMcpIntegrationTests` (the built CLI under the C# MCP SDK's stdio client, against `tools/Orvano.SdkTestServer`; its own CI step before the CLI integration step, since that one signs out); the pinned command lists |
| `.github/workflows/ci.yml` | The `sdk-integration` job runs `LocalMcpIntegrationTests` before `CliIntegrationTests` |
| `website/src/content/docs/docs/start/local-mcp.mdx`, `website/samples/typescript/local-mcp.ts`, `website/astro.config.mjs`, `website/tests/docs.spec.ts`, `website/src/content/docs/docs/cli/reference.mdx`, `.../start/mcp.mdx`, `.../start/known-gaps.mdx` | AC-18 |

No server, contract, SDK or Dockerfile change: no operation is added, so `contract export --check` and the SdkGen `--check` stay clean, and the server's pinned lists are untouched.

### Session token name

`--name` when given (a person chose it). Otherwise, from the first relayed message: an `initialize`'s `params.clientInfo`, or, for the stateless protocol (`2026-07-28` on, whose clients send `server/discover` and no `initialize`), any request's `params._meta["io.modelcontextprotocol/clientInfo"]`; its `title`, else its `name`, when a string: control (`Cc`) and format (`Cf`, which holds the bidirectional and zero width marks) characters removed, runs of white space made one space, trimmed, cut to 50 characters (by text elements, so no character is split), then `" (orvano mcp)"` appended (at most 63 characters, the `DisplayName` rule). When that leaves nothing, or the first relayed message carries no client info, the name is `orvano mcp`. The name is set once per process; a renewal reuses it. It is only a label: it grants nothing.

### Errors

| Code | Where | JSON-RPC `code` | Message | Hint |
|---|---|---|---|---|
| (parse) | AC-11 | `-32700` | Parse error | none |
| (too long) | AC-11 | `-32600` | Invalid request: a message may be at most 16 MiB. | none |
| server problem codes (`agent_token.*`, `auth.*`, `mcp.*`, `request.too_large`, `route.not_found`, …) | AC-6, AC-8, AC-9, AC-12 | `-32000` | `<title>: <detail>` | the problem's `hint` |
| `cli.network`, `cli.timeout`, `cli.unexpected` | AC-12, AC-13 | `-32000` | as `CliErrors` words them | as `CliErrors` words them |
| any `CliException` from start (AC-1) | AC-1 | `-32000` | as `Output.Error` words it | its hint |

Every `-32000` error has `message` `"<title>: <detail> <hint>"` for a server problem (its title, detail and hint) or `"<detail> <hint>"` for a CLI error, and `data` `{ "code", "hint", "request_id", "status", "retry_after_seconds" }`, each key present only when known. The error's `id` is the request's raw `id`. No new CLI error code is added.

### API surface

No new endpoint. The command uses: `agent_token.create` (`POST /v1/agent_tokens`, CLI login, developer role), `agent_token.get_current` (`GET /v1/agent_token`, an `ora_` credential at start), `agent_token.revoke_current` (`DELETE /v1/agent_token`, with each issued token at exit) and `POST /mcp` (with the agent token).

| Command | Inputs | Output | Exit |
|---|---|---|---|
| `orvano mcp` | stdin JSON-RPC lines; flags AC-1 | stdout JSON-RPC lines; stderr status lines | `0` end of input, `130` interrupt, spec 0031 codes on a start failure |
| `orvano mcp --dry-run` | flags AC-1 | the AC-17 line or JSON | `0`, or the issue's error code |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| start | instance URL, credential, project | `ResolveInstance`, `ResolveCredential`, `ResolveProjectAsync` (spec 0031, spec 0033 AC-23) |
| issue | name | *Session token name*: `--name`, the first relayed message's client info (`initialize` `clientInfo` or `_meta`), else `orvano mcp` |
| issue | scopes | `--scope` values, else `AgentScopes.All` without `admin` |
| issue | lifetime | `--expires-in` through `ParseLifetime`, else the server's `Ai:AgentTokens:DefaultLifetime` |
| issue | dry run only | `--dry-run-only` |
| issue | token value, `agt_` ID, `expires_at` | the issue answer (`NewAgentTokenBody`) |
| renew | when | the held `expires_at` and lifetime (`expires_at` minus the issue's `created_at`) against `CliHost.Time` |
| relay | `MCP-Protocol-Version` | the last relayed `initialize` answer's `result.protocolVersion`; none for the stateless protocol, whose version rides in the body's `_meta` |
| relay | answer lines | `/mcp`'s JSON body or event stream data |
| relay | error `data` | the problem body's `code`, `hint`, `request_id`; the status; `Retry-After` |
| stderr line | project name | the project reference (`ProjectRef.Name`, else its ID) |
| dry run | `expires_at`, scopes | the dry run envelope of `agent_token.create` |

### Key invariants

- `/mcp` is the only place a tool, resource or prompt runs; the CLI never parses tool arguments, never builds a `/v1` request for a tool and never changes a message's bytes.
- A CLI login (`orl_`) is never sent to `/mcp`. Every relayed message carries an agent token.
- No token value reaches stdout, stderr, disk, the environment or a process argument.
- Stdout holds only whole JSON-RPC lines.
- A revoked or issuer inactive session never issues a new token: the process ends.
- Issuing and renewing are single flight; the reader never waits on stdout or on an issue, only on the 64 MiB of waiting lines.

### Security model

The agent acts only as an agent token: its scopes, its issuer's live role (a viewer cannot issue one, so a viewer cannot run `orvano mcp` with a login), dry run only, the table rules without `admin`, approvals for destructive plans and deletes, and the audit log under the token's name. The default scopes leave out `admin`, so a local agent obeys the table rules unless the person asks for `--scope admin` themselves. The session token lives only in this process; the CLI login it came from is already on disk with owner only permissions (spec 0031), so the session token adds no secret at rest. A message's content comes from the editor and the model; the CLI treats it as opaque bytes and writes none of it to stderr. Revoking a session in the console ends the process (AC-9). The token name comes from an unauthenticated client, so control and format characters are removed and `(orvano mcp)` is always appended to it: it is a label that cannot pass for a token a person named in the console. Signing out (`orvano logout`) stops new sessions and renewals; a running session keeps its current token until that token ends or the editor stops it, as any issued agent token does.

### Configuration required

None. The 16 MiB line limit, 64 MiB of waiting lines, 16 requests in flight, 11 minute answer limit, the 5 second and 1.5 second shutdown budgets and the 10 second wait for a first line after a start failure are constants in `McpRelay` and `McpCommand`. Waits go through `CliHost.Delay` and times through `CliHost.Time` where a test needs them fast.

### Observability

No server change: `/mcp` already counts and logs every relayed call (its logs and metrics carry the `orvano-cli` `User-Agent`), and every issue and revoke writes `agent_token.created` and `agent_token.revoked` with their audit rows. The CLI's stderr lines (AC-5, AC-6, AC-7, AC-9, AC-10, AC-12) are its only diagnostics.

### Critical test scenarios

- Real thread: the built CLI started by the C# MCP SDK's `StdioClientTransport` against the SDK test server with a stored CLI login: `initialize`, `tools/list` equal to HTTP with a hand issued token of the same scopes, a `tools/call` (`get_project_overview`), a resource read and a prompt get; the console list shows the session token named after the client; closing the client revokes it. Verifies **AC-4**, **AC-5**, **AC-10**, **AC-11**, **AC-12**, **AC-15**
- Approvals and caps: `delete_bucket` over stdio answers `pending_approval`; a viewer's login cannot issue (`-32000` `auth.role_required`). Verifies **AC-6**, **AC-15**
- Revocation: revoking the session token in the middle answers `agent_token.revoked` to that request, issues nothing more and exits `3`. Verifies **AC-9**, **AC-10**
- Expiry: a token ending soon is renewed before the next message; a `401` `agent_token.expired` renews and resends once. Verifies **AC-7**, **AC-8**
- Bytes: a non JSON line, a batch, a line over 16 MiB, a byte order mark, string and number ids (and `"1"` beside `1`), a duplicate id in flight, a JSON-RPC response from the client, `notifications/cancelled` for a slow request and for a waiting one, 20 concurrent requests, an event stream answer with a notification then the response, an event stream with no response. Verifies **AC-11**, **AC-12**, **AC-14**
- Secrets: a scan of stdout and stderr over every scenario finds no `ora_` or `orl_` value; stdout parses line by line as JSON-RPC. Verifies **AC-5**, **AC-16**
- Start and flags: no login (stderr error, exit `3`, and the first `initialize` answered with `cli.not_signed_in`), unknown scope, `ora_` with `--scope`, `--dry-run` with both credentials, a terminal stdin, `--json` keeping the stderr lines. Verifies **AC-1**, **AC-2**, **AC-3**, **AC-5**, **AC-17**
- Shutdown: end of input revokes every issued token at once within the budget; a renewal leaves the old token live until exit; an interrupt revokes within 1.5 seconds; a closed stdout shuts down. Verifies **AC-7**, **AC-10**
- MCP off: `Ai:Mcp:Enabled=false` answers `route.not_found`. Verifies **AC-15**

## Build plan

Tracer bullet: the thread through every layer first, then thicken.

1. The thread: `CliHost.OpenStandardInput`, `McpCommand` with a CLI login, `SessionToken` issue at the first message and revoke at the end of input, `McpRelay` for JSON answers with one writer, and an integration test with the C# MCP SDK client over stdio against the SDK test server (`initialize`, `tools/list`, one `tools/call`). Satisfies **AC-1**, **AC-4**, **AC-5**, **AC-10**, **AC-11**, **AC-12**, **AC-15**
2. The relay in full: the line rules and ids, event streams (`SseReader`), problem to JSON-RPC errors, the writer queue, 16 in flight with the reader free, cancel, network and timeout errors, the stdout purity and secret scans. Satisfies **AC-11**, **AC-12**, **AC-13**, **AC-14**, **AC-16**
3. Identity in full: the name rule, the failed issue answer, single flight renewal by time and by `401` expired, the ended session, the `ora_` path and its flag refusals, the start failure answer, `--dry-run`, the terminal notice, interrupts and the shutdown budgets. Satisfies **AC-1**, **AC-2**, **AC-3**, **AC-6**, **AC-7**, **AC-8**, **AC-9**, **AC-10**, **AC-17**
4. The same surface proof: equality with HTTP for every list, a resource read, a prompt, an approval, a viewer, MCP turned off. Satisfies **AC-15**
5. Docs: the page, the sample, the CLI reference, the MCP page pointer, known gaps, the sidebar test; the amendments to specs 0035 and 0069. Satisfies **AC-18**

## Consequences

**Positive**:
- One MCP server: everything spec 0035, 0067, 0069 and later features add to `/mcp` reaches local editors with no CLI change.
- No token to paste: a signed in developer adds one line to their editor.
- Local agents are ordinary agent tokens: listed, capped, approved, audited and revocable, exactly like remote ones.

**Negative / tradeoffs**:
- Needs the instance reachable and `/mcp` turned on; there is no offline mode (there is nothing useful to do offline: every tool acts on the server).
- Each editor session writes an `agent_token.created` and an `agent_token.revoked` event and audit row, plus one more of each per renewal.
- A pending approval ends when the editor stops the server (its token is revoked).
- A session whose token a person revokes ends its process; the editor shows the server as stopped and restarting it issues a new token.
- A hard killed process (`SIGKILL`) leaves its token live until it ends (8 hours by default), counted against `Ai:AgentTokens:MaxLivePerProject`.

**Neutral**:
- Specs 0035 and 0069 planned to rebuild the tools in the CLI; their follow ups close with this different route.

## Follow-up

- [ ] Feature 79 (AI console pages): show a session token's editor and "local" in the agents list (the name already says `(orvano mcp)`).
- [x] `orvano init --agent` (design spec, feature 70's skills pack): may write the editor's MCP settings for `orvano mcp` instead of a pasted token. Done in [spec 0079](../0079-project-init-templates/index.md) (AC-14), for five editors.
