# 0026. Auth abuse protection

**Date**: 2026-12-06
**Status**: Accepted

> Amended 2026-12-08: the native ID token sign in of [spec 0025](../0025-flutter-sdk/index.md), built alongside this spec, counts against `sign_in_per_ip` like every other sign in (AC-4), before the `"user_tokens"` limiter and any database read. It no longer goes through `OAuthGate`, so `oauth_start_per_ip` counts only the Google and Apple starts, and `auth.sign_in_with_id_token` lists `auth.rate_limited`.

> Amended 2026-12-31: a `null` that removes an override is a change even when the override held the default's own value, because from then on the project follows the default: it is stored, and the event and audit row name the setting with equal values before and after.

## Summary

This spec puts limits on the auth endpoints a script hammers first: sign in, sign up, the magic link and passcode sends, the other auth emails and the Google and Apple starts. Each is counted per client address and, where an email is involved, per email, and a request over a limit answers `429` `auth.rate_limited` with `Retry-After` before any database read, password hash or email. Every project can loosen or tighten its limits, its password rules (minimum length, the breached password check) and its failed sign in lock on a new Security page under the console's Auth area, which becomes a set of sub pages that feature 28 extends. A server rendered app (Next.js through `orvano/next`) can now name the real end user's address with a narrow API key, so the limits and session addresses see each user instead of the app server.

## Requirements

