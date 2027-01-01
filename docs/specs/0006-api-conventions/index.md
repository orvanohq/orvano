# 0006. API conventions: one pipeline for errors, pages, safe retries, dry runs and rate limits

**Date**: 2026-11-29
**Status**: Accepted

> Amended 2026-11-30 by [spec 0007](../0007-contract-pipeline/index.md): `ErrorDefinition` gains a required `Description`; the error code list on the errors page is generated from `contract/errors.yaml`, and a docs Playwright test replaces the unit test for its anchors; `ApiResults.Created` and `ApiResults.NoContent` return typed results; every `/v1` endpoint also needs an operation ID, a summary, a described success response and named body types, and is never hidden from the contract.

> Amended 2026-12-01 by [spec 0008](../0008-event-pipeline/index.md): after a real commit the three commit points also flush the pipeline's wake signals (`UseOrvano` always adds a `CommitSignalInterceptor`; `TenantTransaction` and `ChangeCommitter` take `CommitSignals`); the dry run backstop trigger also sits on `core.jobs` and `core.schedules`, and the job queue and the scheduler set `orvano.dry_run` and mark the idempotency key like the outbox writer; the idempotency sweep stays a `BackgroundService`.

> Amended 2026-12-01 by [spec 0009](../0009-secrets-encryption/index.md): `request_hash` is HMAC-SHA256 of the same bytes, keyed by the request hash key derived from the current master key, not a plain SHA-256, because a plain hash of a body that holds a password can be brute forced from a dump. A key retried across a master key rotation answers as a mismatch, which the 24 hour window makes rare.

> Amended 2026-12-01 by [spec 0010](../0010-instance-admin-console-sign-in/index.md): stage 6 (`Identify`) reads the session cookie and stage 8 (`Authorize`) checks CSRF and `Origin`, denies by default and limits session callers to `management` endpoints; both act only on a request matched to a real `/v1` endpoint, so the `404` and `405` answers are unchanged. `.AllowAnonymous()` marks an open endpoint. Stages within one slot run by an `order` given to `AddApiStage` (the Auth stages use 100, after a test stage at 0). `ApiPaths` is public.

> Amended 2026-12-01 by [spec 0011](../0011-members-roles/index.md): stage 8 (Authorize) also checks the endpoint's access mark and the caller's role: a `management` endpoint carries exactly one of `.AllowAnonymous()`, `.RequiresSession()` or `.RequiresRole(...)`; a caller below the mark, or a viewer on `POST`, `PATCH` or `DELETE`, gets `403` `auth.role_required`; no membership, or no mark at all, gets `403` `auth.forbidden`. `.RequiresRole()` declares `auth.role_required` on the endpoint by itself.

> Amended 2026-12-02 by [spec 0012](../0012-projects-platforms/index.md): `ApiHeaders.AllowedRequestHeaders` adds `traceparent` and `tracestate`. The pipeline gains stage 5a, `ApiStage.Cors`, between routing and `Identify`, and `.WithSurface(ApiSurface.Client)` also adds the CORS mark (`ApiCors.PolicyName`); `management` and `server` endpoints never answer a preflight. The Projects module's stages run at order 200 in both `Identify` and `Authorize`, after Auth's.

> Amended 2026-12-02 by [spec 0013](../0013-api-keys/index.md): every `client` and `server` endpoint that is not anonymous carries exactly one scope mark, `.RequiresScope(<scope>)` or `.RequiresNoScope()` (`ScopeCoverageTests`). The key stage runs in `Identify` at order 150, between Auth's (100) and the project stage (200). A refused key sets no caller, so it counts against the anonymous rate limit of its address.

> Amended 2026-12-05 by [spec 0016](../0016-sessions-tokens/index.md): every `POST`, `PATCH` and `DELETE` honors `Idempotency-Key` except an endpoint marked `.IgnoresIdempotencyKey()` (today only `auth.refresh_session`), which accepts the header and ignores it; the contract lists neither the header nor `Idempotency-Replayed` on it. The user token stage runs in `Identify` at order 120, between the cookie stage (100) and the key stage (150).

> Amended 2026-12-06 by [spec 0021](../0021-magic-link-passcode/index.md): a saved response also keeps its `Retry-After` header, so a replayed `202` from a resend rule says the same wait (AC-11).

> Amended 2026-12-07 by [spec 0024](../0024-console-account-emails/index.md): *Configuration required* gains one required setting: `Api:PublicUrl` (Compose `ORVANO_PUBLIC_URL`, by default `https://` and `ORVANO_DOMAIN`), an absolute `https` URL, or `http` for a loopback host, with no user info, query, fragment or path, read through the `PublicUrl` service whenever a link leaves the instance. Startup stops without it; the host commands do not need it.

> Amended 2026-12-08 by [spec 0027](../0027-user-management-labels/index.md): an endpoint still has exactly one surface tag, but one action may be mapped twice, once per surface, over one shared handler: the user actions are `server` endpoints under `/v1/users/…` for keys and `management` twins under `/v1/auth/users/…` (operations `auth_user.*`) for the console.

> Amended 2026-12-08 by [spec 0031](../0031-cli-core/index.md): "A CLI login" in the surface table is a caller with `Authorization: Bearer orl_…`. It may call `management` endpoints only.

> Amended 2026-12-08 by [spec 0032](../0032-rows-api/index.md): handed row 31 is done. Rows answer a `Page` like every list, and a count is its own endpoint (`row.count`). `PageRequest` and its cursor carry `null` and boolean keys, `ToPage` takes `object?[]`, and the cursor length limit is per call (`WithCursorLimit`, default 1,024, rows 8 KiB). The validation entry codes gain `read_only` (a field the caller may not send). `.WithoutLocation()` marks a `201` that creates many resources and so sends no `Location` (the bulk row insert).

> Amended 2026-12-09 by [spec 0038](../0038-server-transactions/index.md): the validation entry codes gain `step_failed`, the one entry `steps[i]` a server transaction step's problem carries when it has no field of its own.

> Amended 2026-12-08 by [spec 0033](../0033-agent-tokens/index.md): a dry run only agent token is refused with `403` `agent_token.dry_run_only` on any change sent without `Orvano-Dry-Run: true`, never turned into a dry run by `Identify`. An agent token calls a `management` endpoint only when it carries `.AllowsAgents(...)`.

> Amended 2026-12-09 by [spec 0035](../0035-mcp-server-v0/index.md): `/mcp` is a second route outside `/v1`. The outer `/mcp` request passes only stages 1 to 5 and the Ai module's `/mcp` gate (an `Identify` stage that acts only on `/mcp`); each tool call then runs as an in process `/v1` request through every stage.

> Amended 2026-12-09 by [spec 0039](../0039-read-only-sql-console/index.md): `sql_query.run` (`POST /v1/db/sql`) joins refresh and the CLI login start and exchange as an endpoint marked `.IgnoresIdempotencyKey()`: the header is accepted and ignored, and nothing is stored.

> Amended 2026-12-10 by [spec 0042](../0042-realtime-connection-events/index.md): a second kind of `/v1` route with no JSON answer: `realtime.connect` (`GET /v1/realtime`) answers `101` and upgrades to a WebSocket, marked `x-orvano-websocket` in the contract; its protocol is exported to `contract/realtime.yaml`.

> Amended 2026-12-10 by [spec 0043](../0043-storage-permissions-signed-urls/index.md): a fourth rate limit tier, `files` (`Api:RateLimits:FileUrls`, default 1,200 a minute per address), for endpoints marked `.UsesFileRateLimit()` (only `file.serve`); such a request never counts in the anonymous tier, and a forwarding key never applies to it.

## Summary

This spec builds the rules every `/v1` endpoint follows, once, in one shared pipeline, so that people and coding agents get the same behaviour everywhere. Every error has the same shape with a stable `code` and a `hint`, every list pages the same way, any changing call can be retried safely with an `Idempotency-Key` (a caller chosen label that makes a repeat harmless), and any changing call can be tried as a dry run (run it, see what would happen, change nothing). An endpoint gets all of this by being mapped into the `/v1` group; its author writes nothing for it. For building, this means new shared types in `Orvano.Wire`, a set of middlewares in `Orvano.Infrastructure`, one new table in `core`, small changes to the outbox writer and the two commit points, and six docs pages.

## Requirements

