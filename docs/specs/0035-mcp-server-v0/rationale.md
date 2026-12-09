# 0035. MCP server v0: rationale

Decision record for [index.md](index.md). `/develop` reads the index; this file holds the why.

## Context

Orvano's promise is that a coding agent, connected to a self hosted Orvano, builds an app without a person clicking through the console. Until now an agent can only reach Orvano through raw HTTP with an agent token (spec 0033). Coding agents (Claude Code, Cursor, Codex and others) speak MCP (Model Context Protocol, a JSON-RPC protocol through which an editor's agent discovers and calls tools on a server). Without an MCP endpoint the agent has to read the docs, guess paths and headers, and hand write every request, which is exactly where agents make mistakes.

The design spec fixes the shape: an MCP server inside the `orvano` process at `/mcp`, stateless Streamable HTTP (each HTTP POST carries one JSON-RPC message and nothing is kept between requests), built on the official C# SDK, with curated task level tools generated from operations tagged `x-mcp` in the contract, and the same permission checks as every other caller. Feature 39 is the first slice: the discover and database tools. Four later features grow it: the full tool set (76), resources and prompts (77), local MCP over stdio in the CLI (78) and the approval queue (75). The private alpha gate (41) needs "an agent adds a column through MCP".

The forces:

- **One set of rules.** Agent tokens already carry scopes, an issuer cap, a dry run only flag and a project binding, all enforced in the `/v1` pipeline's `Identify` and `Authorize` stages, with rate limits, idempotency, dry run, events and audit rows around every handler. Anything an MCP tool does must pass through exactly those rules, or the MCP path becomes the side door the design spec forbids.
- **Contract first.** Tools must come from the contract, so a new endpoint reaches the SDKs, the CLI, the docs and MCP the same way. Hand written tool definitions would drift from the API within weeks.
- **Models are the reader.** Tool names, descriptions and input shapes are read by a language model. Flat, explicit inputs and errors that say what to do next matter more than for a human SDK user.
- **Safety before the approval queue.** Destructive changes and rule changes by a guest level agent are already refused for agents (spec 0033, AC-15). The MCP layer must surface that refusal in a way the model can act on, and stay ready for feature 75 to turn it into a `pending_approval` result.
- **The same tools locally.** Feature 78 runs the same tools over stdio from the Native AOT CLI, which references only `Orvano.Wire`. Whatever turns the contract into tools must be usable there too.
- **Parallel work.** Feature 37 (typed models, spec 0036) builds the row type generator at the same time. `generate_types` must reuse it, not grow a second generator.

## Options considered

### Option 1: Tools dispatch in process through the real `/v1` pipeline, shapes derived from the contract (chosen)

