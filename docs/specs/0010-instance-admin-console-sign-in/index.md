# 0010. Instance admin and console sign in: a setup token, opaque cookie sessions and deny by default

**Date**: 2026-12-01
**Status**: Accepted

> Amended 2026-12-01 by [spec 0011](../0011-members-roles/index.md): `auth.instance.account_id` is nullable with its foreign key on delete set null, and `IInstanceClaim.GetAsync` returns a nullable account ID. The claim sets `pending_role = 'admin'` on the claiming account, and the session body gains `access` (`member`, `pending` or `none`). Authorize step 7 is replaced by the role steps of spec 0011, and `.RequiresSession()` moved to `Orvano.Infrastructure/Api/Access/`; every management endpoint is checked by role. The startup repair queues the setup job only when the claim has an account and the organization has no member at all, and the job adds the claimant only when the organization has none, so a removed claimant is never added back.

> Amended 2026-12-02 by [spec 0012](../0012-projects-platforms/index.md): the Projects module's `Identify` and `Authorize` stages run at order 200, after Auth's at 100, so a missing session or a wrong role is refused before a project header is judged, and a caller with no session never learns whether a project exists.

> Amended 2026-12-02 by [spec 0013](../0013-api-keys/index.md): `Authorize` step 4 answers a credential refused in `Identify` (`RejectedCredential`) with its own code, and a `WWW-Authenticate: Bearer error="invalid_token"` header on a `401`, before `auth.required`. Two steps follow it: a key caller on an endpoint whose surface is not `client` or `server` gets `403` `auth.forbidden`, and a key caller with no scope list is refused (fails closed). A new last step checks the scope (`auth.scope_required`). `RejectedCookieLimiter` moves to `Orvano.Infrastructure/Api/Access/RejectionLimiter.cs`, keyed by `CallerKeys.ForAddress` (IPv6 by `/64`), as the keyed singletons `"cookies"` and `"api_keys"`.

> Amended 2026-12-02 by [spec 0014](../0014-audit-log/index.md): the handoff is done: reading maps the literal actor type `anonymous` through `AuditActorType` in `Orvano.Wire`, which lists it; `ActorType` is unchanged.

> Amended 2026-12-05 by [spec 0016](../0016-sessions-tokens/index.md): `Authorize` gains a user surface step after the key surface step: a `user` caller (an access token) on an endpoint whose surface is not `client` gets `403` `auth.forbidden`. `CredentialErrors` adds the four token codes, and `RejectionLimiter` adds the keyed singleton `"user_tokens"`.

> Amended 2026-12-06 by [spec 0017](../0017-smtp-auth-emails/index.md): the feature 19 row in *Handed to later specs* moves to feature 102, Console account emails: password reset by email for console accounts is not part of the auth emails for end users.

> Amended 2026-12-06 by [spec 0018](../0018-email-password-sign-in/index.md): `PasswordRules` takes the minimum length as a parameter (12 for console accounts, 8 for end users), and both refuse a password made only of white space or holding a control character. AC-5's "no outside call" no longer holds: console passwords (the claim, the account change and `account reset-password`) also take the breached password check of spec 0018 through `PasswordPolicy`, which fails open. The failure lock's upsert is reused per project and email for end users in `auth.user_sign_in_failures`.

> Amended 2026-12-06 by [spec 0019](../0019-typescript-sdk-core/index.md): the *API client* is gone. The console calls `@orvano/management` on the SDK transport (`createTransport` with `url: "/"`, `credentials: "same-origin"`, `retries: 0`), whose credential adds `Orvano-Csrf` on every `POST`, `PATCH` and `DELETE` when the last session read gave a token; a wrapper drops the cached session on any `401` and reads it again on `403` `auth.role_required` or `auth.forbidden`. Problems are the SDK's `OrvanoApiError`, no answer is `OrvanoNetworkError`, and every type comes from the generated models. `apiFetch`, `ApiProblem` and the hand written types are deleted.

> Amended 2026-12-07 by [spec 0024](../0024-console-account-emails/index.md): the handoff row 102 is done. The `Origin` check of AC-10 and AC-11 also covers `account.send_password_reset` (a new `.IgnoresSession()` mark: `Identify` ignores the cookie, `Authorize` checks `Origin` and never asks for `Orvano-Csrf`) and `account.reset_password` (`.SignsIn()`); for these two a present `Origin` must equal the `Api:PublicUrl` origin or be in `Auth:AllowedOrigins`. The anonymous list gains both. Sign in and the account change lock the account row in their transaction and refuse when `password_hash` is no longer the hash they verified. `account.password_reset` adds `via` (`command` or `email`), and `account.password_reset_requested` is new. The account change and the host command also delete the account's reset row. The sign in screen links to the forgot password page; the server line moves there.

> Amended 2026-12-08 by [spec 0031](../0031-cli-core/index.md): the handoff row 36 is done. `auth.account_sessions` gains `kind` (`console` or `cli`) and `client_name`, and the session cap counts each kind on its own. AC-12's "CLI logins later" is done: a CLI login may call `account.get_session` and `account.delete_session` only. The session body gains `session.kind`, and `account.signed_in` gains `via` and `client_name`.

> Amended 2026-12-08 by [spec 0033](../0033-agent-tokens/index.md): `Identify` gains the agent token stage at order 160 (`ora_`), and `Authorize` adds the agent steps: an agent caller with no scope list is refused (fails closed), it may call `management` endpoints only with `.AllowsAgents`, a project route other than its own answers `404` `project.not_found`, every change needs an issuer with at least the developer role (`auth.role_required`), and a dry run only token needs `Orvano-Dry-Run: true` (`agent_token.dry_run_only`).

> Amended 2026-12-31: the default of `Auth:Password:MaxConcurrentHashes` stops at 64, the most the setting takes, so a server with more than 64 processors starts on its defaults.

> Amended 2026-12-31: the HTTPS guard takes every loopback address (`127.0.0.0/8`, `::1` and the IPv4 mapped form), as the `Api:PublicUrl` check does, so a local server that starts on one can be claimed. A credential or project lookup that Postgres refuses for good (a missing column or right) still answers `503` and is now logged as `Error`; an outage stays a `Warning`.
>
> Amended 2026-12-31: `last_seen_at` is written when it is older than 5 minutes or than a tenth of `Auth:Sessions:IdleTimeout`, whichever is shorter, so a session in use outlives every idle timeout the setting takes. The `account reset-password` command answers exit code 1 and writes nothing when the account was deleted while the password was typed.

## Summary

This spec decides how a fresh Orvano instance gets its first admin and how people sign in to the console. While nobody has claimed the instance, `orvano` logs a one time setup token. The person who enters it on `/console/setup/` becomes the instance admin, and a stranger who finds the server first cannot. Console sessions are random tokens in a host only cookie, stored in the database only as a hash, so they can be ended at once. Every change also needs a CSRF header (a check that the request came from the console itself, not from another site). For building, this means a new `Auth` module, a members table pulled forward from feature 13, the `Identify` and `Authorize` stages of the `/v1` pipeline (every endpoint now needs a signed in caller unless it is marked anonymous), two console screens, an account menu, a host command that resets a lost password, and one new package (NSec, for Argon2id password hashing).

## Requirements

