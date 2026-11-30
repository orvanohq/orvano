# Verify: API conventions · spec 0006 · updated 2026-11-30
_Steps derived from spec 0006 acceptance criteria and its value sourcing table. `/check verify` runs these; `/test` locks the durable ones. Most are already covered by `ApiPipelineTests`, `ApiDatabaseTests`, `ApiRateLimitTests`, `ApiStartupTests` and `ApiConventionTests`; the manual steps drive a running stack._

## Manual (a running host: `dotnet run --project server/src/Orvano.AppHost`, or the Compose stack)
- [x] `curl -i https://localhost/v1/nope` → `404`, `application/problem+json`, exactly `type`, `title`, `status`, `code` (`route.not_found`), `detail` ("No route matches GET /v1/nope."), `hint`, `docs_url` (`https://orvano.dev/docs/api/errors/#route.not_found`), `request_id` equal to the `Orvano-Request-Id` header → AC-1, AC-2
- [x] Send the same request with `Orvano-Request-Id: req_...` and `X-Request-Id: x` → the response ID is new, not the sent one → AC-3
- [x] A known `/v1` path with the wrong method → `405` `route.method_not_allowed` with `Allow` (the host has no product `/v1` route yet and the health routes take every method, so until feature 14 this runs through `ApiPipelineTests.A_wrong_method_answers_route_method_not_allowed_with_an_allow_header`) → AC-1
- [x] Any `/v1` response → `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'`, `Cache-Control: no-store`, `RateLimit-Limit: 120`, `RateLimit-Remaining`, `RateLimit-Reset`; no `Server` from orvano (Caddy adds its own) → AC-18, AC-19
- [x] With a real domain in `ORVANO_DOMAIN` → `/v1` responses carry `Strict-Transport-Security: max-age=31536000`; on `localhost` they do not → AC-19
- [x] `/healthz`, `/readyz` and `/console/` → carry `Orvano-Request-Id`, never `RateLimit-*` → AC-3, AC-18
- [x] Start with `Api__DocsBaseUrl=orvano.dev`, then `Api__RateLimits__User=0`, then `Api__TrustedProxies__0=banana` → each stops startup with an error naming that setting → AC-20
- [x] Docs site: `/docs/api/overview/`, `/errors/`, `/pagination/`, `/idempotency/`, `/dry-runs/`, `/rate-limits/` under an "API" sidebar group; `/docs/api/errors/#rate_limit.exceeded` lands on that entry → AC-22

## Value sourcing (vary the input, check the output)
- [x] Request ID: two requests → two different `req_` IDs; an audit row written during a request stores that ID → AC-3
- [x] Client IP: peer `10.0.0.5` with `X-Forwarded-For: 203.0.113.9` → `203.0.113.9`; peer `198.51.100.7` with the same header → `198.51.100.7`; two hops with `ForwardLimit=1` → the nearest hop → AC-4
- [x] `docs_url`: change `Api:DocsBaseUrl` to `https://docs.example.com` → every problem's `docs_url` starts with it → AC-2
- [x] Rate limit key: two users get separate counts; two addresses in one IPv6 `/64` share one; the reset counts down from the first request in the window → AC-18
- [x] Idempotency scope: one key text from two callers (or two anonymous addresses) → two separate results → AC-12
- [x] Request hash: same key, body changed by one character → `422` `idempotency.key_reused` → AC-12
- [x] Withheld body: secret endpoint, anonymous caller, body over `MaxStoredBodyBytes` → each retry `409` `idempotency.response_unavailable`, the secret hint only for the secret endpoint → AC-14
- [x] Dry run effects: a dry run's `effects.events` holds the event type and payload the real call writes; afterwards no row in the change's table, `core.outbox_events`, `core.audit_events` or `core.idempotency_keys` → AC-16
- [x] Cursor fingerprint: a cursor from `?filter=a` used with `?filter=b` → `400` `pagination.cursor_invalid` → AC-10
- [x] Timestamps: an offset input (`+01:00`) comes back as UTC with six fraction digits and `Z` → AC-5

## Commands
- [x] `dotnet test --solution Orvano.slnx` → all pass (needs Docker) → AC-1 to AC-20, AC-22
- [x] `deploy/smoke-test.sh` → the spec 0006 step passes: `/v1` 404 problem, request ID, rate limit and security headers through Caddy → AC-21
- [x] `dotnet publish cli/Orvano.Cli -c Release -r <rid>` → succeeds with no trim or AOT warning → AC-21
- [x] `pnpm --filter @orvano/website typecheck` → the three samples compile; `pnpm --filter @orvano/website test:e2e` (after a build) → the new pages pass axe → AC-22

## Acceptance criteria coverage
- AC-1 `ApiPipelineTests` (problem shape, 404, 405, 500), manual 404 and 405 · AC-2 `ApiStartupTests` (catalog), `ApiConventionTests`, `ApiPipelineTests` (unregistered code), `ConsoleFilesTests` (`console.not_built`) · AC-3 `ApiPipelineTests` (fresh ID, log scope), `ApiDatabaseTests` (audit row) · AC-4 `ApiPipelineTests` (client IP) · AC-5 `ApiPipelineTests` (exact JSON), unit timestamp tests · AC-6 `ApiPipelineTests` (415, 413 sized and chunked, broken JSON, unknown fields, wrong type, null, missing) · AC-7 `ApiPipelineTests` (six failures, handler not run, optional fields, query rule) · AC-8 `ApiStartupTests` (real and bad hosts) · AC-9 `ApiPipelineTests` (201, merge patch, 204) · AC-10 `ApiDatabaseTests` (120 row walk, limits, cursors) · AC-11 to AC-15 `ApiDatabaseTests`, `ApiPipelineTests` (503 when the database is down) · AC-16, AC-17 `ApiDatabaseTests` · AC-18 `ApiRateLimitTests`, smoke · AC-19 `ApiPipelineTests`, smoke · AC-20 `ApiStartupTests` · AC-21 smoke, CLI publish, full suite · AC-22 docs pages, `ApiConventionTests` anchor test, samples typecheck, docs e2e
