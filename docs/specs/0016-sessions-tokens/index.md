# 0016. Sessions and tokens: a 15 minute ES256 access token checked against its session, a rotating refresh token with reuse detection, and signing keys that rotate with an overlap

**Date**: 2026-12-05
**Status**: Accepted

> Amended 2026-12-06 by [spec 0018](../0018-email-password-sign-in/index.md): `auth.users` adds `password_hash`, `password_changed_at` and `email_verified_at` (all nullable) and a check that a password needs an email; the user body adds `email_verified`, `email_verified_at` and `has_password`. `auth.user_sessions.sign_in_method` allows `server` and `password`, and `user_session.ended` adds the reasons `password_reset` and `password_changed`. `SessionStarter` adds `StartInAsync(connection, transaction, …)`, which `StartAsync` wraps. `auth.forget_project` also removes the project's email tokens and sign in failure counts, and the daily `auth.user_sessions.trim` also deletes failure counts whose window ended over a day ago and that hold no lock.

> Amended 2026-12-06 by [spec 0019](../0019-typescript-sdk-core/index.md): for the handoff rows 21 and 22, the TypeScript core also refreshes once on `401` `auth.token_invalid` (a revoked signing key), not only on `auth.token_expired`; the rest of the row holds, and each refresh spends at most 8 seconds, inside the 10 second reuse grace.

> Amended 2026-12-06 by [spec 0020](../0020-dart-sdk-core/index.md): the Dart SDK core does row *21, 22. SDK cores* of *Handed to later specs* for Dart: it keeps both tokens, refreshes on `auth.token_expired` (and `auth.token_invalid`), signs out locally on the three ending codes, runs one refresh per client, stores the new refresh token before the call returns, and always sends `Orvano-Project`.

> Amended 2026-12-06 by [spec 0021](../0021-magic-link-passcode/index.md): `sign_in_method` adds `magic_link` and `passcode`; `user_session.ended` adds the reason `password_cleared`; `auth.forget_project` and `auth.user_sessions.trim` also remove `auth.sign_in_tokens` (the trim the expired ones); `auth.busy` also answers a passwordless sign in that lost a race with another change to the same user.

> Amended 2026-12-06 by [spec 0023](../0023-nextjs-helpers/index.md): the cookie contract holds as written. The refresh it gives "the middleware" is done by the proxy (`proxy.ts`, Next 16's name for middleware) and by the app's token route, each with the 60 second margin; Server Components and the server client never refresh.

> Amended 2026-12-06 by [spec 0022](../0022-google-apple-sign-in/index.md): `sign_in_method` adds `google` and `apple`; `auth.forget_project` also removes the project's OAuth providers, flows and identities; the daily `auth.user_sessions.trim` also deletes expired OAuth flows, writing no event.

> Amended 2026-12-06 by [spec 0025](../0025-flutter-sdk/index.md): the feature 26 row is done: `orvano_flutter` keeps the session, refresh token included, in the iOS keychain or Android's encrypted storage. `auth.forget_project` also removes the project's `auth.used_id_tokens`, and the daily `auth.user_sessions.trim` deletes used ID tokens a minute after they expire, writing no event.

> Amended 2026-12-08 by [spec 0027](../0027-user-management-labels/index.md): the claims are `iss`, `aud`, `sub`, `sid`, `labels`, `iat`, `exp`; `labels` is the user's labels at sign in or refresh (a sorted array, `[]` when none), and the reader accepts a token without it. The row 28 is done. User deletion is done there; user data export moved to the auth Deferred list (spec 0027).

> Amended 2026-12-08 by [spec 0030](../0030-permission-engine-rls/index.md): handed row 29 is done: a user caller's row requests run as `prj_<s>_api` through `ICallerDatabase`, with `uid` from `sub` and labels read fresh with the session (never the token's `labels` claim).

> Amended 2026-12-10 by [spec 0042](../0042-realtime-connection-events/index.md): `UserTokenIdentifyStage`'s checks move into one method the stage and the socket's `ICredentialCheck` share; behaviour unchanged.

## Summary