**User stories**:
- As a self hoster, I want to claim my new instance with a token only I can see in the server logs, so that nobody who stumbles on the URL first can take it over.
- As the instance admin, I want to sign in and out of the console, so that only people with an account can see or change anything.
- As the instance admin, I want to change my password and sign out of every device, so that I can recover from a leaked password or a lost laptop.
- As a self hoster who forgot the admin password, I want one command on the server that sets a new one, so that a lost password does not mean reinstalling.
- As a contributor building later endpoints, I want every endpoint to need a caller unless I say otherwise, so that forgetting a check never exposes data.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `GET /v1/setup` with no credentials answers `200` `{"claimed": false}` on an instance with no `auth.instance` row, and `{"claimed": true}` once the claim has committed. It reveals nothing else, and it answers even when a stale cookie is sent.
- **AC-2**: While the instance is unclaimed, each start of `orvano` logs exactly one `Warning` line, once the database is ready. The line holds the setup token (eight groups of four Crockford base32 characters joined by `-`, 160 random bits) and the path `/console/setup/`. A new token is made at each start and kept in memory only. When `Auth:SetupToken` is set to something other than empty or spaces (Compose passes an unset variable as empty), that value is the token. It is normalized like typed input (see *Tokens and formats*) and must then be 24 to 128 characters of the Crockford alphabet, or startup stops naming the setting and never showing its value, whether or not the instance is claimed. The log line then says the token came from settings, without the value. Once claimed, no token line is logged and no token is held. When the announcer's check fails (the database is down), it logs at `Error`, retries every 5 seconds, and never stops the host.
- **AC-3**: `POST /v1/setup/claim` with the right token (case, spaces and `-` ignored; `I` and `L` read as `1`, `O` as `0`), an email, a name, a password and an organization name answers `201` with `Location: /v1/account/session`, the session body and the cookie of AC-9. The `auth.instance` row, one account, one session, the events `instance.claimed` and `account.signed_in`, and their two audit rows commit in one transaction. A wrong token answers `403` `setup.token_invalid` and creates nothing. Once claimed, every claim answers `409` `setup.already_claimed`, with the right token or not, and creates nothing. Before the announcer has checked the database at this start, a claim answers `503` `service.unavailable`. Twenty concurrent claims with the right token give exactly one `201`, nineteen `409` and one account. A dry run runs the checks and the inserts inside its transaction (so its envelope lists both events), commits nothing, keeps the token, sets no cookie and counts no metric.
- **AC-4**: After `instance.claimed`, the Projects module creates exactly one organization (the claimed name and a slug derived from it) and one `admin` member for the claiming account, with the events `organization.created` and `member.added` and their audit rows, in one transaction. Delivering the event or running the job again creates nothing more. When the job died, the next start of `orvano` sees a claim with no member for its account and enqueues the job again. Until it is done, `GET /v1/account/session` answers `organization: null`; afterwards it shows the organization and the role `admin`.
- **AC-5**: A password is stored only as an Argon2id PHC string with `m=65536`, `t=3`, `p=1`, a 16 byte random salt and a 32 byte hash. A new password must be 12 to 256 characters after Unicode NFKC normalization and must not equal the account's email, ignoring case; otherwise the request answers `400` `request.validation_failed` naming the field. A stored hash with another algorithm or version, or a lower `m` or `t`, is replaced on the next successful sign in. With logs at `Debug`, across a claim, a sign in, a failed sign in, a password change and a reset, no password, setup token or session token appears in the logs, any problem body, `core.outbox_events`, `core.events`, `core.audit_events` or `core.idempotency_keys`.
- **AC-6**: `POST /v1/account/sessions` with an account's email (any case, outer spaces trimmed) and the right password answers `201` with `Location: /v1/account/session`, the session body and the cookie of AC-9, and writes `account.signed_in` with its audit row. A wrong password and an unknown email both answer `401` `auth.invalid_credentials` with the same body, and both run one Argon2id hash, so their timing does not tell them apart. A failure for an email that matches an account writes one audit row `account.sign_in_failed` (actor `anonymous`, target that account, the client IP) and no event; a failure for an unknown email writes only a log line and the metric. When the request also carries a valid session cookie, that old session is ended in the same transaction as the new one is made, and `account.signed_in` counts it in `sessions_ended`. When every hashing slot is busy and the wait queue is full, or a request waits more than 10 seconds, it answers `503` `auth.busy` with `Retry-After: 1`. A dry run verifies the password, makes no session, sets no cookie and counts no metric.
- **AC-7**: Each sign in attempt is counted before its password is checked, in one atomic statement, so parallel attempts cannot slip past the limit. The 5th counted attempt for one email within 15 minutes locks that email for 15 minutes from that attempt; while locked, every sign in for it answers `429` `auth.sign_in_throttled` with `Retry-After` (whole seconds, at least 1), even with the right password, runs no hash and writes no audit row. A success clears the count. Other emails are not affected. The count survives a restart, and dry run sign ins count like real ones (a dry run success clears the count too).
- **AC-8**: A session is valid until 7 days after its last use and never more than 30 days after it was made. Its `last_seen_at` is written at most once every 5 minutes (more often only under an idle timeout below 50 minutes). An expired, unknown or malformed cookie is treated as no caller, and any answer other than `2xx` to a request that carried one also clears the cookie. The database holds only the SHA-256 of a session token. An account keeps at most 50 sessions; making the 51st ends the oldest and counts it in that sign in's `sessions_ended`. The cap counts console sessions only; CLI logins have their own cap (spec 0031). On an anonymous `GET` endpoint the cookie is not looked up at all, and on any anonymous endpoint a failed lookup counts as no caller, so the contract and setup status keep answering while the database is down.
- **AC-9**: The session cookie is `__Host-orvano_session`, with `Path=/`, `Secure`, `HttpOnly`, `SameSite=Strict`, no `Domain`, and a `Max-Age` that ends at the session's 30 day limit. The token is 32 random bytes in base64url. It appears in no response body, no log line and no `core.idempotency_keys` row. A claim or sign in over plain HTTP to a host other than `localhost`, `*.localhost` or a loopback address (`127.0.0.0/8`, `::1`) answers `400` `auth.https_required` before any check, because the browser would drop the cookie.
- **AC-10**: For a caller identified by a session cookie, a `POST`, `PATCH` or `DELETE` without `Orvano-Csrf`, or with a value other than the session's CSRF token, answers `403` `auth.csrf_failed`, and the handler does not run. For any `POST`, `PATCH` or `DELETE` under `/v1` that carries a valid session cookie, and for the claim and sign in endpoints, a present `Origin` that is neither the request's own origin nor in `Auth:AllowedOrigins`, or a `Sec-Fetch-Site` of `cross-site` or `same-site`, answers `403` `auth.csrf_failed`. `GET` needs no CSRF header. The CSRF token is returned by the claim, by sign in and by `GET /v1/account/session`.
- **AC-11**: Every `/v1` endpoint not marked `.AllowAnonymous()` answers `401` `auth.required` to a request with no valid caller. The two stages act only on a request matched to a real `/v1` endpoint, so an unknown `/v1` path still answers `404` `route.not_found` and a wrong method `405` with `Allow` (spec 0006), and `/healthz`, `/readyz` and `/console` are untouched. A convention test on the real host (without the test probes) fails unless the anonymous endpoints are exactly `contract.get_openapi`, `contract.get_events`, `contract.get_errors`, `setup.get_status`, `setup.claim` and `account.create_session`. The three contract endpoints answer `200` with no credentials and also to a session caller (the condition spec 0007 set for this feature).
- **AC-12**: A session caller gets `403` `auth.forbidden` from any endpoint tagged `client` or `server` that is not anonymous. Endpoints tagged `management` work for it. The `/v1/account` endpoints need a session caller: any other kind of caller (a test caller today, API keys and CLI logins later) gets `403` `auth.forbidden`. A CLI login may call `account.get_session` and `account.delete_session` only (spec 0031).
- **AC-13**: `DELETE /v1/account/session` ends the caller's session, writes `account.signed_out` and its audit row, clears the cookie and answers `204`; the old cookie then gets `401`. `DELETE /v1/account/sessions` ends every session of the account the same way, with one event and one audit row. A dry run of either ends nothing and does not clear the cookie. The console treats a `401` from either as signed out.
- **AC-14**: `PATCH /v1/account` changes the name, the password, or both, and answers `200` with the account. A password change needs `current_password`; while the account's email is locked (AC-7) it answers `429` `auth.sign_in_throttled` with no hash; a wrong one answers `403` `account.current_password_wrong`, changes nothing, counts toward the lock, and writes the audit row `account.sign_in_failed` with the account as actor. A password change ends every other session of the account and replaces the caller's session with a new one (a new cookie and a new CSRF token, which the console reads again from `GET /v1/account/session`). It writes `account.updated` (name) or `account.password_changed` (password), with audit rows that never hold a password.
- **AC-15**: `account reset-password --email <email>`, run with the host binary on the server, reads a new password (prompted twice without echo on a terminal, or one line with `--password-stdin`), applies the rules of AC-5, ends every session of the account, clears its throttle, writes `account.password_reset` and its audit row with actor `system`, prints no secret and exits `0`. An unknown email exits `1` and names no other account. `account list` prints each account's email, name and creation time. Neither command starts the web server or any hosted service, and both refuse to run before the `auth` schema exists.
- **AC-16**: In the console, on an unclaimed instance every page leads to `/console/setup/`. After a claim the console shows a "finishing setup" state until the organization exists, then opens the Projects page. Signed out, every page leads to `/console/sign-in/?next=<path>`; after sign in the console returns to `next` only when it is a path under `/console/`, else to the Projects page. Signed in, the top bar has an account menu with the name and email, change password, sign out, and sign out everywhere. When the API cannot be reached (a network error, `503` or `429`), the gate shows one "can't reach Orvano" state that retries by itself and has a retry button. On a page that is not a secure context (plain HTTP to a non local host), both entry screens say that HTTPS is needed instead of showing the form. The setup and sign in screens and the account menu pass the axe checks and work with the keyboard alone.
- **AC-17**: Compose passes `ORVANO_SETUP_TOKEN` to `orvano` only, `.env.example` documents it with no value, and the smoke test claims the instance through Caddy over HTTPS with the token read from the logs, reads the session with the cookie, and signs out. In the contributor AppHost the console dev server reaches the API through a dev proxy, and sign in works there.
- **AC-18**: The `Orvano.Auth` meter exposes the instruments in *Observability*, and service defaults export it. A daily job deletes sessions past their limits and throttle rows whose window ended more than a day ago.
- **AC-19**: The docs site has a first run page (finding the token, claiming, signing in, sessions, a lost password) with a compiling sample, `deploy/README.md` has the setup token steps, and the amendments in *Where this spec changes earlier documents* are applied.

## Decision

**Chosen option**: Option 1: our own small session layer in a new `Auth` module, with opaque tokens in a host only cookie and deny by default `Identify` and `Authorize` stages in the `/v1` pipeline.