**User stories**:
- As a coding agent calling the API, I want every error to carry a stable `code`, a `hint` and a `request_id`, so that I can fix my call from the response alone.
- As a developer on a flaky network, I want to send the same changing request twice with one `Idempotency-Key` and get one change, so that a retry is always safe.
- As an agent about to change something, I want `Orvano-Dry-Run: true` to show me the result and the events without changing anything, so that I can check before I act.
- As a self hoster, I want sane rate limits and security headers with no setting to fill in, so that a fresh server is not wide open.
- As a contributor adding an endpoint, I want the rules applied for me and a test that fails when I break one, so that I only write my feature.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: Every error response the host sends, except the console's HTML `404` page, is `application/problem+json` with exactly the fields `type`, `title`, `status`, `code`, `detail`, `hint`, `docs_url` and `request_id`, plus `errors` only where this spec says so. `type` is `https://orvano.dev/errors/<code>`. `request_id` equals the response's `Orvano-Request-Id` header. An unknown path answers `404` `route.not_found`. A known path with the wrong method answers `405` `route.method_not_allowed` with an `Allow` header. An unhandled exception answers `500` `internal.error`, and the body holds no exception text, type name or stack.
- **AC-2**: Every `code` is `<area>.<reason>`, both parts lowercase `snake_case`, and comes from an `ErrorDefinition` that fixes its status and title. Startup stops when two definitions share a code or a code breaks the grammar. Writing a problem whose code is not registered answers `500` `internal.error`. The platform codes in the table under *Errors* exist with those statuses. `id.invalid` and `id.wrong_type` keep the texts of spec 0005 and gain `docs_url` and `request_id`. The console's `console_not_built` becomes `console.not_built` and goes through the same writer.
- **AC-3**: Every response from the host carries `Orvano-Request-Id` with a fresh `req_` ID. A request ID sent by the caller is ignored. Every log line written during the request carries `request_id`, and the request's trace span carries `orvano.request_id`. `ITenantContext.RequestId` and `ClientIp` hold the request's values, so an audit row written during the request stores both.
- **AC-4**: The client IP is the direct peer's address, unless that peer is inside `Api:TrustedProxies`, in which case it is read from `X-Forwarded-For`, going back at most `Api:ForwardLimit` hops. The default trusted list is loopback and the private ranges, so the Compose stack reports the real caller with no setting. A request from an address outside the list cannot change its IP with the header. Amended by spec 0026: at stage 6 a forwarding key (`Orvano-Forwarding-Key`, a key holding only `auth.forward_client_ip`) may replace the client IP with `Orvano-Client-Ip` on a `client` or `server` call in its project; both join the documented request headers, and neither is a CORS allowed header.
- **AC-5**: JSON responses use `snake_case` field names, write every field including those that are `null`, write enums as lowercase `snake_case` strings, write IDs as prefixed strings, and write every timestamp as UTC with six fraction digits and a `Z` (`2026-11-29T15:04:05.123456Z`). A timestamp in a request must carry an offset or `Z`.
- **AC-6**: Under `/v1`, a body the endpoint cannot read answers as follows. A body that is not JSON by content type answers `415` `request.unsupported_media_type`. A body over `Api:MaxJsonBodyBytes` (default 1 MiB) answers `413` `request.too_large`. An empty body where one is required, or JSON that does not parse, answers `400` `request.invalid` (a parse error gives the line and position in `detail`). A field the endpoint does not know answers `400` `request.unknown_field` with every unknown field in `errors`, and a `hint` that names the closest known field or lists the allowed ones. A field of the wrong type, or `null` where it is not allowed, answers `400` `request.validation_failed` with one `errors` entry whose code is `invalid_type`. A required field that is missing answers `400` `request.validation_failed` with one `required` entry per missing field. No response repeats the body's values.
- **AC-7**: Request rules written as data annotation attributes on request types and handler parameters are checked before the handler runs. A request that breaks any rule answers `400` `request.validation_failed`, and `errors` lists every failure at once (up to 100). Each entry has `in` (`body`, `query`, `path` or `header`), `field` (the wire name, such as `items[2].email`), `code` (from the fixed list under *Validation*) and `detail`. The handler does not run.
- **AC-8**: A convention test reads the host's endpoint list and fails for any `/v1` endpoint that has no surface tag (`client`, `server` or `management`), uses a method other than `GET`, `POST`, `PATCH` or `DELETE`, has a literal path segment or a route or query parameter name that is not `snake_case`, or takes a JSON body on `GET` or `DELETE`. The test also proves it catches a bad endpoint mapped on purpose.
- **AC-9**: A create answers `201` with the new resource as the body and its address in `Location`. A delete answers `204` with no body. An update is `PATCH` with merge semantics: a field left out stays as it is, a field sent as `null` is cleared, and the response is the full resource. `application/json` and `application/merge-patch+json` are both accepted on `PATCH`.
- **AC-10**: A list answers `{ "data": [...], "next_cursor": "..." }`, with `next_cursor` `null` on the last page. `limit` defaults to 50 and must be 1 to 200; anything else answers `400` `pagination.limit_invalid`. Walking a list by cursor returns every row once and in a fixed order, also when rows are added while walking. A cursor that does not decode, or is used with a different path, filter or sort than the one that made it, answers `400` `pagination.cursor_invalid`.
- **AC-11**: A `POST`, `PATCH` or `DELETE` under `/v1` that carries `Idempotency-Key` and answers `2xx` is saved. Sending the same request again with the same key within 24 hours returns the saved status, body, `Content-Type` and `Location`, adds `Idempotency-Replayed: true`, and does not run the handler. Without the header nothing is stored. The header is ignored on `GET`, on `HEAD`, outside `/v1` and in a dry run. A key that is empty, longer than 255 characters or holds anything but visible ASCII answers `400` `idempotency.key_invalid`.
- **AC-12**: The same key with a different method, path, query or body answers `422` `idempotency.key_reused`. The same key while the first request is still running answers `409` `idempotency.in_progress` with `Retry-After: 1`. When a request with a key ends without `2xx` and its change did not commit, the key is free again: the caller may send a corrected request with the same key. Two signed in callers, or two anonymous callers from different addresses, may use the same key text without affecting each other.
- **AC-13**: A change is never applied twice for one key. The key is marked inside the same database transaction as the change. When the process stops after that commit and before the response is saved, a retry answers `409` `idempotency.response_unavailable`, and the handler does not run. When the process stops before the commit, the claim goes stale after `Api:Idempotency:ClaimLock` and a retry runs the handler. A slow first request whose claim was taken over cannot commit: its transaction fails.
- **AC-14**: A saved response never holds its body when the endpoint is marked as returning a secret, when the caller is anonymous, or when the body is larger than `Api:Idempotency:MaxStoredBodyBytes`. A retry then answers `409` `idempotency.response_unavailable` with a `hint` that says why, and the handler does not run.
- **AC-15**: A key is forgotten 24 hours (`Api:Idempotency:Retention`) after it was first used: the same key then counts as new. A background sweep deletes expired rows from `core.idempotency_keys`.
- **AC-16**: A `POST`, `PATCH` or `DELETE` under `/v1` with `Orvano-Dry-Run: true` runs the real handler and answers `200` with `Orvano-Dry-Run: true` and the body `{ "dry_run": true, "status": <the status the real call would send>, "result": <the body it would send, or null>, "effects": { "events": [...], "sql": [...], "files": [...] } }`. `events` lists the type and payload of every outbox event the handler wrote. Afterwards the database holds none of it: no changed row, no outbox row, no audit row, no idempotency row. A dry run that fails answers the same problem the real call would. The header is ignored on `GET` and `HEAD`. A value other than `true` or `false` answers `400` `dry_run.invalid`.
- **AC-17**: A transaction that wrote an outbox event during a dry run cannot commit, whatever code path tries: Postgres refuses the commit with SQLSTATE `OR002`, the response is `500` `internal.error`, and nothing is applied. The two shared commit points (the tenant transaction and EF Core) roll back in a dry run without an error.
- **AC-18**: Every response under `/v1` carries `RateLimit-Limit`, `RateLimit-Remaining` and `RateLimit-Reset` (whole seconds until the window ends). A caller over its limit gets `429` `rate_limit.exceeded` with `Retry-After` and `RateLimit-Remaining: 0`, and the handler does not run. Callers are counted apart: an anonymous caller by IP (an IPv6 address by its `/64`), a signed in caller by actor type and ID. The defaults per minute are 120 anonymous, 600 for a user or an account, 3000 for an API key or an agent. `/healthz`, `/readyz` and `/console` are never limited. `Api:RateLimits:Enabled=false` turns limiting and its headers off.
- **AC-19**: Every response outside `/console` carries `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'` and `Cache-Control: no-store`, each only when the endpoint did not set that header itself. Over HTTPS on a host other than localhost it also carries `Strict-Transport-Security: max-age=31536000`, unless `Api:Hsts` is `false`. No response carries a `Server` header from `orvano`.
- **AC-20**: Every setting under `Api` is optional and checked at startup. A bad value (a trusted proxy that is not an address range, a limit of zero, a `DocsBaseUrl` that is not an absolute `http` or `https` URL) stops startup with an error that names the setting. `deploy/compose.yaml`, `deploy/.env.example` and the AppHost need no change.
- **AC-21**: `deploy/smoke-test.sh` calls an unknown `/v1` path through Caddy and checks the `404` problem body, the `Orvano-Request-Id` header, the rate limit headers and the security headers (not the `Server` header: Caddy adds its own). `dotnet publish cli/Orvano.Cli -c Release -r <rid>` still succeeds with no trim or AOT warning. The existing test suites still pass.
- **AC-22**: The docs site gains an "API" sidebar group with `/docs/api/overview/`, `/docs/api/errors/`, `/docs/api/pagination/`, `/docs/api/idempotency/`, `/docs/api/dry-runs/` and `/docs/api/rate-limits/`. The errors page has an element whose `id` equals each platform code. Since spec 0007 the list is generated from `contract/errors.yaml`, and a docs Playwright test fails when a code has none. Three compiled samples are shown through `<Sample>`: `handle-problem.ts`, `safe-retry.ts` and `page-through.ts`.

## Decision

**Chosen option**: Option 1: one shared pipeline that every endpoint passes through