This spec builds the session every end user sign in method will end in. Signing in gives two tokens: a short lived access token (a JWT, a signed JSON note that says who the user is, valid for 15 minutes, signed with the project's own ES256 key) and a long lived refresh token (a random secret, stored only as a hash, swapped for a new one on every use). Orvano checks the session behind every access token on each request, so signing out works at once; a refresh token used twice ends the whole session, except inside a 10 second grace that keeps two browser tabs from signing each other out. Because no sign in method exists yet, a server key can create a user and start a session for them (useful forever for custom sign in from your own backend); each project's signing key can be rotated with a 20 minute overlap, and a public JWKS endpoint (the list of public keys) lets any backend check the tokens itself. For building, this means two new tables and a changed one, one new pipeline stage, thirteen endpoints, a console section and a docs page.

## Requirements

**User stories**:
- As an app developer, I want every sign in method to end in the same session model, so that my app handles sessions one way whatever the user signed in with.
- As an app developer, I want my backend to start a session for a user it has already checked, so that I can bring my own sign in before (or instead of) Orvano's methods.
- As an end user, I want signing out, on one device or on all of them, to take effect at once, so that a lost phone or a shared computer stops being me.
- As an app developer, I want a stolen refresh token to stop working the moment it is used twice, so that a leak ends in a forced sign in and not a silent takeover.
- As an app developer with my own backend, I want to check Orvano's access tokens myself from a public key list, so that my API trusts Orvano users without calling Orvano on every request.
- As a developer on the console, I want to rotate a project's signing key, and revoke the old one at once in an emergency, so that a leaked private key is a routine fix.
- As a contributor building features 20 to 24, I want one call that starts a session for a user, so that each sign in method only proves who the user is.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `POST /v1/users` with a key holding `auth.write` and an optional `email` answers `201` with `Location: /v1/users/<id>` and the user body. The ID starts with `usr_`. An email is stored as given (trimmed) and in its normalized form; a second user in the same project with the same normalized email answers `409` `user.email_taken`; the same email in another project is allowed. A bad email answers `400` `request.validation_failed` on `email`. One `user.created` event and one audit row commit with the row (the audit diff says whether an email was set, never the email). `GET /v1/users/{user_id}` with `auth.read` answers the user; a user of another project answers `404` `user.not_found`.
- **AC-2**: `POST /v1/users/{user_id}/sessions` with a key holding `auth.write` answers `201` with `Location: /v1/auth/session`, `access_token`, `token_type` `Bearer`, `expires_in` `900`, `access_token_expires_at`, `refresh_token`, the session body and the user body. The refresh token matches `^orr_[0-9a-hjkmnp-tv-z]{48}$` and is made from 30 bytes of `RandomNumberGenerator`; the row holds only its SHA-256. The session's `sign_in_method` is `server`, its `expires_at` is now plus `Auth:UserSessions:Lifetime`, and optional `ip` and `user_agent` from the body are stored. One `user_session.created` event and one audit row commit with the row. A dry run answers the dry run envelope with both tokens `null`, leaves no row and never makes a signing key or a data key; a retry with the same `Idempotency-Key` answers `409` `idempotency.response_unavailable` and makes no second session.
- **AC-3**: The access token is a JWS in compact form with the header `{"alg":"ES256","kid":"sgk_…","typ":"JWT"}` and exactly the claims `iss` (`orvano`), `aud` (the project ID, `prj_…`), `sub` (the user ID), `sid` (the session ID, `uss_…`), `iat` and `exp` (`iat` plus `Auth:UserSessions:AccessTokenLifetime`, 15 minutes by default), both whole seconds. It is signed by the project's current signing key, and verifying it with the public key from the JWKS endpoint succeeds in a standard JOSE library.
- **AC-4**: A request to a `client` endpoint with `Authorization: Bearer <access token>` of a live session runs as that user: the actor has type `user`, the user's ID and no name (an email never becomes an actor name, so the append only audit log holds no end user email); `ITenantContext` holds the project's organization and the project; every event and audit row it writes names the user; it counts in the `Api:RateLimits:User` tier under `user:<user ID>`; and it carries no `CallerScopes`. An `Orvano-Project` header naming another project answers `403` `project.mismatch`.
- **AC-5**: On an endpoint that is not anonymous, a bearer token that does not start with `ork_` or `ora_` and is not a well formed access token (wrong shape, header, `alg`, `kid` or claim set, or an `iat` more than 60 seconds in the future), names an unknown or retired signing key, or fails the signature check answers `401` `auth.token_invalid`. A well formed token whose `exp` is not later than now answers `401` `auth.token_expired`. A token with a good signature whose session is gone, has passed its idle or absolute limit, belongs to another user than `sub`, or whose project no longer exists answers `401` `auth.session_ended`. Each carries `WWW-Authenticate: Bearer error="invalid_token"`, the handler does not run, and the request counts as anonymous. An anonymous endpoint never reads the token.
- **AC-6**: After 60 token lookups from one client address (an IPv6 address counted by its `/64`) within one minute that found no signing key, failed the signature or found no refresh token, a further lookup from that address is refused until the minute ends with `429` `auth.token_lookups_limited` and `Retry-After`. An access token whose `kid` is already in the in memory key cache and whose signature verifies skips the limiter entirely, so valid users behind a shared address keep working. A malformed token costs no database read and does not count; an expired token or an ended session does not count. When the database cannot be reached during a lookup the request answers `503` `service.unavailable` with `Retry-After: 5`.
- **AC-7**: A user caller gets `403` `auth.forbidden` from every endpoint that is not anonymous and whose surface is not `client`, with a `detail` saying a user token may call only `client` endpoints. `GET /v1/auth/session`, `DELETE /v1/auth/session` and `DELETE /v1/auth/sessions` answer `403` `auth.forbidden` to an API key caller.
- **AC-8**: `POST /v1/auth/sessions/refresh` (anonymous, `client`, `.RequiresProject()`, so `Orvano-Project` is required and an unknown project answers `404` `project.not_found`) with the session's current refresh token answers `200` with a new access token, a new refresh token and the session and user bodies, and leaves only the new token's hash as current. `last_refreshed_at` becomes now; `expires_at` does not move. It writes no outbox event and no audit row (a named exception). The old token is kept as the previous token, with the new token protected (encrypted) for the grace period. Refresh ignores `Idempotency-Key` (the grace is its retry safety; a named exception to the idempotency rule), and with `Orvano-Dry-Run` it checks the token, writes nothing and answers both tokens `null`.
- **AC-9**: The previous refresh token sent again strictly within `Auth:UserSessions:RefreshReuseGrace` (10 seconds by default, `0` meaning no grace) of its rotation answers `200` with the same new refresh token that rotation gave and a freshly signed access token, and changes nothing. Ten refreshes in parallel with one token all answer `200` with the same new refresh token. Sent after the grace, it deletes the session, writes `user_session.ended` with reason `refresh_token_reused` and its audit row, and answers `401` `auth.refresh_token_reused`; afterwards the session's current refresh token and its access tokens are refused too.
- **AC-10**: A refresh token that does not match the format, matches no session (current or previous), or belongs to another project than the `Orvano-Project` header answers `401` `auth.refresh_token_invalid`. A refresh token of a session past its idle limit (`last_refreshed_at` plus `Auth:UserSessions:IdleTimeout`, 30 days) or its absolute limit (`expires_at`, one year after it began) answers `401` `auth.session_ended` and is not refreshed.
- **AC-11**: `DELETE /v1/auth/session` with a user's access token answers `204`, deletes that session and writes `user_session.ended` with reason `signed_out`; the same access token then answers `401` `auth.session_ended` and the session's refresh token `401` `auth.refresh_token_invalid`. `DELETE /v1/auth/sessions` ends every session of that user in the project, each with its own `user_session.ended` (reason `signed_out_everywhere`), and answers `204`; the user's sessions in other projects are untouched. `DELETE /v1/users/{user_id}/sessions` with a key holding `auth.write` does the same with reason `ended_by_server`. Ending zero sessions answers `204` and writes nothing.
- **AC-12**: Starting a session for a user who already holds `Auth:UserSessions:MaxPerUser` sessions (50 by default) in the project deletes the one with the oldest `last_refreshed_at` first and writes `user_session.ended` with reason `evicted` for it. Starts for one user take turns under the user row lock, so parallel starts never leave more than the cap.
- **AC-13**: A project with no current signing key (the job of spec 0012 has not run yet) still gets a session: the session start or refresh makes the key in its own transaction, writing `signing_key.created` and its audit row, and two of them at once make exactly one current key. A dry run never makes a key.
- **AC-14**: `GET /v1/auth/projects/{project_id}/jwks` (anonymous, `client`) answers `200` with `{"keys":[…]}` holding the public JWK (`kty`, `crv`, `x`, `y`, `kid`, `alg`, `use`) of every key of the project that is current or retiring, current first, and `Cache-Control: public, max-age=300`. It never holds a private part. An unknown project answers `404` `project.not_found`.
- **AC-15**: `POST /v1/signing_keys` (management, developer, `Orvano-Project`) answers `201` with `Location: /v1/signing_keys/<id>` and the new key's body: the new key is current at once, and the key that was current becomes `retiring` with `retires_at` equal to now plus the access token lifetime plus 5 minutes. With `revoke_previous: true` every other key of the project is deleted at once instead, and an access token signed by one of them answers `401` `auth.token_invalid` on its next request while its session's refresh still works. `signing_key.created` and one `signing_key.superseded` or `signing_key.revoked` per other key commit together, each with its audit row. A project that already holds 5 keys that are current or retiring answers `409` `signing_key.limit_reached`, except with `revoke_previous`, which never hits the limit. Rotations, revokes and the "ensure a current key" step of one project take turns, so two rotations at once never both supersede the same key, and no session is signed with a key a concurrent `revoke_previous` deletes.
- **AC-16**: `GET /v1/signing_keys` (viewer) lists the project's current and retiring keys, newest first, with `status`; `GET /v1/signing_keys/{signing_key_id}` (viewer) answers one of them, or `404` `signing_key.not_found` for an unknown or retired key. `DELETE /v1/signing_keys/{signing_key_id}` (developer) on a retiring key deletes it at once and writes `signing_key.revoked`; on the current key it answers `409` `signing_key.current`; on an unknown or already retired key `404` `signing_key.not_found`. A retiring key past `retires_at` is no longer in the JWKS nor accepted, and the hourly `auth.signing_keys.trim` job deletes it and writes `signing_key.deleted`.
- **AC-17**: The private key of a signing key appears in no log line, event, audit row, answer or idempotency row; no refresh token or its hash appears in a log line, event, audit row, `core.idempotency_keys` row or any answer other than the one that issued it; the protected grace token is never readable without the project's data key.
- **AC-18**: `auth.users` and `auth.user_sessions` sit behind the project wall. The only reads across projects are the function `auth.find_user_session(bytea)` (revoked from `PUBLIC`, named only in `Modules/Orvano.Modules.Auth/UserSessions/` and `Persistence/`, a source scan test) and none else. When a project is deleted, `auth.forget_project` also removes its users and sessions.
- **AC-19**: The daily `auth.user_sessions.trim` job deletes sessions past their idle or absolute limit, writing no event (a named exception). A session in neither state is untouched.
- **AC-20**: Every new operation carries its marks: the `/v1/users` operations are `server` with `.RequiresScope(ApiScopes.AuthRead | AuthWrite)` and `.RequiresProject()`; the three `/v1/auth/session(s)` operations are `client` with `.RequiresNoScope()` and `.RequiresProject()`; refresh is `client`, `.AllowAnonymous()` and `.RequiresProject()`; the JWKS endpoint is `client` and `.AllowAnonymous()`; the four `/v1/signing_keys` operations are `management` with reads `viewer` and changes `developer`. `RoleCoverageTests`, `ScopeCoverageTests` and `RoleMatrixTests` pass. Every `POST`, `PATCH` and `DELETE` honors `Idempotency-Key` (except refresh, AC-8) and `Orvano-Dry-Run`; the session start and refresh carry `.WithSecretResponse()`.
- **AC-21**: `/console/project/settings/?project=<id>` gains a "Signing keys" section between API keys and Members: a table of current and retiring keys (kid, status, created, retires at), and for a developer or admin a "Rotate key" dialog with a "Revoke the previous key now" choice that warns every signed in user's access token stops working until it is refreshed, and a revoke action on retiring keys. A viewer sees the table only. It works by keyboard and passes axe in light and dark.
- **AC-22**: `contract/` is regenerated: the thirteen operations, the `bearer` scheme describing both API keys and user access tokens, `x-orvano-scope`, `Orvano-Project` required on every `client` operation marked `.RequiresProject()`, the new error codes and the five new events; `contract export --check` passes, each new operation has a contract case, and the SDKs are regenerated (`generate --check` passes).
- **AC-23**: The metrics under *Observability* are recorded.
- **AC-24**: The docs site gains `/docs/start/sessions/` with one compiled sample; `deploy/smoke-test.sh` creates a user and a session through Caddy with a key holding `auth.read` and `auth.write`, calls `GET /v1/auth/session` with the access token, refreshes, signs out and sees `401` `auth.session_ended`; and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: a short lived ES256 access token that Orvano checks against its session row on every request, a rotating opaque refresh token with reuse detection and a short grace, and per project signing keys rotated with an overlap.

Orvano signs a 15 minute JWT with the project's current key and verifies it on every request together with one indexed read of its session, so revocation is instant on Orvano while any other backend can verify the same token offline from the JWKS endpoint; the refresh token is a random secret stored as a hash and swapped on every use, and the session start is one shared call that every sign in method (and a server key, today) uses.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Chosen with the engineer in the design conversation:

- **How a session starts in this feature**: a server key creates a user and starts a session for them (`POST /v1/users`, `POST /v1/users/{user_id}/sessions`). Runner up: test only issuance, which would leave refresh, sign out and the JWKS unproven on the real app until feature 20.
- **Revocation**: Orvano checks the session row behind every access token on every request; other backends may verify offline from the JWKS. Runner up: stateless verification, which lets a signed out token work for up to 15 minutes.
- **Refresh reuse**: reuse ends the whole session, except inside a 10 second grace where the previous token gets back the same new pair. Runner up: no grace, which signs out users whose tabs or server requests refresh in parallel.
- **Web cookies**: the API always answers tokens in the body; the Next.js helpers (feature 25) keep them in `httpOnly` cookies on the app's own domain, to the contract under *Handed to later specs*. The scope's cookie clause moves to feature 25. Runner up: Orvano sets its own cookies, which needs a same site app, CORS with credentials and CSRF guards on `client` endpoints.
- **Session life**: 30 days idle, one year at most, as instance settings (per project settings come with feature 27). Runner up: Appwrite's one year with no idle limit.
- **Key rotation**: manual, from the API or the console, with the old key kept for the access token lifetime plus 5 minutes, and a "revoke now" for emergencies. Runner up: also an automatic rotation every 90 days.
- **Refresh audit**: a normal refresh writes no event and no audit row (a named exception, like the console session touch); everything else does. Runner up: an event and audit row per refresh, about 96 rows per active user per day.

Calls made while writing, each with its runner up:

- **JWT library**: `Microsoft.IdentityModel.JsonWebTokens` (`JsonWebTokenHandler`, `JsonWebKey`, `ECDsaSecurityKey`) for signing and validation. Boring, audited, and it gets the JOSE signature format right. Runner up: hand rolled ES256 over `ECDsa`, a hundred lines of security code we would own.
- **Claims**: exactly `iss`, `aud`, `sub`, `sid`, `iat`, `exp`. `iss` is the constant `orvano` and `aud` is the project ID, so a verifier checks "my project" with one setting. Labels (feature 28) and anything the permission engine needs (feature 29) are added by those specs. Runner up: an issuer URL, which needs a public URL setting the instance does not have.
- **JWKS address**: the project in the path, `GET /v1/auth/projects/{project_id}/jwks`, because JWKS clients take a URL and cannot send `Orvano-Project`. Runner up: the header, which most verifiers cannot set.
- **Refresh token**: `orr_` plus 48 characters of lowercase Crockford base32 over 30 random bytes, hashed with plain SHA-256, the same shape as an API key (spec 0013). Runner up: base64url, which breaks double click selection.
- **Reuse detection memory**: the session row keeps the current hash and the one previous hash. Reuse of the previous token is detected and ends the session; a token two or more rotations old matches nothing and is refused as invalid. Runner up: a table of every rotated hash, which grows by about 96 rows per active session per day.
- **Grace token**: the token a rotation gave is kept protected with `ISecretProtector` (project scope, purpose `auth.refresh_grace`, the session ID as context) so the grace can answer it again. Runner up: answer a fresh token in the grace, which leaves the first tab holding a token that matches nothing.
- **Access check cost**: one statement under the project wall reads the session and the signing key by ID, plus `IProjectDirectory.FindAsync` for the organization and to refuse a deleted project at once. Verified public keys are cached in memory by `kid` (public keys never change); the status comes from the database on every request. Runner up: cache the session too, which brings back the 15 minute window the engineer refused.
- **Stage order**: a new `UserTokenIdentifyStage` in the Auth module at `Identify` order 120, before the key stage (150); it takes every bearer token that does not start with `ork_` or `ora_`. Runner up: fold it into the cookie stage, which would mix two callers in one class.
- **Refused tokens**: the stage leaves a `RejectedCredential`, which `Authorize` answers after the rate limit counted it (spec 0013). Four codes: `auth.token_invalid`, `auth.token_expired`, `auth.session_ended`, `auth.token_lookups_limited`. The SDK refreshes on `token_expired` and signs out on `session_ended`. Runner up: one code, which makes every client guess.
- **Order of checks**: shape first, then `exp` (no read for an expired token), then the limiter, then the read and the signature. An expired token is not looked up, so an attacker learns nothing new from an expired forgery. Runner up: verify first, a read per expired token.
- **User callers reach only `client` endpoints**, refused in `Authorize` beside the key surface step. `server` endpoints stay for keys, `management` for people. Runner up: let users call `server` endpoints with permission rules, which is feature 29's call.
- **`Orvano-Project` on `client` operations stays required** in the contract (closes spec 0013's follow up): a browser's real request needs it for the CORS check (spec 0012), and the anonymous refresh and the SDKs already know the project. A user token whose `aud` differs answers `project.mismatch`. Runner up: optional, which leaves CORS without a project for user calls.
- **Refresh shape**: `POST /v1/auth/sessions/refresh` with the token in the body, anonymous, answering `200` (it makes no new resource). Runner up: the token in the `Authorization` header, which an access token already uses.
- **Sign out paths**: `DELETE /v1/auth/session` (this device), `DELETE /v1/auth/sessions` (all devices), both with the access token; the SDK refreshes first when its access token has expired. Runner up: a token revocation endpoint (RFC 7009 style) with the refresh token, a fourth way to end a session.
- **Server side end of sessions**: `DELETE /v1/users/{user_id}/sessions` with `auth.write`, so a backend with custom sign in can end a user's sessions after a password change. Runner up: wait for feature 28.
- **Session cap**: 50 per user per project, the oldest by `last_refreshed_at` evicted. Runner up: refuse the 51st sign in, which locks a user out of a new phone.
- **Users in this feature**: the columns spec 0005 fixed (`id`, `project_id`, `email`, `labels`) plus `email_normalized` (spec 0010's rule), `created_at`, `updated_at`; `email` is optional because a server made user may have none. Listing, searching, blocking, deleting and setting labels are feature 28. Runner up: no user table yet, with sessions pointing at a free form subject, which feature 20 would then have to migrate.
- **Event names**: `user.created`, `user_session.created`, `user_session.ended` (with a `reason`), `signing_key.superseded`, `signing_key.revoked`; the existing `signing_key.created` and `signing_key.deleted` keep their meaning. Runner up: one `auth.changed` event, which consumers cannot filter.
- **Signing key states**: derived from one new column, `retires_at`: empty is `current`, later than now is `retiring`, not later than now is retired (gone from the JWKS, refused, trimmed hourly). Runner up: a stored status column that the clock makes stale.
- **Key limit**: at most 5 keys current or retiring per project, a constant. Runner up: none, which lets a script grow the JWKS without end.
- **Clock skew**: Orvano checks `exp` with no leeway (it issued the token and reads one clock) and refuses an `iat` more than 60 seconds in the future; the 5 minute key overlap is for other verifiers' clocks and caches. Runner up: a 5 minute leeway everywhere, which stretches a 15 minute token to 20.
- **Anonymous refresh and its project**: refresh carries `.RequiresProject()`; for an anonymous request with no caller, the project stage now reads the header's project (any organization; there is one in v1) and answers `Found` without setting a caller, and the refresh handler reads that resolution, then sets the caller itself after the token lookup, as the console sign in does with `.SignsIn()`. Runner up: the handler reads the header itself, which breaks "never read the project from the header".
- **Refresh and `Idempotency-Key`**: ignored (a new `.IgnoresIdempotencyKey()` mark the idempotency stage honors), a named exception. A stored answer would hold a token, and a `409` to a client that lost its answer would sign it out; the grace already makes a quick retry safe. Runner up: the usual `409` `idempotency.response_unavailable`.
- **Concurrency**: a session start locks the user row first (`FOR UPDATE`), so the cap holds; every change to a project's signing keys (rotate, revoke, the "ensure a current key" step) takes the transaction advisory lock `orvano.signing_key:<project id>` after the project hold; a session start or refresh reads the current key `FOR SHARE`, so a `revoke_previous` waits for signers in flight. Runner up: catch the unique violation and retry, which leaves rotate racing rotate.
- **Dry runs and keys**: a dry run never makes a signing key or calls `ProtectAsync` (which may make the project's data key, an effect Postgres cannot roll back, spec 0009); a dry run start or refresh answers `null` tokens, and a dry run rotate builds the new key's body from an in memory public key and skips the protect and the insert. Runner up: let the dry run make the key, which breaks the dry run promise.
- **No end user email in the audit log**: a user actor carries no name and `user.created`'s audit diff records only whether an email was set. The audit log is append only (spec 0014), so an email written there could never be removed when feature 28 deletes a user. Runner up: the email as actor name, which reads nicer and can never be erased.
- **Limiter and shared addresses**: an access token whose `kid` is already cached and whose signature verifies skips the limiter (no read is needed to know the signature is good); only unknown `kid`s, bad signatures and unknown refresh tokens count. Runner up: limit every lookup, which lets one broken app lock out everyone behind the same carrier NAT.
- **Removed project data**: `auth.forget_project` deletes the project's sessions and users with no events of their own, as the project delete does for platforms and keys; `project.deleted` is the event. Runner up: one `user.deleted` per user, thousands of rows for one decision.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Scope, feature 18 | Done when ends "web sessions use `httpOnly` cookies" | That clause moves to feature 25 (Next.js helpers), whose done when already says "cookie sessions"; feature 18 fixes the cookie contract under *Handed to later specs* |
| Spec 0005, `auth.users` | `id`, `project_id`, `email`, `labels text[]` | `email` nullable; adds `email_normalized`, `created_at`, `updated_at`; unique per project on the normalized email |
| Spec 0012, `auth.signing_keys` | Unique index on `project_id`, one key per project | Adds `retires_at`; the unique index becomes partial, `(project_id) WHERE retires_at IS NULL` (one current key). The create job and the session start share one "ensure a current key" step |
| Spec 0012, `auth.forget_project` | Removes the project's signing keys | Also removes its user sessions and users |
| Spec 0012, handoff to 18 | "Signing runs the same creation step when it finds none" | Done (AC-13) |
| Spec 0013, handoff to 18 and follow up | A bearer branch for tokens not `ork_` or `ora_`; decide whether `Orvano-Project` stays required on `client` operations | `UserTokenIdentifyStage` at order 120; the header stays required |
| Spec 0010 and 0013, `Authorize` | Key surface step, scope step | A user surface step after the key surface step: a `user` actor outside `client` answers `403` `auth.forbidden` |
| Spec 0012, `ProjectIdentifyStage` | No caller: `NotFound` without a read | No caller on an anonymous endpoint: read the project by ID (any organization); found answers `Found` with no caller set, missing answers `NotFound` |
| Spec 0006, idempotency | Every `POST`, `PATCH` and `DELETE` honors `Idempotency-Key` | Except an endpoint marked `.IgnoresIdempotencyKey()` (today only refresh), where the header is accepted and ignored |
| Spec 0012, `auth.create_signing_key` and `auth.repair_signing_keys` | "Has a key" is any row of the project | "Has a key" is a row with `retires_at IS NULL`; both go through `SigningKeyStore.EnsureCurrentAsync` and its advisory lock |
| Spec 0007, contract | The `bearer` scheme describes API keys | It describes API keys and user access tokens |
| Spec 0012, Settings page | Five sections | Six: General, Platforms, API keys, Signing keys, Members, Delete project |
| Root `AGENTS.md`, Rules | Named exceptions to the outbox rule; every mutating endpoint supports `Idempotency-Key` | Adds "a refresh token rotation" and "the trim of expired user sessions" to the outbox exceptions, and refresh as the one endpoint that ignores `Idempotency-Key`. For `/sync` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Wire/Ids/UserSessionId.cs` | The `uss` ID |
| `server/src/Orvano.Wire/Events/` | `UserCreated`, `UserSessionCreated`, `UserSessionEnded`, `SigningKeySuperseded`, `SigningKeyRevoked` |
| `server/src/Orvano.Wire/Api/` or the module | Request and response types of the thirteen operations, with XML docs |
| `server/src/Modules/Orvano.Modules.Auth/Users/` | `User` (aggregate), `UserEmail` (the rule of spec 0010), `UserBody`, `UserEndpoints` (`user.create`, `user.get`) |
| `server/src/Modules/Orvano.Modules.Auth/UserSessions/` | `UserSession` (aggregate), `RefreshToken` (format, parse, hash), `SessionStarter` (the one call every sign in method uses), `SessionRefresher`, `SessionEnder`, `UserSessionLookup` (the only caller of `auth.find_user_session`), `UserSessionEndpoints`, `TrimUserSessionsJob` |
| `server/src/Modules/Orvano.Modules.Auth/UserSessions/Tokens/` | `AccessTokenIssuer`, `AccessTokenReader` (shape, claims, signature with `JsonWebTokenHandler`), `PublicKeyCache` |
| `server/src/Modules/Orvano.Modules.Auth/UserSessions/Identify/` | `UserTokenIdentifyStage` (order 120), `UserCaller` |
| `server/src/Modules/Orvano.Modules.Auth/SigningKeys/` | `SigningKeyStore.EnsureCurrentAsync` (shared by the job and `SessionStarter`), `SigningKeyEndpoints` (list, get, rotate, revoke), `JwksEndpoint`, `TrimSigningKeysJob`, `SigningKeySigner` (unprotects and caches the private key by `kid`) |
| `server/src/Modules/Orvano.Modules.Auth/Sessions/AuthStages.cs` | The user surface step in `Authorize` |
| `server/src/Modules/Orvano.Modules.Auth/` | `AuthOptions` (`UserSessions`), `AuthErrors`, `AuthMetrics`, `AuthModule` (stage, events, jobs, schedules, endpoints, the keyed limiter), `InitialAuth` regenerated |
| `server/src/Orvano.Infrastructure/Api/Access/` | `RejectionLimiter` keyed singleton `"user_tokens"`; `CredentialErrors` gains the four token codes so the marks declare them |
| `server/tests/` | The classes in *Critical test scenarios*; `UserTestSupport` (`CreateUserAsync`, `StartSessionAsync`, `WithUser`) and a `client` probe that echoes the caller |
| `server/tests/Orvano.ArchitectureTests/FindUserSessionAllowListTests.cs` | The source scan of AC-18 |
| `Directory.Packages.props`, Auth `.csproj` | `Microsoft.IdentityModel.JsonWebTokens` |
| `console/src/project-settings/` | `signing-keys-section.tsx`, `rotate-key-dialog.tsx`, `signing-keys.ts` |
| `console/tests/` | Route mocks, Playwright and axe tests for the section |
| `contract/`, `sdks/*/generated/` | Regenerated |
| `deploy/smoke-test.sh` | The user, session, refresh and sign out steps |
| `website/src/content/docs/docs/start/sessions.mdx`, `website/samples/typescript/server-sign-in.ts` | The docs page and its sample |

### Data model

Schema `auth` (Auth module). `InitialAuth` is regenerated once, in build step 1, with the whole target below and its hand written SQL carried across (spec 0010's rule).

**`auth.users`** (new, project wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`usr`) | no | Primary key |
| `project_id` | `uuid` | no | The project by ID only (it lives in the Projects module), index |
| `email` | `text` | yes | Trimmed, 3 to 254 characters, one `@`, no spaces or control characters (spec 0010's rule) |
| `email_normalized` | `text` | yes | Trim, NFKC, `ToLowerInvariant`, computed in C#. Null exactly when `email` is null (check). Unique index `(project_id, email_normalized) WHERE email_normalized IS NOT NULL` |
| `labels` | `text[]` | no | Default `'{}'`. No writer in this feature (feature 28) |
| `created_at`, `updated_at` | `timestamptz` | no | From `TimeProvider` |

**`auth.user_sessions`** (new, project wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`uss`) | no | Primary key |
| `project_id` | `uuid` | no | Index `(project_id, user_id)` |
| `user_id` | `uuid` | no | FK to `auth.users`, delete cascades |
| `refresh_token_hash` | `bytea` | no | `SHA256(UTF8(token))`, 32 bytes (check). Unique index |
| `previous_token_hash` | `bytea` | yes | The token the last rotation replaced, 32 bytes (check). Unique index where not null |
| `rotated_at` | `timestamptz` | yes | When the last rotation happened. Null exactly when `previous_token_hash` is null (check) |
| `grace_token` | `bytea` | yes | `ISecretProtector` output of the current refresh token, written by a rotation, used only within the grace after `rotated_at` |
| `sign_in_method` | `text` | no | Check `sign_in_method IN ('server')`; features 20 to 24 widen it when they regenerate the baseline |
| `ip` | `inet` | yes | From the session start |
| `user_agent` | `text` | yes | From the session start, cut to 512 characters |
| `created_at` | `timestamptz` | no | |
| `last_refreshed_at` | `timestamptz` | no | `created_at` at first; the idle limit counts from here. Index `(last_refreshed_at)` for the trim |
| `expires_at` | `timestamptz` | no | `created_at` plus `Auth:UserSessions:Lifetime`; never moves. Index for the trim |

**`auth.signing_keys`** (changed): adds `retires_at timestamptz` null. The unique index on `project_id` is replaced by `ix_signing_keys_project_id_current`, unique on `(project_id) WHERE retires_at IS NULL`, plus a plain index on `project_id`.

One database function, in `InitialAuth`:

```sql
CREATE FUNCTION auth.find_user_session(p_token_hash bytea)
  RETURNS TABLE (id uuid, project_id uuid, user_id uuid, matched text)
  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
  SELECT s.id, s.project_id, s.user_id, 'current' FROM auth.user_sessions s WHERE s.refresh_token_hash = p_token_hash
  UNION ALL
  SELECT s.id, s.project_id, s.user_id, 'previous' FROM auth.user_sessions s WHERE s.previous_token_hash = p_token_hash
$$;
REVOKE ALL ON FUNCTION auth.find_user_session(bytea) FROM PUBLIC;
```

It is listed under `functions` for `AuthDbContext`, so startup grants `EXECUTE` to the app login. It answers only the IDs and which hash matched; the refresh then reads and locks the row under the project's wall. It returns a row only to a caller that already holds the hash of a real token.

**Relationships**: one project has many users; one user has 0 to 50 sessions; a session belongs to one user of the same project. A project has 1 current signing key (0 for a moment after creation) and up to 4 retiring ones.

**State transitions**:

- A session goes `active` to `ended` by a sign out, a sign out everywhere (by the user or a server key), a refresh token reuse or the cap. Ended means the row is deleted, in the same transaction as its `user_session.ended` event.
- A session goes `active` to `expired` when `now >= last_refreshed_at + IdleTimeout` or `now >= expires_at`. Derived, never stored; an expired session is refused everywhere and the daily trim deletes it with no event.
- A refresh token is `current`, then `previous` for one rotation (accepted only within the grace), then unknown.
- A signing key is `current` (`retires_at` null), then `retiring` (a rotation set `retires_at` in the future), then retired (`retires_at <= now`: refused, out of the JWKS, trimmed with `signing_key.deleted`). A revoke deletes a retiring key at once with `signing_key.revoked`. The current key is never revoked directly; a rotation with `revoke_previous` replaces and deletes it in one transaction.

### Tokens and formats

- **Refresh token**: `orr_` and 30 bytes from `RandomNumberGenerator` as 48 characters of lowercase Crockford base32 (the ID alphabet, as `ApiKeySecret` writes it). Parsed with exactly `^orr_[0-9a-hjkmnp-tv-z]{48}$`, no trimming or case folding. Hashed as `SHA256(UTF8(token))`.
- **Access token**: compact JWS made by `JsonWebTokenHandler.CreateToken` with an `ECDsaSecurityKey` from the unprotected PKCS #8 key, `SecurityAlgorithms.EcdsaSha256`, `kid` the key's `sgk_…` ID, `typ` `JWT`. Claims in this order: `iss`, `aud`, `sub`, `sid`, `iat`, `exp`, all as strings except `iat` and `exp` (numbers). No `nbf`, no `jti`.
- **Reading an access token** (`AccessTokenReader`): exactly three base64url segments, at most 4096 characters; the header decodes to JSON with `alg` `ES256`, `typ` `JWT` and a `kid` that parses as a `SigningKeyId`, and no `jku`, `jwk`, `x5u`, `x5c` or `crit`; the payload holds `iss` equal to `orvano`, an `aud` that parses as a `ProjectId`, a `sub` that parses as a `UserId`, a `sid` that parses as a `UserSessionId`, and integer `iat` and `exp`. Anything else is `token_invalid` without a read. The signature is checked by `JsonWebTokenHandler.ValidateTokenAsync` with that key only (`IssuerSigningKey`, `TryAllIssuerSigningKeys = false`), `ValidIssuer` `orvano`, `ValidAudience` the `aud`, `ValidAlgorithms` `[ES256]`, `ClockSkew` zero, and `RequireExpirationTime`.
- **Header**: `Authorization: Bearer <token>`, one value, the scheme compared ignoring case (spec 0013).
- **Cookie contract for feature 25** (not built here): `__Host-orvano_access` and `__Host-orvano_refresh` on the app's own host, `HttpOnly`, `Secure`, `SameSite=Lax`, `Path=/`, no `Domain`; `Max-Age` to `access_token_expires_at` and to the session's `expires_at`. The middleware refreshes when the access token has less than 60 seconds left and the refresh goes server to server.

### Request pipeline

**User token identify** (`UserTokenIdentifyStage`, Auth module, `ApiStage.Identify`, order 120):
1. `ApiPaths.MatchedV1Endpoint(context)` is null: pass.
2. A caller is already set (a console session or a test caller): pass. The token is not read.
3. `Authorization` is missing, has more than one value, is not `Bearer` and one token, or the token starts with `ork_` or `ora_`: pass.
4. The endpoint is anonymous: pass, with no read.
5. `AccessTokenReader.TryParse` fails: `RejectedCredential(TokenInvalid, …)`, count `malformed`, pass. No read; the limiter neither checks nor counts.
6. `exp <= now`: `RejectedCredential(TokenExpired, "This access token expired at <exp>. Refresh the session.")`, count `expired`, pass. No read.
7. When `PublicKeyCache` holds the `kid`: check the signature now (no read). A failure is `token_invalid`, counted in the limiter (`RejectionLimiter.Rejected(clientIp)`, `count invalid`), pass. A success skips step 8's limiter check.
8. Otherwise, when the `"user_tokens"` `RejectionLimiter.Allows(clientIp)` is false: `RejectedCredential(TokenLookupsLimited, …, Retry-After: SecondsToWindowEnd())`, count `limited`, pass.
9. One transaction on the app login: `set_config('orvano.project_id', <aud>, true)`, then one statement that reads the key (`public_jwk`, `retires_at`) by `kid` and the session (`user_id`, `last_refreshed_at`, `expires_at`) by `sid`, both under the wall. A database failure throws `ApiException(PlatformErrors.ServiceUnavailable, "The access token could not be checked.")` with `Retry-After: 5` and logs a warning. The key is read before its signature is checked on purpose: the row decides which key may verify.
10. No key row, or `retires_at <= now`: `token_invalid`, counted in the limiter. When the signature was not checked in step 7, parse the JWK into `PublicKeyCache` (only now, after a database hit, so an attacker cannot grow the cache) and check it; a failure is `token_invalid`, counted.
11. No session row, `user_id` not equal to `sub`, `now >= last_refreshed_at + IdleTimeout`, or `now >= expires_at`: `RejectedCredential(SessionEnded, …)`, count `session_ended`. Not counted in the limiter.
12. `IProjectDirectory.FindAsync(aud)` is null: `session_ended`.
13. Otherwise `tenant.Set(new Actor(ActorType.User, sub, null), organizationId, aud)` and `Features.Set(new UserCaller(sid, sub))`.

**Caches**: `PublicKeyCache` holds parsed public keys by `kid` for 5 minutes after the last use; `SigningKeySigner` holds parsed private keys by `kid` for 5 minutes. Both drop a project's entries when that project's signing key changes in this process and when `ISecretKeys.DeleteProjectKeyAsync` runs; a stale entry is harmless because the database row decides on every request whether a key may verify or sign.

**Authorize** (Auth's `AuthorizeStage`): one new step right after the key surface step: the actor's type is `user` and the endpoint's surface is not `client`: `403` `auth.forbidden`, detail "A user token may call only client endpoints. Server endpoints need an API key, management endpoints a console session." A user caller carries no `CallerScopes`, so the scope step skips it.

**Project resolution**: unchanged. A user caller names its project, so no header runs in `aud`, and a header naming another project answers `project.mismatch` (spec 0013). The contract still lists `Orvano-Project` as required on `client` operations.

**Rate limit**: unchanged. A user caller counts as `user:<id>` in the `User` tier; a refused token counts by address.

### Flows

Every change reads `TimeProvider` once and uses that time for its rows, events and audit rows. Changes run in one transaction under the project's wall (`orvano.project_id` from `ITenantContext.ProjectId`, or from the session row in refresh).

**Create a user** (`user.create`, server, `auth.write`): validate `email` with `UserEmail`; insert; a unique violation on the normalized email answers `409` `user.email_taken`; write `user.created` and its audit row; commit through the committer; answer `201`.

**Start a session** (`SessionStarter.StartAsync(projectId, userId, method, ip, userAgent)`, used by `user.create_session` today and by every sign in method later):
1. `SELECT … FROM auth.users WHERE id = $1 FOR UPDATE` under the wall (`404` `user.not_found` when missing). This lock makes starts for one user take turns.
2. `SigningKeyStore.EnsureCurrentAsync` in this transaction: `IProjectDirectory.HoldAsync` (gone: `404` `project.not_found`), then read the current key `FOR SHARE`; none: take the advisory lock `orvano.signing_key:<project id>`, read again, and when there is still none make one exactly as `auth.create_signing_key` does (protect, insert, `signing_key.created` and its audit row, with this request's actor). In a dry run with no current key, skip creating it and answer `null` tokens.
3. Count the user's sessions in the project; at `MaxPerUser`, delete the one with the oldest `last_refreshed_at` and write `user_session.ended` (`evicted`).
4. `RefreshToken.Generate()`; insert the session with its hash; write `user_session.created` and its audit row.
5. Sign the access token with `SigningKeySigner` (unprotects the key, caching the parsed private key by `kid` for 5 minutes; the row read in step 2 decides which key, never the cache).
6. Commit; answer the token body, or tokens `null` in a dry run. Lock order: project hold, user row, sessions, signing key.

**Refresh** (`auth.refresh_session`, client, anonymous, `Orvano-Project`):
0. The project comes from the project stage's resolution (anonymous, `.RequiresProject()`), not from a caller.
1. `RefreshToken.TryParse` fails: `401` `auth.refresh_token_invalid`, no read, the limiter neither checks nor counts.
2. The `"user_tokens"` limiter refuses: `429` `auth.token_lookups_limited`.
3. `auth.find_user_session(hash)`. No row, or its `project_id` is not the header's project: `401` `auth.refresh_token_invalid`, and the limiter counts it.
4. `IProjectDirectory.FindAsync` gives the organization; set the caller `tenant.Set(new Actor(ActorType.User, user_id, null), organizationId, projectId)`. Open the transaction under the row's project; `SELECT … FROM auth.user_sessions WHERE id = $1 FOR UPDATE`, and read `now` from `TimeProvider` only after the lock is held. Gone: `401` `auth.refresh_token_invalid`. Idle or absolute limit passed: `401` `auth.session_ended`.
5. Compare the token's hash with the locked row (it may have rotated while waiting):
   - It is `refresh_token_hash`: rotate. A new token; `previous_token_hash` = the old hash, `refresh_token_hash` = the new hash, `rotated_at` = now, `grace_token` = `ProtectAsync(project, "auth.refresh_grace", new token, session ID)`, `last_refreshed_at` = now. No event; `IdempotencyClaim.MarkCommittedAsync`.
   - It is `previous_token_hash` and `now < rotated_at + RefreshReuseGrace` (strict; a zero grace never matches): `UnprotectAsync(grace_token)` is the answer's refresh token. No write. A null `grace_token` or a failed unprotect answers `401` `auth.refresh_token_invalid` and keeps the session. `grace_token` is overwritten by every rotation.
   - It is `previous_token_hash` after the grace: delete the row, write `user_session.ended` (`refresh_token_reused`) and its audit row, commit, count it, log a warning with the session and user IDs, answer `401` `auth.refresh_token_reused`.
   - Neither: `401` `auth.refresh_token_invalid`.
6. Ensure the current key and sign a new access token as in session start steps 2 and 5; commit; answer `200` with `expires_in` the full lifetime (the access token is always new). In a dry run, steps 1 to 5 run their checks, nothing is written, and both tokens are `null`.

**Read the session** (`auth.get_session`, client, user): a caller that is not a user answers `403` `auth.forbidden` ("Only a signed in user may call this."). Else the session and the user by `UserCaller`.

**Sign out** (`auth.end_session`): user only; delete the session by `sid`; write `user_session.ended` (`signed_out`); `204`. **Sign out everywhere** (`auth.end_sessions`): user only; delete every session of the user in the project, one `user_session.ended` (`signed_out_everywhere`) per row; `204`. **Server end** (`user.end_sessions`, server, `auth.write`): the same for a user ID (`404` `user.not_found` when missing), reason `ended_by_server`. A deleted row of zero sessions writes nothing and calls `IdempotencyClaim.MarkCommittedAsync`.

**JWKS** (`auth.get_jwks`, client, anonymous): parse `project_id` (`400` `id.invalid` or `id.wrong_type`); `IProjectDirectory.FindAsync` (`404` `project.not_found`); read the keys with `retires_at IS NULL OR retires_at > now` under that project's wall, current first then newest; answer `{"keys":[…]}` from `public_jwk` with `Cache-Control: public, max-age=300`. No `.RequiresProject()`: the project is in the path.

**Rotate** (`signing_key.rotate`, management, developer): `HoldAsync`; the advisory lock `orvano.signing_key:<project id>`; read the project's keys that are current or retiring `FOR UPDATE`. Without `revoke_previous`: at 5 keys, `409` `signing_key.limit_reached`; set the current key's `retires_at = now + AccessTokenLifetime + 5 minutes` and write `signing_key.superseded`. With `revoke_previous`: delete every one of them and write `signing_key.revoked` for each. Then make the new key (protect, insert; the old current key was updated or deleted first, so the partial unique index holds) and write `signing_key.created`; each event with its audit row; `201` with `Location: /v1/signing_keys/<id>`. In a dry run the new key's body comes from an in memory key pair, and the protect and the insert are skipped.

**Get one** (`signing_key.get`, viewer): a current or retiring key by ID; unknown or retired: `404` `signing_key.not_found`.

**Revoke** (`signing_key.revoke`, developer): `HoldAsync`, the advisory lock, load `FOR UPDATE` under the wall; missing or retired: `404` `signing_key.not_found`; current: `409` `signing_key.current`; else delete, write `signing_key.revoked`, `204`.

**Trims**: `auth.user_sessions.trim` daily at 03:40 UTC deletes sessions past either limit in batches of 10,000, no event. `auth.signing_keys.trim` hourly deletes keys with `retires_at <= now`, writing `signing_key.deleted` and its audit row per key, one transaction per project (`HoldAsync` first).

**Project delete**: `auth.forget_project` also runs `DELETE FROM auth.user_sessions WHERE project_id = $1` and `DELETE FROM auth.users WHERE project_id = $1`, with no events of their own.

### Console

Follows the API keys section (TanStack Query, shadcn/ui, tokens only). Every call passes `{ project: id }`.

- **Table**: Key ID (`mono-small`, copy button), Status ("Current" or "Retiring until <time>"), Created. Query key `["signing-keys", projectId]`.
- **States**: loading skeleton rows; error block with "Try again"; an empty list shows "This project's first key is being made. Refresh in a moment." (the moment after creation).
- **Rotate dialog** (developer and up): explains that new tokens are signed with the new key at once and the old key keeps working for about 20 minutes. A checkbox "Revoke the previous key now (use this if the key leaked)" shows a warning: "Every signed in user's access token stops working until their app refreshes it." `signing_key.limit_reached` shows in the dialog's alert.
- **Revoke** on a retiring row: a confirm dialog that says tokens signed by that key stop working at once.
- A viewer sees the table only. Every change invalidates `["signing-keys", projectId]`.

### API surface

All under `/v1`. Every `POST` and `DELETE` accepts `Idempotency-Key` (refresh ignores it) and `Orvano-Dry-Run`.

| Endpoint (operation) | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/users` (`user.create`) | POST | `email: string` (opt) | `201`, `Location`, user body | `server`, `auth.write`, project | `400`, `409` `user.email_taken` |
| `/users/{user_id}` (`user.get`) | GET | `user_id` | `200`, user body | `server`, `auth.read`, project | `404` `user.not_found` |
| `/users/{user_id}/sessions` (`user.create_session`) | POST | `ip: string` (opt, an IPv4 or IPv6 address), `user_agent: string` (opt, cut to 512 characters) | `201`, `Location: /v1/auth/session`, token body | `server`, `auth.write`, project, secret response | `404` `user.not_found`, `400` on `ip` |
| `/users/{user_id}/sessions` (`user.end_sessions`) | DELETE | `user_id` | `204` | `server`, `auth.write`, project | `404` `user.not_found` |
| `/auth/sessions/refresh` (`auth.refresh_session`) | POST | `refresh_token: string` (req) | `200`, token body | `client`, anonymous, project, secret response, ignores `Idempotency-Key` | `401` `auth.refresh_token_invalid`, `auth.refresh_token_reused`, `auth.session_ended`; `429` `auth.token_lookups_limited` |
| `/auth/session` (`auth.get_session`) | GET | none | `200`, `{session, user}` | `client`, user, no scope, project | `401` token codes, `403` `auth.forbidden` |
| `/auth/session` (`auth.end_session`) | DELETE | none | `204` | `client`, user, no scope, project | `401` token codes, `403` `auth.forbidden` |
| `/auth/sessions` (`auth.end_sessions`) | DELETE | none | `204` | `client`, user, no scope, project | `401` token codes, `403` `auth.forbidden` |
| `/auth/projects/{project_id}/jwks` (`auth.get_jwks`) | GET | `project_id` | `200`, `{keys}` | `client`, anonymous | `404` `project.not_found`, `400` `id.invalid` |
| `/signing_keys` (`signing_key.list`) | GET | `limit`, `cursor` | `200`, page of key bodies, newest first | `management`, viewer, project | `400` `page.invalid_cursor` |
| `/signing_keys` (`signing_key.rotate`) | POST | `revoke_previous: boolean` (opt, default `false`) | `201`, `Location`, key body | `management`, developer, project | `409` `signing_key.limit_reached` |
| `/signing_keys/{signing_key_id}` (`signing_key.get`) | GET | `signing_key_id` | `200`, key body | `management`, viewer, project | `404` `signing_key.not_found` |
| `/signing_keys/{signing_key_id}` (`signing_key.revoke`) | DELETE | `signing_key_id` | `204` | `management`, developer, project | `404` `signing_key.not_found`, `409` `signing_key.current` |

The list is a normal page (spec 0006) ordered by `id` newest first; with at most five keys it is one page in practice. Every operation can also answer the usual `401` `auth.required`, `400` header errors, `404` `project.not_found` and `403` codes of its surface.

**Bodies**:
- **User**: `id`, `project_id`, `email` (or `null`), `labels` (always `[]` here), `created_at`, `updated_at`.
- **Session**: `id`, `user_id`, `sign_in_method`, `ip`, `user_agent`, `created_at`, `last_refreshed_at`, `idle_expires_at` (the earlier of `last_refreshed_at + IdleTimeout` and `expires_at`), `expires_at`.
- **Token body**: `access_token`, `token_type` (`Bearer`), `expires_in` (whole seconds), `access_token_expires_at` (a timestamp per spec 0006, on a whole second), `refresh_token`, `session`, `user`. In a dry run both tokens are `null`.
- **Signing key**: `id`, `algorithm`, `status` (`current` or `retiring`), `public_jwk` (object), `created_at`, `retires_at`.

**Errors** (new, each with a docs link to `/docs/start/sessions/`). The four token codes are `CredentialErrors` in `Orvano.Infrastructure/Api/Access/`, declared by the scope marks and added by the contract post pass to every operation that is not anonymous; the rest are `AuthErrors`:

| Code | Status | Title | Hint |
|---|---|---|---|
| `auth.token_invalid` | 401 | Access token not valid | Sign in again. If you verify tokens yourself, fetch the project's JWKS again |
| `auth.token_expired` | 401 | Access token expired | Refresh the session with POST /v1/auth/sessions/refresh, then retry |
| `auth.session_ended` | 401 | Session ended | The user signed out, was signed out, or the session expired. Sign in again |
| `auth.token_lookups_limited` | 429 | Too many unknown tokens | This address sent many tokens that do not exist. Fix the token your code sends, then wait `Retry-After` seconds |
| `auth.refresh_token_invalid` | 401 | Refresh token not valid | Sign in again. A refresh token works once; keep the newest one |
| `auth.refresh_token_reused` | 401 | Refresh token used twice | The session was ended because an old refresh token came back. Sign in again, and store only the newest token |
| `user.not_found` | 404 | User not found | Check the user ID; it starts with `usr_` |
| `user.email_taken` | 409 | Email already in use | A user of this project already has this email. Get that user instead |
| `signing_key.not_found` | 404 | Signing key not found | List the project's signing keys; a retired key is gone |
| `signing_key.current` | 409 | This is the current key | Rotate first; to drop the current key at once, rotate with `revoke_previous` |
| `signing_key.limit_reached` | 409 | Too many signing keys | Wait until a retiring key retires, or rotate with `revoke_previous` |

### Events

Payload types in `Orvano.Wire/Events/`, registered by the Auth module. Each writes an audit row with the same action; no payload or audit row holds a token, a hash or a private key.

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `user.created` | `user.create` | `user_id`, `project_id`, `email` | `user`; `after` `{has_email}` (never the email) |
| `user_session.created` | `SessionStarter` | `session_id`, `user_id`, `project_id`, `sign_in_method` | `user_session`; `after` `{user_id, sign_in_method, expires_at}` |
| `user_session.ended` | sign out, sign out everywhere, server end, reuse, cap | `session_id`, `user_id`, `project_id`, `reason` (`signed_out`, `signed_out_everywhere`, `ended_by_server`, `refresh_token_reused`, `evicted`) | `user_session`; `before` `{user_id}`, `after` `{reason}` |
| `signing_key.created` (existing) | the job, `EnsureCurrentAsync`, rotate | as spec 0012 | as spec 0012 |
| `signing_key.superseded` | rotate | `signing_key_id`, `project_id`, `retires_at` | `signing_key`; `before` `{retires_at: null}`, `after` `{retires_at}` |
| `signing_key.revoked` | rotate with `revoke_previous`, revoke | `signing_key_id`, `project_id` | `signing_key`; `before` `{algorithm, kid}`, `after` `null` |
| `signing_key.deleted` (existing) | `auth.signing_keys.trim`, `auth.forget_project` | as spec 0012 | as spec 0012 |

The actor is the key (server operations), the user (client operations and a refresh reuse, with no name), the account (management) or `system` (jobs). A `signing_key.created` written inside a session start or refresh names that request's actor. Event payloads (trimmed with the event log, spec 0008) may hold an email; audit rows never do.

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| `user.create` | `id`, `email`, `email_normalized` | `UserId.New()`; the body through `UserEmail`; a taken email is known only from the unique violation (`409`), never a read first |
| Session start | `id`, `refresh_token` | `UserSessionId.New()`; `RefreshToken.Generate()` |
| Session start | `sign_in_method` | The caller of `SessionStarter` (`server` for `user.create_session`) |
| Session start | `ip`, `user_agent` | The body's optional fields (a backend relays its user's), `ip` parsed as `IPAddress` (`400` on `ip` otherwise); `null` when absent |
| Session start | `expires_at` | `now + Auth:UserSessions:Lifetime` |
| Any session read | `idle_expires_at` | The earlier of `last_refreshed_at + Auth:UserSessions:IdleTimeout` and `expires_at` |
| Access token | `kid` and signing key | The project's current key row read in the same transaction (`EnsureCurrentAsync`) |
| Access token | `iss`, `aud`, `sub`, `sid` | The constant `orvano`; the session's `project_id`, `user_id` and `id` |
| Access token | `iat`, `exp`, `expires_in`, `access_token_expires_at` | `now` in whole seconds; `iat + AccessTokenLifetime` |
| Refresh | Which project | The session row from `auth.find_user_session`, which must equal `Orvano-Project` |
| Refresh in grace | The refresh token answered | `UnprotectAsync(grace_token)` with the session ID as context |
| Refresh | The grace | `Auth:UserSessions:RefreshReuseGrace` |
| User identify | Actor ID, name, project, organization | `sub`; `null`; `aud`; `IProjectDirectory.FindAsync(aud).OrganizationId` |
| Refresh | Actor and organization | The session row's `user_id`; `IProjectDirectory.FindAsync(project).OrganizationId` |
| Refresh | `now` | `TimeProvider` read after the session row lock is held |
| User identify | The public key | `auth.signing_keys.public_jwk` by `kid`, parsed once per `kid` in `PublicKeyCache` |
| User identify | Expired, ended | `exp` against `now`; the session row's `last_refreshed_at`, `expires_at` |
| Limiter | The address key | `CallerKeys.ForAddress(TenantContextHolder.ClientIp)` |
| `auth.token_expired` | The time in `detail` | The token's `exp` |
| JWKS | Keys and order | Rows with `retires_at` null or later than now; current first, then `created_at` newest first |
| Rotate | Old key's `retires_at` | `now + AccessTokenLifetime + 5 minutes` |
| Cap | Which session goes | The oldest `last_refreshed_at` under the user's session lock |
| Key status | `current`, `retiring` | `retires_at` and the request's `now` |
| Events | `occurred_at` and every timestamp | One `TimeProvider.GetUtcNow()` per change |
| `Location` | Created user, session, key | `/v1/users/<id>`, `/v1/auth/session`, `/v1/signing_keys/<id>` |

### Key invariants

- A project has at most one current signing key (partial unique index), and a token signed by a retired or revoked key is refused by Orvano on the next request.
- A refresh token is valid only while it is its session's current token, or its previous token within the grace; a rotation replaces both hashes under the row lock, so two refreshes never both rotate.
- The previous token outside the grace never returns a token: it ends the session.
- A session's `expires_at` never moves; `last_refreshed_at` moves only on a rotation.
- An ended session's row is gone in the same transaction that writes `user_session.ended`, so the next request with its access token is refused.
- Every user caller's request read its session and key on that request; nothing caches a session or a key's status.
- A user caller reaches only `client` endpoints; a key never reaches the user only operations; a console session never reaches `client` ones (spec 0010).
- No token, hash, private key or grace token leaves the module except the tokens in the one answer that issued them.
- Only `UserSessions/` calls `auth.find_user_session`; only it and `Persistence/` name it.
- Lock order: project hold, then the user row, then the user's sessions, then the signing key advisory lock and key rows.
- A project's signing keys change one transaction at a time (the advisory lock), and no signer holds a key a concurrent revoke deletes (`FOR SHARE` against `FOR UPDATE`).

### Security model

- **Who may do what**: a key with `auth.write` creates users, starts and ends their sessions; with `auth.read` reads a user. A user manages only their own sessions in their project. Any member reads a project's signing keys (public parts only); a developer or admin rotates and revokes (spec 0011's rule).
- **Theft of a refresh token**: the first party to refresh after the theft rotates; the other's next refresh presents the previous token and ends the session for both, forcing a fresh sign in. A thief who refreshes within 10 seconds of the owner gets the same token as the owner and is caught on the next rotation. A token two rotations stale is merely refused.
- **Theft of an access token**: useful for at most 15 minutes, ended at once by a sign out on Orvano; other backends that verify offline accept it until `exp`. The docs say so.
- **Signing keys**: private halves are protected under the project's data key (spec 0009) and decrypted only in memory to sign; a leak is fixed by rotating with `revoke_previous`, which kills every outstanding access token while refresh tokens keep working, so users stay signed in.
- **Token confusion**: `aud` binds a token to one project; the JWKS is per project; `alg` is pinned to `ES256` and header key hints (`jku`, `jwk`, `x5u`, `x5c`) are refused, so a token cannot name its own key.
- **Guessing and load**: 240 bit refresh tokens and ES256 signatures cannot be guessed; failed lookups count against the address and are capped at 60 a minute; expired and malformed tokens cost no read. A token with a cached `kid` and a good signature skips the cap, so a flood of garbage from a shared address (office, carrier NAT) blocks only refreshes and tokens whose key is not cached yet, for at most a minute; the docs name this.
- **Browsers**: tokens are bearer headers and body fields, never cookies Orvano sets, so CSRF does not apply; `client` endpoints keep CORS from registered web platforms without credentials (spec 0012). Web apps keep tokens in `httpOnly` cookies on their own domain through feature 25.
- **Audit**: every user created, every session started and ended, and every key change has an audit row; refreshes do not (named exception) and refused tokens are counted, not audited.
- **Personal data**: `auth.users.email`, the session's `ip` and `user_agent`. They live behind the project wall and leave with the project; user deletion and export are feature 28. Emails appear in `user.created` event payloads (trimmed with the event log) and never in the append only audit log.
- **Compliance scope**: none beyond holding end user emails and addresses; no regulated data.

### Configuration required

No new environment variable and no change to `deploy/.env.example` or the AppHost. `AuthOptions` gains `Auth:UserSessions:`, validated at startup:

- `AccessTokenLifetime`: default `00:15:00`, 1 minute to 1 hour.
- `IdleTimeout`: default `30.00:00:00`, 1 hour to 365 days.
- `Lifetime`: default `365.00:00:00`, at least `IdleTimeout`, at most 400 days.
- `MaxPerUser`: default `50`, 1 to 1,000.
- `RefreshReuseGrace`: default `00:00:10`, 0 to 60 seconds.

Constants: the key overlap's extra 5 minutes, 5 keys per project, 60 refused lookups per address per minute, the 60 second future `iat` limit, the 5 minute private key cache.

### Observability

- `AuthMetrics` (`Orvano.Auth`): `orvano.auth.user_sessions.started` (counter, tagged `method`), `orvano.auth.user_sessions.refreshed` (counter, tagged `grace`: `true` or `false`), `orvano.auth.user_sessions.ended` (counter, tagged `reason`), `orvano.auth.user_tokens.rejected` (counter, tagged `reason`: `malformed`, `expired`, `invalid`, `session_ended`, `limited`, `refresh_invalid`, `refresh_reused`), `orvano.auth.signing_keys.rotated` (counter, tagged `revoke_previous`).
- Logs at `Information`: user created, session started and ended (IDs only), key rotated or revoked. A warning for a refresh token reuse (session and user IDs) and when a lookup fails. No log line holds a token, a hash, an `Authorization` value or a private key.

### Docs site

`/docs/start/sessions/`: the two tokens and their lifetimes; how a session starts (a server key today, sign in methods later); refreshing and why to keep only the newest refresh token; the grace; sign out and sign out everywhere; verifying an access token in your own backend from the JWKS (refetch on an unknown `kid`, check `aud` equals your project, a signed out token stays valid offline until `exp`); key rotation and "revoke now"; each error code and what to do. One compiled sample through `<Sample>`: `server-sign-in.ts` (reads `ORVANO_URL`, `ORVANO_API_KEY` and `ORVANO_PROJECT`, creates a user, starts a session, reads it with the access token, refreshes, signs out).

### Critical test scenarios

- Happy path (`UserSessionTests`): create a user, start a session, call the `client` probe and `GET /v1/auth/session` with the access token, refresh, sign out; rows, events and audit rows at each step; the stored hash equals the SHA-256 of the answered token, verifies **AC-1**, **AC-2**, **AC-4**, **AC-8**, **AC-11**
- Token shape (`AccessTokenTests`): header and exact claim set; verification with the JWKS key through a second library path (`JsonWebKey` from the JWKS answer); a token with `alg` `none`, `HS256`, a `jku`, a wrong `iss` or `aud`, a bad signature, a retired `kid`, each refused as `token_invalid`; `exp` reached with a `ManualClock` gives `token_expired` with no database read, verifies **AC-3**, **AC-5**
- Refresh reuse (`RefreshTests`, `ManualClock`): previous token at 9 seconds returns the same refresh token; at 11 seconds ends the session and later the current token and access token are refused; ten parallel refreshes with one token all get the same new token; a token two rotations old is `refresh_token_invalid` and ends nothing; another project's header, verifies **AC-9**, **AC-10**
- Session limits (`RefreshTests`, `ManualClock`): idle at 30 days, absolute at one year with steady refreshes; the 51st session evicts the oldest; the trim deletes only expired rows, verifies **AC-10**, **AC-12**, **AC-19**
- Ended sessions (`UserSessionTests`): sign out, sign out everywhere (other project untouched), server end; each access token refused next request with `session_ended`; zero sessions writes nothing, verifies **AC-11**
- No key yet (`SigningKeyTests`): delete the project's key row, then start a session; two starts at once make one current key and one `signing_key.created`, verifies **AC-13**
- Keys (`SigningKeyTests`, `ManualClock`): JWKS content, order and cache header; rotate, both keys valid until `retires_at`, then the old one refused and out of the JWKS; `revoke_previous` kills old tokens at once while refresh works; revoke a retiring key; `signing_key.current`; the limit; the hourly trim with `signing_key.deleted`, verifies **AC-14**, **AC-15**, **AC-16**
- Limiter and outage (`UserTokenIdentifyTests`): the 61st failed lookup from one address gives `429` with no read; malformed and expired tokens never count; Postgres down gives `503`, verifies **AC-6**
- Surfaces (`UserTokenAccessTests`): a user token on a `server` probe, a `management` endpoint and a probe with no surface gets `403`; a key on `GET /v1/auth/session` gets `403`; a session plus a user token on one request: the session wins; a user token with another project's header gets `project.mismatch`, verifies **AC-4**, **AC-7**
- Leaks (`UserSessionLeakTests`, logs at `Debug`): no token, hash or private key in logs, other bodies, outbox, events, audit or idempotency rows; dry run tokens `null` and no row; idempotent retry `409`, verifies **AC-2**, **AC-17**
- Isolation (`ProjectWallTests`, `FindUserSessionAllowListTests`): raw statements with project A set see nothing of project B's users and sessions; the function is not callable by `PUBLIC`; the source scan; project delete removes users and sessions, verifies **AC-18**
- Marks and conventions (`RoleMatrixTests`, `RoleCoverageTests`, `ScopeCoverageTests`, contract cases), verifies **AC-20**, **AC-22**
- Console (Playwright and axe, route mocks): the section in its states and both roles, rotate with and without revoke, revoke a retiring key, verifies **AC-21**
- Metrics (`MeterListener`), the docs build with its sample, the smoke test, verifies **AC-23**, **AC-24**

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 20, 23, 24. Sign in methods | Each proves who the user is, then calls `SessionStarter.StartAsync` with its method name, widening the `sign_in_method` check in the regenerated baseline. `auth.users.email_normalized` is the lookup and uniqueness key |
| 21, 22. SDK cores | Keep both tokens; refresh on `auth.token_expired`, sign out locally on `auth.session_ended`, `auth.refresh_token_invalid` and `auth.refresh_token_reused`; serialize refreshes per client where possible (the grace covers the rest); persist the new refresh token before using it, because a lost answer retried after the grace ends the session; always send `Orvano-Project` |
| 25. Next.js helpers | Owns the `httpOnly` cookie clause, to the cookie contract under *Tokens and formats* |
| 26. Flutter SDK | Stores the refresh token in secure storage |
| 27. Auth abuse protection | Per project overrides of `Auth:UserSessions` on the security settings page. Moved by spec 0026 to the Auth scope's Deferred list ("Per project lifetimes and code length") |
| 28. User management & labels | List, search, block (a blocked user's refresh and access are refused), delete (cascades sessions), revoke sessions in the console over `user.end_sessions`; labels into the claims. Audit rows hold no end user email (this spec), so deleting a user needs no audit scrub. Done by spec 0027 (AC-1, AC-7 to AC-9, AC-11): a block ends every session, so access and refresh are refused at once, and every sign in refuses while blocked |
| 29. Permission engine | Reads `sub`, `aud` and later claims from the user caller; a user caller runs under the project's `_api` role |
| 49, 50. Realtime | A socket opened with a user token must close when `user_session.ended` arrives for its session and when its access token's `exp` passes |
| Operations | Alerts on `orvano.auth.user_tokens.rejected{reason=refresh_reused}` |

## Build plan

Tracer Bullet: step 1 runs one thin thread from a server key through a minted session to a user caller on a real `client` endpoint; each later step thickens one strand.

1. The thread: regenerate `InitialAuth` with the whole data model (users, sessions, the `signing_keys` change, `find_user_session`, walls, grants); `UserSessionId`; `Microsoft.IdentityModel.JsonWebTokens`; `user.create`, `user.get`; `SigningKeyStore.EnsureCurrentAsync` (the job now uses it) and `SigningKeySigner`; `SessionStarter` and `user.create_session`; `AccessTokenIssuer` and `AccessTokenReader`; `UserTokenIdentifyStage` for a good token; the user surface step in `Authorize`; `auth.get_session`; the project stage change for anonymous endpoints; the events and audit rows; contract cases, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-7**, **AC-13**
2. Refusals: the four token codes in `CredentialErrors`, the `"user_tokens"` limiter, the outage answer, every refusal branch of the stage, the leak test, satisfies **AC-5**, **AC-6**, **AC-17**
3. Refresh: `RefreshToken`, `auth.refresh_session` with rotation, grace, reuse and the limits; `.IgnoresIdempotencyKey()`; idle and absolute rules, satisfies **AC-8**, **AC-9**, **AC-10**
4. Ending sessions: sign out, sign out everywhere, server end, the cap, the trim job, `auth.forget_project`, the wall and scan tests, satisfies **AC-11**, **AC-12**, **AC-18**, **AC-19**
5. Signing keys: JWKS, get, rotate, revoke (with the advisory lock), the hourly trim, the console section, satisfies **AC-14**, **AC-15**, **AC-16**, **AC-21**
6. Close: the marks and role matrix rows, the metrics, contract export and SDK regeneration, the smoke test, the docs page and sample, the amendments under *Where this spec changes earlier documents*, satisfies **AC-20**, **AC-22**, **AC-23**, **AC-24**

## Consequences

**Positive**:
- Every sign in method from feature 20 on only proves identity and calls one starter; sessions, refresh, sign out and keys are done once.
- Sign out and theft response take effect on the next request on Orvano, with no cache to flush.
- Any backend verifies Orvano users offline with a standard JWKS client.
- A leaked signing key is fixed in one call without signing anyone out.
- A database dump holds no usable refresh token and no usable private key.
- Custom sign in from a developer's own backend works today, before any built in method.

**Negative / tradeoffs**:
- Every user request costs two indexed reads (session with key, and the project) plus an ES256 verification; when Postgres is down every user call answers `503`.
- Other backends that verify offline accept a signed out access token until it expires (at most 15 minutes) and a revoked key until their JWKS cache refreshes (up to 5 minutes).
- Reuse detection remembers only one previous token, so a stolen token used after two of the owner's refreshes is refused but does not end the session.
- A thief who refreshes within 10 seconds of the owner shares the owner's next token until the next rotation exposes the reuse.
- Each rotation encrypts the new token for the grace, one more use of the project's data key per refresh.
- A normal refresh leaves no audit trail.
- Users exist before user management (feature 28), so a project can collect users nobody can list in the console until then.
- `auth.find_user_session` is a second read across projects in the Auth module, guarded by a scan test.

**Neutral**:
- `InitialAuth` is regenerated, so dev and test databases are recreated.
- The scope's cookie clause moves from feature 18 to feature 25.
- The project Settings page has six sections.

## Follow-up

- [x] Apply the amendments under *Where this spec changes earlier documents* (build step 6); `/sync` adds the two named exceptions to the root `AGENTS.md`.
- [x] Move "web sessions use `httpOnly` cookies" from feature 18's done when to feature 25's in `docs/scope/` (done with this spec's acceptance).
- [ ] Revisit a table of rotated refresh hashes if reuse detection beyond one generation is ever needed.
- [ ] Revisit an automatic key rotation schedule once self hosters ask for it.
- [ ] Declined a skill for `Microsoft.IdentityModel.JsonWebTokens` (a small, well documented library; nothing to gain).