First run is guarded by a setup token from the logs; Auth owns accounts and sessions and announces the claim as an event, the Projects module creates the organization and the admin member from it, and every `/v1` endpoint needs a caller unless it is marked anonymous.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `aspire` (`microsoft/aspire-skills`, `.claude/skills/aspire/`) · `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Where the `nextjs-app-router-patterns` skill suggests middleware or server side redirects for auth, this spec wins: the console is a static export (spec 0003), so the session gate runs in the browser.

Your answers, fixed as requirements:

- **Claim guard**: a setup token logged while unclaimed; `Auth:SetupToken` (Compose `ORVANO_SETUP_TOKEN`) pins it for the install script.
- **Setup form**: email, password, your name and the organization name.
- **Lost password**: a host command run with `docker compose exec`.
- **Session life**: 7 days idle, 30 days at most.
- **Two modules**: event driven. Auth commits the claim; Projects reacts.
- **Sessions**: an opaque token; the server keeps only its SHA-256.
- **CSRF**: a `__Host-` cookie with `SameSite=Strict`, an `Orvano-Csrf` header derived from the session, and an `Origin` check.
- **Default**: deny. Anonymous endpoints are marked and listed in a test.
- **Argon2id**: NSec (libsodium).
- **Console API calls**: a small hand typed client, replaced by the SDK at feature 21.
- **Passwords**: 12 to 256 characters, no outside call.
- **Throttle**: 5 attempts per email in 15 minutes, then `429` for 15 minutes (the cross check moved the lock to start at the 5th attempt and the count to before the hash).
- **Audit**: the claim, sign in, sign out, password changes and failed sign ins (the cross check narrowed failures to those against a real account, so made up emails cannot flood the log).
- **Look**: the design system and the console shell; no mockup.
- **Account actions**: change own password and sign out everywhere (listing sessions waits for a later feature).
- **Surfaces**: a session caller reaches `management` endpoints only.
- **Token life**: until claimed, a new one per start.
- **Agent Skills**: none found for NSec or Argon2id; recorded as declined.
- **References**: none.

Calls made here (the reasoning and the runner up for each are in `rationale.md`):

- **Paths**: console identity lives under `/v1/account` and `/v1/setup`, leaving `/v1/auth` to end users (feature 18).
- **Organization creation**: the Projects consumer enqueues a job; the job does the work. Consumers stay database only and quick.
- **Claim record**: a one row `auth.instance` table (the claiming account and the organization name) behind a transaction scoped advisory lock. It is the claimed marker, and it lets Projects repair a dead organization job at the next start.
- **CSRF token**: HMAC-SHA256 of a fixed label keyed by the raw session token. Nothing to store.
- **Argon2id settings**: `m=65536` (64 MiB), `t=3`, `p=1`, with at most `Auth:Password:MaxConcurrentHashes` hashes at once.
- **Failed sign in audit**: the audit writer records the literal actor type `anonymous` for these rows only. `ActorType` in `Orvano.Wire` stays unchanged, so no event or SDK ever lists it. Only failures against a real account are audited.
- **Throttle counting**: each attempt is counted before the hash, in one atomic upsert; a success deletes the row.
- **Hash limit**: at most `Auth:Password:MaxConcurrentHashes` at once, a wait queue of 8 times that, a 10 second wait at most, then `503` `auth.busy`.
- **HTTPS**: claim and sign in refuse plain HTTP except on a loopback host, so a dropped cookie never looks like a working sign in.
- **Bookkeeping without events**: the session touch, the throttle counter and a hash upgrade write no outbox event, like rate limit counters.
- **Dry runs and the throttle**: failures are counted on their own connection, so a dry run cannot be used to guess passwords for free.
- **Session cap**: 50 per account.
- **Session ID**: a new prefix `ses` (`AccountSessionId`), because it appears in events and audit rows.
- **Dev console**: a Next dev rewrite for `/v1` plus `Auth:AllowedOrigins`, set only by the AppHost.
- **Email rule**: trimmed, 3 to 254 characters, exactly one `@`, no spaces or control characters. One normalized form (trim, NFKC, `ToLowerInvariant`, computed in C#) is stored as `email_normalized` and used for uniqueness, lookup and the throttle key.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, stack table | "Data Protection keys in Postgres" | No ASP.NET Core Data Protection in v1. Session and CSRF tokens need none. A later feature that needs it decides where its keys live |
| Design spec, Auth | "minimum length 8" | Stays for end users (feature 20). Console accounts need 12 |
| Spec 0003 | "There is no sign in yet, so every console page is public" | Every page except `/console/setup/` and `/console/sign-in/` needs a session. These two pages are not rail destinations, so they set their own title instead of reading `nav.ts` |
| Spec 0005, prefix registry | No session prefix | `ses`, `AccountSessionId`, kind "account session", owner Auth |
| Spec 0005, target model | `auth.accounts`: `id`, `email` (unique, ignoring case), `password_hash` | Adds `email_normalized` (the unique column that carries "ignoring case"), `name`, `password_changed_at`, `created_at`, `updated_at`. Adds `auth.instance`, `auth.account_sessions` and `auth.sign_in_failures` |
| Spec 0005, target model | `projects.members` built by feature 13 | Built here, with `created_at` and `updated_at`. Feature 13 adds the endpoints and enforces the roles |
| Spec 0005, audit | `actor_id` is null only when `actor_type` is `system` | Null when `actor_type` is `system` or `anonymous` (the check `ck_audit_events_actor` in `CoreDbContext` changes). `AuditEntry` gains `Anonymous`: when true the writer checks it first, before reading `ITenantContext.Actor` (which throws when no caller is set), and writes `actor_type` `anonymous` with `actor_id` and `actor_name` null. `ActorType` in `Orvano.Wire` is unchanged; feature 16 maps the literal when it reads audit rows |
| Spec 0005, *Handed to later specs* | Feature 12 "adds the Data Protection keys table to `core`" | It adds none (see the first row) |
| Spec 0005 and `server/AGENTS.md`, migrations | Each schema adds a migration per change (`core` has eight) | Until the first public release (v1.0, feature 101), each schema keeps exactly one baseline migration, `Initial<Schema>`. A schema change deletes the baseline and its snapshot and generates them again (hand written SQL such as RLS walls, expression indexes and functions is carried into the new file), and dev and test databases are recreated, never upgraded in place. The startup migrator, its advisory lock and the history table per schema are unchanged. From v1.0 on, changes are normal additive migrations. Your rule, set during this spec |
| Spec 0006, stages 6 and 8 | Empty | `Identify` reads the session cookie; `Authorize` checks CSRF and `Origin`, denies by default and enforces surfaces for session callers. Both act only on a request matched to a real `/v1` endpoint. `.AllowAnonymous()` (the ASP.NET Core metadata, safe without `UseAuthorization`) marks an open endpoint. The session `Identify` skips a request whose caller is already set, so the test `Identify` stage keeps working; its callers are not session callers, so the surface and CSRF rules skip them |
| Spec 0007 | No security in the OpenAPI document | A `session` security scheme (cookie `__Host-orvano_session`) on every endpoint that needs a caller, `security: []` on anonymous ones, and the `Orvano-Csrf` header on unsafe ones. `x-orvano-sdk` is unchanged |
| Spec 0009, *Handed to later specs* | Feature 12 encrypts the Data Protection key ring | Nothing to encrypt. Feature 12 still sets the actor that `data_key.created` records, through the `Identify` stage |
| Root `AGENTS.md` rule | "Every state change writes its outbox event in the same transaction" | Three more named exceptions: the session touch, the sign in throttle counter and a password hash upgrade. For `/sync` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Auth/` | New module, schema `auth`. Public: `AuthModule.AddAuthModule`, `AuthModule.MapAuthEndpoints`. Internal, by feature folder: `Setup/` (status, claim, `SetupToken`, `SetupAnnouncer`), `Sessions/` (create, read, end one, end all, `SessionCookie`, `SessionTokens`, `IdentifyStage`, `AuthorizeStage`, `CsrfGuard`), `Account/` (update), `Passwords/` (`PasswordHasher`, `PasswordRules`), `SignIn/` (`SignInThrottle`), `Commands/` (the two host commands), `Persistence/` (`AuthDbContext`, migrations), `AuthOptions`, `AuthMetrics`, `AuthEvents`, `AuthErrors`, the trim job |
| `server/src/Modules/Orvano.Modules.Projects/` | `Members/` (the `members` table and `Member` aggregate), `Setup/` (the `instance.claimed` consumer, the `projects.setup_organization` job, the slug rule, the startup repair task), `MembershipDirectory`, the `InitialProjects` baseline generated again with `members` |
| `server/src/Orvano.Contracts/` | `IMembershipDirectory` (`FindByAccountAsync`), `AccountMembership`; `IInstanceClaim` (`GetAsync`, returning the claiming account ID and organization name, or nothing), implemented by Auth |
| `server/src/Orvano.Wire/` | `AccountSessionId`, the event payloads in *Events* |
| `server/src/Orvano.Infrastructure/` | `AuditEntry.Anonymous`, the audit writer branch and the changed `ck_audit_events_actor`; the eight `core` migrations folded into one `InitialCore` baseline; `ApiSurface` lookup for the `Authorize` stage; the OpenAPI security scheme; the convention test's anonymous list hook; `Api/Contract/ContractEndpoints.cs` gains `.AllowAnonymous()` on its group |
| `server/src/Orvano.Host/Program.cs`, `Commands/` | Registers the module after Projects; dispatches `account reset-password` and `account list` like `contract export` |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | Adds the `Orvano.Auth` meter |
| `server/src/Orvano.AppHost/AppHost.cs` | `Auth__AllowedOrigins__0` set to the console endpoint; `ORVANO_API_URL` passed to the console |
| `server/tests/` | The test classes in *Critical test scenarios*; `OrvanoAppFactory` helpers to claim and sign in; the probe endpoints marked anonymous or given a test caller; `ContractCases` for each new operation |
| `console/next.config.ts` | `output: "export"` only for builds; a dev only rewrite of `/v1/:path*` to `ORVANO_API_URL` (`basePath: false`) |
| `console/src/lib/api/` | `apiFetch`, `ApiProblem`, the hand written types, the CSRF and idempotency headers |
| `console/src/auth/` | `SessionGate`, `useSession`, `AccountMenu`, `ChangePasswordDialog`, `safeNext` |
| `console/src/app/(entry)/setup/`, `console/src/app/(entry)/sign-in/` | The two screens, under a layout with no rail |
| `console/tests/` | Playwright route mocks for `/v1/setup` and `/v1/account/session`, so existing page tests stay signed in; tests for the gate and both screens |
| `deploy/compose.yaml`, `.env.example`, `README.md`, `smoke-test.sh` | The setup token setting, steps and smoke checks |
| `website/src/content/docs/docs/start/first-run.mdx`, `website/samples/typescript/setup-status.ts` | The docs page and its sample |
| `Directory.Packages.props` | `NSec.Cryptography` |

