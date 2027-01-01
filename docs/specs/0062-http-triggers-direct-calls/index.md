# 0062. HTTP triggers and direct calls: a raw `/fn` route and a JSON invoke operation over one call path, invoke rules in the shared rule language, per call context in request headers with a short lived function key, and each call's logs captured by the executor into a run record

**Date**: 2026-12-12
**Status**: Accepted

> Amended 2026-12-31: AC-13 says what happens to a log line Postgres would refuse.

## Summary

This spec makes a deployed function callable. Anyone may call it at `https://<host>/fn/<project>/<function>/...` as plain HTTP, or through `POST /v1/functions/{function}/invoke` (the SDKs, the CLI and the MCP tool `invoke_function`); both go through one call path that checks who is calling, asks the function's `invoke` rule (the same rule language tables and buckets use) and hands the call to the invoker from spec 0060. The function learns about the call from `Orvano-*` request headers: the run ID, the caller, the signed in user if there is one, and a short lived function key (`orf_…`, a signed token that acts like a server key for its own project and expires with the call), which it can use to call the Orvano API through a new, narrow route in the executor's egress proxy. Every call that passes the rule leaves a run record with its outcome and the function's output, captured line by line by the executor, with the call's secrets and keys blanked out, so feature 59 (tenant logs) can build on it.

## Requirements

**User stories**:
- As an app developer, I want my function to answer at a stable URL with whatever status, headers and body it returns, so that I can receive webhooks and serve small APIs without another server.
- As an app developer, I want to call a function from my app with one SDK call, as the signed in user, so that server logic runs where the user cannot tamper with it.
- As an app developer, I want my function to know who called it, only from a credential Orvano checked, so that I never trust a header the caller wrote.
- As an app developer, I want my function to call the Orvano API with a key it did not have to store, so that no long lived key sits in my secrets.
- As an app developer, I want to choose who may call each function (anyone, signed in users, users with a label, or only my server), so that a function is closed until I open it.
- As an app developer, I want every call recorded with its outcome and the function's output, so that I can see why a call failed.
- As an AI agent, I want to invoke a function and read its run's logs through MCP, so that I can test what I deployed.
- As a self hoster, I want function answers served from my instance's host to be unable to run scripts or set cookies there, so that tenant code cannot attack the console.
- As a contributor building event and cron triggers (58), tenant logs (59) and the functions console (61), I want one call path, one run record and one log line shape, so that each feature reuses them.

