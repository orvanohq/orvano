# Verify: Sessions and tokens · spec 0016 · updated 2026-12-05

_Steps derived from spec 0016 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

## UI / manual

- [x] Open `/console/project/settings/?project=<id>` as an admin → the sections read General, Platforms, API keys, Signing keys, Members, Delete project → AC-21
- [x] The Signing keys table shows the key ID with a copy button, "Current" or "Retiring until <date>", and Created; a project with no key yet says "This project's first key is being made. Refresh in a moment." → AC-21
- [x] Rotate key without the choice → the old key turns "Retiring until" now plus 20 minutes; focus returns to "Rotate key" → AC-15, AC-21
- [x] Tick "Revoke the previous key now" → the warning "Every signed in user's access token stops working until their app refreshes it." shows and the button reads "Rotate and revoke"; after it only the new key is listed → AC-15, AC-21
- [x] Revoke a retiring key through "Revoke this signing key?" → the row is gone; the current key offers no revoke → AC-16, AC-21
- [x] Sign in as a viewer → the table shows, with no rotate or revoke controls → AC-21
- [x] Every control works by keyboard, and axe finds nothing in light and dark on the section and both dialogs → AC-21

## Commands

- [x] `POST /v1/users` with an `auth.write` key and `" Ada@Example.com "` → `201`, `Location: /v1/users/usr_…`, the email trimmed; the same email in other case → `409` `user.email_taken`; in another project → `201`; `email: "nope"` → `400` on `email`; one `user.created` and one audit row whose diff holds no email → AC-1
- [x] `GET /v1/users/{id}` with `auth.read` → the user; a user of another project → `404` `user.not_found` → AC-1
- [x] `POST /v1/users/{id}/sessions` → `201`, `Location: /v1/auth/session`, `token_type` `Bearer`, `expires_in` `900`, a refresh token matching `^orr_[0-9a-hjkmnp-tv-z]{48}$`; the row holds only its SHA-256; `sign_in_method` `server`, `expires_at` one year ahead, `ip` and `user_agent` stored → AC-2
- [x] The same start as a dry run → the envelope with both tokens `null`, no session, no signing key; a retry with the same `Idempotency-Key` → `409` `idempotency.response_unavailable` and one session → AC-2
- [x] Decode the access token → header `{"alg":"ES256","kid":"sgk_…","typ":"JWT"}`, exactly `iss`, `aud`, `sub`, `sid`, `iat`, `exp` with `exp - iat = 900`; it verifies against the JWKS key in a standard JOSE library → AC-3
- [x] `GET /v1/auth/session` with the access token → the session and the user; the actor is `user` with no name; `RateLimit-Limit` is the `User` tier; `Orvano-Project` of another project → `403` `project.mismatch` → AC-4
- [x] Send a garbage bearer, a token with `alg: HS256`, an unknown `kid`, a bad signature, an expired token, and a token of an ended session → `401` `auth.token_invalid` (four times), `auth.token_expired`, `auth.session_ended`, each with `WWW-Authenticate: Bearer error="invalid_token"`; an anonymous endpoint ignores a bad bearer → AC-5
- [x] Send 60 tokens with unknown `kid`s from one address → the next answers `429` `auth.token_lookups_limited` with `Retry-After`, while a good token already seen keeps answering `200`; revoke `SELECT` on `auth.user_sessions` from the app login and call with an access token, and revoke `EXECUTE` on `auth.find_user_session` and refresh → both `503` `service.unavailable` with `Retry-After: 5` → AC-6
- [x] An access token on `GET /v1/projects` and on a `server` endpoint → `403` `auth.forbidden`; an API key on `GET /v1/auth/session` → `403` `auth.forbidden` → AC-7
- [x] `POST /v1/auth/sessions/refresh` with the refresh token and `Orvano-Project` → `200` with new tokens; `last_refreshed_at` moves, `expires_at` does not; no outbox event and no audit row; an unknown project → `404` `project.not_found`; a dry run → both tokens `null` and nothing written → AC-8
- [x] The old refresh token again within 10 seconds → `200` with the same new refresh token; ten parallel refreshes with one token → ten `200` with one new token; the old token after the grace → `401` `auth.refresh_token_reused`, the session gone, one `user_session.ended` with reason `refresh_token_reused` → AC-9
- [x] A malformed refresh token, an unknown one, one of another project → `401` `auth.refresh_token_invalid`; a session idle 31 days or older than a year → `401` `auth.session_ended` → AC-10
- [x] `DELETE /v1/auth/session` → `204`, the access token then `401` `auth.session_ended` and the refresh token `401` `auth.refresh_token_invalid`; `DELETE /v1/auth/sessions` ends every session of the user in this project only; `DELETE /v1/users/{id}/sessions` with a key ends them with reason `ended_by_server`; ending none → `204` and no event → AC-11
- [x] With `Auth:UserSessions:MaxPerUser=2`, start a third session → the oldest refreshed one ends with reason `evicted`; parallel starts never leave more than 2 → AC-12
- [x] On a project with no current key, start two sessions at once → both `201`, one `signing_key.created`, one current key → AC-13
- [x] `GET /v1/auth/projects/{id}/jwks` with no credential → `200`, current key first, `Cache-Control: public, max-age=300`, no `d`; an unknown project → `404` `project.not_found` → AC-14
- [x] `POST /v1/signing_keys` as a developer → `201`, the old key `retiring` until now plus 20 minutes, one `signing_key.superseded`; with `revoke_previous: true` → the others deleted, an old token `401` `auth.token_invalid`, its refresh still `200`; at 5 live keys → `409` `signing_key.limit_reached`, except with `revoke_previous` → AC-15
- [x] `GET /v1/signing_keys` and `GET /v1/signing_keys/{id}` as a viewer → the list newest first and one key; `DELETE` the current key → `409` `signing_key.current`; an unknown key → `404` `signing_key.not_found`; the hourly trim deletes a key past `retires_at` with `signing_key.deleted` → AC-16
- [x] With logs at `Debug`, start, refresh, sign out and rotate → no private key, refresh token or its hash in logs, events, audit rows or `core.idempotency_keys` → AC-17
- [x] As the app login with project A set, `auth.users` and `auth.user_sessions` show none of project B's rows; `auth.find_user_session` is revoked from `PUBLIC`; `FindUserSessionAllowListTests` pass; deleting a project removes its users and sessions → AC-18
- [x] Run `auth.user_sessions.trim` → idle and expired sessions gone, a live one kept, no event → AC-19
- [x] `dotnet test --solution Orvano.slnx` → `RoleCoverageTests`, `ScopeCoverageTests` and `RoleMatrixTests` pass with the new operations → AC-20
- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` and `dotnet run --project tools/Orvano.SdkGen -- generate --check` → both current; `ContractCaseTests` has a case for each of the thirteen operations → AC-22
- [x] A meter listener sees the metrics under *Observability* → AC-23
- [x] `pnpm --filter @orvano/website lint && pnpm --filter @orvano/website typecheck && pnpm --filter @orvano/website build` → `/docs/start/sessions/` builds and `server-sign-in.ts` compiles → AC-24
- [ ] `deploy/smoke-test.sh` → the spec 0016 step creates a user and a session, reads the session, refreshes, signs out and sees `401` `auth.session_ended` → AC-24

## Value sourcing

- [x] Two users and two sessions → different `usr_…` and `uss_…` IDs, and different refresh tokens → `UserId.New()`, `UserSessionId.New()`, `RefreshToken.Generate()`
- [x] The token's `aud` is the `Orvano-Project` header's project, `sub` the path's user, `sid` the new session → the session row
- [x] The token's `kid` is the project's current key, and after a rotation new tokens carry the new `kid` → `SigningKeyStore.EnsureCurrentAsync`
- [x] `expires_at` of a session equals its `created_at` plus `Auth:UserSessions:Lifetime`; `exp` equals `iat` plus `Auth:UserSessions:AccessTokenLifetime` → the options
- [x] `retires_at` of a superseded key equals now plus the access token lifetime plus 5 minutes → the rotation
- [x] Every row, event and audit row of one change carries one time → one `TimeProvider.GetUtcNow()` per change