### Data model

Schema `auth` (Auth module, EF Core, one `InitialAuth` baseline per the migrations rule above). No table here has `project_id`, so none takes the project wall.

| Table | Columns | Keys and rules |
|---|---|---|
| `auth.instance` | `id smallint` (always `1`), `account_id uuid`, `organization_name text`, `claimed_at timestamptz`, all not null | PK `id` with check `id = 1`, so there is never a second row. FK `account_id` to `accounts`, delete restricted. Written once by the claim, never changed |
| `auth.accounts` | `id uuid`, `email text`, `email_normalized text`, `name text`, `password_hash text`, `password_changed_at timestamptz`, `created_at timestamptz`, `updated_at timestamptz`, all not null | PK `id`. Unique index on `email_normalized` (trim, NFKC, `ToLowerInvariant`, computed in C#, so it never depends on the database's collation). `email` is stored trimmed, as typed, for display. `name` is 1 to 100 characters after trimming, no control characters |
| `auth.account_sessions` | `id uuid`, `account_id uuid`, `token_hash bytea` (32 bytes), `created_at`, `last_seen_at`, `expires_at timestamptz`, all not null; `ip inet` null, `user_agent text` null (cut to 512 characters); `kind text` not null, default `'console'` (`console` or `cli`), and `client_name text` null (spec 0031) | PK `id`. FK `account_id` to `accounts`, many sessions to one account, delete cascades. Unique index on `token_hash`. Index on (`account_id`, `created_at`) for the cap and sign out everywhere. `expires_at` is `created_at` plus `Auth:Sessions:Lifetime` |
| `auth.sign_in_failures` | `email_key text`, `failures int`, `window_started_at timestamptz`, `locked_until timestamptz` null | PK `email_key` (the same normalized form as `email_normalized`). No FK: unknown emails are counted too. Despite the name, `failures` counts attempts not yet proven good (see the sign in flow) |

Schema `projects` (Projects module):

| Table | Columns | Keys and rules |
|---|---|---|
| `projects.members` | `id uuid` (`mem`), `organization_id uuid`, `account_id uuid`, `role text`, `created_at`, `updated_at`, all not null | PK `id`. FK `organization_id` to `organizations`, delete restricted. `account_id` is an ID only, no FK (it crosses modules). Unique (`organization_id`, `account_id`). Check `role IN ('admin', 'developer', 'viewer')` |
| `projects.organizations` | unchanged (spec 0005) | First run inserts its one row |

"Claimed" means the `auth.instance` row exists. Feature 12 offers no way to make a second account, so the claiming account is the only one until feature 13.

**State transitions**: an instance goes `unclaimed` to `claimed` once, never back. A session goes `active` to `ended` (signed out, ended by a password change or reset, pushed out by the cap) or `expired` (idle or hard limit); both mean the row is deleted or unusable, and the trim job removes expired rows.

### Tokens and formats

- **Setup token**: 20 bytes from `RandomNumberGenerator`, written in Crockford base32 (alphabet `0123456789ABCDEFGHJKMNPQRSTVWXYZ`, 32 characters), shown as eight groups of four joined by `-`. Typed input and a pinned `Auth:SetupToken` are normalized the same way: remove spaces and `-`, uppercase, read `I` and `L` as `1` and `O` as `0`. A normalized value with any other character (including `U`) is wrong (typed) or invalid (pinned). The two are compared with `CryptographicOperations.FixedTimeEquals` on the SHA-256 of both sides. The token holder has three states: `Unknown` (before the announcer's first check), `Token` and `Claimed`.
- **Session token**: 32 bytes from `RandomNumberGenerator`, base64url without padding (43 characters). Stored as `SHA256(raw bytes)`.
- **CSRF token**: `base64url(HMACSHA256(key: raw session token bytes, data: UTF8("orvano/csrf/v1")))`. Recomputed from the cookie on each unsafe request; compared in fixed time.
- **Password hash**: NSec `PasswordBasedKeyDerivationAlgorithm.Argon2id` with `MemorySize = 65536` (KiB), `NumberOfPasses = 3`, `DegreeOfParallelism = 1`, a 16 byte salt and 32 output bytes, over the UTF-8 bytes of the NFKC normalized password. Stored as `$argon2id$v=19$m=65536,t=3,p=1$<salt>$<hash>` (base64 without padding, the PHC format). Verify parses the stored settings, so old rows keep working. A row "needs an upgrade" when its algorithm or version differs, or its `m` or `t` is lower than the current settings; it is then hashed again on the next successful sign in. A fixed dummy hash, made once per process, is verified for unknown emails.
- **Organization slug**: the name lowercased, every run of characters outside `a-z0-9` replaced by `-`, `-` trimmed from both ends, cut to 40 characters and trimmed again; when shorter than 3, `orvano`.

### Request pipeline

Both stages act only when the path is under `/v1` and the request matched a real endpoint carrying surface metadata. A request with no endpoint, or routing's own `405` endpoint, passes through untouched, so spec 0006's `404` and `405` answers are unchanged.

**Session lookup** (`SessionTokens.FindValidAsync(cookieValue)`, shared by `Identify` and the claim and sign in handlers): a value that is not 43 base64url characters, a hash that matches no row, or a session past `expires_at` or past `last_seen_at` plus `Auth:Sessions:IdleTimeout` gives "rejected"; otherwise the session, its account and the expected CSRF token, from one query joining `account_sessions` and `accounts`.

**Identify** (spec 0006 stage 6, registered by the Auth module after any test stage):
1. The caller is already set (the test stage): skip.
2. Endpoints marked `.SignsIn()` (the claim and sign in): skip. Their handlers run the session lookup themselves and set the caller after verifying the person.
3. An anonymous `GET` endpoint: skip the lookup, so the contract and setup status need no database.
4. No `__Host-orvano_session` cookie: leave the caller unset.
5. Run the session lookup. Rejected, or the lookup throws on an anonymous endpoint: leave the caller unset and note `CookieRejected` on the request (a lookup that throws on any other endpoint answers `503` `service.unavailable` as today).
6. A valid session: read its membership through `IMembershipDirectory`, then `TenantContextHolder.Set(Actor(Account, accountId, name), organizationId or null, projectId: null)`. Put a `SessionCaller` (session ID, account ID, expected CSRF token) on `HttpContext.Features`.
7. When `last_seen_at` is older than 5 minutes, `UPDATE ... SET last_seen_at = now` for that row on its own short command. No event.

**Authorize** (stage 8):
1. Unsafe method (`POST`, `PATCH`, `DELETE`) and either a `SessionCaller` or a `.SignsIn()` endpoint: when `Origin` is present it must equal `<scheme>://<host>` of the request (after the forwarded headers stage) or a value in `Auth:AllowedOrigins`, compared ignoring case and with a default port (`:443` for `https`, `:80` for `http`) removed; when `Sec-Fetch-Site` is present it must be `same-origin` or `none`. Otherwise `403` `auth.csrf_failed`, whose `detail` and `Warning` log line name the expected and the received origin, and whose `hint` points at `Api:TrustedProxies` when the scheme looks wrong.
2. Unsafe method with a `SessionCaller`: `Orvano-Csrf` must equal the expected token. Otherwise `403` `auth.csrf_failed`.
3. Endpoint has `IAllowAnonymous` metadata: pass.
4. No caller set: `401` `auth.required` (with `WWW-Authenticate: Bearer`, per spec 0006).
5. A `SessionCaller` on an endpoint whose surface is not `management`: `403` `auth.forbidden`.
6. An endpoint marked `.RequiresSession()` (every `/v1/account` endpoint except sign in) and a caller with no `SessionCaller`: `403` `auth.forbidden`.
7. Pass. Roles are not checked here; feature 13 adds that.

The rate limit stage (7) sits between them, so refused callers still count (spec 0006).

**Cookie writing**: on a `201` from the claim or sign in, `Set-Cookie: __Host-orvano_session=<token>; Path=/; Max-Age=<seconds to expires_at>; Secure; HttpOnly; SameSite=Strict`. On sign out, sign out everywhere, and any answer other than `2xx` to a request that carried a rejected cookie (noted by `Identify`, or by the claim and sign in handlers from their own lookup): the same name with an empty value and `Max-Age=0`.

**HTTPS guard**: the claim and sign in handlers first check that the request scheme (after the forwarded headers stage) is `https`, or that the host is `localhost`, a `*.localhost` name or a loopback address (`127.0.0.0/8`, `::1`). Otherwise they answer `400` `auth.https_required`. The claim, sign in and session read endpoints are marked `.WithSecretResponse()` (their body holds the CSRF token), and the idempotency store keeps only `content_type` and `location` headers, so no token reaches `core.idempotency_keys`.

### Flows

**Claim** (`setup.claim`, anonymous, `.SignsIn()`):
1. The HTTPS guard. Validate the body: `email` (the email rule), `name` (1 to 100 characters after trimming, no control characters), `password` (the password rules), `organization_name` (1 to 63 characters after trimming, no control characters, the rule of spec 0005 and `Organization.TryCreate`).
2. Token state `Unknown`: `503` `service.unavailable`. `Claimed`: `409` `setup.already_claimed` at once, with no hash. `Token`: normalize and compare in fixed time; wrong: log `Warning` with the client IP, answer `403` `setup.token_invalid`.
3. Hash the password (outside any transaction, under the hash limit).
4. Open an `AuthDbContext` transaction, run `SELECT pg_advisory_xact_lock(<constant key for "orvano.setup">)`, then check for the `auth.instance` row. Present: `409` `setup.already_claimed`.
5. Read the clock once. Insert the account, the `auth.instance` row and the session. Set the caller to the new account (`TenantContextHolder.Set`, which `Identify` left unset because the endpoint is `.SignsIn()`). Write `instance.claimed` and `account.signed_in` through the outbox writer and two audit rows. Commit (the EF Core commit point wakes the pipeline).
6. Only after a real commit: set the token state to `Claimed`, set the cookie, count the metric, answer `201` with `Location: /v1/account/session` and the session body.

In a dry run, steps 1 to 5 run inside the transaction (so the dry run envelope lists both events), the commit point rolls back, and step 6 is skipped except the answer: the body carries the would be IDs, `organization: null` and a `csrf_token` of `null`, with no cookie, the token state unchanged and no metric.

**Organization** (Projects): the consumer `projects_setup` (types `instance.claimed`) enqueues `projects.setup_organization` with the payload and `dedupe_key` `setup:<account id>`. The job, in one raw Npgsql transaction through `ChangeCommitter`: if a member row for the account exists, finish; if an organization exists, insert only the member (repair); else build the organization with `Organization.TryCreate` and the member with the `Member` aggregate (so the domain rules run), then insert both. A name the aggregate refuses throws `PermanentJobException`; the claim's validation makes that unreachable. It writes `organization.created` (when it made one) and `member.added`, with audit rows, actor `system` (the job scope's actor, spec 0008). A failure retries per spec 0008.

**Repair at start**: the Projects module's startup database task (step 6 of spec 0005's startup) calls `IInstanceClaim.GetAsync`. When there is a claim and no member row for its account, it enqueues `projects.setup_organization` with the same `dedupe_key`, so a dead or lost job is redone by restarting `orvano`.