**Acceptance criteria**:
- **AC-1** (invoke rules, and who may change what runs): a function carries `invoke`, a list of 0 to 50 principals from spec 0030's language limited to `any`, `guests`, `users`, `user:<user id>` and `label:<label>` (`owner` and anything else answers `400` `request.validation_failed` naming `invoke[n]`; repeats are dropped; the list is stored in `Principal` order). `POST /v1/functions` takes `invoke` (default `[]`) and `PATCH /v1/functions/{function}` replaces it when present (`null` or absent keeps it); `FunctionInfo` carries it. An empty list lets only bypass callers (AC-3) call. Because a running function holds a key that passes table rules (AC-7), an agent token without the `admin` scope may only narrow who calls and may not change what runs: a create whose `invoke` is not empty, an update whose `invoke` adds a principal the stored list lacks (an empty list or a subset is allowed), an upload or inline deploy with `deploy=true`, a deployment create that activates, and an activate all answer `403` `agent.approval_required` (the code buckets answer for the same kind of change, spec 0043) before any write. `function.created` and `function.updated` payloads and diffs gain `invoke`.
- **AC-2** (the HTTP trigger): any method on `/fn/{project}/{function}` and `/fn/{project}/{function}/{**path}` calls the function. `{project}` is a `prj_` ID (`400` `id.invalid` or `id.wrong_type` otherwise); `{function}` is matched exactly against the stored name (a name that cannot exist matches nothing). An unknown or deleted project, an unknown function and a function closed to the caller all answer the same `404` `function.not_found` (AC-3), so `/fn` never tells a caller whether a project exists. The function receives the method, the path after the function name as sent, percent encoding kept (`/` when none; more than 1,024 bytes answers `414` `function_call.uri_too_long`, and a control character, space, `#` or `\` answers `400` `function_call.invalid_request`), the query as sent (at most 8,192 bytes, else `414`), the caller's headers less those AC-5 removes (each value of a repeated header kept; trailers never forwarded), and the body (at most `Functions:Calls:MaxBodyBytes`, 6 MiB: a `Content-Length` over the cap answers `413` `function_call.body_too_large` at the caps step, and a body without one is counted as it is read, after the rule passes). The caller's forwarded headers count at most `Functions:Calls:MaxHeaderCount` (64) and `Functions:Calls:MaxHeaderBytes` (16,384) bytes of names and values, else `431` `function_call.headers_too_large`. Every call in progress on the process reserves its body size (`Content-Length`, or the cap when absent) from `Functions:Calls:MaxInFlightBytes` (256 MiB); a call that cannot reserve answers `503` `function_call.busy` with `Retry-After: 1`. An `ok` outcome answers the function's status, its headers as AC-6 filters them, and its body (a `HEAD` answer has none). A route outside `/v1` passes none of the `/v1` stages; it runs its own steps in this order: request ID, client address (the resolution `/v1` uses: the peer, or the forwarded address only from trusted proxies), the URI, header and `Content-Length` caps (no reads), credential (AC-3), rate limit (AC-4), one transaction that reads the project, the function, its `invoke` rule and its call target (AC-3), depth (AC-8), the in flight reservation, the body, the call. Nothing is buffered before the rule passes, and Kestrel's minimum body data rate bounds a slow body. `Orvano-Dry-Run` has no meaning on `/fn` (it is removed with every `orvano-*` header), and `Idempotency-Key` passes to the function untouched.
- **AC-3** (callers): only `Authorization: Bearer <token>` identifies a caller on `/fn`, and only through the registered `ICredentialCheck`s, the same checks the REST identify stages and the realtime socket run. A token some check owns is consumed: a refused one answers `401` with that check's code and `WWW-Authenticate: Bearer error="invalid_token"` (never downgraded to a guest); a passed one sets the caller. An access token (a JWT) is owned on `/fn` only when it has the exact shape of an Orvano access token (ES256, typ `JWT`, a `kid` that parses as a signing key ID, Orvano's claims) and its `project` claim names the project in the path, a check made with no database read, so a third party's bearer JWT sent to a webhook function is not read and reaches the function; an owned token is then checked in full (signature, session) as on `/v1`. An `orl_` (CLI login) token answers `403` `auth.forbidden` (an account acts only on `management` operations), and any other bearer that starts with `ork_`, `ora_` or `orf_` but no check owns answers `401` `auth.token_invalid`; neither is ever passed on. A key or function key of another project answers `403` `project.mismatch`. An agent token on `/fn` answers `403` `auth.forbidden` with a `detail` naming `function.invoke`. Any other `Authorization` value is not read and passes to the function untouched, and the caller is a guest. Cookies are never read. These answers depend only on the token, never on whether the project in the path exists. Who may call: an API key holding `functions.write` (bypass), a function key (bypass: a function calling another function is server code calling, and passes the callee's `invoke` rule), a user, or a guest; an API key without `functions.write` answers `403` `auth.scope_required`. A user or a guest may call when the function's `invoke` list matches them by `PermissionRules`' principal matching (`any` every caller; `guests` a caller with no user; `users` any user; `user:<id>`; `label:<label>` a user holding the label at the time of the call, read with the session). A function that does not exist, one in an unknown project and one whose `invoke` list does not match the caller all answer `404` `function.not_found` with the same `detail`; nothing about the function is read past its rules, and no secret is opened before the rule passes.
- **AC-4** (rate limits): every `/fn` request counts in the shared `ApiRateLimiter` after the credential and before the project and the function are read: a guest in the new tier `Api:RateLimits:FunctionGuests` (default 600 a minute) under `functions:<client address>` (an IPv6 address by its `/64`), a user in `User` keyed as `/v1` keys it, an API key in `Server` keyed as `/v1` keys it, and a function key in `Server` under `function:<function ID>`, on `/fn` and on every `/v1` request it makes; over the limit answers `429` `rate_limit.exceeded` with `Retry-After` and the usual rate limit headers. A function key check reads nothing, so it needs no rejection limiter. Requests a sandbox makes through the API route (AC-16) without a function key share the executor's address in address keyed limits; since an instance has one organization, that slows only the organization's own functions, and the docs tell functions to call with their key.
- **AC-5** (context): before the call these caller headers are removed: every header whose name, lowercased with `_` read as `-`, starts with `orvano-` or `orvano_`; every `Cookie`; the consumed `Authorization`; the hop by hop and proxy headers `Connection`, `Keep-Alive`, `TE`, `Trailer`, `Transfer-Encoding`, `Upgrade`, `Expect`, `Host`, `Content-Length` (set again from the buffered body), `Proxy-*`, `Forwarded`, `X-Forwarded-*` and `X-Real-Ip`. The call gains these request headers: `Orvano-Run` (the run ID, `run_`), `Orvano-Request-Id`, `Orvano-Trigger` (`http` on `/fn`, `call` on `function.invoke`), `Orvano-Caller` (`guest`, `user`, `api_key` or `function`; `agent` on `function.invoke`), `Orvano-Caller-Id` (the passed credential's `Actor.Id`: the user, key, agent or function ID, which for a user equals `Orvano-User-Id`; absent for a guest), `Orvano-User-Id` and `Orvano-User-Labels` (comma separated, empty when none; both only for a user), `Orvano-User-Token` (only for a user: the bearer token the user check just passed, taken from the request, so the function can call the API as that user under rules; it is the caller's own credential and lives as long as that token does), `Orvano-Client-Ip` (the caller's address as Orvano resolved it, IPv6 in its canonical text; absent when none resolved), and `Orvano-Key` (the function key of AC-7). The shim's own `Orvano-Sandbox-Call` (AC-12) is added by the executor after this. The function's environment gains `ORVANO_API_URL` (`Functions:Calls:ApiUrl`), `ORVANO_PROJECT_ID`, `ORVANO_FUNCTION`, `ORVANO_FUNCTION_ID` and `ORVANO_DEPLOYMENT_ID` beside the secrets: values that stay the same for a deployment, so warm containers are reused (spec 0053's warm key covers the environment).
- **AC-6** (answers on the instance host): the function's answer keeps its status (a status outside 200 to 599 answers `502` `function_call.bad_answer`; a `204` or `304` keeps no body) and its body; of its headers only these pass: `Content-Type`, `Content-Language`, `Content-Disposition`, `Content-Encoding`, `Cache-Control`, `Expires`, `ETag`, `Last-Modified`, `Location`, `Vary`, `Retry-After`, `WWW-Authenticate`, `Link`, `Allow`, and any name starting `x-` other than `x-frame-options`, `x-content-type-options`, `x-xss-protection`, `x-orvano-*`, `x-forwarded-*`, `x-real-ip`, `x-accel-*` and `x-sendfile`; every other header (`Set-Cookie`, `Clear-Site-Data`, `Service-Worker-Allowed`, `Content-Security-Policy`, `Strict-Transport-Security`, `Accept-Ranges`, `Content-Range`, every `Access-Control-*`, every `Orvano-*`) is dropped. Then every occurrence of the call's function key and of the user token in the kept header values and in the body is replaced with `[redacted]` (a function that echoes its request headers, a common debugging habit, must not hand its key to a guest; a compressed body is not searched, a residual the docs name). Orvano then sets `Content-Security-Policy: sandbox; default-src 'none'; frame-ancestors 'none'`, `X-Content-Type-Options: nosniff`, `Cross-Origin-Resource-Policy: cross-origin`, `Referrer-Policy: no-referrer`, `Orvano-Run` and `Orvano-Request-Id`, so an answer can never run a script, set a cookie or clear data on the console's origin. The answer's own caps are the executor's (spec 0053: 6 MiB of body, 100 headers and 32 KiB), past which the outcome is `response_too_large`.
- **AC-7** (the function key): every call that passes AC-3 gets a function key: `orf_` then base64url (no padding) of a payload (version `1`; organization, project, function and run UUIDs; call depth; expiry as Unix seconds; the function's name, which `CheckedCredential` and the actor carry, so the check needs no read) then `.` then base64url of `IKeyedHash.Compute("functions.call_key", <the text before the dot>)`. It expires at the call's start plus the function's `timeout_ms` plus `Functions:Calls:KeyGrace` (10 seconds) and cannot be revoked earlier; a master key rotation voids keys in flight, which is harmless. A new `ICredentialCheck` (Functions module) and identify stage (order 165, after agent tokens) own every bearer starting `orf_` and accept it: the form, the tag (compared in fixed time) and the expiry are checked with no database read; a bad form or tag answers `401` `auth.function_key_invalid`, an expired one `401` `auth.function_key_expired` with its `detail` saying when; it is valid only for its own project (another project's `Orvano-Project` or `/fn` path answers `403` `project.mismatch`). The caller is the new actor type `function` (ID the function's ID, name the function's name): it reaches `client` and `server` endpoints like an API key holding the sixteen scopes of `ApiScopes` (never `auth.forward_client_ip`), runs tenant SQL as a bypass caller exactly as a key does, is refused on `management` endpoints (`403` `auth.forbidden`, so it never reaches secrets, deployments, keys or members), counts in the `Server` tier (AC-4), and is accepted by the realtime socket through the same check (`CredentialCheckParityTests`). Every event and audit row a function key's request writes names actor type `function`. `IActorStanding` answers for a `function` actor: the function still exists in the project (so a send it scheduled, spec 0056, dispatches only while the function exists).
- **AC-8** (call depth): a call made by a function key carries that key's depth plus one and records the key's run as `parent_run_id`; a call made by any other caller has depth 1. A call whose depth would exceed `Functions:Calls:MaxDepth` (5) answers `409` `function_call.depth_exceeded`, checked after the rule passes, and is not made.
- **AC-9** (direct calls): `POST /v1/functions/{function}/invoke` (`function.invoke`, `client`, `.RequiresProject()`, `.AllowsGuests()`, `.RequiresScope(FunctionsWrite)`, `.IgnoresIdempotencyKey()`, MCP tool `invoke_function` marked destructive, which is the MCP hint only: an invoke is not a plan and never waits for an approval) takes JSON `FunctionCallRequest` (`method` default `POST`, matching `^[A-Z]{1,16}$`; `path` default `/`, the AC-2 path rules; `query` optional, the AC-2 query rule; `headers` an optional object of string values under the AC-2 header caps, names HTTP tokens, values with no CR, LF or NUL, else `400` `function_call.invalid_request`, and AC-5's removals apply to them; `body` optional text; `body_encoding` `utf8` (default) or `base64`, which must decode) of at most `MaxBodyBytes` decoded and a JSON body of at most `MaxBodyBytes × 4 / 3 + 64 KiB` (`.WithJsonBodyLimit`, else `413` `function_call.body_too_large`). It runs the very same call path as `/fn` with trigger `call`: the same callers as AC-3 plus agent tokens (an agent without `admin` is matched as a guest; with `admin` it bypasses), the same rule, context, key, depth, caps and failure answers. `Idempotency-Key` is accepted and not stored; it is passed to the function as an `Idempotency-Key` request header, so the function can deduplicate, and the docs say a retry runs the function again. An `ok` outcome answers `200` `FunctionCallResult`: `run_id`, `status` (the function's), `headers` (an object of strings, filtered and redacted as AC-6, a repeated header joined with `, `, without the headers Orvano adds), `body` and `body_encoding` (`utf8` when the bytes are valid UTF-8, else `base64`), `duration_ms` and `cold_start`. A dry run (`Orvano-Dry-Run: true`) checks the caller, the rule, the active deployment, the caps and the depth, calls nothing, records no run and answers `200` `FunctionCallResult` with `run_id`, `status`, `headers` and `body` null; a dry run only agent token without that header is refused by `Authorize` with `403` `agent_token.dry_run_only`, as for every change.
- **AC-10** (failures): both surfaces answer problem+json with `Orvano-Run` (when a run was recorded) and `Orvano-Request-Id`: no active deployment `503` `function_call.not_deployed`; `busy` (the executor's, or the in flight reservation of AC-2) `503` `function_call.busy` with `Retry-After: 1`; `executor_unavailable` `503` `function_call.unavailable` with `Retry-After: 5`; `secrets_unavailable` `500` `function_call.secrets_unavailable`; `internal` `500` `function_call.failed`; outcome `timeout` `504` `function_call.timeout`; `out_of_memory` `502` `function_call.out_of_memory`; `crashed` `502` `function_call.crashed`; `start_failed` `502` `function_call.start_failed`; `response_too_large` `502` `function_call.response_too_large`; a bad status `502` `function_call.bad_answer`. No problem `detail` quotes the request, the answer, a header value or a secret. A caller who disconnects cancels the executor call, which kills and removes the container (spec 0053, AC-6); the run is recorded with outcome `canceled`.
- **AC-11** (run record): every call that reached the executor (not a dry run, and not refused before it: `not_deployed`, `secrets_unavailable`, `depth_exceeded` and an in flight `busy` write no run, and are counted in `orvano.functions.calls` only) writes one `functions.runs` row in its own short transaction after the call ends, before the answer is sent, with `CancellationToken.None` so a disconnect still records it: `id` (`run_`), `project_id`, `function_id`, `deployment_id`, `parent_run_id` (the run of the function key that made the call, else null; loops can be traced), `trigger` (`http` or `call`), `caller_type`, `caller_id` (null for a guest), `method`, `depth`, `request_id`, `outcome` (`ok`, `timeout`, `out_of_memory`, `crashed`, `start_failed`, `response_too_large`, `bad_answer`, `busy`, `unavailable`, `failed` or `canceled`), `status` (the function's, for `ok`), `duration_ms`, `cold_start`, `started_at`, `logs`, `logs_dropped` and `logs_complete`. It holds no path (paths often carry a webhook's shared secret), no query, no request or answer body, no header value and no key. A row that fails to write (its function or project deleted meanwhile, or the database away) is logged with IDs only and counted, and the call still answers. Writing and trimming runs is a named exception to the outbox rule: no event and no audit row (spec.md lists function execution events for later).
- **AC-12** (log capture): the executor captures each call's output: the shim of each runtime, given the executor's request header `Orvano-Sandbox-Call: <32 hex>` (read and removed before any user code, middleware included, sees the request), writes a line `\x1eorvano-call <nonce> start` before the handler and `\n\x1eorvano-call <nonce> end` after the answer is written, to stdout and to stderr. The executor follows each run container's log from its start (`GET /containers/{name}/logs?follow=true&stdout=true&stderr=true&timestamps=true`, a route the socket proxy already allows for `r-` containers), and gives a call the lines of each stream between its markers, without the markers and without an empty line just before an end marker: after an `ok` answer it waits for both end markers up to `Executor:Sandbox:LogSettleTimeout` (500 ms; they normally arrive with the answer, so the wait is short); after `timeout`, `out_of_memory`, `crashed`, `start_failed` or `response_too_large` it reads to the end of the stream (the container stops) within that same wait. `SandboxInvocationResult` gains `logs` (each `at` (Docker's timestamp), `stream` (`stdout` or `stderr`) and `line`), `logs_dropped` and `logs_complete` (both end markers seen, or the stream ended, with nothing dropped). A call keeps at most `Executor:Sandbox:MaxCallLogBytes` (64 KiB) and 1,000 lines; a line longer than `Executor:Sandbox:MaxLogLineBytes` (8 KiB) is cut; every line past a cap counts in `logs_dropped`. Output written between calls belongs to no call and is dropped. A follow that ends while its container lives is started again with `since` set to its last timestamp, and the call in progress gets `logs_complete: false`. A function that prints a forged end marker can only cut its own call's logs. The executor never logs a line's text. A request from `orvano` that carries `Orvano-Sandbox-Call` itself answers `400` `sandbox.invalid_request`.
- **AC-13** (logs shaped and redacted): `FunctionInvoker`, which holds the opened secrets, turns each captured line into `{at, stream, level, message, fields}` before it returns, given also the call's function key and user token. First it replaces, in the raw line, every opened secret value of at least 8 bytes, the function key and the user token, each also in its JSON string escaped form, with `[redacted]` (longest values first); then a line that parses as a JSON object of at most 8 KiB with a string `message` or `msg` takes its `level` from a string `level` (`trace` and `debug` to `debug`, `info` to `info`, `warn` and `warning` to `warn`, `error`, `fatal` and `critical` to `error`, anything else `info`), its `message` from that field and `fields` from the remaining members, whose decoded strings are redacted again (at most 4 KiB as JSON, else `fields` is null and `logs_dropped` counts it); any other line is `message` as is, level `info` on stdout and `error` on stderr, `fields` null. Nothing in a line may cost the run its row (added 2026-12-31): U+0000 becomes U+FFFD, a number whose exponent is past 1,000 either way is kept as a string (`jsonb` refuses it), and an object nested deeper than 32 levels stays text. The record keeps at most `Functions:RunHistory:MaxLogBytes` (64 KiB) of messages and fields, counting the rest in `logs_dropped`. Values shorter than 8 bytes, and values the function encodes itself (base64, URL encoding, split lines), are not found: the docs say so.
- **AC-14** (reading runs): `GET /v1/functions/{function}/runs` (`function_run.list`, paged newest first by `started_at` then `id`, filter `outcome` optional) answers `FunctionRun` items without logs; `GET /v1/functions/{function}/runs/{run}` (`function_run.get`) answers one with `logs`, `logs_dropped` and `logs_complete` (`404` `function_run.not_found`, also for another function's run). Both are `management`, `.RequiresProject()`, `.RequiresRole(Viewer)`, `.AllowsAgents(FunctionsRead)`; MCP tools `list_function_runs` and `get_function_logs`.
- **AC-15** (retention): the scheduled job `functions.trim_runs` (every 10 minutes) deletes runs older than `Functions:RunHistory:Retention` (7 days), per function all but the newest `Functions:RunHistory:MaxPerFunction` (1,000) and per project all but the newest `Functions:RunHistory:MaxPerProject` (20,000), in batches of at most 5,000 rows; at the defaults a project's runs hold at most about 1.3 GB of logs. Deleting a function removes its runs (foreign key cascade); `functions.forget_project` removes the project's runs.
- **AC-16** (the API route for functions): the executor's egress proxy serves an absolute form `http://` request from a run container whose host, lowercased and without a trailing dot, is `Executor:Egress:ApiHost` (`orvano.internal`, port 80 or none, no user info, no fragment) by sending it to `Executor:Egress:ApiUpstream` (an absolute `http` URL; empty turns the route off, and the host then answers `403` `host_not_allowed` like any unknown name). Only a path that starts `/v1/` and, before any decoding, holds no `..` or `.` segment, no `//`, no `\` and no `%2e`, `%2f` or `%5c` (any case) passes, else `403` with `Orvano-Egress-Denied: path_not_allowed`. The request line is rewritten to origin form, `Host` set to the upstream's authority, `Forwarded`, `X-Forwarded-*`, `X-Real-Ip`, `Proxy-*` and `Orvano-Client-Ip` removed, `Connection: close` set, and the body copied by its single `Content-Length`: a request with `Transfer-Encoding`, with more than one `Content-Length` or with folded header lines answers `400`, under the existing plain request rules (one request a connection, the head limits). A run container's `CONNECT` to the API host on port 80 (Node's built in `fetch` tunnels even plain `http` through a proxy) answers `200`, after which the proxy reads exactly one plain HTTP/1.1 request from the tunnel (origin form with `Host` the API host, or absolute form) and serves it under the very same path, header and body rules and rewrite, then closes the tunnel; TLS bytes in the tunnel and a second request are refused. A `CONNECT` to any other port answers `403` `port_not_allowed`; a build container asking for the API host answers `403` `host_not_allowed`. The route is the only way a sandbox reaches `orvano`, it reaches only `/v1/`, and `orvano` never treats the executor as a trusted proxy, so a function cannot set its own client address. Each runtime sends plain `http` through `HTTP_PROXY` already (Node through `NODE_USE_ENV_PROXY`, Dart through the shim's `HttpOverrides`, .NET by default); the executor sets no `NO_PROXY`. Compose sets `ApiUpstream` to `http://orvano:8080` and the AppHost to `orvano`'s address; `Functions:Calls:ApiUrl` (`http://orvano.internal`) must name the same host.
- **AC-17** (limits hold end to end): through the real executor and the Node runtime: a body one byte over the cap answers `413` and the executor sees no call; a function that echoes its request headers hands back `[redacted]` in place of its key; a call past `timeout_ms` answers `504` and its run holds the output written before the timeout; with `concurrency` 1 a second call during the first answers `503` `function_call.busy`; a function reads `Orvano-User-Id` only when a real user token was sent, and a forged `Orvano-User-Id` header from the caller never reaches it; the function reads a row of its project's table through `ORVANO_API_URL` with `Orvano-Key` and succeeds, and the same key is refused after its expiry and for another project; a function printing a secret value, its key and the user token leaves `[redacted]` in its run.
- **AC-18** (secret read cost): the invoker's metric `orvano.functions.invocation.prepare.duration` (histogram, ms) measures reading the function, its deployment and the secrets and opening them; a test with 50 secrets records the median in `verify.md`. No cache is added in this feature (spec 0060's follow up stays open unless the median exceeds 5 ms).
- **AC-19** (observability): the meter `Orvano.Functions` gains `orvano.functions.calls` (counter, tags `trigger` and `outcome`), `orvano.functions.runs.record_failed` (counter) and `orvano.functions.call_keys.rejected` (counter, tag `reason`); the executor gains `orvano.executor.invocation.log_lines_dropped` (counter). `orvano` logs name project, function, deployment, run and request IDs, outcomes and reasons only; never a body, a header value, a query, a log line, a function key, a user token or a secret value. A test plants a body, a header value, a secret value and a log line, calls through both surfaces (also through MCP), with a fake executor that answers a problem quoting them, and finds none of them in `orvano`'s log output, `core.events`, `core.audit_events`, `core.jobs` or `core.idempotency_keys`, and no key, token, secret value or path in `functions.runs`.
- **AC-20** (surfaces): operations `function.invoke`, `function_run.list`, `function_run.get`; MCP tools `invoke_function` (destructive), `list_function_runs`, `get_function_logs`; the new problem codes; `run` ID prefix; the `function` actor type in the contract and both SDKs; contract and SDKs regenerated. The CLI gains `orvano functions invoke <name> [--method <m>] [--path <p>] [--header <name:value>]... [--data <text> | --data-file <path>]` (`--data-file` sends `base64` when the file is not valid UTF-8; prints the body to stdout; exit `0` for a status below 400, `1` otherwise) and `orvano functions runs list|get <name> [<run>]` (`get` prints the log lines), with spec 0031's rules.
- **AC-21** (CORS on `/fn`): `orvano` answers a preflight (`OPTIONS` with `Origin` and `Access-Control-Request-Method`) itself, after the rate limit and without calling the function, allowing the origin only when it equals one of the project's web platform origins exactly (spec 0012, the list and the match `/v1` uses, through the existing `IProjectDirectory.IsRegisteredWebOrigin`), every method, the requested headers (at most 32, each an HTTP token), no credentials and `Access-Control-Max-Age: 600`; a refused origin and an unknown project both get `204` with no `Access-Control-*` header. An actual request from an allowed origin gains `Access-Control-Allow-Origin` (that origin), `Vary: Origin` and `Access-Control-Expose-Headers: *`. Every other `OPTIONS` reaches the function.
- **AC-22** (docs): the docs site gains `/docs/functions/calling-functions/` (the URL, invoke rules and their `404`, the context headers and variables, the function key and calling the API with it, the user token, call depth, the caps, the answer rules and CORS, runs and their logs, structured log lines, the errors), linked after `deployments-and-secrets`; the sidebar test is updated; `/docs/cli/reference/` lists the new commands; `deploy/smoke-test.sh` opens the smoke function to `any`, calls it through Caddy at `/fn/...`, and reads its run.