All the rules live in `Orvano.Infrastructure` as one ordered pipeline plus one `/v1` route group, so an endpoint follows them by being mapped there, and convention tests fail an endpoint that breaks one.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`)

Where this spec and the `dotnet-webapi` skill differ, this spec wins: errors go through `ProblemWriter`, never `TypedResults.Problem` or `ValidationProblem`, and validation is the Orvano filter, not `AddValidation`.

Your answers, fixed as requirements:

- **Lists**: `{ "data": [...], "next_cursor": ... }`. A single resource is the bare object.
- **Paths**: `snake_case` segments (`/v1/api_keys`).
- **Updates**: `PATCH` with merge semantics. No `PUT`.
- **Unknown request fields**: rejected with a hint.
- **Field errors**: all at once, in an `errors` list with a code per entry.
- **Surface tags**: `client`, `server` and a third tag, `management`.
- **Rate limit headers**: the three plain headers.
- **Rate limits**: per caller in three tiers, 120, 600 and 3000 per minute.
- **Idempotency**: optional, on `POST`, `PATCH` and `DELETE`.
- **Retry safety**: a change never runs twice.
- **Secret responses**: their bodies are never saved.
- **Dry run reply**: an envelope with the result and the effects.
- **Dry run engine**: run for real and roll back; an endpoint with effects outside the database handles those itself.
- **Validation**: an Orvano endpoint filter over standard data annotation attributes. The built in `AddValidation` cannot say which rule failed, so it cannot fill the per field `code`.
- **First slice**: test only endpoints, plus a real `404` through Caddy in the smoke test.
- **Idempotency table**: as shown under *Data model*, with no `project_id` column.
- **Client IP**: trust `X-Forwarded-For` from private ranges by default.
- **References**: none.

Calls made while writing, each with its runner up:

- **Pipeline ownership**: one `UseOrvanoApi()` call owns the order, with two named stages (`Identify`, `Authorize`) that later features fill through DI. Runner up: ordered calls in `Program.cs`, which one moved line breaks without a compile error.
- **Raising errors**: an endpoint returns `ProblemResult`; code that cannot return throws `ApiException`. Both end in one writer. Runner up: exceptions only, which hides an endpoint's failures from its signature.
- **Status for bad request content**: `400` for everything wrong with what was sent, as the design spec's own sample does. `422` is used once, for a reused key. Runner up: `422` for validation.
- **Request ID**: always made by the server. Runner up: accept `X-Request-Id`, which lets a caller forge the ID stored in the audit log. Callers who want their own trail send `traceparent`.
- **Rate limiter**: an Orvano middleware over `System.Threading.RateLimiting` with a small fixed window limiter of its own. Runner up: `UseRateLimiter`, which cannot add headers to a successful response and does not know when a window resets.
- **Accounts** (people signed in to the console or CLI) count in the 600 tier. Runner up: the 3000 tier.
- **Idempotency as middleware**, placed after sign in. Runner up: an endpoint filter, which runs after the body is bound and so cannot hash the raw request.
- **What is saved**: only `2xx`. A failure frees the key. Runner up: save every answer under `500`, which locks a caller's typo to the key for a day.
- **One code for "it ran, but there is no saved body"**: `idempotency.response_unavailable`, for a lost response, a secret, an anonymous caller and an oversized body. Runner up: one code each, four codes for one caller action.
- **Anonymous callers** never have a body saved. Runner up: save it, which would hand a response to anyone who learns the key.
- **Expired keys**: a `BackgroundService` sweep. Runner up: wait for the scheduler of feature 10.
- **Dry run backstop**: a deferred Postgres trigger on `core.outbox_events`. Runner up: a source scan for raw commits, which cannot tell an allowed commit from a stray one.
- **Dry run state reaches the tenant transaction** by making `ITenantDatabase` scoped; tests that resolve it from the root provider move into `CreateAsyncScope()`. Runner up: an optional dry run argument on `BeginAsync`, which every caller would have to remember.
- **Body buffering**: stage 9 reads the whole JSON body into memory, up to the limit, before anything else reads it. The idempotency hash, the JSON failure analysis and the `413` all use that one copy. Runner up: `EnableBuffering`, whose overflow surfaces as an `IOException` that the framework turns into a `400` with no body.
- **Anonymous idempotency scope** includes the caller's address (its `/64` for IPv6), the same key the rate limit uses. Runner up: one shared anonymous scope, where every anonymous caller would collide on a common key text until sign in exists.
- **Dry run status**: always `200`, with the real status in the body. Runner up: mirror the real status, which makes a `201` that created nothing.
- **Cursor**: opaque, not signed, tied to its query by a fingerprint. Runner up: an HMAC signed cursor, which needs a key and protects nothing, since the query checks access again.
- **`limit` out of range** is an error. Runner up: clamp it, which hides a caller's mistake.
- **No `ETag` or `If-Match` in v1.** Two updates to one resource: the last one wins. Runner up: optimistic concurrency now, for no caller that needs it yet.
- **Timestamps**: microseconds, the precision Postgres stores. Runner up: milliseconds, which do not round trip.
- **`docs_url`**: by default the errors page with the code as the anchor; a definition may point to a better page. Runner up: one page per code.
- **Where types live**: shapes a client reads (`Problem`, `ErrorDefinition`, `Page<T>` as a plain shape, the dry run envelope, header names) in `Orvano.Wire`. Everything that touches `HttpContext` or `IResult` (`ErrorDefinition.Problem(...)` as an extension method, `PageRequest`, the cursor fingerprint) and `Optional<T>` (its converter needs reflection) live in `Orvano.Infrastructure`. Wire never references ASP.NET Core (spec 0001).

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, API conventions | `Idempotency-Key` on every `POST` | Optional, on every `POST`, `PATCH` and `DELETE` |
| Design spec, API conventions | Tags `client` and `server` | Adds `management` |
| Design spec, API conventions | List shape and update method not stated | `data` plus `next_cursor`; `PATCH` with merge semantics |
| Spec 0001 | "ASP.NET Core's built in rate limiter" | The same library (`System.Threading.RateLimiting`) under an Orvano middleware |
| Spec 0003 | `console_not_built` | `console.not_built`, with `docs_url` and `request_id` |
| Spec 0005 | `OrvanoExceptionHandler` in `Infrastructure/Errors/`; `request.invalid` keeps the binding's status | Moves to `Infrastructure/Api/Errors/`; each status has its own code |
| Spec 0005 | `TenantContextHolder.Set` sets everything at once | `SetRequest` sets the request ID and IP first; `Set` adds the caller |
| Spec 0005 | `ITenantDatabase` is a singleton | Scoped |
| Spec 0005 | The outbox writer only inserts | It also marks the idempotency key and records dry run events |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Wire/Api/ApiHeaders.cs`, `ApiSurface.cs` | Header names, the two header lists for CORS, the three surface tags |
| `server/src/Orvano.Wire/Errors/` | `Problem`, `FieldError`, `ErrorDefinition`, `PlatformErrors` |
| `server/src/Orvano.Wire/Paging/Page.cs` | `Page<T>` (`data`, `next_cursor`) |
| `server/src/Orvano.Wire/DryRun/DryRunResult.cs` | The dry run envelope |
| `server/src/Orvano.Wire/Json/UtcTimestampConverter.cs`, `OrvanoJsonContext.cs` | The timestamp format; the new types join the context |
| `server/src/Orvano.Contracts/IDryRunContext.cs` | Lets a module ask "is this a dry run" and record an effect |
| `server/src/Orvano.Infrastructure/Api/` | `AddOrvanoApi`, `UseOrvanoApi`, `MapV1`, `ApiOptions`, the pipeline stages |
| `server/src/Orvano.Infrastructure/Api/Errors/` | `ErrorCatalog`, `ProblemWriter`, `ProblemResult`, `ApiException`, `OrvanoExceptionHandler` (moved), the JSON body and status code mappers |
| `server/src/Orvano.Infrastructure/Api/Requests/` | The request context, forwarded headers, security headers and JSON body middlewares; the HTTP JSON options; `Optional<T>` |
| `server/src/Orvano.Infrastructure/Api/Validation/` | `ValidationFilter`, `FieldValidationResult` |
| `server/src/Orvano.Infrastructure/Api/Conventions/` | `WithSurface`, `WithSecretResponse`, `WithErrors`, `ApiResults` |
| `server/src/Orvano.Infrastructure/Api/Paging/` | `PageRequest`, `Cursor` |
| `server/src/Orvano.Infrastructure/Api/Idempotency/` | The middleware, the store, the scoped claim, the sweep service |
| `server/src/Orvano.Infrastructure/Api/DryRun/` | The middleware, `DryRunContext`, the EF Core commit interceptor, `ChangeCommitter` |
| `server/src/Orvano.Infrastructure/Api/RateLimiting/` | The middleware and `WindowLimiter` |
| `server/src/Orvano.Infrastructure/Core/` | `IdempotencyKeyRecord` in `CoreDbContext`; two migrations; the outbox writer changes |
| `server/src/Orvano.Infrastructure/Database/TenantTransaction.cs`, `TenantDatabase.cs`, `DatabaseServiceCollectionExtensions.cs` | Dry run aware commit; scoped registration; the commit interceptor on every context |
| `server/src/Orvano.Infrastructure/Tenancy/TenantContextHolder.cs` | `SetRequest` |
| `server/src/Modules/Orvano.Modules.Projects/Provisioning/ProjectProvisioner.cs` | Commits through `ChangeCommitter` |
| `server/src/Orvano.Host/Program.cs`, `ConsoleFiles/ConsoleFilesEndpoints.cs` | Calls `AddOrvanoApi`, `UseOrvanoApi`, `MapV1`; the console `503` uses `ProblemWriter` |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | Adds the `Orvano.Api` meter |
| `server/tests/` | Unit tests for the pure parts; integration tests with test only endpoints; the convention test |
| `deploy/smoke-test.sh`, `deploy/README.md` | The `/v1` check; a note on `Api:TrustedProxies` and `Api:ForwardLimit` |
| `website/src/content/docs/docs/api/`, `website/samples/typescript/`, `website/astro.config.mjs`, `website/src/components/ErrorCode.astro` | Six pages, three samples, the sidebar group, the anchor component |

### Data model

One new table. The app login gets full rights on it (it is not insert only).

| Column | Type | Notes |
|---|---|---|
| `id` | `uuid`, PK | UUIDv7 made by the app |
| `scope` | `bytea`, required | SHA-256 of the caller (below) |
| `key` | `text`, required | The header value |
| `request_hash` | `bytea`, required | HMAC-SHA256 of the request (below, spec 0009) |
| `state` | `text`, required | `started`, `committed` or `completed`, with a check constraint |
| `claim_token` | `uuid`, required | Changes at every takeover |
| `locked_until` | `timestamptz`, required | A `started` row older than this may be taken over |
| `response_status` | `integer`, null | Set at `completed` |
| `response_headers` | `jsonb`, null | An object with `content_type` and `location`, each a string or `null` |
| `response_body` | `bytea`, null | Null when withheld or when there is no body |
| `body_withheld` | `boolean`, required | Default `false` |
| `created_at` | `timestamptz`, required | |
| `expires_at` | `timestamptz`, required | `created_at` plus the retention |

- Table `core.idempotency_keys`. Unique index on (`scope`, `key`). Index on `expires_at`. No foreign key.
- No `project_id` column, so no project wall: the wall refuses rows with no project, and management calls have none. Every statement on this table filters by `id` or by (`scope`, `key`), except the sweep.

**State transitions** of one key:

```text
(none) -> started      claim
started -> committed   inside the change's transaction, by the outbox writer
started -> completed   2xx with no committed change (the handler changed nothing)
committed -> completed 2xx saved
started -> (none)      the request ended without 2xx; the row is deleted
started -> started     takeover of a stale claim (new claim_token)
any -> (none)          expired and swept, or replaced by a new claim after expires_at
```

The second migration adds the dry run backstop:

```sql
CREATE FUNCTION core.refuse_dry_run_commit() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION 'a dry run tried to commit' USING ERRCODE = 'OR002';
END $$;

CREATE CONSTRAINT TRIGGER outbox_events_dry_run_wall
  AFTER INSERT ON core.outbox_events
  DEFERRABLE INITIALLY DEFERRED
  FOR EACH ROW
  WHEN (current_setting('orvano.dry_run', true) = 'on')
  EXECUTE FUNCTION core.refuse_dry_run_commit();
```

The `WHEN` test runs at insert time, so a normal insert queues nothing. In a dry run the trigger waits until commit, and a rollback never reaches it.

### The pipeline

`UseOrvanoApi()` adds these in this order. Nothing else in `Program.cs` may sit between them.