**User stories**:
- As an app developer, I want sign in, sign up and auth emails limited per address and per email without writing anything, so that a script cannot guess passwords, enumerate users or flood inboxes through my project.
- As an app developer, I want to see and change those limits, my password rules and the failed sign in lock on one console page, so that a busy app or a strict one gets the numbers it needs.
- As an app developer with a Next.js app, I want Orvano to see my users' real addresses, so that one noisy user does not lock everyone out and sessions show where each user signed in.
- As a self hoster, I want sane defaults, a way to switch every auth limit off for load tests, and limits on the console's own forgot password email, so that my instance is protected without tuning.
- As a contributor building feature 28, I want the Auth area split into sub pages driven by one list, so that Users and Sign in methods slot in as entries.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `GET /v1/auth/security_settings` (`management`, `.RequiresRole(Viewer)`, `.RequiresProject()`, operation `security_settings.get`) answers `200` with the project's effective settings: `limits` holding exactly the seven limits of *Limits and defaults*, each `{max, window_seconds, is_default}`; `sign_in_lock` `{max_failures, window_seconds, is_default}`; `password_min_length` `{value, is_default}`; `breached_password_check` `{value, is_default, available}`; and `updated_at` (`null` until the first change). A project that never changed them answers the instance defaults with every `is_default` `true`. `available` is `Auth:BreachedPasswords:Enabled`.
- **AC-2**: `PATCH /v1/auth/security_settings` (`management`, `.RequiresRole(Developer)`, `.RequiresProject()`, operation `security_settings.update`) takes any subset of `limits` (an object whose keys are limit names, each an object with both `max` and `window_seconds`, or `null`; `limits: null` resets all seven), `sign_in_lock` (object with both fields, or `null`), `password_min_length` (integer or `null`) and `breached_password_check` (boolean or `null`); `null` removes the override so the instance default applies again, an omitted key is left as it is, and a body of `{}` (or `limits: {}`) changes nothing. `breached_password_check: true` is stored even while the instance check is off; the body then shows `value: true, available: false`. It answers `200` with the AC-1 body after the change and, in the same transaction, writes `security_settings.updated` and its audit row (actor the account, diff built by `AuditDiff` from the effective values before and after, naming only the fields that changed). A body that changes no effective value and removes no override answers `200`, writes nothing and no event. `Idempotency-Key` and `Orvano-Dry-Run` work (a dry run validates and answers the would be body, writing nothing).
- **AC-3**: The update refuses with `400` `request.validation_failed` on the field, writing nothing: `max` outside 1 to 10,000; `window_seconds` not one of 60, 300, 900, 3600, 21600, 86400; a limit or lock object missing a field; `sign_in_lock.max_failures` outside 1 to 100; `password_min_length` outside 8 to 64; a wrong type. An unknown limit name or field answers `400` `request.unknown_field`. A viewer gets `403` `auth.role_required`; an API key or user token gets `403` `auth.forbidden`.
- **AC-4**: Every sign in attempt (password sign in, password change, magic link sign in, passcode sign in, password reset, OAuth code sign in, native ID token sign in) counts against the project's `sign_in_per_ip`, keyed by the project and the client address (an IPv6 address by its `/64`), at the point *Check order* names: before any database read (other than the settings cache), hash or write. On password sign in and change it runs before the failure lock, so `auth.rate_limited` wins over `auth.sign_in_throttled`. The attempt over `max` within the window answers `429` `auth.rate_limited` with `Retry-After` (whole seconds to the window's end, at least 1), runs nothing else and writes nothing. Other addresses and other projects are unaffected.
- **AC-5**: Per email sign in: spec 0018's failure lock uses the project's `sign_in_lock` values (a change applies from the next attempt; console accounts keep `Auth:SignIn`). A passcode sign in also counts against `passcode_per_email` keyed by the project and the normalized email, after `sign_in_per_ip` and with the same `429`, whether or not the email has a user or a code.
- **AC-6**: A password sign up counts against `sign_up_per_ip` and then `sign_up_per_email` (the normalized email) after the email parses and the `redirect_url` link builds, and before the password rules, the SMTP check, the taken check, the breached check, the hash and any write; over either answers the AC-4 `429`. `sign_up_per_email` is also the budget for the verification email a sign up with `redirect_url` queues (it does not count `email_per_*`).
- **AC-7**: The magic link send, the passcode send and the password recovery count against `email_per_ip` and then `email_per_email` after their email and `redirect_url` checks and before the SMTP check, any read and any write (`PasswordlessSender` moves its gate call ahead of `IsConfiguredAsync`); over either answers the AC-4 `429`, the same for an email with or without a user. The verification resend counts after the caller's user row is read (a user with no email answers `409` `user.email_missing` first, an already verified one `409` `auth.email_already_verified`), keyed by the user's stored email, before the SMTP check and any write. The 60 second and 5 minute resend rules of specs 0018 and 0021 still apply under the limits.
- **AC-8**: A Google or Apple start counts against `oauth_start_per_ip` in `OAuthGate`, after its validation and before any write, with the AC-4 `429`.
- **AC-9**: Accounting: the per address limit is checked first; a request it refuses does not count per email; a request the per email limit refuses has counted per address. `Retry-After` is the refusing key's own window end. Counting one key is atomic: of many parallel requests at most `max` pass. A request with no client address (`ClientIp` null) skips the per address limits (one `Warning` a minute) and still counts per email. Dry runs count like real requests; an idempotent replay never reaches the endpoint and does not count; a `429` is never stored with its idempotency key (the claim is released), so a retry with the same key counts again. Counts live in process memory: a restart clears them, and a change to a limit's `max` or window starts fresh counts for that limit. Each limit tracks at most `Auth:Limits:MaxTrackedKeys` keys; when full, keys whose window ended are swept, and if it is still full the key with the earliest window end is evicted (counted in `orvano.auth.limit_evictions`); a new key is never left untracked. The API's own rate limit (spec 0006) still runs first.
- **AC-10**: The project's `password_min_length` binds every new end user password (sign up, reset, change), answering `too_short` with a reason that states the minimum; passwords set earlier keep working. With `breached_password_check` off the range API is not called and `orvano.auth.breach_checks` counts `off`; with it on and `Auth:BreachedPasswords:Enabled` off, the check stays off and the body says `available: false`. Console passwords keep spec 0010's 12 characters and the instance switch.
- **AC-11**: The console's `account.send_password_reset` (spec 0024) counts against `account_recovery_per_ip` (`Auth:Limits:AccountRecoveryPerIp`, 10 per hour) and then `account_recovery_per_email` (`Auth:Limits:AccountRecoveryPerEmail`, 5 per hour, the normalized email; both instance wide, no project) before any read, answering the AC-4 `429` the same for a known and an unknown email; its 15 minute rule still applies.
- **AC-12**: With `Auth:Limits:Enabled` `false` no auth limit of this spec counts or refuses; the failure lock, the resend rules and the token lookup limiters still work. Every `Auth:Limits:*` setting is checked at startup and each error names its setting.
- **AC-13**: A request to a `client` or `server` endpoint marked `.RequiresProject()` that carries `Orvano-Forwarding-Key` (a live key of the project named in `Orvano-Project`, holding the scope `auth.forward_client_ip`) and `Orvano-Client-Ip` (one IPv4 or IPv6 literal, no port or zone) is handled as coming from that address: the API rate limit, the anonymous idempotency scope, the token lookup limiters, every auth limit and the session's recorded `ip` use it. The caller is unchanged (anonymous, the user of the bearer token, or the key in `Authorization`, looked up on its own as today). The forwarding key's `last_used_at` is touched as spec 0013 does. Audit rows written by the request record the forwarded address (intended: the audit shows the end user); the real address stays on the `ForwardedClientIp` feature and in the stage's `Debug` log. Because the real address is no longer counted, stage 7 also counts every forwarded request in a partition `forward:<key id>` with the `Server` tier's limit (`Api:RateLimits:Server`, 3,000 a minute), answering spec 0006's `429` `rate_limit.exceeded` past it, so a leaked key cannot send without bound.
- **AC-14**: Forwarding refuses, also on anonymous endpoints (deliberately: the headers are an explicit claim, unlike a stray bearer token, which anonymous endpoints ignore), after the API rate limit has counted the real address (a refusal leaves it in place) and before Auth's Origin and CSRF checks and the endpoint: only one of the two headers, a header sent twice, or an address that is not a literal answers `400` `request.invalid` naming the header; a malformed or unknown key `401` `api_key.invalid` (counted in the `"api_keys"` rejection limiter by the real address), a revoked one `401` `api_key.revoked`, an expired one `401` `api_key.expired`; a key without the scope `403` `auth.scope_required`; a key of another project `403` `project.mismatch`. On any other endpoint, or when `Orvano-Project` is missing or malformed, both headers are ignored.
- **AC-15**: `auth.forward_client_ip` is a 17th scope in `ApiScopes.All` (and so in the contract's scope enum); no endpoint requires it. A key create whose scopes hold it together with any other scope answers `400` `request.validation_failed` on `scopes` (code `forward_scope_alone`), so a key either forwards or works, never both (an update cannot change scopes: spec 0013 refuses `scopes` in its body, and a roll keeps them). `ApiKeyTests`' scope name rule allows this one name, and test helpers that make an "all scopes" key leave it out. The console's create key dialog lists it with a description and makes it exclusive in the picker; its secret is shown once as today.
- **AC-16**: `orvano/next` reads `ORVANO_FORWARDING_KEY` (server only) or a `forwardingKey` option. When set, every call the server client, the route handlers and the proxy refresh make sends `Orvano-Forwarding-Key` and `Orvano-Client-Ip`, the address taken from a `clientIp(headers)` option when given, else the `trustedProxyHops`th `X-Forwarded-For` value counted from the right (option, default 1, 1 to 10; fewer values than hops sends nothing), else `X-Real-Ip`; with no usable address it sends neither header. The docs say the app must sit behind a proxy that appends `X-Forwarded-For` (Vercel, Netlify, Caddy, nginx) and to raise `trustedProxyHops` behind a CDN plus a proxy. The browser client never reads or sends the key. `tools/Orvano.SdkTestServer` prints a `forwarding_key`, and a TypeScript integration test signs in through it and reads the forwarded address on the session.
- **AC-17**: The console's Auth area becomes sub pages under a tab strip of links driven by one `authNav` list in `src/shell/nav.ts`: Emails (`/console/project/auth/`, today's content) and Security (`/console/project/auth/security/`). The Security page shows the seven limits (name, what it counts, max, window from the six choices, shown as an extra "Custom (N minutes)" choice when the stored or default value is not one of them, a Default badge and a per row reset), the failed sign in lock, and the password rules (minimum length, the breach check switch with a note when `available` is false), with loading, error and saving states. Save sends only the changed fields; reset sends `null`. A viewer sees every value with the controls disabled and a note. It meets WCAG AA (labelled controls, `aria-current` on the active tab, visible focus, status not by color alone) and passes axe.
- **AC-18**: `auth.security_settings` sits behind the project wall; `auth.forget_project` deletes the project's row when `project.deleted` arrives.
- **AC-19**: No log line, metric tag, problem body, event or audit row holds an email or the forwarding key; a refusal logs one `Warning` per limit and project at most once a minute naming the limit, the project and the address; `orvano.auth.limit_refusals` counts refusals by `limit`. The contract gains the two operations, `auth.rate_limited`, `security_settings.updated` and the scope; `contract export --check` passes; each operation has a contract case; SDKs are regenerated (`generate --check` passes; the generator's real operation count moves from 81 to 83). The docs site gains `/docs/start/abuse-protection/` with one compiled sample; `deploy/smoke-test.sh` reads the settings through Caddy; every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: limits in the Auth module's existing gates, counted in memory, with per project overrides in one settings row and a scoped API key that forwards the end user's address.

Each limited endpoint calls one `AuthLimiter` with a limit name, the client address and, where it has one, the normalized email; the limiter reads the project's effective settings from a cache over `auth.security_settings` and the instance defaults; and a stage early in the pipeline swaps in a forwarded address when a key with `auth.forward_client_ip` vouches for it.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Calls made here (each with its runner up):
- **Counters in memory** (engineer's pick): one process in v1 (spec 0001), so counts are exact with no write per request and no new outbox exception. Runner up: Postgres counters, which survive restarts.
- **Fixed windows per key**, the rule of spec 0006's `WindowLimiter`: a window starts at the key's first counted request and lasts the window length. Runner up: sliding windows, which smooth the boundary burst (up to twice `max` across two windows) at more memory per key.
- **Per address first, then per email**, so an address over its limit cannot also drain an email's budget. Runner up: count both always, which lets one address lock many emails' sends.
- **Dry runs count**, as spec 0018 counts a dry run sign in, so a dry run is no free oracle. Runner up: dry runs free.
- **Limits only loosen, never switch off** per project (engineer's pick); `max` 1 to 10,000; windows from six fixed choices so the console can always show the stored value. Runner up: any seconds from 60 to 86,400.
- **Overrides in one `jsonb` column**, absent fields meaning the instance default, so a default changed by the operator reaches every project that never overrode it. Runner up: typed nullable columns (sixteen of them, each with a pair check).
- **Settings cache** per project, 30 seconds, dropped after an update commits in this process. What gets cached: the effective settings, including "no row" (all defaults); what invalidates it: a committed update, project delete, the TTL; its size is bounded by the number of projects; stale for at most 30 seconds only if a second process ever runs. A stored value that no longer validates falls back to its default field by field, with a `Warning`. Runner up: a read per limited request.
- **Counters**: one `ConcurrentDictionary` per limit, each key's count updated under that key's own lock, so parallel requests never both take the last permit; a hosted service sweeps ended windows every 60 seconds on `TimeProvider`, and a full table sweeps then evicts the earliest ending window before adding a key. Runner up: the runtime's `PartitionedRateLimiter`, which neither caps nor evicts partitions.
- **No client address skips per address limits** rather than sharing one `ip:unknown` bucket, which would lock out everyone behind a misconfigured proxy together. Runner up: the shared bucket.
- **One detail per kind of refusal** ("from this address" or "for this email") with `Retry-After` from the refusing key; it tells a caller which limit tripped but nothing about whether a user exists. Runner up: one detail and a `limit` extension member.
- **Forwarding stage at Identify order 50**, after the test hosts' stage (order 0) and before Auth's identify stages, so the token and cookie lookup limiters also see the user's address; it parses `Orvano-Project` itself to compare the key's project, and leaves a `RejectedCredential` (the spec 0013 type) on a `RefusedForwarding` feature for a new Authorize stage (order 50, before Auth's 100, so before the Origin and CSRF checks) to answer after the rate limit counted the real address. `TenantContextHolder.ForwardClientIp` works once per request, whether or not a caller is already set. The forwarding key is looked up on its own, beside any key in `Authorization` (two indexed reads at most). Runner up: after the project stage (order 250), which leaves the token limiters on the app server's address.
- **Refusals reuse existing codes** (`request.invalid`, `api_key.*`, `auth.scope_required`, `project.mismatch`); the only new code is `auth.rate_limited`. Runner up: `auth.forwarding_*` codes, more to document for the same meaning.
- **Next.js address source**: the `trustedProxyHops`th `X-Forwarded-For` value from the right (default 1, the value the nearest appending proxy such as Vercel, Caddy or nginx saw, which a browser cannot choose behind it), `X-Real-Ip` only as a fallback, a `clientIp` option for anything else. Runner up: the first value, which the browser controls when a proxy appends.
- **Tests**: the shared test hosts and `tools/Orvano.SdkTestServer` set `Auth:Limits:Enabled=false` (they sign in hundreds of times from `127.0.0.1`); this feature's tests start a host with it on and a manual `TimeProvider`, and vary the address with `X-Test-Peer`. Limit refusals write no event, so `AuditCoverage` needs no change. The Compose smoke test runs with the defaults on.
- **Password policy** takes the project's values: `PasswordPolicy.CheckAsync(password, email, minLength, checkBreaches, ct)` and `PasswordRules.Evaluate(password, email, minLength)`; end user callers (sign up, reset, change) pass the effective `password_min_length` and `breached_password_check && available` from the cache; console callers pass 12 and the instance switch. The policy counts `orvano.auth.breach_checks` `off` when `checkBreaches` is false.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Auth, Rate limits | Add: counted in memory, settable per project on the console's Security page, the console's forgot password included, and a server rendered app names the user's address with an `auth.forward_client_ip` key (spec 0026) |
| Spec 0006, client IP and headers | The client IP may be replaced at stage 6 by a forwarding key (spec 0026); `Orvano-Forwarding-Key` and `Orvano-Client-Ip` join the documented request headers; the handed row 27 is done |
| Spec 0010, handed row 27 | Not folded: the console keeps `auth.sign_in_failures` and `Auth:SignIn`; per project lock values apply to end users only |
| Spec 0013, the scope list | 17 scopes: `auth.forward_client_ip`, required by no endpoint, accepted only as a forwarding key |
| Spec 0016, handed row 27 | Per project session lifetimes move to the Auth scope's Deferred list ("Per project lifetimes") |
| Spec 0017, handed row 27 | Done (AC-7) |
| Spec 0018, password rules and lock; handed row 27 | The minimum length (8 by default) and the breach switch are per project, the lock values too (AC-5, AC-10); the per user reset cap is the per email email limit; per path redirect rules and per project lifetimes move to Deferred |
| Spec 0021, gate and handed row 27 | `SignInEmailGate.CheckAsync` counts `email_per_ip` and `email_per_email`; the passcode cap is `passcode_per_email`; the code length moves to Deferred with lifetimes; shared server addresses are solved by forwarding (shared NAT is not) |
| Spec 0022, `OAuthGate` and handed row 27 | `OAuthGate.CheckAsync` counts `oauth_start_per_ip`; lifetimes and per path rules move to Deferred |
| Spec 0023, shared server address | The accepted risk ends when the app sets `ORVANO_FORWARDING_KEY` (AC-16); without it the old behavior stays |
| Spec 0024, handed row 27 | Done (AC-11) |
| `docs/scope/auth.md` | Row 27 done; Deferred gains "Per project lifetimes and code length" and "Redirect path rules" |
| `website/.../api/rate-limits.mdx` | Points at the new page for auth limits and forwarding |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Auth/Security/` | `AuthLimitNames`, `AuthLimiter` (the keyed fixed window counters, eviction, `CheckAsync`, `CheckInstanceAsync`), `AuthLimitSweepService`, `SecuritySettings` (the effective record and the override document, its validation), `SecuritySettingsStore`, `SecuritySettingsCache`, `SecuritySettingsEndpoints` (get, update), bodies |
| Auth module, existing flows | `SignInEndpoint`, `SignUpEndpoint`, `PasswordResetEndpoints` (recovery and reset), `EmailVerificationEndpoints` (resend), `PasswordlessEndpoints` (both sign ins), `SignInEmailGate`, `OAuthGate`, `OAuthSignInEndpoint`, `AccountResetEndpoints`, `UserSignInThrottle` (project lock values), `PasswordPolicy` callers (project minimum and switch) |
| `AuthOptions`, `AuthErrors`, `AuthMetrics`, `AuthModule` | `Auth:Limits:*`, `auth.rate_limited`, the two metrics, the event, the stage, the table in `forget_project`; `InitialAuth` regenerated |
| `server/src/Modules/Orvano.Modules.Projects/ApiKeys/Forwarding/` | `ClientIpForwardingStage` (Identify 50) and `ForwardingRefusalStage` (Authorize 50) |
| `server/src/Orvano.Infrastructure/` | `TenantContextHolder.ForwardClientIp` (once per request), stage 7's `forward:<key id>` partition, the `ForwardedClientIp` feature (real address, forwarded address, key ID); the two header names in `ApiHeaders`; the contract's header docs |
| `server/src/Orvano.Wire/Api/ApiScopes.cs`, Projects `ApiKeys/` | `AuthForwardClientIp`; the create and update rule that it stands alone; `ApiKeyTests` and the all scope test helpers |
| `sdks/ts/orvano/src/next/` | `config.ts` (`forwardingKey`, `clientIp`, `trustedProxyHops`), `server-client.ts`, `route-handlers.ts`, `refresh.ts`; tests |
| `tools/Orvano.SdkTestServer` | Limits off; makes a forwarding key and prints it |
| `console/src/auth-email/`, `console/src/auth-security/`, `console/src/shell/nav.ts`, `src/app/(console)/project/auth/security/page.tsx` | The tab strip and `authNav`, the Security page, its queries and form; `api-keys.ts` gains the scope |
| `website/src/content/docs/docs/start/abuse-protection.mdx` | The docs page and its compiled sample |
| `deploy/` | Compose passes `ORVANO_AUTH_LIMITS_ENABLED`; the smoke test reads the settings |

### Limits and defaults

| Name | Counts | Keyed by | Default |
|---|---|---|---|
| `sign_in_per_ip` | Password, magic link, passcode, password reset, OAuth code and native ID token sign ins | Project and address | 30 per 5 minutes |
| `sign_up_per_ip` | Password sign ups | Project and address | 20 per hour |
| `sign_up_per_email` | Password sign ups | Project and email | 5 per hour |
| `email_per_ip` | Magic link, passcode, verification and recovery sends | Project and address | 20 per hour |
| `email_per_email` | The same sends | Project and email | 5 per hour |
| `passcode_per_email` | Passcode sign ins | Project and email | 10 per 15 minutes |
| `oauth_start_per_ip` | Google and Apple starts | Project and address | 30 per 5 minutes |

The lock (`sign_in_lock`) defaults to `Auth:SignIn:MaxFailures` and `FailureWindow` (5 in 15 minutes); `password_min_length` to 8; `breached_password_check` to on. An address is spec 0006's caller key (`ip:<address>`, IPv6 cut to its `/64`, `ip:unknown` without one); an email is spec 0010's throttle key (`SignInThrottle.KeyFor`). The counter key is `<limit>:<project>:<subject>:<max>:<window>`, so a changed limit starts fresh.

### Data model

**`auth.security_settings`** (behind the project wall, like every Auth table):

| Column | Type | Notes |
|---|---|---|
| `project_id` | `uuid` | Primary key. No foreign key across schemas |
| `overrides` | `jsonb` not null | Only overridden values: `{"limits": {"<name>": {"max": n, "window_seconds": n}}, "sign_in_lock": {"max_failures": n, "window_seconds": n}, "password_min_length": n, "breached_password_check": b}`; validated by `SecuritySettings` on write and read (a stored value that no longer validates falls back to the default with a `Warning`) |
| `updated_at` | `timestamptz` not null | Last committed change |

**Relationships**: a project has 0 or 1 row; no row means every default. Nothing references it. `auth.forget_project` deletes it.

**State**: none; a row is created by the first update that changes something and kept (an update that resets everything leaves `{}`).

### Flows

**Limit check** (`AuthLimiter.CheckAsync(project, addressLimit, emailLimit?, address, email?)`): with `Auth:Limits:Enabled` off, allow. Read the effective settings (cache). When the address is known, count the address key; over: refusal. Then, when an email is given, count the email key; over: refusal. A refusal is a `ProblemResult` for `auth.rate_limited` with `Retry-After` and a detail naming what was counted ("Too many sign in attempts from this address" or "for this email"), never the email. The console recovery uses `CheckInstanceAsync` with the two instance limits.

**Check order** (where each endpoint calls the limiter):

| Endpoint | Limits | Called after | Called before |
|---|---|---|---|
| Password sign in | `sign_in_per_ip` | `PasswordFlow.Anonymous` | `UserSignInThrottle.ReserveAsync` |
| Password change | `sign_in_per_ip` | the caller and body checks | the lock and the hash |
| Password sign up | `sign_up_per_ip`, `sign_up_per_email` | the email parse and the link build | `PasswordPolicy`, the SMTP check, the hash |
| Password reset | `sign_in_per_ip` | the token's shape check | the `"user_tokens"` limiter and the token read |
| Magic link sign in | `sign_in_per_ip` | the token's shape check | the `"user_tokens"` limiter |
| Passcode sign in | `sign_in_per_ip`, `passcode_per_email` | the email and code shape checks | the `"user_tokens"` limiter |
| OAuth code sign in | `sign_in_per_ip` | the code's shape check | the code read |
| Native ID token sign in (spec 0025) | `sign_in_per_ip` | the body and provider checks | the `"user_tokens"` limiter and the provider read |
| Magic link and passcode sends | `email_per_ip`, `email_per_email` | the email and link checks (`SignInEmailGate`) | `IsConfiguredAsync` (the gate call moves) |
| Recovery | `email_per_ip`, `email_per_email` | the email and link checks | the SMTP check and the user read |
| Verification resend | `email_per_ip`, `email_per_email` | the user read, `user.email_missing`, `auth.email_already_verified` | the SMTP check and any write |
| OAuth start | `oauth_start_per_ip` | its validation (`OAuthGate`) | any write |
| Console recovery | `account_recovery_per_ip`, `account_recovery_per_email` | the email check | any read |

Not limited by this spec (accepted): email verify (`"user_tokens"` counts its misses), refresh (the same, spec 0016), and the console sign in (spec 0010's lock and the API rate limit).

**Update**: validate the body into a new override document; read the row `FOR UPDATE` (or none); compute the effective values before and after; nothing changed and no override removed: answer `200` with no write. Else upsert the row, add `security_settings.updated` and its audit row in the transaction, commit through `ChangeCommitter`, drop the cache entry, answer `200`.

**Forwarding** (`ClientIpForwardingStage`, Identify 50): when the matched endpoint is `client` or `server`, marked `.RequiresProject()`, `Orvano-Project` parses, and either forwarding header is present: check both are single values and the address parses (else refusal `request.invalid`); parse the key (bad: `api_key.invalid`, no read); the `"api_keys"` rejection limiter by the real address; look the key up (unknown: count, `api_key.invalid`); revoked, expired, wrong project, missing scope: their codes. Pass: `tenant.ForwardClientIp(address)`, set the `ForwardedClientIp` feature (real address, forwarded address, key ID) that stage 7 reads for the `forward:<key id>` partition, touch `last_used_at`. A refusal sets a `RefusedForwarding` feature and leaves the address alone; `ForwardingRefusalStage` (Authorize 50) answers it.

### API surface

| Operation | Method and path | Marks | Answers |
|---|---|---|---|
| `security_settings.get` | `GET /v1/auth/security_settings` | `management`, viewer, project | `200` body |
| `security_settings.update` | `PATCH /v1/auth/security_settings` | `management`, developer, project, idempotency, dry run | `200` body; `400`, `403` |

**New error**: `auth.rate_limited` (`429`, "Too many attempts", hint: wait `Retry-After` seconds; a developer can change the limit on the console's Auth Security page; docs `/docs/start/abuse-protection/`). Every limited endpoint in *Check order* declares it with `.WithErrors(...)` (sign in and change keep `auth.sign_in_throttled` too); the console recovery declares it; the SDKs expose both codes. The contract cases and the generator's tests move with these changes.

**New event**: `security_settings.updated` (payload: `project_id`, `changed` (the names of the changed settings), and the before and after effective values of those settings only).

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Any limit | The address | `ITenantContext.ClientIp` after stage 6 (the forwarded one when AC-13 applied, else spec 0006's) |
| Any per email limit | The email key | `SignInThrottle.KeyFor` of the request's email; for the verification resend, of the user's stored email |
| Any limit | `max`, window | `SecuritySettingsCache`: the row's override, else `Auth:Limits:Defaults:<Name>` |
| `429` | `Retry-After` | The key's window end minus now, rounded up, at least 1 |
| Get | `is_default` | Whether the override document holds that setting |
| Get | `breached_password_check.available` | `Auth:BreachedPasswords:Enabled` |
| Get | `sign_in_lock` default | `Auth:SignIn:MaxFailures` and `FailureWindow` |
| Get | `updated_at` | The row, `null` without one |
| Update | The audit diff and event values | The effective values before and after, from the row read `FOR UPDATE` and the defaults |
| Account recovery | Limits | `Auth:Limits:AccountRecoveryPerIp` and `PerEmail` (instance only) |
| Forwarding | The forwarded address | `Orvano-Client-Ip`, IPv4 mapped IPv6 turned into IPv4 |
| Forwarding | The key's project and scopes | `ApiKeyLookup` (spec 0013) by the secret's hash |
| `orvano/next` | The key | `forwardingKey` option, else `ORVANO_FORWARDING_KEY` |
| `orvano/next` | The end user's address | `clientIp(headers)` option, else the `trustedProxyHops`th `X-Forwarded-For` value from the right, else `X-Real-Ip` |
| Stage 7 | The forwarded request's extra partition | `forward:<key id>` from the `ForwardedClientIp` feature, limit `Api:RateLimits:Server` |
| Password rules | Minimum, breach switch | The cache's effective `password_min_length` and `breached_password_check && available` |
| Console | Window choices, ranges | Fixed in `src/auth-security/` (mirrors AC-3) |

### Key invariants

- No limited request reads the database, hashes, sends or writes before its limit check passes (the cache read of the settings is the one exception, and it is a read of `auth.security_settings` only on a miss).
- A limit never reaches 0 per project; only `Auth:Limits:Enabled` switches them off.
- The forwarded address is used only when a live key of the request's own project with `auth.forward_client_ip` vouches for it; the real address is kept on the `ForwardedClientIp` feature.
- Counters hold no email in clear text in logs or metrics (keys in memory only).

### Security model

- Reading the settings: viewer and up; changing them: developer and up (spec 0011's rule for project changes). Loosening limits or switching the breach check off is audited.
- Forwarding: a key holder can choose any address for its own project's requests, which is the point; a key holding only `auth.forward_client_ip` can call nothing else. The key lives only in the app's server environment; docs say to never use a `NEXT_PUBLIC_` name.
- `Orvano-Client-Ip` without a valid key is refused, never silently trusted.
- A leaked forwarding key lets its holder pick addresses, so per address limits stop binding it; the per email limits, the lock and the `forward:<key id>` partition (3,000 a minute) still bind, and the docs say to revoke a leaked key at once.
- `orvano/next` trusts `X-Forwarded-For` only as far as `trustedProxyHops`; an app exposed with no appending proxy lets a browser pick its address, which the docs warn about.
- Accepted: users behind one NAT share address limits; the defaults leave room (30 sign ins per 5 minutes) and a developer can raise them. A restart clears counts. Fixed windows allow up to twice `max` across a window boundary.
- Accepted: anyone can use up an email's `email_per_email` budget (5 per hour), delaying that user's next link or code; the per address limit bounds how many emails one address can do this to.

### Configuration required

- `Auth:Limits:Enabled` (true; Compose `ORVANO_AUTH_LIMITS_ENABLED`)
- `Auth:Limits:MaxTrackedKeys` (100,000 per limit; 1,000 to 10,000,000)
- `Auth:Limits:Defaults:<Name>:Max` and `:Window` for the seven limits (the table's defaults; the same ranges as AC-3, the window as a `TimeSpan` from the six choices)
- `Auth:Limits:AccountRecoveryPerIp:Max`/`Window` (10, 1 hour) and `AccountRecoveryPerEmail:Max`/`Window` (5, 1 hour)
- `orvano/next`: `ORVANO_FORWARDING_KEY` (server only)

### Observability

`orvano.auth.limit_refusals` (counter, tag `limit`, the names of *Limits and defaults* plus `account_recovery_per_ip` and `account_recovery_per_email`), `orvano.auth.limit_evictions` (counter, tag `limit`), `orvano.auth.breach_checks` gains its `off` count for a project switch. One `Warning` per limit and project per minute on refusals; one `Warning` per minute when a limit evicts; one `Warning` per minute when a request has no client address.

### Docs site

`/docs/start/abuse-protection/`: what is limited and the defaults, the `429` and `Retry-After`, the Security page, the instance switch, and forwarding with `orvano/next` (create a key with only `auth.forward_client_ip`, set `ORVANO_FORWARDING_KEY`). Its compiled sample: a TypeScript client catching `auth.rate_limited` and reading `retryAfter`, and a `createServerClient({ forwardingKey })` call.

### Critical test scenarios

- Thirty one password sign ins from one address in 5 minutes: the last answers `429` with `Retry-After` and runs no hash; another address still works, verifies **AC-4**
- Six sends to one email from six addresses: the sixth answers `429`; an unknown email answers the same, verifies **AC-7**, **AC-9**
- A request refused per address does not count per email; a dry run counts, verifies **AC-9**
- Update by a developer: event, audit diff of changed fields only, cache dropped so the next sign in uses the new limit; a no change update writes nothing; a viewer gets `403`, verifies **AC-2**, **AC-3**
- Minimum length 12 refuses an 11 character sign up; breach switch off calls no range API, verifies **AC-10**
- A forwarded sign in records the forwarded `ip` on the session and counts against it; a key without the scope, of another project, or an address with a port each refused with its code, verifies **AC-13**, **AC-14**
- Console Security page: viewer read only, developer save and reset, axe clean, verifies **AC-17**
- A key with `auth.forward_client_ip` and another scope is refused at create; forwarded requests past 3,000 a minute per key answer `rate_limit.exceeded`, verifies **AC-13**, **AC-15**
- A full limit table evicts the earliest ending key and keeps counting new ones; a request with no address skips per address limits, verifies **AC-9**

### Handed to later specs

| Feature | What |
|---|---|
| Deferred: per project lifetimes and code length | Per project values for `Auth:UserSessions`, `Auth:UserEmails`, `Auth:Passwordless`, `Auth:OAuth` lifetimes and the passcode length, as Security page rows |
| Deferred: redirect path rules | Optional allowed paths per web platform for `redirect_url` (specs 0018, 0022) |
| 28. User management & labels | Adds Users and Sign in methods as `authNav` entries. Done by spec 0027 (AC-17): Users is the landing tab, and Emails moved to `/console/project/auth/emails/` |

## Build plan

1. The thread: `auth.security_settings` and `InitialAuth`, `SecuritySettings` with defaults, the cache, `AuthLimiter`, `auth.rate_limited`, `sign_in_per_ip` on password sign in, and `security_settings.get`, satisfies **AC-1**, **AC-4**, **AC-9**, **AC-18**
2. Every limit on every endpoint: the token and code sign ins, sign up, the four sends through the gates, OAuth starts, the console recovery, the instance switch and options, satisfies **AC-4** to **AC-9**, **AC-11**, **AC-12**
3. The update: validation, the event and audit row, cache drop, the project lock values and password rules in the flows, satisfies **AC-2**, **AC-3**, **AC-5**, **AC-10**
4. Forwarding: the scope, the tenant change, both stages, the refusals, satisfies **AC-13** to **AC-15**
5. `orvano/next` forwarding and the SDK test server's key, with tests, satisfies **AC-16**
6. Console: `authNav`, the tab strip, the Security page, the scope in the key dialog, Playwright and axe, satisfies **AC-15**, **AC-17**
7. Close: leaks, metrics and logs, contract and SDKs, the docs page, the smoke test, amendments, satisfies **AC-19**

## Consequences

**Positive**:
- Guessing, enumeration and inbox flooding cost a script one address per handful of tries, before any expensive work.
- Projects tune limits and password rules themselves, audited, without an instance restart.
- Server rendered apps stop sharing one address, so limits, sessions and the token limiters see real users.
- The Auth area has room for feature 28.

**Negative / tradeoffs**:
- Counts reset on restart and would not be shared if a second process ever ran; scale out must move them (Valkey or Postgres).
- A NAT'd office shares address limits; a stranger can delay one email's links for up to an hour.
- A forwarding key is one more secret for the app to keep server side.
- Tests and the SDK test server run with limits off, so this feature's own tests carry the coverage.

**Neutral**:
- One new table, regenerated baseline; one new scope; two operations; one error code; one event.

## Follow-up

- [x] When v1 scales beyond one process (spec 0001), move the counters to a shared store. Tracked in the scope under "Scale out across instances".
- [x] Revisit sliding windows if the boundary burst shows up in practice. Tracked in the auth scope as "Sliding window auth limits".
- [x] Cross check option not taken: ship forwarding first and the Security page as a second feature. Kept as one feature because the scope row names the page.