**Sign in** (`account.create_session`, anonymous, `.SignsIn()`):
1. The HTTPS guard. Validate. Compute `email_key` (the normalized email).
2. **Reserve the attempt** on a connection of its own from the app `NpgsqlDataSource`, committed at once (no outbox event, so it may commit directly, also in a dry run), with one statement: `INSERT INTO auth.sign_in_failures ... ON CONFLICT (email_key) DO UPDATE` that starts a new window (`failures = 1`, `window_started_at = now`, `locked_until = null`) when the old one started more than `Auth:SignIn:FailureWindow` ago and its lock has ended, and otherwise adds 1; when the new count reaches `Auth:SignIn:MaxFailures`, it sets `locked_until = now + FailureWindow`. It returns the lock as it was before this statement. Locked before: `429` `auth.sign_in_throttled` with `Retry-After`, no hash, no audit.
3. Run the session lookup on the request's cookie, if any (for step 6 and for clearing a rejected cookie).
4. Find the account by `email_normalized`. Verify the password, or the dummy hash when there is no account (under the hash limit).
5. Failure: when the email matches an account, insert the audit row `account.sign_in_failed` with `Anonymous = true` on the reservation's connection, in its own transaction. Log the failure (and, when step 2 just set the lock, a `Warning` that the email is now locked). Answer `401` `auth.invalid_credentials`.
6. Success: delete the throttle row on the reservation's connection (also in a dry run). Then, in the `AuthDbContext` transaction: when the stored hash needs an upgrade, write the new hash; when step 3 found a valid session, delete it; when the account already holds `Auth:Sessions:MaxPerAccount` sessions, delete the oldest; insert the new session; set the caller; write `account.signed_in` (with `sessions_ended` counting the two deletes) and its audit row; commit. After a real commit: set the cookie, count the metric. Answer `201` with `Location: /v1/account/session` and the session body (its `organization` and `role` from `IMembershipDirectory`). In a dry run the transaction rolls back, the body carries the would be session ID and a `csrf_token` of `null`, and no cookie or metric follows.

**Hash limit**: a `SemaphoreSlim` of `Auth:Password:MaxConcurrentHashes`. At most 8 times that many requests wait; a request beyond that, or one that waits 10 seconds, answers `503` `auth.busy` with `Retry-After: 1` (and its reserved attempt stays counted). A cancelled request leaves the queue.

**Session read** (`account.get_session`, management): the session, the account, the membership and the CSRF token from the request's `SessionCaller`. No database write beyond the touch.

**Sign out** (`account.delete_session`) and **sign out everywhere** (`account.delete_sessions`), management: delete the row or rows, write `account.signed_out` (`all` false or true, `sessions_ended` count) and one audit row, commit, clear the cookie, `204`.

**Update account** (`account.update`, management, `PATCH`): `name`, `new_password` and `current_password` are `Optional<T>`; `current_password` is required when `new_password` is present (`400` `request.validation_failed` otherwise). A password change first reserves an attempt for the account's email (step 2 of sign in; locked: `429`), then verifies. A wrong current password writes the audit row `account.sign_in_failed` with the account as actor (not anonymous) and answers `403` `account.current_password_wrong`. A right one deletes the throttle row, then in one transaction: updates the hash and `password_changed_at`, deletes every session of the account (the caller's too), inserts a new session for the caller, writes the events and audit rows; after a real commit it sets the new cookie. The console then reads the session again for the new CSRF token. Events `account.updated` (`fields: ["name"]`) and `account.password_changed`, with audit rows; the name diff is `{"before": {"name": ...}, "after": {"name": ...}}` and the password row has no diff.

**Host commands** (dispatched in `Program.cs` before the web host starts, like `contract export`). They build the host's own service registrations (`AddOrvanoDatabase`, the API services the outbox writer needs, the event catalog, `AddAuthModule`), never start the web server or any hosted service, run the work inside one DI scope with `TenantContextHolder.Set(Actor.System, ...)`, and connect as the app login derived by `DatabaseLogins` (spec 0005), like every request:
- `account list`: prints `email`, `name`, `created_at` per account, oldest first.
- `account reset-password --email <email> [--password-stdin]`: on a terminal, prompts twice without echo and refuses a mismatch; else reads one line from stdin with `--password-stdin` and refuses without it. Applies the password rules. In one raw Npgsql transaction through `ChangeCommitter`: update the hash and `password_changed_at`, delete every session, delete the throttle row, write `account.password_reset` and its audit row (actor `system`). The running `orvano` picks the event up on its next poll. Exit codes: `0` done, `1` unknown email, `2` bad input or the `auth` schema missing.
- Run on the server as `docker compose exec orvano dotnet Orvano.Host.dll account reset-password --email you@example.com`.

**Setup announcer**: a hosted service in the Auth module that waits for the database ready signal (spec 0005), checks for the `auth.instance` row, sets the token state to `Claimed` or to `Token` (and logs the AC-2 line), and stops. A failing check logs at `Error` and is retried every 5 seconds inside the service, so it never throws out and never stops the host.

### Console

- **API client** (`console/src/lib/api/`): `apiFetch<T>(path, init)` calls same origin `/v1/...` with `credentials: "same-origin"`, sends JSON, adds `Orvano-Csrf` from the cached session on `POST`, `PATCH` and `DELETE`, adds a fresh `Idempotency-Key` (`crypto.randomUUID()`) per user action, parses `application/problem+json` into `ApiProblem` (`status`, `code`, `detail`, `hint`, `errors`), and on `401` drops the cached session so the gate redirects. It never retries an unsafe request by itself, so `409` `idempotency.response_unavailable` only reaches the user as an ordinary problem. A `401` from sign out or sign out everywhere counts as signed out. Types are hand written, with a comment that the SDK replaces them at feature 21.
- **Dev proxy**: `next.config.ts` keeps `output: "export"` for `next build` only and adds, in development, a rewrite from `/v1/:path*` to `${ORVANO_API_URL}/v1/:path*` with `basePath: false`. The AppHost sets `ORVANO_API_URL` and `Auth__AllowedOrigins__0`. Before writing it, read the rewrites guide in `node_modules/next/dist/docs/` (console `AGENTS.md`); if this Next version refuses rewrites beside a conditional export, stop and come back to `/architect`.
- **Session gate** (`console/src/auth/session-gate.tsx`, inside the providers in the root layout): queries `GET /v1/account/session` with TanStack Query (key `["session"]`). Loading: a quiet full page skeleton with an `aria-busy` region. `401`: query `GET /v1/setup`; unclaimed leads to `/console/setup/`, claimed to `/console/sign-in/?next=<current path and query>`. Signed in on `/setup/` or `/sign-in/`: go to the Projects page. Signed in with `organization: null`: the "finishing setup" state, polling every second for up to 30 seconds, then an error state whose hint says to restart `orvano` (which repairs the organization) and check `docker compose logs orvano`. A network error, `503` or `429` from the session or setup query: one "can't reach Orvano" state with a retry button, retrying by itself after 2, 4, 8, 16 and then every 30 seconds (or after `Retry-After` when given).
- **Entry screens** (route group `(entry)` with its own layout: no rail, no nav drawer, the Orvano mark and the theme menu, a centered card about 400px wide, tokens only):
  - `/console/setup/`: heading "Set up Orvano", a short explanation, a code block with `docker compose logs orvano | grep "setup token"`, then fields setup token (`autocomplete="off"`, monospace), your name (`name`), email (`email`), password and confirm password (`new-password`, with the 12 character rule shown as help text), organization name. One primary button.
  - `/console/sign-in/`: heading "Sign in", email (`username`), password (`current-password`), one primary button, and a line saying a lost password is reset on the server, linking to the docs page.
  - Both: when `window.isSecureContext` is false, the card says the console needs HTTPS (or `localhost`) and links to the docs page, instead of showing the form. React Hook Form with Zod schemas that mirror the server rules, field errors from `ApiProblem.errors`, a form level alert with `role="alert"` for other problems (including the `Retry-After` wait in words for `429`), the button disabled with a spinner while sending, and focus moved to the first invalid field.