| # | Stage | What it does |
|---|---|---|
| 1 | Forwarded headers | `UseForwardedHeaders` for `X-Forwarded-For` and `X-Forwarded-Proto`, with `Api:TrustedProxies` and `Api:ForwardLimit` |
| 2 | Request context | Makes the `RequestId`, calls `TenantContextHolder.SetRequest`, opens a log scope with `request_id`, tags the current `Activity` with `orvano.request_id`. In `Response.OnStarting` it sets `Orvano-Request-Id` and the security headers, so they survive the exception handler clearing the response |
| 3 | Exception handler | `UseExceptionHandler` with `OrvanoExceptionHandler` |
| 4 | Status problems | After the rest of the pipeline returns, turns an error response with no body into a problem (below) |
| 5 | Routing | `UseRouting` |
| 6 | `Identify` stage | Empty today. Features 12, 15 and 18 add what reads a session, a key or a token and sets the caller |
| 7 | Rate limit | Under `/v1` only. Sets its three headers in `Response.OnStarting`, so a later exception does not remove them |
| 8 | `Authorize` stage | Empty today. Later features add what refuses a caller |
| 9 | JSON body | Under `/v1`, for a request with a body and an endpoint with no `IRequestSizeLimitMetadata` of its own: refuses a `Content-Length` over `Api:MaxJsonBodyBytes` with `request.too_large`; else reads the whole body into memory, stopping with `request.too_large` once it passes the limit (a chunked body), and puts that copy in `Request.Body` |
| 10 | Dry run | Under `/v1`, on `POST`, `PATCH`, `DELETE` |
| 11 | Idempotency | Under `/v1`, on `POST`, `PATCH`, `DELETE`, when the header is present and this is not a dry run |
| 12 | The endpoint | With the validation filter that `MapV1` adds |

- A stage is added with `services.AddApiStage(ApiStage.Identify, app => ...)` or `ApiStage.Authorize`. Stages run in registration order. Tests use this to set a caller from a test header.
- The rate limit sits before `Authorize` so that a refused caller still counts.
- `MapV1()` is an extension on `IEndpointRouteBuilder` that returns a `/v1` route group with the validation filter, and maps into it any endpoints registered with `AddV1Endpoints`. `Program.cs` becomes `var v1 = app.MapV1(); v1.MapProjectsEndpoints();`, and a module maps paths relative to the group.
- "Under `/v1`" means the path is `/v1` or starts with `/v1/`.
- `Program.cs` calls `UseOrvanoApi()` before anything else that answers requests, then maps the health endpoints, `MapConsoleFiles` and `MapV1`, in that order. So health and console responses also carry `Orvano-Request-Id`.
- `services.AddV1Endpoints(Action<RouteGroupBuilder> map)` registers extra endpoints that `MapV1()` maps into the group after the modules. The integration tests use it to put test endpoints behind the real pipeline. An `IStartupFilter` cannot do that, because it runs ahead of `UseOrvanoApi`.

### Errors

`Problem` (in `Orvano.Wire`): `Type`, `Title`, `Status`, `Code`, `Detail`, `Hint`, `DocsUrl`, `RequestId` (a `RequestId`), `Errors` (a list of `FieldError`, or null). `errors` is the one field left out of the JSON when null. `FieldError`: `In`, `Field`, `Code`, `Detail`.

`ErrorDefinition` (in `Orvano.Wire`): `Code`, `Status`, `Title`, `Description` (one to three sentences on when the code is sent, required since spec 0007), `DefaultHint`, `DocsPath` (null for the default). A module declares its definitions as static fields and registers them with `services.AddErrors(...)`. `ErrorCatalog` checks the grammar `^[a-z][a-z0-9_]*\.[a-z][a-z0-9_]*$` and uniqueness when the host starts, and exposes the full list (feature 9 writes `errors.yaml` from it).

- `docs_url` is `Api:DocsBaseUrl` plus `DocsPath`, or plus `/docs/api/errors/#<code>` when `DocsPath` is null.
- An endpoint fails with `return definition.Problem(detail, hint)`, an extension method in `Orvano.Infrastructure.Api.Errors` that returns a `ProblemResult` (an `IResult`). Code that cannot return throws `new ApiException(definition, detail, hint)`. A null `hint` means the definition's default. Every problem has a `hint` that is not empty.
- `PlatformErrors.ValidationFailed.Problem(params FieldError[])` is how a handler reports a field that a value object refused.
- `detail` and `hint` never repeat a header value, a secret, or more of a sent value than its field name. The ID rules of spec 0005 stand.
- `ProblemWriter` is the only code that writes a problem body. It writes through `OrvanoJsonContext`, and takes optional extra headers (`Retry-After`, `Allow`, `WWW-Authenticate`), which `ProblemResult` and `ApiException` can carry.

Platform codes (`PlatformErrors`):

| Code | Status | Title | When |
|---|---|---|---|
| `request.invalid` | 400 | Invalid request | JSON that does not parse; a route, query or header value of the wrong type; a missing body |
| `request.unknown_field` | 400 | Unknown field | The body has a field the endpoint does not know |
| `request.validation_failed` | 400 | Validation failed | One or more fields break a rule |
| `request.timeout` | 408 | Request timeout | The body arrived too slowly (`BadHttpRequestException` with 408) |
| `request.too_large` | 413 | Request too large | The body is over the limit |
| `request.unsupported_media_type` | 415 | Unsupported media type | The body is not JSON |
| `route.not_found` | 404 | Route not found | No route matches the path |
| `route.method_not_allowed` | 405 | Method not allowed | The path exists, the method does not |
| `auth.required` | 401 | Sign in required | Defined here, raised by features 12, 15 and 18, with `WWW-Authenticate: Bearer` |
| `auth.forbidden` | 403 | Not allowed | Defined here, raised by later features |
| `id.invalid`, `id.wrong_type` | 400 | As in spec 0005 | As in spec 0005 |
| `pagination.limit_invalid` | 400 | Invalid limit | `limit` is not a whole number from 1 to 200 |
| `pagination.cursor_invalid` | 400 | Invalid cursor | The cursor does not decode or belongs to another query |
| `idempotency.key_invalid` | 400 | Invalid idempotency key | Empty, too long, not visible ASCII, or sent twice |
| `idempotency.key_reused` | 422 | Idempotency key reused | Same key, different request |
| `idempotency.in_progress` | 409 | Request in progress | Same key, first request still running, or this request lost its claim |
| `idempotency.response_unavailable` | 409 | Response not available | The first request made its change, but no body can be replayed |
| `dry_run.invalid` | 400 | Invalid dry run header | The value is not `true` or `false` |
| `rate_limit.exceeded` | 429 | Too many requests | The caller is over its limit |
| `service.unavailable` | 503 | Service unavailable | `DatabaseNotReadyException`, or the database cannot be reached for an idempotency claim. Sends `Retry-After: 5` |
| `internal.error` | 500 | Internal error | Anything unhandled. `detail` is "Something went wrong on the server." and `hint` is "Retry the request. If it keeps failing, give the request_id to whoever runs this server." |
| `console.not_built` | 503 | Console not built | As in spec 0003 |

**`OrvanoExceptionHandler`** maps, in this order, and always returns `true`. `AddProblemDetails()` stays registered, because `UseExceptionHandler()` without a path needs `IProblemDetailsService`, but its own writer is never reached. An aborted request never reaches the handler: the framework answers it with `499` first.

1. `ApiException`: its definition, detail, hint and extra headers.
2. `BadHttpRequestException` whose endpoint has an ID parameter that fails to parse: `id.wrong_type` or `id.invalid`, as today.
3. `BadHttpRequestException` with an inner `JsonException`: the JSON body rules below.
4. Any other `BadHttpRequestException`: `request.timeout` for 408, `request.too_large` for 413, `request.unsupported_media_type` for 415, else `request.invalid`.
5. `DatabaseNotReadyException`: `service.unavailable`.
6. `IdempotencyClaimLostException`: `idempotency.in_progress`.
7. A `PostgresException` with SQLSTATE `OR002`, found by walking inner exceptions: `internal.error`, logged at `Critical` as "A dry run tried to commit."
8. Anything else: `internal.error`, logged at `Error` with the exception.

**Status problems** (stage 4): after the rest of the pipeline returns, when the response has not started, its status is 400 or higher and it has no content type, it writes the problem for that status: 401 `auth.required`, 403 `auth.forbidden`, 404 `route.not_found` (`detail` "No route matches <METHOD> <path>."), 405 `route.method_not_allowed` (keeping the `Allow` header routing set). Any other such status is a bug: it is logged at `Error` and answered as `internal.error`. Paths under `/console` are skipped, because the console serves its own `404` page. So is an aborted request (`RequestAborted` cancelled, or status `499`).

### JSON rules

HTTP JSON options, set once in `AddOrvanoApi` through `ConfigureHttpJsonOptions`:

- `PropertyNamingPolicy` and `DictionaryKeyPolicy`: `SnakeCaseLower`. `PropertyNameCaseInsensitive`: `false`.
- `DefaultIgnoreCondition`: `Never`.
- `UnmappedMemberHandling`: `Disallow`.
- `RespectNullableAnnotations` and `RespectRequiredConstructorParameters`: `true`.
- `NumberHandling`: `Strict`. `AllowTrailingCommas`: `false`. `ReadCommentHandling`: `Disallow`.
- Converters: `UtcTimestampConverter` for `DateTimeOffset`, a `SnakeCaseLower` string converter for enums, and the `Optional<T>` converter factory.
- `TypeInfoResolverChain`: `OrvanoJsonContext.Default` first, then `DefaultJsonTypeInfoResolver`. The server may use reflection; `Orvano.Wire` may not.
- `DateTime` is not allowed in a request or response type. The convention test fails a `/v1` endpoint whose body or response type has a `DateTime` property.

`UtcTimestampConverter` writes `yyyy-MM-ddTHH:mm:ss.ffffffZ` after converting to UTC. It reads any ISO 8601 date and time that carries `Z` or an offset, and throws `JsonException` otherwise.

**JSON body failures.** Stage 9 holds the whole body in memory, so it can be read again. When binding the body throws a `JsonException`, with `T` the endpoint's body type (from `IAcceptsMetadata.RequestType`):

1. Parse the buffered body with `JsonDocument`. If that fails: `request.invalid`, `detail` "The body is not valid JSON (line <n>, position <n>).", from the `JsonException`'s zero based `LineNumber` and `BytePositionInLine`, each plus 1. Amended 2027-01-01: text nobody can read, half of a surrogate pair in a `\u` escape or bytes that are not UTF-8, in any string or name, is JSON that does not parse too: `request.invalid`.
2. Else walk the document against the `JsonTypeInfo` of `T` (from the HTTP JSON options), through nested objects and arrays, and collect every property name that the type at that place does not have. An `Optional<T>` property is walked as its inner `T`. A dictionary, `JsonElement`, `JsonNode` or `object` property is not walked. If any: `request.unknown_field`. `detail` names the first. `errors` holds one entry per unknown field (`in` `body`, `field` the path, `code` `unknown_field`). The `hint` is "Did you mean '<name>'?" when a known field of that object is within an edit distance of 2 of the first unknown field (the smallest distance wins, then ordinal order), else "Allowed fields: <up to 20 names>."
3. Else walk it again and collect every missing property that is required: `JsonPropertyInfo.IsRequired`, or a constructor parameter with no default value. If any: `request.validation_failed` with one entry each: `in` `body`, `field` the path, `code` `required`, `detail` "This field is required."
4. Else: `request.validation_failed` with one entry: `in` `body`, `field` the `JsonException.Path` without its leading `$.`, `code` `invalid_type`, `detail` "This field has the wrong type or may not be null."

