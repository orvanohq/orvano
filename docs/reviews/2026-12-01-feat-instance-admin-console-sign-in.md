# Review, feat/instance-admin-console-sign-in, 2026-12-01

**Reviewed by**: Claude Sonnet 5.5 (author: Claude Opus 5.5, from the commit trailers)
**Scope**: 173 files, branch vs main (merge base 2798533)
**Verdict**: Blocked

## Summary
Feature 12 adds the Auth module (setup token claim, opaque cookie sessions, CSRF and Origin checks, an Argon2id hash queue, an email throttle, host commands), the Projects first organization job, the Identify and Authorize stages, and the console gate and forms. The core design is sound: SHA-256 of a 32 byte token, an HMAC derived CSRF token with a fixed time compare, an advisory lock plus a one row primary key for the claim, an atomic throttle upsert counted before the hash, a dummy hash for unknown emails, `__Host-` cookies. The headline problem is that the deny by default pipeline is keyed on a case sensitive path test, so `/V1/...` reaches the same endpoints with Identify, Authorize, the rate limiter, the Origin check, dry run and idempotency all skipped. That is a blocker for a feature whose purpose is deny by default.

## Blockers
### 🔴 `/V1/...` (any casing other than `/v1`) skips every pipeline stage, including Identify and Authorize, `server/src/Orvano.Infrastructure/Api/ApiPaths.cs:15` (used at `server/src/Modules/Orvano.Modules.Auth/Sessions/AuthStages.cs:51`)
**Problem**: `ApiPaths.IsV1` uses `PathString.StartsWithSegments("/v1", StringComparison.Ordinal)`, but ASP.NET Core endpoint routing matches literals case insensitively (no `RouteOptions` override exists in the repo). I confirmed this with a scratch app on .NET 10: `GET /V1/account/session` matches the endpoint registered at `/v1/account/session` while `StartsWithSegments("/v1", Ordinal)` is `false`. `V1Endpoint.Of` therefore returns `null`, so `IdentifyStage` and `AuthorizeStage` both just call `next`. The same predicate gates `RateLimitMiddleware` (line 73), `JsonBodyMiddleware`, `DryRunMiddleware` and `IdempotencyMiddleware`, so all of them are skipped too.
**Why it matters**: Deny by default (AC-11) does not hold. Today the damage is limited because the account handlers call `SessionEndpoints.Caller`, which throws (a 500) without a session caller, and Projects maps no endpoints yet. Still, in this branch: the anonymous rate limit (120 per window per address) does not apply to `/V1/account/sessions` and `/V1/setup/claim`, so password guessing and claim attempts are limited only by the per email throttle and the hash gate; the Origin and Sec-Fetch-Site check on the claim and sign in is skipped; `Orvano-Dry-Run` is ignored on those routes, so a "dry run" sign in or claim is executed for real. Every non anonymous `/v1` endpoint added by feature 13 onward (API keys, tokens, projects) would be reachable with no caller and no CSRF check.
**Suggested fix**: Compare case insensitively (`OrdinalIgnoreCase`) for `IsV1` and `IsConsole`. Better, make the stages fail closed: decide from the matched endpoint, and treat any matched endpoint whose route pattern starts with `/v1` as a `/v1` endpoint regardless of the request casing. For an endpoint without `SurfaceMetadata`, refuse rather than skip. Add integration tests that send `/V1/account/session`, `/V1/setup/claim`, and a secured probe with mixed casing and assert the same 401, 403 and CSRF answers as the lowercase path, plus an assertion that the rate limiter counts them.

## Minor
### 🟡 Sign in accepts an unbounded email and stores it as the throttle key, `server/src/Modules/Orvano.Modules.Auth/Sessions/SessionEndpoints.cs:91` and `server/src/Modules/Orvano.Modules.Auth/SignIn/SignInThrottle.cs:34`
**Problem**: The claim validates the email (3 to 254), but sign in only normalizes it (`AccountEmail.Normalize`) and inserts the result into `auth.sign_in_failures.email_key`, a text primary key (btree). Any caller can send a multi kilobyte email.
**Why it matters**: A value over roughly 2.7 KB that does not compress makes Postgres refuse the index row (`program_limit_exceeded`), so an unauthenticated caller can make sign in answer an error (5xx) at will, and every request with a distinct email writes a row that lives at least a day (the trim only deletes rows whose window ended more than a day ago). With the blocker above this is not rate limited at all.
**Suggested fix**: In sign in, treat an email longer than 254 characters (or otherwise failing the email rule) as an unknown account: use a fixed key (for example a hash of it) for the throttle, still run the dummy hash, answer the same `auth.invalid_credentials`. Also cap the password length checked at sign in before NFKC normalization (a megabyte password is normalized and then hashed).

