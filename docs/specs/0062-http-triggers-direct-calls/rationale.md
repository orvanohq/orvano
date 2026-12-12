# 0062. HTTP triggers and direct calls: rationale

## Context

Features 54 to 56 built the sandbox, the runtimes and builds, and deployments with secrets and limits. Spec 0060 left `FunctionInvoker`, an internal method that turns "call this function with this HTTP request" into one executor request, and nothing outside the Functions module calls it. Feature 57 must make functions callable from outside, and its scope row says what done means: a function answers at `/fn/<project>/<function>` and from SDK calls; it receives the request, the calling user if there is one, and a short lived server key scoped to the project; its structured logs are captured.

`docs/design/spec.md` settles the product: HTTP triggers at `https://<host>/fn/<project>/<function>` (custom domains come with sites in M8), direct calls from SDKs, the context (request data, the calling user, a short lived server key scoped to the project, secrets as variables, structured logs), the limits (15 second default timeout, up to 5 minutes, memory and concurrency caps), the MCP tools `invoke_function` and `get_function_logs`, one permission language across database, storage and functions, and the instance host layout where `/console`, `/v1`, `/mcp` and `/fn` share one origin. It says uploaded files are served with `Content-Disposition` and a strict CSP so they cannot run as pages, and that sessions on the instance host are host only cookies.

Forces that shape this decision:

- **Security tier Beta.** The brief names four properties: the key is scoped to its project and expires; the user's identity comes only from a verified credential; size, time and concurrency caps hold; no secret or key reaches a log, event or audit diff.
- **The existing wall.** A sandbox has no route to the platform network (spec 0053). Egress goes through the executor's proxy, which refuses private ranges and every subnet of the executor's own interfaces, which covers `orvano`'s network. A key a function cannot use is worth nothing, and on a local or private instance the public URL is not reachable from a sandbox either.
- **Warm reuse.** The executor's warm key covers the environment (spec 0053), so anything that changes per call cannot be an environment variable without a cold start on every call.
- **The executor does not capture run output today.** Run containers keep a 1 MiB json-file log, and a container serves one call at a time.
- **The shims pass the raw request to the handler** (spec 0055): web standard `Request` in Node, `HttpRequest` in Dart, `HttpContext` in .NET. Headers are the one channel all three expose without a new API.
- **The same origin.** Anything `/fn` answers is served from the console's origin.
- **Feature 59 (tenant logs) is not designed yet**, and features 58 and 61 build on what this feature records.
- **Feature 74** (OAuth for agents) is built at the same time and also touches credential handling.

## Options considered

### Option A: one raw route, SDKs call it directly

`/fn/<project>/<function>` only; the SDKs send plain HTTP to it with the user's token; the function gets a real API key row made per deployment, rotated on each deploy.

- Pro: the smallest surface; one route to secure.
- Pro: SDK calls and webhooks behave identically.
- Con: no contract operation, so no generated SDK method, no MCP `invoke_function` (a tool is an operation, spec 0035), no dry run, no typed result for agents.
- Con: a key per deployment is long lived (as long as the deployment is active), stored, and leaks into every container's environment; it is not the "short lived" key spec.md asks for.

### Option B: two surfaces over one call path, a stateless function key, executor log capture (chosen)

The raw route for webhooks and browsers, plus `POST /v1/functions/{function}/invoke` (`client`) for SDKs, CLI and MCP, both through `FunctionCalls`. The function key is an HMAC signed token minted per call. Per call context in `Orvano-*` request headers, stable context in `ORVANO_*` variables. Output captured by the executor between markers the shim writes. A narrow egress route lets sandboxes reach `orvano`'s `/v1/`.

- Pro: every caller kind is served by the form that suits it, and every check lives once.
- Pro: the key expires with the call and needs no database row, event or trim.
- Pro: capture survives timeouts and crashes (the executor reads the log to its end), which is exactly when output matters.
- Con: a new credential kind and actor type ripple through the identify pipeline, rate limits, the caller database and standing.
- Con: the shims change and the wall gains one edge.

### Option C: a gateway in the executor

Route `/fn` in Caddy straight to the executor, which checks credentials itself and calls the container.

- Pro: no `orvano` hop on the hot path.
- Con: the executor would need the database (rules, deployments, secrets, sessions), which breaks spec 0053's design where the executor knows nothing about tenants; credential checks would exist twice and drift.
- Con: run records, rate limits and the realtime parity rule all live in `orvano`.

## Rationale

Option B, because the brief and spec.md need both a typed call (MCP, SDKs, dry run) and real HTTP (webhooks), and the Beta properties are easiest to hold when there is exactly one place that decides.

The interview, answered from spec.md, specs 0053, 0055, 0060 and AGENTS.md:

- **Surfaces.** spec.md lists HTTP triggers, direct SDK calls and the MCP tool `invoke_function`; a tool must be an operation (spec 0035), so both surfaces exist. Runner up: SDKs call `/fn` directly (Option A), which loses MCP and dry run.
- **Who may call.** spec.md says one permission language across database, storage and functions, so a function carries an `invoke` principal list in that language, closed by default like a bucket (spec 0043), opened by a person or an agent with `admin` (the line spec 0043 draws). A refused caller gets the same `404` as a missing function, as a closed bucket does. Runner up: functions always public with their own auth (common elsewhere), which makes every function an open endpoint by accident.
- **Who the caller is.** Only `Authorization: Bearer` through the registered `ICredentialCheck`s, the same object the REST stages and the socket use (`CredentialCheckParityTests`), so `/fn` can never disagree with the API. A bad Orvano credential is refused, never downgraded (spec 0030's rule for guests). Cookies are never read: the console's session cookie lives on the same host. Agent tokens are sent to `function.invoke`, where dry run and the agent marks apply. Runner up: read every `Authorization` and refuse what does not verify, which breaks Basic auth webhook senders.
- **Context channel.** Per call values in request headers, because the warm key includes the environment and a per call variable would make every call cold; all three shims already pass headers to the handler. Every `orvano-*` header from the caller is removed first, so the function can trust the ones it sees. Stable values (`ORVANO_API_URL`, IDs) are variables, inside the room spec 0060 kept for them.
- **The short lived key.** A stateless `orf_` token signed with the instance's keyed hash, carrying project, function, run, depth and expiry; checked without a database read. It acts like a server key with the sixteen service scopes because spec.md calls it a server key and functions are the project's backend. Its life is the call's timeout plus a minute, so a leaked key dies within six minutes. Runner up: a real API key row per call, which costs an insert, an event and an audit row per call and a trim, and fails the "no key reaches an event" property; or a per deployment key, which is not short lived.
- **The actor type.** A new `function` actor, so the audit log says a function did it, which spec.md's agent first audit story needs too. Runner up: reuse `api_key`, which would put a function ID where a key ID belongs.
- **Reaching the API.** The wall has no way back to `orvano`, and the public URL is not reachable from a sandbox on local or private instances, so the executor's proxy gets one fixed upstream for one reserved host and only `/v1/`. The upstream is the operator's setting, never the tenant's choice, and `orvano` does not trust the executor as a proxy. AGENTS.md requires a spec and an executor test for any widening; this is both. Runner up: tell users to call the public URL, which fails in development and behind NAT.
- **Loops.** A function can call functions. Depth travels in the key and stops at five; anonymous loops through the public URL are bounded by per function concurrency and timeouts.
- **Logs.** The executor already may read `r-` containers' logs through the socket proxy, so capture needs no wall change. Markers written by the shim around each call make the attribution exact (stdout and stderr are separate pipes, so each stream gets its own end marker), and a per call nonce the handler never sees means user code cannot forge a boundary. Reading the stream to its end after a kill keeps the output of timeouts and crashes. Runner up: the shim returns captured output in the answer, which loses exactly the failing calls; or attribution by timestamps alone, which needs a fixed wait on every call.
- **Structure.** A JSON line with `message` or `msg` becomes a structured record (level, message, fields), the shape common logging libraries already print; any other line is plain text with a level from its stream. This is the "structured logs" spec.md promises, without a new logging API in three runtimes.
- **Redaction.** Orvano knows the call's secret values, key and user token, so it blanks them in captured lines before storing; values under 8 bytes are not blanked because they would erase ordinary text. Feature 56's leak scan already plants values; this extends it to runs.
- **Run record.** One row per call with its logs as `jsonb`, written after the call: one insert per call, nothing to join, easy for 58 and 61 and for 59 to read or move. No event, because spec.md defers function execution events and an event per call would flood webhooks and the audit log; this is a named outbox exception like `email.messages`. Trimmed by age and per function count.
- **Answers on the instance host.** A script in a function's answer would run on the console's origin, and a cookie it set would reach the console. So answers get a sandbox CSP, `nosniff`, a header allowlist with no cookies, and Orvano owns CORS with the project's web origins, which also lets a browser preflight reach a closed function's route without running its code. spec.md applies the same idea to uploaded files. Custom domains (M8) can relax it.
- **Idempotency and dry run.** Orvano cannot make arbitrary code idempotent and must not store answers that may hold anything, so `function.invoke` accepts the key, does not store it, and passes it to the function. Dry run checks everything and runs nothing, which is what an agent needs before a real call.
- **Caps.** The body cap equals the executor's 6 MiB; header caps leave room under the executor's 100 headers and 32 KiB for Orvano's own; URI caps match the executor's. Guests get their own rate limit tier, sized for webhook senders, separate from the API's anonymous tier.
- **Secret cost (spec 0060's open item).** Measure it with a metric and a 50 secret test; add no cache unless the median passes 5 ms.

### Cross check (another model, applied)

A read only review on another model found these, all applied to `index.md`:

- An echoed `Orvano-Key` would hand a project wide key to a guest: answers now have the key and user token replaced in kept headers and the body (AC-6), and the grace is 10 seconds.
- An agent token without `admin` could redeploy an open function and so gain a key that passes table rules: opening a function and making a deployment active now need `admin` for an agent (AC-1). Closing stays allowed.
- `/fn` leaked whether a project exists (`project.not_found` against `function.not_found`, and a `401` that depended on the project): an unknown project now answers like a closed function, and an access token is owned only when its `kid` is one of the project's keys, which also lets third party bearer JWTs reach webhook functions (AC-2, AC-3).
- A run's `path` can hold a webhook's shared secret: runs store no path (AC-11).
- Bodies could be buffered for any caller and run rows written for calls no code ran: nothing is read before the rule, a `Content-Length` over the cap is refused first, an in flight byte budget caps memory, and only calls that reached the executor leave a run (AC-2, AC-11). Run retention is bounded per project too (AC-15).
- Header forgery through `_` spellings, proxy headers and trailers; answer headers a proxy might act on (`X-Accel-*`, `X-Sendfile`); range headers with no range support: all closed (AC-5, AC-6).
- The egress route's path check now refuses dot segments and encoded separators before the prefix test, and refuses `Transfer-Encoding` and duplicate lengths (AC-16).
- Smaller gaps filled: where the user token and `Orvano-Caller-Id` come from, the invoker split so the rule and the target are read in one transaction, redaction inside the invoker and of JSON escaped values, `parent_run_id` to trace chains, the dry run only agent answer, what the destructive MCP mark means, CORS for an unknown project, and the CLI's binary body.

Kept as decided, with the reason recorded in the spec: the function key keeps the sixteen scopes and passes other functions' `invoke` rules (it is server code, and `management` stays closed to it); `Orvano-User-Token` stays (the caller's own credential, needed to act under rules); address keyed limits for keyless sandbox requests stay shared, since an instance has one organization; log capture stays on the container log (the failing calls are the ones that matter).

## Build notes

Choices made while building, inside what the spec decided:

- **`function.test_invoke`, the member twin.** The CLI's `functions invoke` (build plan step 11) needs a credential that reaches the call, and a CLI login acts only on `management` operations (spec 0031). So `POST /v1/functions/{function}/test_invoke` maps the very handler of `function.invoke` on the `management` surface, developer and up, with no agent mark and no MCP tool. A member who may deploy code may run it, so the twin bypasses the `invoke` rule like a server key; its runs carry caller type `account` and `Orvano-Caller: account`. Agents keep calling `function.invoke` under their rules. The console's test call (feature 59) uses the same twin.
- **No `IWebOrigins` contract.** `IProjectDirectory.IsRegisteredWebOrigin` (spec 0018) already answers from the same origin snapshot `/v1` uses, so AC-21 calls it instead of adding a contract.
- **The function key's refusals are credential errors.** `auth.function_key_invalid` and `auth.function_key_expired` sit in `CredentialErrors.Refusals` beside the other bearer refusals, so every operation that needs a caller lists them, as the other credential kinds do.
- **`FunctionCallResult` lives in the Functions module.** Its `headers` is a free form object of strings, and the SDK generator accepts only named free form schemas, which `[FreeFormObject]` (an Infrastructure attribute) provides. The CLI reads its own copy of the shape, as it does for every module type.
- **The API route through a tunnel.** Node 22's built in `fetch` (undici) sends even plain `http` through a proxy as a `CONNECT` tunnel, so the first build of AC-16, which refused `CONNECT` to the API host, left `fetch` and the SDK unable to reach `ORVANO_API_URL` from a Node function. The proxy now accepts `CONNECT` to the API host on port 80 from run containers and serves exactly one plain request from the tunnel under the same checks and rewrite. Telling functions to use `node:http`, or patching `fetch` in the shim, were weighed: the first breaks the SDK, the second reaches into user code's globals.
- **`IRateLimitGate`.** `/fn` runs outside the `/v1` stages, so the shared limiter is reached through a small gate in Infrastructure that partitions the request the way stage 7 does (AC-4), instead of a second limiter.

## References

- Project sources: `docs/design/spec.md` (Functions, MCP, Security, Domains), specs 0012, 0013, 0030, 0033, 0035, 0042, 0043, 0053, 0055, 0056, 0060, root `AGENTS.md`.