An empty body where one is required (the buffered body has zero bytes) is `request.invalid` with `detail` "A JSON body is required."

### Validation

`ValidationFilter` is an endpoint filter that `MapV1` adds to the group. For each handler argument:

- A simple parameter (route, query, header) with attributes on the parameter itself: run each `ValidationAttribute` against its value. `in` is `path`, `query` or `header`; `field` is the wire name from the binding attribute's `Name`.
- A body object, or an `[AsParameters]` object: walk its public properties. `field` is the JSON name from the `JsonTypeInfo` (body) or the binding name (`[AsParameters]`).
  - An `Optional<T>` property that is not set is skipped. When set, the rules apply to its inner value.
  - `[Required]` on a null value adds `required` and skips that property's other rules.
  - Then every other `ValidationAttribute` on the property.
  - A nested object is walked the same way (`address.city`). A collection of objects is walked per item (`items[2].email`). The depth stops at 32.
  - Last, when the object implements `IValidatableObject`, `Validate` runs. Each result becomes an entry: `field` from the first of `MemberNames` (empty for the whole body), `code` from `FieldValidationResult.Code` when the result is that type, else `invalid`.
- Reflection results are cached per type. The filter stops collecting at 100 entries.

| Attribute | `code` | `detail` |
|---|---|---|
| `Required` | `required` | "This field is required." |
| `StringLength`, `MaxLength`, `Length` (over the maximum) | `too_long` | "Must be at most <n> characters." (or "items" for a collection) |
| `StringLength`, `MinLength`, `Length` (under the minimum) | `too_short` | "Must be at least <n> characters." (or "items") |
| `Range` | `out_of_range` | "Must be between <min> and <max>." |
| `RegularExpression`, `EmailAddress`, `Url`, `Phone`, `Base64String` | `invalid_format` | "Is not in the expected format." |
| `AllowedValues`, `DeniedValues`, `EnumDataType` | `invalid_value` | "Is not one of the allowed values." |
| Any other | `invalid` | The attribute's own `FormatErrorMessage(field)` |

Field codes used by this spec: `required`, `too_long`, `too_short`, `out_of_range`, `invalid_format`, `invalid_value`, `invalid_type`, `unknown_field`, `invalid`. A feature may add its own through `FieldValidationResult`.

When any entry exists the filter returns `request.validation_failed` with `detail` "<n> field(s) failed validation." and the default hint "Fix every entry in errors and send the request again."

### Endpoint conventions

- **Surface**: `.WithSurface(ApiSurface.Client | Server | Management)`, exactly one per endpoint. Later features enforce it:

  | Tag | Callable with | In which SDK |
  |---|---|---|
  | `client` | A user token, an API key, an agent token | Client and server SDKs |
  | `server` | An API key, an agent token | Server SDKs only |
  | `management` | An account session, a CLI login (`Authorization: Bearer orl_…`, spec 0031), an agent token | None. Console, CLI and MCP only |

- **Names**: literal path segments match `^[a-z][a-z0-9_]*$`. A route or query parameter sets its wire name with `[FromRoute(Name = "project_id")]` or `[FromQuery(Name = "...")]`, and that name is `snake_case`.
- **Methods**: `GET`, `POST`, `PATCH`, `DELETE`. `GET` and `DELETE` take no JSON body.
- **Create**: `ApiResults.Created(location, resource)` gives `201`, `Location` and the body, as a typed `Created<T>`. `location` is a path that starts with `/v1/`.
- **Delete**: `ApiResults.NoContent()` gives `204`, as a typed `NoContent`.
- **Contract** (spec 0007): `.WithName("<group>.<method>")` (lowercase `snake_case`, unique), `.WithSummary(...)`, a typed result (or `.Produces<T>()`) that describes the success response, named request and response types, and `Page<T>` exactly when the endpoint takes `PageRequest`. Never `ExcludeFromDescription()`. The convention test and the contract export fail otherwise.
- **Update**: a `PATCH` request type declares each field as `Optional<T>`. `Optional<T>` is a struct with `HasValue` and `Value`; its converter sets `HasValue` for any present field, including `null`. A nested object is replaced as a whole unless its own type uses `Optional<T>`. `Optional<T>` is used only in `PATCH` request types. A field that may be cleared is declared `Optional<T?>` (for example `Optional<string?>`), because `RespectNullableAnnotations` refuses `null` for `Optional<string>`.
- **Secrets**: an endpoint whose response holds a secret that is shown once adds `.WithSecretResponse()`.
- **Declared errors**: `.WithErrors(definition, ...)` lists the codes an endpoint can answer, for the contract (feature 9). The platform codes are implied.
- **Dry run and the response**: build the response from what the handler already holds, before the commit point. After the commit point a dry run has rolled the data back, so a fresh query would find nothing.
- **Effects outside Postgres**: before touching anything Postgres cannot roll back (a file, an outside HTTP call, a container), check `IDryRunContext.Active`. When it is `true`, skip the effect and record it with `RecordFile` or `RecordSql`.

### Pagination

- `PageRequest` (in `Orvano.Infrastructure`) is a handler parameter with a static `BindAsync(HttpContext, ParameterInfo)`. It reads the query values `limit` and `cursor` as text. `limit` defaults to 50 (`PageRequest.DefaultLimit`) and must be a whole number from 1 to 200 (`PageRequest.MaxLimit`); anything else throws `ApiException` with `pagination.limit_invalid`. These are constants, not settings, because they are part of the contract. No data annotation goes on `limit`, so the validation filter never sees it.
- `BindAsync` also computes the request's fingerprint and decodes `cursor`. `PageRequest.Limit` is the limit, and `PageRequest.After` is the decoded sort keys as `JsonElement[]`, or null on the first page.
- Every list has a total order that ends with `id`. The default order is newest first by `id`, since IDs sort by creation time. An endpoint may offer other sorts; each still ends with `id`.
- The handler fetches `Limit + 1` rows with a keyset condition built from `After` (a `WHERE` on the sort values, never `OFFSET`). `pageRequest.ToPage(rows, row => keys)` drops the extra row and returns a `Page<T>` whose `next_cursor` encodes the last row kept, or `null`. `Page<T>` in `Orvano.Wire` is only the shape (`Data`, `NextCursor`).
- A cursor is base64url (no padding) of the UTF-8 JSON `{"v":1,"f":"<fingerprint>","k":[<sort key values of the last row>]}`. Key values are JSON strings or numbers; an ID is its prefixed string, a timestamp its wire form. Only what JSON itself needs is escaped, so a cursor for the longest file name fits in a request line (2026-12-31).
- The fingerprint is the first 16 hex characters of the SHA-256 of the request path as sent (so route values count), a line break, and every query pair except `limit` and `cursor` (in any case, 2026-12-31), sorted by name then value and joined with `&`.
- `BindAsync` refuses a value over 1024 characters, bad base64url, bad JSON, a `v` other than 1, or a wrong fingerprint. The handler refuses a number or kind of keys it did not expect. All of these are `pagination.cursor_invalid` with the hint "Start again without cursor."
- No total count is returned.

### Request ID, client IP and security headers

- `TenantContextHolder.SetRequest(RequestId requestId, IPAddress? clientIp)` sets those two values once; a second call throws. `Set(actor, organizationId, projectId, clientIp, requestId)` stays for jobs and tests, and throws when it is given a `clientIp` or `requestId` after `SetRequest` ran. `IsSet` still means "the caller is set".
- Forwarded headers: `ForwardedHeaders.XForwardedFor | XForwardedProto`, `ForwardLimit` from `Api:ForwardLimit`. `KnownProxies` and `KnownIPNetworks` are cleared, then filled from `Api:TrustedProxies`. `ApiOptions.TrustedProxies` starts empty and the defaults are applied only when the bound list is still empty, because the configuration binder appends to a list that already has items. The client IP is `HttpContext.Connection.RemoteIpAddress` after this stage, with an IPv4 address mapped into IPv6 turned back into IPv4.
- Security headers are added in `Response.OnStarting`, each only when the response does not already have that header. Paths under `/console` are skipped; spec 0003 owns those.
- HSTS is added when `Request.IsHttps` is true after forwarded headers, the host is not `localhost` or a loopback address, and `Api:Hsts` is `true`. It has no `includeSubDomains` and no `preload`.
- `AddOrvanoApi` sets Kestrel's `AddServerHeader` to `false`.

### Rate limits

- One middleware (stage 7) over `PartitionedRateLimiter.Create<HttpContext, string>`. Each partition holds a `WindowLimiter`, a small `RateLimiter` subclass: a fixed window that starts at the partition's first request and lasts `Api:RateLimits:Window`. Its lease carries the limit, the permits left and the time until the window ends, also on success. Its `IdleDuration` is `null` while a window is open, and the time since the window ended after that, so `PartitionedRateLimiter` drops a partition only once its window is over. Time comes from `TimeProvider`.
- Partition key and limit:

  | Caller | Key | Limit setting |
  |---|---|---|
  | No caller set | `ip:<address>`, an IPv6 address cut to its first 64 bits | `Api:RateLimits:Anonymous` |
  | Actor type `user` or `account` | `<actor type>:<actor ID>` | `Api:RateLimits:User` |
  | Actor type `api_key` or `agent` | `<actor type>:<actor ID>` | `Api:RateLimits:Server` |
  | Actor type `system` | `system:-` | `Api:RateLimits:Server` |

  The caller is read from `TenantContextHolder` (`IsSet`, then `Actor`). An unknown client IP uses the key `ip:unknown`.
- `RateLimit-Reset` and `Retry-After` are the seconds until the window ends, rounded up, at least 1. The three `RateLimit-*` headers are set in `Response.OnStarting`. The `429` `detail` is "This caller may send <n> requests per <s> seconds.", with the window in whole seconds.
- Counters live in memory, per process. v1 runs one `orvano` process (spec 0001).
- Replays and dry runs count like any request.

### Idempotency

Stage 11 runs when the method is `POST`, `PATCH` or `DELETE`, the path is under `/v1`, `Idempotency-Key` is present and the request is not a dry run.