## Decision

**Chosen option**: Option B: two surfaces over one call path in the Functions module, invoke rules on the function in the shared rule language, per call context in request headers with a stateless signed function key, the executor capturing each call's output between shim markers, and a narrow egress route to `orvano`'s `/v1/`.

The raw route serves webhooks and browsers with real HTTP; the JSON operation gives the SDKs, the CLI and MCP a typed call with dry run. Everything security relevant (who calls, may they, what the function learns, what it can do afterwards) is decided once, in `FunctionCalls`, before spec 0060's invoker opens a secret.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`, for the CLI)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0053, AC-6 | The invocation request gains the executor's own `Orvano-Sandbox-Call` header (a request from `orvano` naming it answers `400` `sandbox.invalid_request`); the result gains `logs`, `logs_dropped`, `logs_complete`; the executor follows each run container's log |
| Spec 0053, AC-7 | The egress proxy gains the API route (AC-16): the one edge from a sandbox to `orvano`, `/v1/` only |
| Spec 0055, AC-3 | Each shim writes the call markers and hides `Orvano-Sandbox-Call` from the handler |
| Spec 0055, AC-5 | `FunctionInfo`, create and `PATCH` gain `invoke` |
| Spec 0060, AC-7 | The `ORVANO_` names it kept free now hold five context variables (AC-5) |
| Spec 0060, AC-10 | `FunctionInvoker` splits in two: `PrepareAsync` reads the function's rule, its active deployment and its limits and opens the secrets in one transaction (no read between the rule and the target), and `RunAsync` sends the call with the context (extra env, extra headers) and returns the captured logs redacted and shaped (AC-13); it measures its preparation (AC-18) |
| Spec 0060, AC-3 to AC-5 | An agent token without `admin` may no longer make a deployment active (AC-1) |
| Spec 0013, AC-13 | A second key kind, the function key, carries the sixteen scopes; `ApiScopes` is unchanged |
| Spec 0030, AC-7 | `ICallerDatabase` runs a `function` caller as bypass |
| Spec 0056 | `IActorStanding` answers for a `function` actor |
| AGENTS.md | New outbox exception (runs); `function.invoke` accepts and ignores `Idempotency-Key`; `/fn` is the third route outside `/v1` |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Orvano.Wire/` | `ActorType.Function`; `Ids/RunId` (`run`); `Functions/` `FunctionCallRequest`, `FunctionCallResult`, `FunctionRun`, `FunctionRunLog`, `FunctionInfo.invoke`; `Sandbox/` `SandboxLogLine`, result fields, `SandboxCallHeader` |
| `server/src/Modules/Orvano.Modules.Functions/` | `Calls/` (`FnEndpoint` for `/fn`, `InvokeEndpoint`, `FunctionCalls` (the one path), `CallCaller`, `CallHeaders` (strip and add), `AnswerHeaders` (AC-6), `CallCors`, `CallCaps`); `CallKeys/` (`FunctionKey`, `FunctionKeyCheck`, `FunctionKeyIdentifyStage`, `FunctionKeyCredentialCheck`); `Runs/` (`RunStore`, `RunLogShaper` (redaction and structure, pure), endpoints, `RunTrimJob`); `Invocations/` changes; `Functions/` invoke rules; options, errors, metrics; `InitialFunctions` regenerated |
| `server/src/Orvano.Infrastructure/` | `ActorType.Function` in rate limits, `CallerDatabase`, audit filters; `FunctionGuests` tier |
| `server/src/Modules/Orvano.Modules.Projects/` | no new contract for AC-21 (`IProjectDirectory.IsRegisteredWebOrigin` already answers from the origin snapshot); `ActorStanding` delegates `function` to `IFunctionStanding` |
| `server/src/Orvano.Executor/` | `Sandbox/RunLogs` (follow, markers, caps), `RunInvoker` (nonce header, settle wait), `Egress/ApiRoute` (AC-16), settings |
| `runtimes/{node22,dart3,dotnet10}/shim/` | the markers (AC-12) |
| `deploy/compose.yaml`, AppHost | `ORVANO_EXECUTOR_API_UPSTREAM` for the executor |
| `cli/Orvano.Cli/Commands/Functions/` | `invoke`, `runs` |
| tests | unit (`FunctionKey`, `RunLogShaper`, `AnswerHeaders`, `CallHeaders`, caps), integration (both surfaces with `FakeExecutor`, rules, callers, keys, runs, trims, the leak scan), executor (`FunctionCallLogTests`, `ApiRouteTests`, `FunctionCallLimitsTests` through the Node runtime) |

### Data model

Schema `functions` (the baseline `InitialFunctions` is regenerated):

| Table | Column | Type | Rules |
|---|---|---|---|
| `functions` (new column) | `invoke_rules` | `text[]` | required, default `'{}'` |
| `runs` | `id` | `uuid` | PK (`run_`) |
| | `project_id` | `uuid` | required; behind the project wall |
| | `function_id` | `uuid` | required, FK `functions.id` on delete cascade |
| | `deployment_id` | `uuid` | required; no FK (a deployment may be deleted while its runs stay) |
| | `parent_run_id` | `uuid` | the calling function key's run, else null; no FK (trimmed separately) |
| | `trigger` | `text` | required, check `http`, `call` (58 adds `event`, `cron`) |
| | `caller_type` | `text` | required, check `guest`, `user`, `api_key`, `agent`, `function` |
| | `caller_id` | `uuid` | null for a guest |
| | `method` | `text` | required |
| | `depth` | `smallint` | required, 1 to 10 |
| | `request_id` | `uuid` | required |
| | `outcome` | `text` | required, check the list in AC-11 |
| | `status` | `integer` | null unless `ok` |
| | `duration_ms` | `bigint` | required (Orvano's wall time when the executor gave none) |
| | `cold_start` | `boolean` | required |
| | `started_at` | `timestamptz` | required |
| | `logs` | `jsonb` | required, `[]` when none: an array of `{at, stream, level, message, fields}` |
| | `logs_dropped` | `integer` | required, default 0 |
| | `logs_complete` | `boolean` | required |

Indexes: `runs (function_id, started_at desc, id desc)` (list and per function trim); `runs (started_at)` (age trim); `runs (project_id, started_at desc, id desc)` (the wall and the per project trim). The new table is walled (its `project_id` policy), so `ProjectWallTests` gains one table.

### State transitions

A run is written once, finished; it is never updated, only trimmed or removed with its function or project. A function key has no state: valid from issue to expiry.

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/fn/{project}/{function}[/{**path}]` | any | the raw request | the function's answer (AC-6) | bearer optional (AC-3); rule | `400`, `401`, `403`, `404` `function.not_found`, `409` depth, `413`, `414`, `429`, `431`, AC-10 |
| `/v1/functions/{function}/invoke` | POST | `FunctionCallRequest` | `200` `FunctionCallResult` | `client`; guests allowed; scope `functions.write`; rule | as `/fn`, plus `403` `agent_token.dry_run_only` for a dry run only token without `Orvano-Dry-Run: true` |
| `/v1/functions/{function}/test_invoke` | POST | `FunctionCallRequest` | `200` `FunctionCallResult` | `management`; developer; bypass, caller type `account` (build note in rationale) | as `function.invoke` |
| `/v1/functions/{function}/runs` | GET | `PageRequest`, `outcome`? | `Page<FunctionRun>` | viewer; agent read | `404` `function.not_found` |
| `/v1/functions/{function}/runs/{run}` | GET | IDs | `FunctionRun` with logs | viewer; agent read | `404` `function_run.not_found` |
| `/v1/functions`, `/v1/functions/{function}` | POST, PATCH | adds `invoke` | `FunctionInfo` with `invoke` | developer; agent write | adds `403` `agent.approval_required` (the code buckets answer for the same kind of change, spec 0043) |
| uploads with `deploy=true`, `function.deploy`, `function_deployment.create` (activating), `function_deployment.activate` | as spec 0060 | as spec 0060 | as spec 0060 | developer; agent write and `admin` | adds `403` `agent.approval_required` (the code buckets answer for the same kind of change, spec 0043) |