### 🟡 The throttle connection stays open while the request waits for a hash slot, `server/src/Modules/Orvano.Modules.Auth/Sessions/SessionEndpoints.cs:92`
**Problem**: `ReserveAsync` opens a dedicated pooled connection that is held (`await using var _ = throttleConnection`) through the whole hash wait (up to 10 s) and the hash.
**Why it matters**: Up to `9 × Auth:Password:MaxConcurrentHashes` requests can hold a connection each (default `MaxConcurrentHashes` is the CPU count, so 144 on 16 cores). Unless the app data source pool is larger than that (I did not find a pool setting for it, so Npgsql's default of 100 applies), unauthenticated sign in traffic with distinct emails can starve the pool that session lookups, the outbox and the job queue also use, turning into `503` for signed in users. Medium confidence: it depends on the pool size and the working rate limit.
**Suggested fix**: Release the connection after the reservation and open a new one only for the failure audit row or the success delete, or lower the waiting queue so waiting requests times connections stays well under the pool size. Validate `MaxConcurrentHashes` against the pool.

### 🟡 A known email costs an extra database commit on failure, `server/src/Modules/Orvano.Modules.Auth/Sessions/SessionEndpoints.cs:126`
**Problem**: The spec requires equal bodies and one hash for unknown and known emails (met), but only a known account writes the audit row (its own transaction and commit) before the 401.
**Why it matters**: The extra commit is a few milliseconds on top of a roughly 100 ms hash, a small but averageable timing difference that can confirm an email exists. The audit rule itself is in the spec, so this is low severity on a single admin self hosted instance.
**Suggested fix**: Accept and document it, or write the audit row after the response is sent (a background write), or add a matching dummy write for unknown emails.

### 🟡 A rejected cookie is cleared on any non 2xx answer, including a database outage, `server/src/Modules/Orvano.Modules.Auth/Sessions/AuthStages.cs:99` and `:111`
**Problem**: On an anonymous mutating endpoint (or the claim and sign in), a failed lookup due to a database failure leaves `session` null and sets `CookieRejectedFeature`, so a `503` from the same outage clears a perfectly valid cookie.
**Why it matters**: A signed in admin who retries a sign in during a database blip loses a good session. The anonymous `GET` case is already skipped, so this is narrow.
**Suggested fix**: Set `CookieRejectedFeature` only when the lookup completed and found nothing (separate "rejected" from "could not check").

### 🟡 Session lookup runs before the rate limiter, `server/src/Orvano.Infrastructure/Api/ApiApplicationBuilderExtensions.cs:35` and `:40`
**Problem**: Stage 6 (Identify) does a database query per request carrying any well formed 43 character cookie, before stage 7 counts the caller.
**Why it matters**: An unauthenticated caller can send random cookies at full speed and each request costs an indexed database read that no limit counts. The order follows spec 0006, so it is a design trade off, but the cost is not bounded anywhere.
**Suggested fix**: Count the address in the limiter first (a cheap pre limit keyed on the address), or cache negative lookups briefly.

### 🟡 Claim ignores the client IP set by the tenant context in its log line, `server/src/Modules/Orvano.Modules.Auth/Setup/SetupEndpoints.cs:149` and `server/src/Modules/Orvano.Modules.Auth/Sessions/SessionEndpoints.cs:131`
**Problem**: Both use `http.Connection.RemoteIpAddress`, while sessions and the anonymous idempotency scope use `tenant.ClientIp`. Behind a trusted proxy these should be the same address after the forwarded headers stage; if they differ the log line and the stored IP disagree.
**Why it matters**: Minor inconsistency in the security log. Low confidence that they differ in practice.
**Suggested fix**: Use one source (`tenant.ClientIp`) everywhere.

### 🟡 No test for the hash gate and throttle `Busy` counting, and none for mixed case paths
**Problem**: `SignInTests` covers the busy answer, but no test asserts what a `Busy` attempt does to the throttle count (it is counted, since the reservation precedes the hash), and nothing exercises `/V1/...` casing (see the blocker).
**Why it matters**: The first is a documented but surprising behavior (a flood of busy answers can lock an email); the second is how the blocker passed all the tests.
**Suggested fix**: Add both tests.

## Nits
- ⚪ `server/src/Modules/Orvano.Modules.Auth/Commands/AccountCommands.cs:241`, `--password-stdin` keeps a trailing `\r` from CRLF input in the password; trim one line ending.
- ⚪ `server/src/Modules/Orvano.Modules.Auth/Accounts/UpdateAccountEndpoint.cs:121`, a password change to the same password is accepted; consider refusing it.
- ⚪ `server/src/Modules/Orvano.Modules.Auth/Setup/SetupEndpoints.cs:171`, when `auth.instance` already has a row but this process still holds `Token` (a second replica), the process is not set to `Claimed` until restart; set the holder to claimed on that path.
- ⚪ `server/src/Modules/Orvano.Modules.Auth/Sessions/AuthStages.cs:183`, the `Sec-Fetch-Site: same-site` refusal is right but its message says "not from this server's own pages"; say "another site".

## Strengths
- Claim: the advisory lock, the `auth.instance` check inside the transaction and the `id = 1` primary key are three independent guards, and `Twenty_parallel_claims_make_exactly_one_account` proves it against real Postgres. The token is held only as a SHA-256 and compared in fixed time with the alphabet check applied after, and the wrong token path runs no hash.
- Sessions: 32 random bytes, only the SHA-256 stored, a malformed cookie never reaches the database, absolute and idle expiry both enforced, last seen touched at most every 5 minutes, and a CSRF token derived by HMAC from the raw token (so a database dump cannot produce it) compared in fixed time with exactly one header value.
- Throttle: a single atomic upsert whose `WHERE` leaves a locked row untouched, so parallel attempts cannot slip past; unknown emails are counted; a dummy hash equalizes cost; the failure audit row uses an `Anonymous` flag that cannot be an event actor.
- Cookie: `__Host-` prefix, `Path=/`, `Secure`, `HttpOnly`, `SameSite=Strict`, fresh token on every sign in (no fixation), old cookie ended on re sign in, a password change ends every session.
- Dry run and idempotency: sign in and claim are marked `WithSecretResponse` so no session secret or CSRF token is ever stored for a replay, and a dry run returns no CSRF token and sets no cookie.
- Console: `safeNext` rejects `//`, backslash and non `/console/` targets, and `router.replace` runs with the `/console` base path, so a control character trick cannot leave the origin; the CSRF token lives only in memory; the 401 handler only invalidates an already successful session query, so a wrong password does not loop.
- Host commands read the password from a hidden prompt or stdin, never argv, and clear sessions, throttle and write an audit row in one transaction.

## Test coverage
Strong for the paths the author thought of: unit tests for the password rules, PHC format and upgrade, token format, email and name rules, CSRF compare, cookie text, origin normalization and options validation; real Postgres integration tests for claim races, dry runs, sign in (equal answers, one hash each, busy), the throttle (lock timing, 20 parallel attempts, restart, dry run counting), sessions (idle and absolute expiry, touch rate, cap, database down), CSRF and Origin matrix, account update, the reset command, the trim job, secret leak scans, and the contract. Gaps: no test sends a `/v1` path in another casing (the blocker), no test of an oversized sign in email or password, none of what a `Busy` attempt does to the throttle count, none of the cookie clearing during a database failure on a mutating anonymous call. I did not run the test suite or the console e2e tests.

## Resolution (2026-12-01, commit e25a82b)

Every finding was fixed on this branch, each with a test. The full server suite (828 tests) and the console suite (89) pass, and the contract is unchanged.

- 🔴 `/V1/...` casing: `ApiPaths.IsV1` and `IsConsole` now ignore case, and the `Identify` and `Authorize` stages also decide from the matched endpoint's route pattern; a `/v1` route with no surface tag is denied, never skipped. Tests send `/V1/account/session`, `/v1/ACCOUNT/session` and `/V1/Secured/Management` (401, rate limit counted), and check the surface rule, the CSRF header, the `Origin` check and dry runs on mixed case paths.
- 🟡 Unbounded sign in input: the throttle key is the normalized email up to 254 characters, else `sha256:<hex>`; a value that is not an email is never looked up; a password longer than 1,024 characters as typed is never normalized or hashed in full (one dummy hash, the same `auth.invalid_credentials`).
- 🟡 Connection held during the hash wait: the reservation now uses a short lived connection; the audit row and the success delete open their own (`ThrottleTicket`).
- 🟡 Extra commit for known emails: a failure for an unknown email now runs a transaction that takes a transaction ID and commits, so both failures wait for a WAL flush.
- 🟡 Cookie cleared on an outage: a lookup that could not run is no longer marked as rejected, in `Identify` and in the claim and sign in handlers.
- 🟡 Lookup before the rate limit: `RejectedCookieLimiter` allows 60 rejected cookie lookups per client address per minute; past that, cookies from that address are not looked up for the rest of the minute (no caller, cookie not cleared). Trade off: a valid session sharing that address with an attacker gets `401` for up to a minute.
- 🟡 Two IP sources: the claim and sign in log lines use `ITenantContext.ClientIp`.
- 🟡 Missing tests: a busy attempt counts toward the lock, and the mixed case paths above.
- ⚪ `--password-stdin` and CRLF: no change needed, `TextReader.ReadLine` already drops `\r\n`; a test proves it.
- ⚪ Same password: a new password equal to the current one is refused (`400`, field `new_password`).
- ⚪ Second replica: a claim that meets an existing `auth.instance` row now sets this process's holder to `Claimed`.
- ⚪ `same-site` wording: the refusal now says the request came from another site on this domain.

Also fixed: a flaky assertion in `SessionTests` that read a random `bytea` hash as `LATIN1`.