**Key**: exactly one header value, 1 to 255 characters, each from `!` to `~`. Else `idempotency.key_invalid`.

**Scope**: SHA-256 of the UTF-8 text `<actor type>\n<actor ID>\n<project ID>`, Actor and project come from `TenantContextHolder`. When no caller is set, the actor type is `anonymous` and the actor ID is the address's rate limit key (`ip:<address>`, an IPv6 address cut to its `/64`). For `system` the actor ID is `-`. The project ID is the prefixed ID or `-`.

**Request hash**: HMAC-SHA256, keyed by the request hash key derived from the current master key (spec 0009), of the method, a line break, the path, a line break, the raw query string, a line break, then the buffered body bytes. For an endpoint that stage 9 did not buffer, the `Content-Length` header text takes the place of the body.

**Claim**, on a pooled app login connection, each statement on its own, with a 5 second command timeout (a timeout answers `idempotency.in_progress`; a connection failure or `DatabaseNotReadyException` answers `service.unavailable`; in both cases the handler does not run):

1. `INSERT ... ON CONFLICT (scope, key) DO NOTHING` with `state` `started`, a new `claim_token`, `locked_until` now plus `ClaimLock`, `expires_at` now plus `Retention`. One row inserted: claimed, go to *Run*.
2. Else read the row by (`scope`, `key`):
   - Gone: back to step 1. After three rounds: `idempotency.in_progress`.
   - `expires_at` in the past: delete it by `id` where `expires_at` is still in the past, back to step 1.
   - `request_hash` differs: `idempotency.key_reused`.
   - `completed`: replay, or `idempotency.response_unavailable` when `body_withheld`.
   - `committed`: `idempotency.response_unavailable`.
   - `started` and `locked_until` in the future: `idempotency.in_progress` with `Retry-After: 1`.
   - `started` and `locked_until` in the past: take over with `UPDATE ... SET claim_token = <new>, locked_until = <now plus ClaimLock> WHERE id = <id> AND state = 'started' AND claim_token = <the token read> AND locked_until <= <now>` (the last check since 2026-12-31: a claim renewed since the read is not taken). One row: claimed. No row: back to step 2.

Every "now" and "in the past" above is one `TimeProvider.GetUtcNow()` read per request, sent as a parameter. No statement uses SQL `now()`, so tests can move the clock.

**Run**: the claim (row `id` and `claim_token`) goes into a scoped `IdempotencyClaim`. The middleware wraps the response body in a stream that copies up to `MaxStoredBodyBytes`, then calls the next stage.

**Mark**, inside `OutboxWriter.WriteAsync`, after its insert, when the scope has a claim and this transaction has not been marked yet: `UPDATE core.idempotency_keys SET state = 'committed' WHERE id = $1 AND claim_token = $2 AND state IN ('started', 'committed')` on the caller's connection and transaction. No row updated means the claim was taken over: throw `IdempotencyClaimLostException`, which fails the transaction. A handler that changes state without an outbox event (none should) calls `IdempotencyClaim.MarkCommittedAsync(connection, transaction)` itself.

**Finish**. When the next stage throws, the request counts as failed whatever `Response.StatusCode` says: the delete below runs, the original response stream is put back, and the exception is thrown again for the exception handler. When it returns:

- Status `2xx`: `UPDATE ... SET state = 'completed', response_status, response_headers, response_body, body_withheld WHERE id = $1 AND claim_token = $2`. The body is withheld (stored as null, `body_withheld` `true`) when the endpoint has `.WithSecretResponse()`, when no caller is set, or when the body passed `MaxStoredBodyBytes`.
- Anything else: `DELETE ... WHERE id = $1 AND claim_token = $2 AND state = 'started'`. A row that reached `committed` stays.
- A failure of either statement is logged at `Warning` and does not change the response.
- The finish step calls an internal `IIdempotencyFaults` (a no op by default) just before its statement. Tests replace it to throw there, or to skip the finish entirely, which is how a crash between the commit and the save is simulated.

**Replay**: the saved status, `Content-Type`, `Location` and body, plus `Idempotency-Replayed: true`. The replay has its own new `Orvano-Request-Id`.

**`idempotency.response_unavailable`**: `detail` "The first request with this key made its change, but its response cannot be replayed." The hint is "The response held a secret that is shown only once. Create a new one if you lost it." for a secret endpoint, and "Read the resource to see the result. Do not send the change again with a new key." otherwise.

**Sweep**: `IdempotencySweepService`, a `BackgroundService`, first awaits `DatabaseReadiness.WaitAsync`, then every `SweepInterval`: `DELETE FROM core.idempotency_keys WHERE id IN (SELECT id FROM core.idempotency_keys WHERE expires_at < $1 LIMIT 1000)`, repeated until fewer than 1000 rows go. A failed run is logged at `Warning` and tried again at the next interval.

### Dry run

Stage 10 runs when the method is `POST`, `PATCH` or `DELETE` and the path is under `/v1`.

- Header `Orvano-Dry-Run`: absent or `false` is a normal call. `true` is a dry run. Both are read in any letter case. Anything else, or more than one value, is `dry_run.invalid`.
- `IDryRunContext` (in `Orvano.Contracts`, scoped): `bool Active`, `void RecordSql(string statement)`, `void RecordFile(string path, string change)` where `change` is `create`, `update` or `delete`. Outside a request it is never active.
- In a dry run the middleware sets `Active`, buffers the response, and after the next stage:
  - Status `2xx`: writes `200`, `Content-Type: application/json`, `Orvano-Dry-Run: true` and the envelope. `status` is the handler's status. `result` is the handler's body when its content type is JSON, else `null`. `Location` is not sent.
  - Any other status: passes the response through unchanged.
  - The next stage throws: the original response stream is put back and the exception is thrown again, so the caller gets the problem the real call would get.
  - `Orvano-Dry-Run: true` is added in `Response.OnStarting`, so it is on every dry run response, an error included.
- `DryRunResult` (in `Orvano.Wire`): `DryRun` (always `true`), `Status`, `Result` (`JsonElement?`), `Effects` with `Events` (each `Type` and `Payload`), `Sql` (strings) and `Files` (each `Path` and `Change`). The three lists are always present, empty when there is nothing.
- **The outbox writer in a dry run**: before its insert it runs `SELECT set_config('orvano.dry_run', 'on', true)` on the caller's transaction, then inserts as usual, then records the event's type and payload in the context. The audit writer is unchanged.
- **Commit points**. Each rolls back when `IDryRunContext.Active`, and commits otherwise:
  - `TenantTransaction.CommitAsync`. `ITenantDatabase` becomes scoped and hands the context to the transaction.
  - EF Core: a `DbTransactionInterceptor` that `AddOrvanoDbContext` adds to every context. In `TransactionCommittingAsync` during a dry run it rolls the transaction back and returns `InterceptionResult.Suppress()`.
  - Raw Npgsql: `ChangeCommitter.CommitAsync(transaction, cancellationToken)` in `Orvano.Infrastructure`. `ProjectProvisioner` uses it. No other code calls `NpgsqlTransaction.CommitAsync` on a transaction that wrote an outbox event.
  - After a real commit each of the three also flushes the event pipeline's wake signals, and a rollback clears them (spec 0008): `TenantTransaction` and `ChangeCommitter` take `CommitSignals`, and `UseOrvano` always adds a `CommitSignalInterceptor` beside the dry run interceptor.
- **The backstop**: a commit that slips past those points fails in Postgres with `OR002` (the trigger above), which surfaces as `internal.error` and a `Critical` log line "A dry run tried to commit." Spec 0008 puts the same trigger on `core.jobs` (after insert) and `core.schedules` (after insert or update).
- IDs made during a dry run are not kept. The real call makes new ones. The docs say so.

### Observability

- Logs: the scope from stage 2 puts `request_id` on every line (`IncludeScopes` is already on). No extra line per request.
- Metrics, on a `Meter` named `Orvano.Api` that `ServiceDefaults` adds: `orvano.api.problems` (counter, tag `code`), `orvano.api.rate_limit.rejections` (counter, tag `tier`), `orvano.api.idempotency` (counter, tag `outcome`: `claimed`, `replayed`, `in_progress`, `key_reused`, `unavailable`), `orvano.api.dry_runs` (counter).

### API surface

Feature 8 adds no product endpoint. Its surface is the headers, the shapes and the internal entry points.

| Surface | Where | Key inputs | Key outputs | Key errors |
|---|---|---|---|---|
| `Orvano-Request-Id` | Every response | none | `req_...` | none |
| `Idempotency-Key` | Request, mutating `/v1` calls | 1 to 255 visible ASCII characters | `Idempotency-Replayed: true` on a replay | `idempotency.*` |
| `Orvano-Dry-Run` | Request, mutating `/v1` calls | `true` or `false` | The envelope, `Orvano-Dry-Run: true` | `dry_run.invalid` |
| `RateLimit-Limit`, `RateLimit-Remaining`, `RateLimit-Reset` | Every `/v1` response | none | Whole numbers | `rate_limit.exceeded` with `Retry-After` |
| `limit`, `cursor` | Query, list endpoints | 1 to 200; an opaque string | `data`, `next_cursor` | `pagination.*` |
| `AddOrvanoApi`, `UseOrvanoApi`, `MapV1`, `AddApiStage`, `AddErrors` | Infrastructure | configuration; a stage; definitions | the pipeline, the `/v1` group | startup failure on a bad setting or code |
| `ErrorDefinition.Problem`, `ApiException`, `ProblemWriter` | Wire, Infrastructure | definition, detail, hint, field errors | a problem response | an unregistered code |
| `WithSurface`, `WithSecretResponse`, `WithErrors`, `ApiResults` | Infrastructure | endpoint metadata | conventions applied | the convention test |
| `PageRequest`, `Cursor`, `Page<T>` | Infrastructure, Wire | limit, cursor, rows, key selector | a page | `pagination.*` |
| `Optional<T>` | Infrastructure | a `PATCH` body field | `HasValue`, `Value` | `request.validation_failed` |
| `IDryRunContext` | Contracts | none | `Active`; recorded effects | none |
| `ChangeCommitter`, `IdempotencyClaim.MarkCommittedAsync` | Infrastructure | connection, transaction | commit or rollback; the key marked | `IdempotencyClaimLostException` |

**Value sourcing**:

| Action | Value produced | Source |
|---|---|---|
| Any response | `Orvano-Request-Id`, problem `request_id` | `RequestId.New()` in stage 2, kept in `TenantContextHolder` |
| Any request | Client IP | `Connection.RemoteIpAddress` after forwarded headers, per `Api:TrustedProxies` and `Api:ForwardLimit` |
| Any problem | `type` | The constant `https://orvano.dev/errors/` plus the code |
| Any problem | `title`, `status`, `code` | The `ErrorDefinition` |
| Any problem | `detail` | Passed by the caller of the definition; fixed texts in this spec for platform codes |
| Any problem | `hint` | Passed by the caller, else the definition's `DefaultHint` |
| Any problem | `docs_url` | `Api:DocsBaseUrl` plus the definition's `DocsPath`, or plus `/docs/api/errors/#<code>` |
| `route.not_found` | Method and path in `detail` | `Request.Method` and `Request.Path` |
| `route.method_not_allowed` | `Allow` | Set by routing |
| `request.invalid` (bad JSON) | Line and position | `JsonException.LineNumber` and `BytePositionInLine`, both plus 1 |
| `request.unknown_field` | Unknown names and paths | The buffered body walked against the body type's `JsonTypeInfo` |
| `request.unknown_field` | Closest name, allowed names | The property names of the `JsonTypeInfo` at that place; edit distance of at most 2 |
| `request.validation_failed` (type) | `field` | `JsonException.Path` |
| Validation | `in` | The parameter's binding source |
| Validation | `field` | The JSON property name, or the binding attribute's `Name` |
| Validation | `code`, `detail` | The attribute table; `FieldValidationResult.Code` |
| Validation | Limits in `detail` | The attribute's own properties (`MaximumLength`, `Minimum`, ...) |
| List | `limit` | The query, else `PageRequest.DefaultLimit` |
| List | `next_cursor` | The sort keys of the last row kept, from the handler's key selector; `null` when no extra row came back |
| List | Cursor fingerprint | The request path as sent and the request's query pairs, computed in `PageRequest.BindAsync` |
| Create | `Location` | Passed by the handler to `ApiResults.Created` |
| Timestamp fields | Text form | `UtcTimestampConverter` |
| Rate limit | Partition key | `TenantContextHolder.Actor` when set, else the client IP |
| Rate limit | `RateLimit-Limit` | The tier's setting |
| Rate limit | `RateLimit-Remaining`, `RateLimit-Reset`, `Retry-After` | The `WindowLimiter` lease |
| Rate limit | Window start and length | The partition's first request in a window, per `TimeProvider`; `Api:RateLimits:Window` |
| Rate limit | Limit and window in the `429` `detail` | The tier's setting, and `Api:RateLimits:Window` in whole seconds |
| Idempotency | `scope` | Actor type and ID and project ID from `TenantContextHolder`, or `anonymous` and `-` |
| Idempotency | `request_hash` | Method, path, raw query, buffered body (or `Content-Length`) |
| Idempotency | `id`, `claim_token` | `Guid.CreateVersion7()` |
| Idempotency | `created_at`, `locked_until`, `expires_at` | One `TimeProvider.GetUtcNow()` read, plus `ClaimLock` and `Retention` |
| Idempotency | Saved status, headers, body | The response the next stage produced, copied by the wrapping stream |
| Idempotency | `body_withheld` | `.WithSecretResponse()` metadata, no caller set, or the copy passing `MaxStoredBodyBytes` |
| Idempotency | Which hint on `response_unavailable` | The endpoint's `.WithSecretResponse()` metadata |
| Dry run | `status`, `result` | The buffered response of the next stage |
| Dry run | `effects.events` | Recorded by `OutboxWriter` from its `type` and serialized payload |
| Dry run | `effects.sql`, `effects.files` | Recorded by handlers through `IDryRunContext` |
| HSTS | Whether to send | `Request.IsHttps` after forwarded headers, `Request.Host`, `Api:Hsts` |

### Key invariants

- Only `ProblemWriter` writes a problem body, and only for a registered code.
- A key's row reaches `committed` only inside the transaction of the change it guards.
- A handler runs at most once per (`scope`, `key`) for a change that committed.
- A response body with a secret, or for an anonymous caller, is never stored.
- A transaction that wrote an outbox event during a dry run cannot commit.
- A request ID is never taken from the caller.
- Every `/v1` endpoint has exactly one surface tag.
- The pipeline order is fixed inside `UseOrvanoApi`.

### Security model

- **No caller yet.** Feature 8 authorizes nobody. It reads the caller from `ITenantContext` when a later feature has set it, and treats everyone as anonymous until then.
- **Idempotency store.** Rows are found only by the caller's own `scope`, so one caller cannot read another's saved response by guessing a key. The table has no project wall; that is safe only while every statement on it filters by `id` or by (`scope`, `key`). A saved body is tenant data at rest for up to 24 hours, readable by the app login only.
- **Secrets.** Features 15 and 18 must put `.WithSecretResponse()` on every endpoint that returns a key or a token. A forgotten marker stores that secret for 24 hours.
- **Client IP.** Trusting private ranges is safe while only Caddy can reach port 8080, which is how `deploy/compose.yaml` is built. An operator who publishes that port must narrow `Api:TrustedProxies`.
- **Rate limits** are a guard against abuse, not a quota. They are per process and reset on restart.
- **Errors** never carry exception text, SQL, file paths or sent values.
- **Dry runs** take the same locks and need the same rights as the real call. A caller who may not do the real call may not dry run it.
- **Headers.** The default `Content-Security-Policy` and `Cache-Control` suit JSON. An endpoint that serves files (storage) sets its own.
- No regulated data is handled here.

### Configuration required

One required setting since spec 0024, `Api:PublicUrl` (see the note at the top). The rest are optional, bound to `ApiOptions` from the `Api` section, checked with `ValidateOnStart`:

- `Api:DocsBaseUrl`: default `https://orvano.dev`. An absolute `http` or `https` URL with no trailing slash.
- `Api:MaxJsonBodyBytes`: default `1048576`. From 1024 to 104857600.
- `Api:TrustedProxies`: a list of address ranges in CIDR form. Default `127.0.0.0/8`, `::1/128`, `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `fc00::/7`. A list that is set replaces the default.
- `Api:ForwardLimit`: default `1`. From 1 to 10. Raise it when another proxy sits in front of Caddy.
- `Api:Hsts`: default `true`.
- `Api:RateLimits:Enabled`: default `true`.
- `Api:RateLimits:Window`: default `00:01:00`. From 1 second to 1 hour.
- `Api:RateLimits:Anonymous`, `User`, `Server`: defaults `120`, `600`, `3000`. Each from 1 to 1000000.
- `Api:Idempotency:Retention`: default `1.00:00:00`. From 1 minute to 7 days, and longer than `ClaimLock`.
- `Api:Idempotency:ClaimLock`: default `00:01:00`. From 5 seconds to 10 minutes.
- `Api:Idempotency:MaxStoredBodyBytes`: default `262144`. From 0 to 10485760.
- `Api:Idempotency:SweepInterval`: default `00:10:00`. From 10 seconds to 1 hour.

No new package. `System.Threading.RateLimiting` and the data annotation attributes ship with the framework.

### Critical test scenarios

Test only endpoints live in `server/tests/Orvano.IntegrationTests/Support/` and are registered with `AddV1Endpoints` under `/v1/test/`. One writes to a probe table through `ITenantDatabase`, one through a test EF Core context, and both write an outbox event. A third writes a probe row with no outbox event and marks its key with `IdempotencyClaim.MarkCommittedAsync`, for anonymous callers (the outbox writer needs a caller). A test `Identify` stage sets the caller from a test header. Under `TestServer` the peer address is null, so a test `IStartupFilter`, which runs ahead of stage 1, sets `Connection.RemoteIpAddress` from a test header. The convention checker is a function over an endpoint list: one test runs it on the real host, another on a separate host built with deliberately bad endpoints. Tests that resolve `ITenantDatabase` from `factory.Services` move into `CreateAsyncScope()`.

- Problem shape: an unknown path, a wrong method and a throwing endpoint each give the eight fields, a matching `request_id`, and no exception text. Verifies **AC-1**.
- Catalog: two definitions with one code, and a code with a capital letter, each stop startup; an unregistered code gives `internal.error`; the console `503` carries `console.not_built`. Verifies **AC-2**.
- Request ID: a sent `Orvano-Request-Id` or `X-Request-Id` is ignored; a log line written in a handler holds the response's ID; an audit row written in a handler stores the ID and the IP. Verifies **AC-3**.
- Client IP: `X-Forwarded-For` from a trusted peer is used; from an untrusted peer it is ignored; two hops with a limit of 1 give the nearest one. Verifies **AC-4**.
- JSON output: a response with a null field, an enum, an ID and a timestamp matches the expected text exactly. Verifies **AC-5**.
- Body failures: wrong content type, 1 MiB plus one byte, broken JSON, `autor_id` next to a known `author_id` (hint "Did you mean 'author_id'?"), two unknown fields (both listed), a string where a number belongs. The sent values appear in no response. Verifies **AC-6**.
- Validation: a body that breaks five rules in nested and listed objects returns five entries with the right `in`, `field` and `code`; the handler's counter stays at zero; a set `Optional<T>` field is checked and an unset one is not. Verifies **AC-7**.
- Conventions: the real endpoint list passes; a test endpoint with no tag, one with `PUT`, one with `/apiKeys` and one with a `DateTime` field each fail the checker. Verifies **AC-8**.
- Create, update, delete: `201` with `Location`; a `PATCH` that leaves one field out, clears one with `null` and sets one; `204`. Verifies **AC-9**.
- Paging: 120 rows walked with `limit=50` give 50, 50, 20 and a `null` cursor, with no row twice, while ten rows are inserted during the walk; `limit=0`, `limit=201` and `limit=abc` are refused; a cursor from one filter used with another is refused. Verifies **AC-10**.
- Replay: the same `POST` twice with one key gives one row, the same body and `Idempotency-Replayed: true`; a `DELETE` twice gives `204` twice; without a key the table stays empty. Verifies **AC-11**.
- Key conflicts: a different body gives `422`; a second request while the first waits in the handler gives `409` with `Retry-After`; a request that fails validation, then the corrected request with the same key, succeeds; two callers with one key text each get their own result. Verifies **AC-12**.
- Never twice: stop the request after the commit and before the save (an `IIdempotencyFaults` that skips the finish), then retry: `409` `idempotency.response_unavailable`, one row in the probe table. Stop it before the commit, advance the clock past `ClaimLock`, retry: the handler runs. Hold a first request in the handler, take its claim over, let it go on: its transaction fails and one row exists. Verifies **AC-13**.
- Withheld: an endpoint with `.WithSecretResponse()`, an anonymous caller and a body over the cap each store no body and answer the retry with `409`; the secret appears nowhere in `core.idempotency_keys`. Verifies **AC-14**.
- Expiry: advance the clock 24 hours, the same key runs again; the sweep removes the expired rows and leaves the others. Verifies **AC-15**.
- Dry run: both test endpoints with `Orvano-Dry-Run: true` give `200`, the envelope with the event, and no row in the probe table, `core.outbox_events`, `core.audit_events` or `core.idempotency_keys`; a dry run that breaks a unique constraint gives the same problem as the real call; `Orvano-Dry-Run: maybe` is refused; a `GET` with the header is a normal `GET`. Verifies **AC-16**.
- Backstop: a test endpoint that calls `NpgsqlTransaction.CommitAsync` directly during a dry run gives `500`, a `Critical` log line, and no row. Verifies **AC-17**.
- Rate limit: with a limit of 3, the fourth request in a window gives `429`, `Retry-After` and `RateLimit-Remaining: 0`; after the window the count starts again; two users do not share a count; two addresses in one IPv6 `/64` do; `/healthz` has no rate limit headers; `Enabled=false` removes them. Verifies **AC-18**.
- Headers: a `/v1` response has the five headers and no `Server`; an endpoint that sets its own `Cache-Control` keeps it; HSTS appears with `X-Forwarded-Proto: https` from a trusted peer on a real host name, and not on `localhost`. Verifies **AC-19**.
- Settings: `Api:TrustedProxies:0=banana`, `Api:RateLimits:User=0` and `Api:DocsBaseUrl=orvano.dev` each stop startup naming the setting. Verifies **AC-20**.
- Smoke and AOT: the smoke test step; the CLI publish. Verifies **AC-21**.
- Docs: the build has the six pages; the unit test finds an `id` for every platform code in `errors.mdx`; `pnpm --filter @orvano/website typecheck` compiles the three samples. Verifies **AC-22**.

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 9. Contract pipeline | Writes `errors.yaml` from `ErrorCatalog`. Puts the surface tag, the declared errors and the standard headers on every operation. Describes `Page<T>`, the dry run envelope and `Optional<T>` (as its inner type) in OpenAPI. May generate the errors docs page |
| 10. Event pipeline | May move the idempotency sweep onto its scheduler. Settled by spec 0008: the sweep stays a `BackgroundService`, because its interval can be 10 seconds, below cron's one minute floor |
| 12, 15, 18. Sign in, keys, sessions | Register `Identify` and `Authorize` stages, set the caller, enforce the surface table, answer with `auth.required` and `auth.forbidden`, and mark secret responses |
| 14. Projects & platforms | Resolves the project from `Orvano-Project`. Builds CORS from registered platforms with `ApiHeaders.AllowedRequestHeaders` (`Authorization`, `Content-Type`, `Idempotency-Key`, `Orvano-Dry-Run`, `Orvano-Project`) and `ApiHeaders.ExposedResponseHeaders` (`Orvano-Request-Id`, `RateLimit-Limit`, `RateLimit-Remaining`, `RateLimit-Reset`, `Retry-After`, `Location`, `Idempotency-Replayed`, `Orvano-Dry-Run`) |
| 27. Auth abuse protection | Stricter limits per endpoint on top of the tiers. Settled by spec 0026: `auth.rate_limited` per address and per email in the Auth module, after this spec's tiers; forwarded requests also count against their key in a `forward:<key id>` partition at the `Server` tier |
| 31. Rows API | Done in spec 0032: filters, sorts and `select` on top of the cursor rules; maps Postgres errors such as a statement timeout to its own codes |
| Storage | Bodies over the JSON limit, the request hash for uploads, its own headers, and recording files in a dry run |
| Agent tokens (AI) | A token marked dry run only must turn `IDryRunContext.Active` on from the `Identify` stage |
| MCP server | Brings `/mcp` under the rate limit |

## Build plan

Ordered as a tracer bullet: tasks 1 to 4 run one thin thread from a request through Caddy to a correct problem response, and tasks 5 to 16 thicken it one rule at a time.

1. Add `Problem`, `FieldError`, `ErrorDefinition`, `PlatformErrors`, `ApiHeaders` and `ApiSurface` to `Orvano.Wire` and to `OrvanoJsonContext`, with unit tests for the code grammar, satisfies **AC-1**, **AC-2**
2. Add `ApiOptions` with `ValidateOnStart`, `AddOrvanoApi`, `UseOrvanoApi` (stages 1 to 5, with the two empty named stages), `MapV1`, `ErrorCatalog`, `ProblemWriter`, `ProblemResult`, `ApiException`, the moved and widened `OrvanoExceptionHandler` and the status problems stage; `AddV1Endpoints` and the test support (test endpoints registered through it, the test peer address filter); wire them in `Program.cs` with `UseOrvanoApi()` first, satisfies **AC-1**, **AC-2**, **AC-20**
3. Add the request context stage (`RequestId`, `SetRequest`, forwarded headers, the log scope, the `Activity` tag, `Orvano-Request-Id`) and the security headers, satisfies **AC-3**, **AC-4**, **AC-19**
4. Add the `/v1` check to `deploy/smoke-test.sh` (rate limit headers join in task 10) and confirm the CLI still publishes as Native AOT, satisfies **AC-21**
5. Add the HTTP JSON options, `UtcTimestampConverter`, the JSON body stage and the three JSON body failure rules; move the console `503` onto `ProblemWriter` as `console.not_built`, satisfies **AC-5**, **AC-6**, **AC-2**
6. Add `ValidationFilter` and `FieldValidationResult`, satisfies **AC-7**
7. Add `WithSurface`, `WithSecretResponse`, `WithErrors`, `ApiResults`, `Optional<T>` and the convention test, satisfies **AC-8**, **AC-9**
8. Add `Page<T>`, `PageRequest` and `Cursor`, satisfies **AC-10**
9. Add the test `Identify` stage through `AddApiStage` and the three probe endpoints (tenant transaction, test EF Core context, no outbox event). This is the harness tasks 10 to 15 test against, satisfies **AC-18** (callers counted apart) and prepares **AC-11** to **AC-17**
10. Add `WindowLimiter` and the rate limit stage; extend the smoke test with its headers, satisfies **AC-18**, **AC-21**
11. Add the `core.idempotency_keys` migration and record, the store, the scoped claim and the idempotency stage with claim, replay, refusals and release, satisfies **AC-11**, **AC-12**
12. Make the outbox writer mark the key; add `IdempotencyClaimLostException`, the takeover and the withheld body rules, satisfies **AC-13**, **AC-14**
13. Add `IdempotencySweepService` and the expiry handling in the claim, satisfies **AC-15**
14. Add `IDryRunContext`, the dry run stage and envelope, the event recording in the outbox writer, the three commit points (`TenantTransaction`, the EF Core interceptor, `ChangeCommitter` in the provisioner) and the scoped `ITenantDatabase`, moving the existing tests that resolve it from the root provider into a scope, satisfies **AC-16**, **AC-21**
15. Add the `core.refuse_dry_run_commit` migration and the `set_config` call in the outbox writer, satisfies **AC-17**
16. Add the `Orvano.Api` meter and its counters; write the six docs pages, `ErrorCode.astro`, the three samples, the sidebar group, the errors anchor test and the `deploy/README.md` note, satisfies **AC-22**, **AC-3**

## Consequences

**Positive**:
- A new endpoint follows every rule by being mapped into `/v1`. Its author writes none of it.
- An agent can fix a bad call from the response alone: a stable code, a hint, and every bad field at once.
- A retry with a key never applies a change twice, even across a crash.
- A dry run runs the real code, so its errors are the real errors, and Postgres itself stops it from committing.
- A fresh server has rate limits and security headers with nothing to configure.
- Features 9, 12, 14, 15 and 18 each get a named place to plug in.

**Negative / tradeoffs**:
- Hidden behaviour. A handler author must know that a commit may roll back, that the response is built before the commit point, and that effects outside Postgres need a dry run check. A forgotten check makes a dry run act for real outside the database.
- A forgotten `.WithSecretResponse()` stores a secret for 24 hours.
- A request with a key costs two extra round trips to Postgres and one extra statement in its transaction.
- A dry run takes real locks and uses real sequence values for the length of the request.
- Rate limit counters are per process and vanish on restart. A second `orvano` process would double every limit.
- The idempotency table has no project wall. It relies on every statement filtering by scope.
- Anonymous callers behind one address share an idempotency scope, so they can collide on a common key text until sign in exists.
- Rejecting unknown fields means a newer client can fail against an older server.
- Orvano owns a validation filter, a limiter and a problem writer that the framework also offers in a simpler form. They must be kept working across .NET upgrades.
- Saved bodies make `core.idempotency_keys` the fastest growing platform table. At 256 KiB a row and a busy API it can reach gigabytes within the 24 hours.
- The dry run trigger is unusual. Someone reading the schema will not expect a trigger whose only job is to refuse a commit.
- A status problem for any error status outside the table is turned into a `500`. That is loud on purpose, and will surprise a contributor once.

**Neutral**:
- Feature 8 ships no product endpoint. Its proof is test endpoints and one real `404`.
- The contract folder stays empty until feature 9. No SDK changes.
- `console_not_built` changes its name. Nothing outside the repo depends on it yet.
- The pipeline order lives in one method. Changing it is a spec change.

## Follow-up

- [x] Update `docs/design/spec.md`: the `management` tag, idempotency on `POST`, `PATCH` and `DELETE`, the list shape, `PATCH` with merge semantics, and unknown fields being refused.
- [x] For `/sync`: add to `server/AGENTS.md` the handler rules (return `ProblemResult`, build the response before the commit point, check `IDryRunContext.Active` before an outside effect, mark secret responses, commit raw transactions through `ChangeCommitter`, `Optional<T>` only in `PATCH` types) and note in spec 0003 that the console code is now `console.not_built`. (Done: `/sync` recorded the rules, and spec 0003 is amended in place.)
- [x] Feature 9 should replace the hand written errors page and its anchor test with a page generated from `errors.yaml`. (Done in spec 0007: `<ErrorList />` and a docs Playwright test.)
- [ ] Features 15 and 18: do not accept either spec without a test that no key or token value is ever present in `core.idempotency_keys`.
- [ ] Add to the threat model when the security review runs: "a forgotten secret marker stores a secret for 24 hours", "a spoofed `X-Forwarded-For` when port 8080 is published", and "an effect outside Postgres that ignores a dry run".
- [ ] When a second `orvano` process is ever planned, the rate limit counters need a shared store. Spec 0001 defers that.