- **Account menu** (top bar, right): a button with the account's initials and an accessible name, opening a menu with the name and email, "Change password" (a dialog with current, new and confirm fields, ending other sessions as the description says), "Sign out", and "Sign out everywhere" (a confirm dialog). After sign out the session query is cleared and the gate leads to sign in.
- **`next`** (`safeNext`): accepted only when it starts with `/console/` and does not start with `//` and holds no `\`; otherwise the Projects page.

### API surface

All under `/v1`, all tagged `management` (console only, in no SDK).

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/setup` (`setup.get_status`) | GET | none | `claimed: bool` | anonymous | none |
| `/setup/claim` (`setup.claim`) | POST | `setup_token: SecretValue` (req), `email: string` (req), `name: string` (req), `password: SecretValue` (req), `organization_name: string` (req) | `201`, `Location`, session body, cookie | anonymous, HTTPS, Origin check | `403` `setup.token_invalid`, `409` `setup.already_claimed`, `400` `request.validation_failed`, `400` `auth.https_required`, `503` `service.unavailable`, `503` `auth.busy` |
| `/account/sessions` (`account.create_session`) | POST | `email: string` (req), `password: SecretValue` (req) | `201`, `Location`, session body, cookie | anonymous, HTTPS, Origin check | `401` `auth.invalid_credentials`, `429` `auth.sign_in_throttled`, `400`, `503` `auth.busy` |
| `/account/session` (`account.get_session`) | GET | none | session body | session | `401` `auth.required` |
| `/account/session` (`account.delete_session`) | DELETE | none | `204`, cookie cleared | session, CSRF | `401`, `403` `auth.csrf_failed` |
| `/account/sessions` (`account.delete_sessions`) | DELETE | none | `204`, cookie cleared | session, CSRF | `401`, `403` |
| `/account` (`account.update`) | PATCH | `name: string` (opt), `new_password: SecretValue` (opt), `current_password: SecretValue` (req with `new_password`) | `200` account, new cookie after a password change | session, CSRF | `403` `account.current_password_wrong`, `400`, `429` `auth.sign_in_throttled`, `503` `auth.busy` |

**Session body**: `session` (`id`, `created_at`, `last_seen_at`, `idle_expires_at`, `expires_at`, and `kind` since spec 0031), `account` (`id`, `email`, `name`, `created_at`), `organization` (`id`, `name`, `slug`) or `null`, `role` (`admin`, `developer`, `viewer`) or `null`, `csrf_token` (string, or `null` in a dry run).

**Account body**: `id`, `email`, `name`, `created_at`, `updated_at`, `password_changed_at`.

**Errors** (each an `ErrorDefinition` with a description, registered with `AddErrors`):

| Code | Status | Title | When |
|---|---|---|---|
| `setup.token_invalid` | 403 | Setup token is wrong | The claim's token does not match. Hint: find it with `docker compose logs orvano` |
| `setup.already_claimed` | 409 | Instance already set up | An account exists. Hint: sign in, or reset the password on the server |
| `auth.invalid_credentials` | 401 | Email or password is wrong | Unknown email or wrong password |
| `auth.sign_in_throttled` | 429 | Too many failed sign ins | The email is locked for its window, with `Retry-After` |
| `auth.csrf_failed` | 403 | Request not from the console | Missing or wrong `Orvano-Csrf`, or a foreign `Origin` or `Sec-Fetch-Site` |
| `account.current_password_wrong` | 403 | Current password is wrong | `PATCH /v1/account` with a wrong `current_password` |
| `auth.busy` | 503 | Too many sign ins at once | The hashing queue is full or the wait passed 10 seconds, with `Retry-After: 1` |
| `auth.https_required` | 400 | HTTPS required | A claim or sign in over plain HTTP to a non loopback host. Hint: serve Orvano over HTTPS (the Compose stack does) |

`auth.required` and `auth.forbidden` come from spec 0006.

### Events

Each is an `EventDefinition<T>` with a summary and a description; payloads live in `Orvano.Wire/Events/`. No payload carries an email, a password or a token.

| Type | Module | Payload |
|---|---|---|
| `instance.claimed` | Auth | `account_id`, `organization_name` |
| `account.signed_in` | Auth | `account_id`, `session_id`, `sessions_ended` (a replaced session and a cap eviction); `via` (`console` or `cli`), `client_name` and `ended_client_names` (spec 0031) |
| `account.signed_out` | Auth | `account_id`, `all`, `sessions_ended` |
| `account.updated` | Auth | `account_id`, `fields` |
| `account.password_changed` | Auth | `account_id`, `sessions_ended` |
| `account.password_reset` | Auth | `account_id`, `sessions_ended` |
| `organization.created` | Projects | `organization_id`, `name`, `slug` |
| `member.added` | Projects | `member_id`, `organization_id`, `account_id`, `role` |

Audit actions use the same strings, plus `account.sign_in_failed` (audit only, written only when the email matches an account: actor `anonymous` from sign in, the account itself from a password change). Targets: `account` with the `acc_` ID for the Auth rows, `organization` and `member` for the Projects rows. Every audit row stores the request's IP and request ID when there is a request (spec 0006).

### Value sourcing

| Action | Value produced or displayed | Source |
|---|---|---|
| Setup status | `claimed` | `EXISTS` on `auth.instance` |
| Announcer | The token | `RandomNumberGenerator`, or `Auth:SetupToken` (empty means unset) |
| Claim | Token state `Unknown`, `Token`, `Claimed` | Set by the announcer at start; `Claimed` after a real claim commit |
| Claim | Account `id`, session `id` | `Guid.CreateVersion7()` (spec 0005) |
| Claim | `email`, `name`, `organization_name` | Request body, trimmed |
| Claim, sign in | `email_normalized`, throttle `email_key` | The email trimmed, NFKC normalized, `ToLowerInvariant` |
| Claim, sign in | `Location` | The constant `/v1/account/session` |
| Dry run claim, sign in | Session and account IDs in the body | Made with `Guid.CreateVersion7()` and never stored |
| Claim, sign in | Session token, CSRF token | `RandomNumberGenerator`; HMAC of the token (*Tokens and formats*) |
| Claim, sign in | `expires_at`, `Max-Age` | The clock read once plus `Auth:Sessions:Lifetime` |
| Any session read | `idle_expires_at` | `last_seen_at` plus `Auth:Sessions:IdleTimeout` |
| Session read, claim, sign in | `organization`, `role` | `IMembershipDirectory.FindByAccountAsync` (Projects); always `null` in the claim's answer |
| Projects repair | The claiming account and organization name | `IInstanceClaim.GetAsync` (Auth, from `auth.instance`) |
| Session read | `csrf_token` | Recomputed from the cookie token |
| Identify | Caller actor and name | `accounts.id`, `accounts.name` |
| Identify | `organization_id` on the context | The membership; `null` before the organization exists |
| Authorize | The expected origin | Request scheme and `Host` after `UseForwardedHeaders` (Caddy sends `X-Forwarded-Proto`; spec 0006 trusts it from private ranges), plus `Auth:AllowedOrigins` |
| Organization job | Organization `name` | `instance.claimed` payload |
| Organization job | `slug` | Derived from the name (*Tokens and formats*) |
| Sign in | `Retry-After` | `locked_until` minus now, rounded up, at least 1 (from the reservation statement) |
| Failed sign in audit | Target ID | The account found by `email_normalized` (no row when none matches) |
| `auth.csrf_failed` detail | Expected and received origin | The request's scheme and host; the `Origin` header |
| Failed sign in audit | IP | `ITenantContext.ClientIp` (spec 0006) |
| Session row | `ip`, `user_agent` | `ClientIp`, the `User-Agent` header cut to 512 characters |
| Console | Path in `next` | `window.location` at the redirect |
| Console | Name and email in the menu | Session body `account` |
| Host command | New password | Terminal prompt, or stdin with `--password-stdin` |
| Every write | `occurred_at`, timestamps | The clock read once per change (spec 0005) |

### Key invariants

- At most one claim ever succeeds; the advisory lock, the `auth.instance` check and its one row primary key all guard it.
- An email is unique among accounts by its normalized form.
- Every sign in attempt is counted before any hash.
- No password, setup token or session token is stored or logged in clear. Only the session token's SHA-256 and the password's Argon2id hash are stored.
- Every `/v1` endpoint needs a caller unless it is on the anonymous list.
- A session caller never changes anything without a matching CSRF header.
- A session caller reaches only `management` endpoints and anonymous ones.
- An account holds at most one membership in the single organization.
- A throttled email is never hashed.

### Security model