Each tool is the contract operation that carries its `x-mcp` mark. At runtime the Ai module reads the served contract document and builds each tool's name, description, annotations and input schema with one pure function in `Orvano.Wire`. A tool call becomes an in process `/v1` request: a fresh `HttpContext` with the caller's `Authorization` header, run through a second instance of the same middleware pipeline (`UseOrvanoApi`'s stages plus the endpoint), and its HTTP answer becomes the tool result.

**Pros**:
- Every rule applies with zero duplication: identify, rate limit, scopes, issuer cap, dry run only, the agent apply refusals, idempotency, dry run, events and audit rows. A future change to any stage reaches MCP for free.
- A new tool is one mark on an existing endpoint; no tool code is written per tool.
- The derivation lives in `Orvano.Wire`, so feature 78 builds the identical tool list in the CLI and sends the same requests over HTTP.
- Errors keep their stable `code` and `hint`, which the model can act on.

**Cons**:
- A second pipeline instance and a hand built `HttpContext` are unusual. The request must run on a clean execution context so the outer request's `IHttpContextAccessor` is not cleared, which is subtle and needs its own tests.
- Each MCP POST also runs one in process `GET /v1/agent_token` to authenticate, so a tool call costs two counted requests and two token lookups.
- Tool inputs are limited to what the contract expresses; a tool that needs two operations (plan then apply) cannot be one tool.

### Option 2: Tools call application services directly

Each tool is a C# method in the Ai module that calls the Database module's services through `Orvano.Contracts` interfaces, with its own authorization check against the agent's scopes and role.

**Pros**:
- No second pipeline; one token lookup per call.
- Tools can combine steps freely (plan and apply in one call).

**Cons**:
- Every rule (scopes, issuer cap, dry run only, rules access, idempotency, dry run, audit actor) is written a second time, which is the side door the design spec forbids and the drift spec 0033 was built to prevent.
- Each tool is hand written, so "generated from operations tagged `x-mcp`" becomes a label, not a fact.
- Modules would need new interfaces for every operation a tool wraps.

### Option 3: Tools call the public API over loopback HTTP

The MCP endpoint uses an `HttpClient` aimed at the process's own listening address.

**Pros**:
- Exactly the external behaviour, with no in process tricks.
- Same code would work for the local stdio server in feature 78.

**Cons**:
- The listening address differs between Compose, the AppHost and tests (the test server has no socket), so it needs per environment plumbing.
- The inner request arrives from `127.0.0.1`, which loses the real client address for rate limits and audit rows, and a loopback peer may be trusted by the forwarded headers stage, which lets the MCP layer forge `X-Forwarded-For`.
- Adds sockets, connection pools and timeouts for a call that never leaves the process.

### Option 4: A generated C# tool table from `Orvano.SdkGen`

The SDK generator gains an MCP target that writes C# tool classes from `x-mcp` into the Ai module, committed like the SDKs.

**Pros**:
- Tool definitions are reviewable in a diff.
- Matches the design spec line "the same generator emits the CLI command tree and MCP tool definitions".

**Cons**:
- A second generated artifact that must be regenerated and checked on every endpoint change, for information already in the committed `openapi.json`.
- The server would compile code generated from its own contract, a loop the contract pipeline otherwise avoids.
- It still needs a dispatch strategy (options 1 to 3); it only moves where shapes live.

## Rationale

Option 1 wins because the force that dominates is "one set of rules". Spec 0033 spent real effort making the agent caller safe in exactly one place, the `/v1` pipeline, and its rationale says plainly that a rule left to the MCP layer is a rule a direct HTTP call skips. Option 2 inverts that: the MCP layer would hold its own copy of every rule, and the first stage added after this feature (a new limit, a new refusal) would silently miss MCP. Running the real pipeline in process costs one unusual piece of infrastructure (the in process request and its clean execution context), which is small, testable and contained behind an allow list, and it makes every later tool a one line mark.

Option 3 gets the same rule reuse but pays for it with sockets, environment plumbing and, worse, a lost client address and a forwarded headers trust problem. Option 4 is about where the tool shapes live, not how they run; putting the derivation in `Orvano.Wire` as a pure function over the contract gives the reviewability that matters (the `x-mcp` blocks are in the committed contract, and a test pins the tool list) without a second generated artifact, and it is exactly what the AOT CLI needs for feature 78. The design spec's "the same generator emits … MCP tool definitions" is honoured in spirit: one derivation from one contract, shared by every surface.

The two new operations follow from "models are the reader". `migration.plan`'s operation shape is a flat bag of optional fields, which a model handles poorly for permission rules; a focused `table.plan_rules` with four principal lists is far harder to get wrong, and it still produces an ordinary plan, so rule changes keep the plan, review and apply rhythm (you chose plan only: a combined call would be refused half way for every agent without `admin`). `project.get_overview` gives the agent its bearings in one call (who it is, what it may do, which tables exist, what to do next) and later feeds `orvano context`. Filtering `tools/list` by the token's scopes (your choice) keeps the model's tool list honest.

Calls made while writing, each with its runner up:

- **SDK**: `ModelContextProtocol.AspNetCore` 2.4.1 (stable, 2026-12-04; targets MCP 2026-07-28 and negotiates older revisions), stateless by default in 2.x. Runner up: hand written JSON-RPC, which would chase every protocol revision alone.
- **Authentication of `/mcp`**: an in process `GET /v1/agent_token` before the SDK runs, relaying any refusal as HTTP. MCP clients expect a transport level `401` for a bad token, and this reuses the token stage's limiter, refusal codes and rate limit. Runner up: let only `tools/call` fail, which answers `initialize` and `tools/list` to anyone.
- **Agent tokens only on `/mcp`**: keys, CLI logins and user tokens get `401` `mcp.agent_token_required`. The design spec says agents get scoped, expiring tokens, never root keys. Runner up: accept server keys too, which invites pasting a root key into an editor config.
- **Origin check**: an `Origin` that is not the public URL's or allow listed is refused, as the MCP transport rules require of servers (a DNS rebinding guard). Runner up: no check, safe today only because a bearer token is required.
- **Errors as tool results**: a refusal is a tool result with `isError: true` and the problem, not a JSON-RPC error, so the model reads the code and hint and corrects itself (the MCP guidance for tool execution errors). Only an unknown tool name is a protocol error. Runner up: JSON-RPC errors for every refusal, which many clients hide from the model.
- **No `outputSchema` in v0**: a dry run answers the dry run envelope, not the operation's body, so one output schema per tool would be wrong for half its answers. Runner up: emit the body schema and wrap dry runs, which changes the envelope agents already learn from the docs.
- **`dry_run` and `idempotency_key` as tool arguments** on exactly the operations whose contract says they take the headers. Runner up: always dry run first, then ask, which doubles every call.
- **A result size cap on read tools** (256 KiB by default), answered as a tool error that tells the model to narrow the query. A 100 row page of wide rows can flood a model's context. A changing tool is not capped: its change is committed before the answer is written, so refusing the answer would hide a change that happened, and its size is already bounded by the operation. Runner up: cap every tool, which loses committed results.
- **`via MCP` seam**: the in process request carries a feature no HTTP header can set, which request logs record now and feature 79 stores with each audit row. Runner up: a request header, which any client could forge.
- **`generate_types` over feature 37's operation**: one generator, owned by spec 0036. Feature 37 is a predecessor, so this spec closes with all eight tools rather than an open criterion. Runner up: a server side generator here, which forks the type mapping.
- **Run `/mcp` itself through `Identify`, the rate limit and `Authorize`** instead of a pre-check request (the cross check's simpler option): rejected. Those stages assume a `/v1` endpoint with a surface, an access mark and contract metadata; `/mcp` has none, so each stage would need a special case, and a tool call would still need the inner request to run the operation's own checks. The pre-check keeps every stage untouched at the cost of one extra lookup per POST.
- **Check notifications too**: every `POST /mcp` runs the token check, notifications included, though the SDK answers them `202` without work. One rule for every POST is simpler to reason about than a door that answers anyone for some message kinds.
- **No `Host` check** beside the origin check: a DNS rebinding page gains nothing without a bearer token, which a browser never sends on its own, and a `Host` allow list would break proxies that rewrite it.
- **Keep the name `set_table_permissions`** (the scope and design spec name), with a title "Plan table permissions" and a description that says it plans; renaming to `plan_table_permissions` was weighed and declined to keep the names the design spec and docs already use.
- **The `/mcp` gate is an `Identify` stage that acts only on `/mcp`**, not an endpoint filter: `MapMcp` builds plain request delegates that filters do not wrap, and a stage runs after the exception handler and stage 4, so its answers are problems like every other.
- **The in process branch ends in `UseEndpoints`** and keeps its own response features that fire `OnStarting` and `OnCompleted`: the stages set their headers in `OnStarting`, and filters, validation and endpoint metadata must run exactly as over HTTP.