`FunctionRun`: `id`, `function`, `deployment_id`, `parent_run_id`, `trigger`, `caller_type`, `caller_id`, `method`, `depth`, `request_id`, `outcome`, `status`, `duration_ms`, `cold_start`, `started_at`; on get also `logs`, `logs_dropped`, `logs_complete`. `FunctionRunLog`: `at`, `stream`, `level`, `message`, `fields` (object or null).

### Value sourcing

| Action | Value produced / displayed | Source |
|---|---|---|
| `/fn` | Project | The `{project}` path segment, checked by `IProjectDirectory` |
| `function.invoke` | Project | `ITenantContext` (`Orvano-Project`, the key's, the token's) |
| Any call | Caller, `Orvano-Caller-Id` | The passed `CheckedCredential` (AC-3, AC-7) and its `Actor.Id`, or guest |
| Any call | `Orvano-User-Token` | The request's own bearer token, only after the user check passed it |
| Any call | User labels | The session read inside the user check (`CheckedCredential.Labels`) |
| Any call | Client address | `/v1`: `ITenantContext.ClientIp`; `/fn`: the same resolver `/v1` runs (the peer, or the forwarded address only from trusted proxies) |
| Any call | Run ID, `started_at` | A new `RunId`; the clock when the rule passed |
| Any call | Request ID | The request's `Orvano-Request-Id` |
| Any call | Depth, `parent_run_id` | The function key's depth plus one and its run, else 1 and null |
| Any call | Function target, limits | `FunctionInvoker.PrepareAsync`, in the same transaction as the rule read |
| Function key | Expiry | `started_at` + the function's `timeout_ms` (lowered to `Functions:Runs:MaxTimeout`) + `Functions:Calls:KeyGrace` |
| Function key | Tag | `IKeyedHash`, purpose `functions.call_key` |
| Context env | `ORVANO_API_URL` | `Functions:Calls:ApiUrl` |
| Context env | IDs and name | The project, the function row and its active deployment |
| Run row | `outcome`, `status`, `duration_ms`, `cold_start` | The executor's result, or the refusal reason with Orvano's own wall time |
| Run row | `logs` | The executor's `logs`, shaped inside `FunctionInvoker` by `RunLogShaper` with the call's opened secret values, key and user token |
| Answer | Body and header values | The executor's answer, through `AnswerHeaders` and the key and token redaction (AC-6) |
| `FunctionCallResult` | `body_encoding` | `utf8` when the bytes decode as strict UTF-8, else `base64` |
| CORS | Allowed origins | The project's web platform origins (spec 0012) through `IProjectDirectory.IsRegisteredWebOrigin` |
| Rate limit | Tier and partition | The caller kind (AC-4) |