- **Who can do what**: anyone may read the setup status and attempt a claim or a sign in. Only the holder of the setup token can claim, and only once. Any signed in account reaches every `management` endpoint; with one account in this feature that is the instance admin. Feature 13 adds roles, and every endpoint added from then on is checked by role.
- **Attacks covered**: claim racing (the token), password guessing (Argon2id at 64 MiB, the email throttle counted before the hash so parallel guesses cannot slip through, the IP rate limit of 120 a minute), audit flooding (only failures against a real account are audited), account discovery (one answer and one hash for unknown emails), session theft from the database (only hashes stored), cookie theft by script (`HttpOnly`), cookie theft by a hosted site on `*.sites.<domain>` (`__Host-`, no `Domain`), CSRF (`SameSite=Strict`, the CSRF header, `Origin` and `Sec-Fetch-Site`), login CSRF (the `Origin` check on sign in), session fixation (the old session is ended on sign in; a new token every time), open redirects (`safeNext`), memory exhaustion by hashing (`Auth:Password:MaxConcurrentHashes`).
- **Accepted risks**: the setup token is in the container logs until the claim (anyone who can read them can claim first; anyone who can read them usually has root already). Without a script policy (feature 99), an injected script in the console could call the API as the admin, since it can read the CSRF token from the session body. The throttle lets an attacker keep an admin locked out by sending a few guesses with their email every 15 minutes from any address; a session already signed in keeps working, and the reset command clears the lock. A stolen cookie works until it expires, the admin signs out everywhere, or the password changes. Behind a proxy on a public address, or more than one hop, the scheme reads wrong until `Api:TrustedProxies` is set; the `auth.csrf_failed` detail says so.
- **Plain HTTP**: claim and sign in refuse it outside loopback hosts, and the console says why, because a `Secure` cookie would be dropped in silence. Safari may refuse `Secure` cookies on `http://localhost`; contributors use Chrome or Firefox with the dev proxy, or the host's own HTTPS endpoint.
- **Compliance**: emails and names are personal data. No regulated data. Every sign in fact is audited.

### Configuration required

| Setting (env in Compose) | Default | Rule |
|---|---|---|
| `Auth:SetupToken` (`ORVANO_SETUP_TOKEN`) | unset | 24 to 128 Crockford base32 characters after removing spaces and `-`. Ignored once claimed |
| `Auth:Sessions:IdleTimeout` | `7.00:00:00` | 5 minutes to 30 days |
| `Auth:Sessions:Lifetime` | `30.00:00:00` | At least the idle timeout, at most 90 days |
| `Auth:Sessions:MaxPerAccount` | `50` | 1 to 1,000 |
| `Auth:SignIn:MaxFailures` | `5` | 1 to 100 |
| `Auth:SignIn:FailureWindow` | `00:15:00` | 1 minute to 1 day |
| `Auth:Password:MaxConcurrentHashes` | The processor count, at least 2 and at most 64 | 1 to 64 |
| `Auth:AllowedOrigins` | empty | Each an absolute `http` or `https` origin with no path. Meant for the AppHost's console dev server only |

`AuthOptions` is validated with `ValidateOnStart`, and an error names the setting. `contract export` and the host commands skip the announcer. The console dev server reads `ORVANO_API_URL` (set by the AppHost).

### Observability

Meter `Orvano.Auth`:

| Instrument | Kind | Tags |
|---|---|---|
| `orvano.auth.sign_ins` | counter | `outcome`: `success`, `invalid`, `throttled`, `busy` (dry runs not counted) |
| `orvano.auth.claims` | counter | `outcome`: `success`, `token_invalid`, `already_claimed` |
| `orvano.auth.sessions.ended` | counter | `reason`: `sign_out`, `sign_out_all`, `password`, `reset`, `cap`, `replaced`, `expired` |
| `orvano.auth.password_hash.duration` | histogram (ms) | `operation`: `hash`, `verify` |
| `orvano.auth.csrf.refused` | counter | `reason`: `header`, `origin`, `fetch_site` |

Logs: the setup token line (`Warning`); a wrong setup token (`Warning`, IP); a failed sign in (`Information`, account ID or "unknown", IP); a newly locked email (`Warning`, account ID or "unknown", IP); a CSRF refusal (`Warning`, reason, path). No line carries an email, a password or a token. The daily trim job is `auth.sessions.trim`, scheduled with `AddSchedule` at `30 3 * * *` UTC.

### Docs site

`start/first-run.mdx`: finding the setup token in the logs; setting it ahead with `ORVANO_SETUP_TOKEN`; the setup form; signing in and out; how long sessions last; the throttle; resetting a lost password with the host command; why the console needs HTTPS (the `__Host-` cookie; `localhost` works without it). The sample `setup-status.ts` calls `GET /v1/setup` with `fetch` and prints whether the instance is claimed. `deploy/README.md` gains the setup token steps and the reset command.

### Critical test scenarios

Integration tests on real Postgres through `OrvanoAppFactory` unless marked.

- `SetupTests`: status before and after a claim, and with a stale cookie; the token line once per start, a new token on a second start, the pinned token from settings without its value in the log, an empty `Auth:SetupToken` treated as unset, bad pinned values (too short, a `U`) stopping startup also when claimed, no line once claimed, the announcer retrying while the database is down without stopping the host; claim with a token typed in lower case with spaces and with `O` for `0` and `l` for `1`; a claim before the announcer's check answers `503`; wrong token; claim after claim; a 64 character organization name refused; 20 parallel claims; a claim dry run lists both events, keeps the token (a real claim after it succeeds), sets no cookie. Verifies **AC-1**, **AC-2**, **AC-3**.
- `OrganizationSetupTests` (with `PipelineTestHost`): relay, consumer, job; one organization, one admin member, the events and audit rows; the event delivered twice and the job run twice; an existing organization with no member is repaired; a claim whose job was made dead is repaired by a new host's startup task; the session read before and after. Verifies **AC-4**.
- `PasswordTests` (unit for the rules and the PHC format; integration for the upgrade): length after NFKC, equal to email, the PHC string round trip, a hash with `m=19456,t=2` upgraded on sign in. Verifies **AC-5**.
- `SignInTests`: right password in mixed case email; wrong password and unknown email give the same body and both call the hasher once (a counting test double around `PasswordHasher`); the failure audit row with actor `anonymous` and the right target for a known email, and no audit row for an unknown one; an old cookie ended on a new sign in and counted in `sessions_ended`; a rejected cookie cleared on a `401`; the hash limit at 1 with a blocked hasher gives `503` `auth.busy` once the queue is full; a sign in dry run. Verifies **AC-6**.
- `SignInThrottleTests` (with a `ManualClock`): five failures then `429` with `Retry-After`, the right password still refused, no hash and no audit while throttled; the lock lasts 15 minutes from the 5th attempt; 20 parallel wrong attempts with a slow test hasher let at most 5 reach the hasher; another email unaffected; a success at four failures clears; a host restart keeps the lock; dry run failures count. Verifies **AC-7**.
- `SessionTests` (with a `ManualClock`): idle expiry at 7 days, hard expiry at 30 days with steady use, the touch at most every 5 minutes (count `UPDATE`s), a malformed cookie and an unknown one give `401` with a clearing `Set-Cookie`, only hashes in the table, the 51st session ends the oldest; with the session table locked or the database stopped, the contract endpoints and `GET /v1/setup` still answer to a request with a cookie. Verifies **AC-8**.
- `SessionCookieTests`: every attribute of the cookie on claim and sign in; the token absent from the body, the logs and `core.idempotency_keys` for a sign in sent with an `Idempotency-Key`; a claim and a sign in with `X-Forwarded-Proto: http` and host `orvano.example.com` answer `400` `auth.https_required`, the same on `localhost` work. Verifies **AC-9**.
- `CsrfTests`: each unsafe session endpoint without the header, with a wrong one, with a foreign `Origin`, with `Sec-Fetch-Site: cross-site`; `GET` without the header works; sign in with a foreign `Origin` refused, with none allowed; an origin in `Auth:AllowedOrigins` accepted; `HTTPS://Host:443` accepted for `https://host`; behind a forwarded proto of `https`; the refusal's detail names both origins. Verifies **AC-10**.
- `DefaultDenyTests` and the convention test: every non anonymous product endpoint answers `401` with no caller; an unknown `/v1` path still answers `404` and a wrong method `405` with `Allow`; `/healthz` and `/console` untouched; the anonymous list on the real host is exact (and the test catches a planted anonymous endpoint); the three contract endpoints answer with no credentials and to a session caller. Verifies **AC-11**.
- `SurfaceTests`: a probe endpoint tagged `client` and one tagged `server` answer `403` `auth.forbidden` to a session caller and work for a test caller; a `management` probe works for it; `GET /v1/account/session` with a test caller answers `403`; a request with both a test caller and a cookie does not throw. Verifies **AC-12**.
- `SignOutTests`: sign out, the old cookie refused after; sign out everywhere with three sessions; the events and audit rows; dry runs of both. Verifies **AC-13**.
- `AccountUpdateTests`: rename; password change ends the other two sessions, replaces the caller's (the old cookie is refused, the new one works, the CSRF token changed); wrong current password gives `403`, an audit row with the account as actor, and counts toward the lock; a locked email gives `429` with no hash; missing `current_password` gives `400`; no password in audit or events. Verifies **AC-14**.
- `AccountCommandTests`: run the command entry point against the test database with `--password-stdin`; sessions gone, throttle gone, the event and audit row with `system`; unknown email exits `1`; rule failures exit `2`; `account list` output; no web server started; refusal on an empty database. Verifies **AC-15**.
- `SecretLeakTests` (extended from spec 0009): the claim, sign in, failed sign in, password change and reset with `Debug` logs captured; search logs, bodies and the five tables of AC-5 for the password, the setup token and the session token. Verifies **AC-5**, **AC-9**.
- Console Playwright (`console/tests/`): the gate leads to setup when unclaimed, to sign in with `next` when signed out, through "finishing setup" to Projects; the setup and sign in forms show field errors and the throttle message; `safeNext` refuses `//evil.example` and `/other`; the account menu signs out (also when sign out answers `401`) and changes the password; a `503` and a network error show the "can't reach Orvano" state and recover; a page served as not secure shows the HTTPS message; axe on both screens and the open menu; keyboard only runs of both forms. All with route mocks. Verifies **AC-16**.
- `deploy/smoke-test.sh` and a manual AppHost run: token from the logs, claim, session read with the cookie through Caddy over HTTPS, sign out; sign in through the console dev server. Verifies **AC-17**.
- `AuthObservabilityTests`: a `MeterListener` sees each instrument; the trim job deletes ended sessions and stale throttle rows and keeps live ones. Verifies **AC-18**.
- The docs build and its sample check, and a read of the amended documents. Verifies **AC-19**.

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 13. Members & roles | The endpoints over `projects.members`, making more accounts (invites or direct), and role checks in `Authorize` (the role is already on the session body and in `IMembershipDirectory`) |
| 14. Projects & platforms | Setting `ProjectId` on the context from `Orvano-Project` in `Identify`, after the session |
| 16. Audit log | Reading the literal actor type `anonymous` (failed sign ins), which `ActorType` does not list |
| 15. API keys, 38. Agent tokens | Their own branch in `Identify`, their own credential kind for the surface rule, and no CSRF (no cookie) |
| 18. Sessions & tokens | End user sessions under `/v1/auth`, with their own ID prefix. Nothing here is shared with them except the password hasher |
| 102. Console account emails (was 19, moved by spec 0017) | Password reset by email for console accounts can reuse `PasswordRules` and the session ending code. Done in spec 0024 |
| 20. Email + password sign in | The breach check, which console accounts may adopt then |
| 27. Auth abuse protection | May fold `auth.sign_in_failures` into its own throttle. Settled by spec 0026: not folded; console accounts keep `auth.sign_in_failures` and `Auth:SignIn`, and per project lock values apply to end users only |
| 36. CLI core | A CLI login is a `management` caller with no cookie, so it needs its own credential kind. Done in spec 0031 |
| 93. Install script | Generates `ORVANO_SETUP_TOKEN` into `.env`, prints it, and may prefill the admin email |
| 94. Setup check | Runs after the claim, from the "finishing setup" state or the Projects page |
| 99. Security review | The script policy that closes the injected script risk; the threat model lines in *Follow up* |