### Key invariants

- A function's code is reached only through `FunctionCalls`, after the caller is checked and the `invoke` rule passed; no secret is opened before that.
- The caller identity a function sees comes only from a credential a registered `ICredentialCheck` passed; every caller header named `orvano-*` is removed first.
- A function key is valid only for its project and only until its expiry; it never reaches a log, an event, an audit row, a run record, an idempotency row, or an answer of `orvano` or of a function (AC-6 redacts an echo).
- No run record holds a request or answer body, a header value, a path, a query string, a key, a token or a secret value.
- `/fn` answers the same for an unknown project as for a closed function.
- A code change that a function key would run with bypass power is made only by a member or an agent holding `admin`.
- An answer from `/fn` never sets a cookie, never runs a script and never sets CORS headers of its own on the instance host.
- A sandbox reaches `orvano` only through the egress API route and only under `/v1/`.
- A call is made with every secret or none (spec 0060), at most `MaxDepth` deep, within the body, header and URI caps.

### Security model

- Who calls: AC-3. Bypass callers are server keys holding `functions.write`, function keys and agents with `admin`; everyone else meets the `invoke` rule, which is closed by default. A `404` hides whether a closed function exists.
- What the function learns: only checked identity, plus the caller's own non Orvano headers and body, which it must treat as untrusted input.
- What the function can do afterwards: anything a server key with the sixteen scopes can do on `client` and `server` endpoints of its own project (never `management`: no secrets, deployments, keys or members), until the key expires (at most 5 minutes plus 10 seconds). This is the power spec.md gives functions. Because the key passes table rules, only a member or an agent with `admin` may change the code that runs (AC-1); deploy power was already secret read power (spec 0060). A function's key also passes other functions' `invoke` rules: that is server code calling. A leaked key cannot be revoked; its short life and AC-6's echo redaction are the defence.
- Tenant separation: the key binds its project in its tag; the `/fn` path names the project, and a credential of another project is refused; runs are walled.
- The instance host: AC-6 and AC-21 stop answers from attacking the console's origin (scripts, cookies, storage clearing, CORS with credentials). Custom domains for functions, where these rules can relax, come with M8.
- The new wall edge: AC-16, tested from a real sandbox.
- Abuse: the URI, header and `Content-Length` caps before any read; AC-4 rate limits before the project is read; nothing buffered before the rule; the in flight byte budget; executor concurrency per function; depth; runs only for calls that reached the executor, and bounded per function and project. A function calling itself through its public URL as a guest starts again at depth 1; concurrency, the rate limit and the timeout bound that loop, and `parent_run_id` shows only key made chains.
- Residual: a function can print anything; Orvano blanks only the values it knows (secrets of at least 8 bytes, the key, the user token, as written or JSON escaped). A function can still log end user data it chooses to, and project members can read run logs. A compressed answer body is not searched for an echoed key. Docker's own container log on the executor host holds raw output for the container's life (spec 0053 keeps it at 1 MiB), as it did before.

### Configuration required

`orvano` (`Functions:`, `ValidateOnStart`, exit 1 naming the setting):

| Setting | Default | Purpose |
|---|---|---|
| `Calls:MaxBodyBytes` | `6291456` | Largest call body, 1 KiB to 6 MiB (keep at or under the executor's `Sandbox:MaxBodyBytes`) |
| `Calls:MaxHeaderCount`, `Calls:MaxHeaderBytes` | `64`, `16384` | The caller's forwarded headers, leaving room under the executor's 100 and 32 KiB for Orvano's |
| `Calls:MaxDepth` | `5` | Deepest chain of calls by function keys, 1 to 10 |
| `Calls:KeyGrace` | `00:00:10` | Function key life past the timeout, 5 seconds to 5 minutes |
| `Calls:MaxInFlightBytes` | `268435456` | Call bodies held at once by one process, 16 MiB to 4 GiB, at least `MaxBodyBytes` |
| `Calls:ApiUrl` | `http://orvano.internal` | `ORVANO_API_URL`, an absolute `http` URL |
| `RunHistory:Retention` | `7.00:00:00` | Run age kept, 1 hour to 90 days |
| `RunHistory:MaxPerFunction` | `1000` | Runs kept per function, 100 to 100,000 |
| `RunHistory:MaxPerProject` | `20000` | Runs kept per project, 1,000 to 1,000,000, at least `MaxPerFunction` |
| `RunHistory:MaxLogBytes` | `65536` | Log text kept per run, 1 KiB to 1 MiB |

`Api:RateLimits:FunctionGuests` (`600`, 1 to 1,000,000). Executor: `Sandbox:MaxCallLogBytes` (`65536`), `Sandbox:MaxLogLineBytes` (`8192`), `Sandbox:LogSettleTimeout` (`00:00:00.5`), `Egress:ApiHost` (`orvano.internal`), `Egress:ApiUpstream` (empty; Compose `ORVANO_EXECUTOR_API_UPSTREAM`, default `http://orvano:8080`).

### Observability

AC-19.

### Critical test scenarios

- Happy path: deploy the Node starter, open it to `any`, call `/fn/<project>/hello/a?x=1` with a body; the function sees method, `/a`, `x=1`, the body and the context headers; the answer passes; a run is recorded with its logs, verifies **AC-2**, **AC-5**, **AC-11**, **AC-12**.
- Direct call: an SDK style `function.invoke` as a user; `FunctionCallResult` carries the status, headers and body; a binary body comes back `base64`; dry run calls nothing, verifies **AC-9**.
- Rules and callers: empty rule closed to users and guests (`404`), open to a server key with `functions.write`, refused to a key without it (`403`); `users`, `label:`, `user:` and `guests` each matched; a bad token of the project `401`, never a guest; a third party JWT passes through to a guest open function; an unknown project and a closed function answer alike; an agent on `/fn` `403`; an agent without `admin` cannot open a function or make a deployment active, but can close one; an `orl_` token `403`, verifies **AC-1**, **AC-2**, **AC-3**, **AC-9**.
- Forgery: caller headers `Orvano-User-Id`, `Orvano-Key`, `orvano-run`, `orvano_user_id`, `X-Forwarded-For` and a cookie never reach the function, verifies **AC-5**.
- Function key: issued, accepted on `/v1` and the socket as actor `function`, refused when expired, tampered, or for another project; refused on `management`; depth 6 refused, verifies **AC-7**, **AC-8**.
- Answer hardening: `Set-Cookie`, `Access-Control-Allow-Credentials`, `Clear-Site-Data`, `Content-Security-Policy`, `X-Accel-Redirect` from the function dropped; ours set; an echoed key and user token redacted in headers and body; a bad status `502`; preflight from an allowed and a refused origin and for an unknown project, verifies **AC-6**, **AC-21**.
- Failures: each invoker failure and outcome maps to its code; a disconnect records `canceled`, verifies **AC-10**.
- Caps: body, headers, path, query over each cap refused before the executor, a large `Content-Length` before any read; the in flight budget; rate limit for guests and per function key, verifies **AC-2**, **AC-4**.
- Logs: markers in all three runtimes; structured JSON lines; redaction of a secret, the key and the token; caps and `logs_dropped`; a timeout keeps the output written before it, verifies **AC-12**, **AC-13**, **AC-17**.
- API route: a run container reaches `/v1/` on the upstream; `/console`, `/mcp`, `/fn`, `/v1/../console`, `/v1/%2e%2e/mcp`, `CONNECT`, `Transfer-Encoding` and two `Content-Length`s, a build container and a spoofed `X-Forwarded-For` all refused or stripped, verifies **AC-16**.
- Runs: list, get, filter, `404` for another function's run; trims by age and count; function delete and project purge, verifies **AC-14**, **AC-15**.
- Leak scan, verifies **AC-19**; secret cost, verifies **AC-18**.

## Build plan

Tracer bullet: one `/fn` call with a context header and a captured log line through every layer first, then each part thickened.

1. Wire and schema: `RunId`, `ActorType.Function`, call and run types, `SandboxLogLine` and result fields; `invoke_rules` and `runs` by regenerating `InitialFunctions`; the new options, satisfies **AC-1**, **AC-11**, **AC-12**
2. The tracer: `/fn` with a guest under `any`, `FunctionCalls`, the context headers and env through `FunctionInvoker`, the run record, the executor's nonce header and log follow, the Node shim markers; one integration test with `FakeExecutor` and one executor test through the Node runtime, satisfies **AC-2**, **AC-5**, **AC-11**, **AC-12**
3. Callers and rules: invoke rules on create and update with the agent rules (open and activate need `admin`), credential reading through `ICredentialCheck` with the `kid` ownership rule, the rule check in one transaction with the target, the one `404`, rate limits, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**
4. The function key: form, check, identify stage, socket check, the `function` actor through rate limits, `CallerDatabase`, `IActorStanding` and audit filters; depth, satisfies **AC-7**, **AC-8**
5. The answer: header allowlist, key and token redaction, our headers, CORS, failure mapping, cancel, caps and the in flight budget, satisfies **AC-2**, **AC-6**, **AC-10**, **AC-21**
6. `function.invoke` with dry run, idempotency pass through and encodings, satisfies **AC-9**
7. Logs: the Dart and .NET shim markers, caps and settle in the executor, `RunLogShaper` redaction and structure, satisfies **AC-12**, **AC-13**
8. The API route in the egress proxy with its tests, Compose and AppHost, satisfies **AC-16**
9. Runs API, trim job, purge, satisfies **AC-14**, **AC-15**
10. Metrics, the preparation measurement, the leak scan, the end to end limits suite, satisfies **AC-17**, **AC-18**, **AC-19**
11. Surfaces: marks, MCP tools, contract, `ContractCases`, SDKs, pinned lists (3 operations, 3 MCP tools, the `run` prefix, 1 walled table, the trim job in `SchedulerTests`, the new errors, the actor type), the CLI, satisfies **AC-20**
12. Docs page, CLI reference, sidebar test, smoke test, satisfies **AC-22**

## Consequences

**Positive**:
- Functions are reachable by webhooks, browsers, apps, agents and other functions, all through one checked path.
- A function never needs a stored long lived key to call Orvano, and its identity in the audit log is its own.
- Every call leaves a record with output, so failures are visible from day one; 58, 59 and 61 build on the same record.
- The console's origin is protected from tenant answers by construction.

**Negative / tradeoffs**:
- A new credential kind and actor type touch the identify pipeline, rate limits, caller database, standing and audit filters.
- A new wall edge: sandboxes can reach `orvano`'s `/v1/` through the executor. It is the public API, but it now has an internal door that skips Caddy.
- A function key cannot be revoked before it expires.
- Functions on the instance host cannot serve pages that run scripts or set cookies; that waits for custom domains (M8).
- Bodies are buffered both ways (6 MiB), so no streaming answers or server sent events yet.
- One database write per call (the run), and run logs are stored in Postgres until 59 decides the log stream.
- A third party bearer JWT whose `kid` happens to equal one of the project's key IDs is read as an Orvano token and refused; key IDs are random, so this needs intent.
- Agents without `admin` lose the power to make a deployment active, which they had (harmlessly) under spec 0060.
- Calls refused before the executor (`not_deployed`, `secrets_unavailable`, `depth_exceeded`, an in flight `busy`) leave no run, only a metric.

**Neutral**:
- `InitialFunctions` is regenerated; contributors recreate their dev databases.
- The runtime images change (the shims), so the executor suites rebuild them.

## Follow-up

- [ ] Feature 58: event and cron triggers run through `FunctionCalls` with triggers `event` and `cron`, and the run record's `trigger` check gains them
- [ ] Feature 59: decide whether run logs move into the tenant log stream or are read from `functions.runs` (the run carries `request_id` for the join)
- [ ] Feature 61: run history, run logs and the invoke panel in the console (the `management` twin `function.test_invoke` is built; the console calls it)
- [ ] M8: functions on custom domains, where the answer rules can allow pages and cookies
- [ ] Streaming answers and server sent events from functions
- [ ] A per function scope list for the function key, if least privilege inside a project is asked for
- [ ] Partition address keyed limits by project for sandbox requests without a key, if one organization's functions ever need isolating from each other
- [ ] Cache a project's opened secrets (carried from spec 0060): AC-18 measured a median of 7.10 ms with 50 secrets (`verify.md`), above the 5 ms line, so this is now due