## Build plan

Ordered as a tracer bullet: task 1 is one thin thread from a fresh instance through the claim to a signed in session that shows the organization, and each later task thickens one strand.

0. Baselines first: fold the eight `core` migrations into one `InitialCore` (same schema, same hand written SQL; prove it with the full suite on a fresh database, and with `contract export --check`), so every later schema change in this feature regenerates a baseline instead of adding a file, satisfies **AC-19** (the migrations amendment)
1. The thread: `Orvano.Modules.Auth` with `AuthDbContext` and its `InitialAuth` baseline for `accounts`, `instance` and `account_sessions`; `AccountSessionId`; NSec in `Directory.Packages.props` and `PasswordHasher` with the PHC format (prove the native library loads in the chiseled image here); `SetupToken` with its three states and `SetupAnnouncer`; `auth.instance`; `setup.get_status` and `setup.claim` with the advisory lock, the two events and audit rows; the cookie writer; the session lookup and a first `Identify`; `account.get_session`; `IMembershipDirectory` and `IInstanceClaim`; `members` in a regenerated `InitialProjects`, the `projects_setup` consumer, the `projects.setup_organization` job and the startup repair; a first `Authorize` with deny by default (matched `/v1` endpoints only) and `.AllowAnonymous()` on the contract endpoints and the probes that need it; an end to end test from claim to a session showing the organization, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-11**
2. Sessions, cookie and CSRF: `account.create_session` with the dummy hash and the old session ending, the HTTPS guard, the full `Identify` (expiry rules, touch, `CookieRejected`, the skips), the cap, `CsrfGuard` with `Origin` and `Sec-Fetch-Site`, the surface rule, `.SignsIn()` and `.RequiresSession()`, the OpenAPI security scheme, the anonymous list convention test, satisfies **AC-6**, **AC-8**, **AC-9**, **AC-10**, **AC-11**, **AC-12**
3. Console thread: `next.config.ts` dev rewrite and the AppHost settings, `apiFetch` and `ApiProblem`, `SessionGate` and `useSession` with the "can't reach Orvano" state, the `(entry)` layout, the setup and sign in screens with the HTTPS message, "finishing setup", `safeNext`, the Playwright route mocks for the existing tests and the new gate and form tests, satisfies **AC-16**, **AC-17**
4. Passwords and the throttle: `PasswordRules` with NFKC, the hash upgrade, the hash limit with its queue and `auth.busy`, `SignInThrottle` with the atomic reservation on its own connection, `AuditEntry.Anonymous` with the audit writer branch and the check in a regenerated `InitialCore`, `sign_in_failures` in a regenerated `InitialAuth`, the failure audit rows, dry run counting, the leak tests, satisfies **AC-5**, **AC-6**, **AC-7**
5. Sign out and the account: `account.delete_session`, `account.delete_sessions`, `account.update` with the throttle on a wrong current password, the account menu and change password dialog in the console, satisfies **AC-13**, **AC-14**, **AC-16**
6. Host commands: `account list` and `account reset-password` with the prompt, `--password-stdin`, exit codes and the schema check, satisfies **AC-15**
7. Hardening: the `Orvano.Auth` meter in service defaults, the trim job and its schedule, `ContractCases` for each operation, the regenerated contract, satisfies **AC-11**, **AC-18**
8. Deploy, docs and close: Compose, `.env.example`, the smoke test and the deploy README; the docs page and its sample; the amendments to the design spec and specs 0003, 0005, 0006, 0007 and 0009; every suite, satisfies **AC-17**, **AC-19**

## Consequences

**Positive**:
- A fresh instance on the internet cannot be claimed by whoever finds it first.
- Every later endpoint is closed unless its author marks it open, and the test lists every open one.
- A session can be ended at once (sign out, sign out everywhere, a password change, the reset command), because the server holds it.
- A database dump gives away no usable session or password.
- No Data Protection key ring to store, encrypt or back up.
- A lost admin password is a one line fix on the server.
- Agent tokens, API keys, CLI logins and roles each slot into `Identify` and `Authorize` without changing the session code.

**Negative / tradeoffs**:
- We own the session layer: token checks, expiry, CSRF and the cookie. That is the "reinventing auth" risk, held down by using libsodium, the .NET random generator and HMAC for every primitive, and by the Beta tier's `/test` run.
- Every signed in request costs two small queries (the session and the membership) and, every 5 minutes, one update. Fine for one instance; a cache comes only when measured.
- The organization appears a moment after the claim, not in the same transaction, so the console has a "finishing setup" state, and a job that died is only redone when `orvano` restarts.
- Audit rows can now carry the actor type `anonymous`, which `ActorType` does not list; the check constraint changes and feature 16 must map it.
- Every sign in attempt is a database write before its hash (the reservation), even a correct one.
- Three more named exceptions to the outbox rule (the session touch, the throttle counter, a hash upgrade).
- The throttle can lock the real admin out for 15 minutes while someone guesses at their email.
- Argon2id at 64 MiB holds memory during each hash; the concurrency limit queues sign ins under load.
- The setup token sits in container logs until the claim.
- The console needs HTTPS or `localhost`, because a `__Host-` cookie is `Secure`. A self hoster on plain HTTP over a LAN address cannot sign in until they add TLS.
- The console's hand written API types are thrown away at feature 21.
- Existing console Playwright tests now need route mocks to stay signed in.

**Neutral**:
- `projects.members` moves from feature 13 to here.
- Every schema holds one baseline migration until v1.0. A contributor on Compose runs `docker compose down -v` after pulling a changed baseline; the AppHost's Postgres has no volume, so it starts fresh every run anyway.
- A second module with endpoints, and the first `management` endpoints in the contract.
- The host gains two commands beside `contract export` and `healthcheck`.
- A new package, NSec, with native libsodium files for each platform.

## Follow-up

- [x] For `/sync`: add to `server/AGENTS.md` the Auth module and its folders, the `Identify` and `Authorize` rules (deny by default, `.AllowAnonymous()`, `.SignsIn()`, the surface rule for session callers, the CSRF header), the `Auth:` settings, the two host commands, and that NSec was chosen with no Agent Skill available (record "Declined: NSec / Argon2id skill (none credible exists yet)").
- [x] For `/sync`: add to `console/AGENTS.md` the `apiFetch` client, the session gate, the `(entry)` route group, the dev proxy, and that Playwright tests mock `/v1/setup` and `/v1/account/session`.
- [x] For `/sync`: note in root `AGENTS.md` the three new named exceptions to the outbox rule.
- [x] For `/sync`: replace the `dotnet ef migrations add` guidance in `server/AGENTS.md` with the baseline rule (one `Initial<Schema>` per schema until v1.0; delete and regenerate it on a change, carry the hand written SQL across, recreate dev databases), and add the same line to root `AGENTS.md` `## Rules`.
- [ ] At v1.0 (feature 101): end the baseline rule; from then on every schema change is an additive migration.
- [ ] Add to the threat model when the security review runs: "the setup token is readable in container logs until the claim", "an injected console script can act as the admin until a script policy exists", "an attacker can lock an admin's email for 15 minutes at a time", "a stolen session cookie lasts up to 30 days unless ended".
