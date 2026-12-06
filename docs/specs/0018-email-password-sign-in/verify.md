# Verify: Email and password sign in · spec 0018 · updated 2026-12-06

_Steps derived from spec 0018 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones. No console screen ships with this spec (the Users and Sign in methods pages are feature 28), so every step runs against the API._

Set up once: run the stack (`dotnet run --project server/src/Orvano.AppHost`, or the Compose stack), claim the instance, create a project, register a `web` platform `https://app.example.com` on it, save SMTP settings pointing at Mailpit, and send every call below with `Orvano-Project: <project>` and no credential unless a step says otherwise.

## Commands

- [x] `POST /v1/auth/password/sign_up` with `{"email":" Ada@Example.com ","password":"quiet harbor compass 17"}` → `201`, `Location: /v1/auth/session`, both tokens, session `sign_in_method: password`, user email `Ada@Example.com`, `has_password: true`, `email_verified: false`; the row's `password_hash` starts `$argon2id$`; `user.created` and `user_session.created` each with an audit row → AC-1
- [x] Sign up again with `ada@example.com` → `409` `user.email_taken` (its hint names the reset); the same email in another project → `201`; a password of 7 characters → `400` `too_short`; 257 → `too_long`; only spaces, a control character, or equal to the email → `invalid`; nothing written for any refusal → AC-2
- [x] With the check on, sign up with `password123456` → `400` on `password` with code `breached`; the range request carries only the 5 character prefix, `Add-Padding: true` and `User-Agent: Orvano`; a clean password → `201`; `ORVANO_BREACHED_PASSWORD_CHECK=false` → no request at all → AC-3
- [x] Point `Auth:BreachedPasswords:RangeUrl` at a closed port → sign up still `201` after about 2 seconds, one `Warning` naming the host and reason; after 5 in a row the next sign up makes no request for 60 seconds → AC-4
- [x] `POST /v1/auth/password/sign_in` with `ADA@example.com` and the right password → `201` with `Location`, method `password`, `user_session.created` and its audit row; an unverified user signs in → AC-5
- [x] A wrong password, an unknown email, and a user made by a server key with no password → the same `401` `auth.invalid_credentials` body; no event or audit row; an `Information` log with the user ID or "unknown" → AC-6
- [x] Five wrong passwords in a row → the sixth (even with the right password) answers `429` `auth.sign_in_throttled` with `Retry-After` near 900, and one `Warning` names the lock; another email and the same email in another project still work; after the window a good sign in works and clears the count → AC-7
- [x] Sign up with `redirect_url` `https://evil.example.com/x` → `400` on `redirect_url` (`origin_not_registered`); `javascript:alert(1)`, `https://user@app.example.com/`, `https://app.example.com./` → `400` (`invalid_format`); over 2048 characters → `too_long` → AC-8
- [x] Sign up with `redirect_url` `https://app.example.com/auth/callback?from=email` → `201`, `user.verification_requested`; Mailpit holds a verification email whose link keeps `from=email` and adds `orvano_token=ore_…` and `orvano_action=verify_email`; no SMTP → `409` `auth.email_not_configured` and no user → AC-9
- [x] `POST /v1/auth/email/verification` with the access token and `redirect_url` → `202` and a new email (the old link answers `400` afterwards); again within 60 seconds → `202` with `Retry-After` and no email; a verified user → `409` `auth.email_already_verified`; an API key → `403` `auth.forbidden` → AC-10
- [x] `POST /v1/auth/email/verify` with the link's token → `200`, `email_verified: true`, `user.email_verified` (`via: link`); the same token again → `400` `auth.email_token_invalid`; `ore_` plus garbage → `400`; no session started → AC-11
- [x] `POST /v1/auth/password/recovery` for the user and for an unknown email → both `202` with no body; only the user gets an email (`orvano_action=reset_password`); asking again within 5 minutes → `202` and no new email; the audit row's actor is `anonymous` and holds no email → AC-12
- [x] `POST /v1/auth/password/reset` with the token and a new password → `201` with a new session; every older access token answers `401` `auth.session_ended` and every older refresh token `401` `auth.refresh_token_invalid`; the user is now verified (`via: password_reset`); the old password gets `401`, the new one `201`; the token again → `400` → AC-13
- [x] `POST /v1/auth/password/change` with the access token, the right `current_password` and a new one → `204`; the caller's session still works, the user's other sessions end (`password_changed`); a wrong current password → `403` `auth.current_password_wrong`; a user with no password → `409` `auth.password_not_set`; a console session or an API key → `403` `auth.forbidden` → AC-14, AC-17
- [x] `dotnet test --project server/tests/Orvano.IntegrationTests -- --filter-class Orvano.IntegrationTests.PasswordRaceTests` → all pass (two sign ups, two resets, verify and reset in either order, a sign in or a change racing a replaced password) → AC-15
- [x] `--filter-class Orvano.IntegrationTests.PasswordLeakTests` → passes: no password, hash, SHA-1 or prefix, token, token hash or link in logs at `Debug`, bodies, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` or `core.idempotency_keys`, and no recorded trace span names the range path → AC-16
- [x] Every one of the seven operations with `Orvano-Dry-Run: true` → its normal status, nothing written (a reset keeps its token); `RoleCoverageTests`, `ScopeCoverageTests` and `ContractCaseTests` pass → AC-17
- [x] Delete the project → its rows leave `auth.email_tokens` and `auth.user_sign_in_failures`; run `auth.user_sessions.trim` → failure counts whose window ended over a day ago and hold no lock are gone, no event; `ProjectWallTests` pass → AC-18
- [x] Start with `Auth:BreachedPasswords:RangeUrl=https://x/range` (no slash), `Timeout=00:00:11`, `UserEmails:VerificationLifetime=7.00:00:00` or `PasswordResetLifetime=00:04:00` → startup stops naming the setting; `deploy/compose.yaml` passes `ORVANO_BREACHED_PASSWORD_CHECK` and `ORVANO_BREACHED_PASSWORD_RANGE_URL`; `PasswordSettingsTests` sees every metric → AC-19
- [x] `contract export --check` and `generate --check` → both current; `ReaderTests` counts 68 operations; the reader accepts a `202` with no content → AC-20
- [x] `pnpm --filter @orvano/website lint && pnpm --filter @orvano/website typecheck && pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` → `/docs/start/password-sign-in/` builds, sits in the sidebar after Sessions and tokens, and `password-sign-in.ts` compiles → AC-20
- [x] `deploy/smoke-test.sh` → the spec 0018 step signs up, signs in, asks for a reset, reads the link from Mailpit, resets, and signs in with the new password (the old one gets `401`), all through Caddy; passed in CI on pull request 39 → AC-20
- [x] Specs 0010, 0012, 0015 and 0016 and the design spec's Passwords line each carry the spec 0018 change → AC-20

## Value sourcing

- [x] A link's `expires_at` is the token row's `created_at` plus `Auth:UserEmails:VerificationLifetime` or `PasswordResetLifetime` → `AuthOptions`
- [x] A link's origin is one of the project's `web` platforms → `IProjectDirectory.IsRegisteredWebOrigin` (the in memory `WebOriginSnapshot`)
- [x] The failure lock's `Retry-After` is `locked_until - now`, rounded up → `auth.user_sign_in_failures`
- [x] `email_verified` is `email_verified_at IS NOT NULL`, and `has_password` is `password_hash IS NOT NULL` → the `auth.users` row
- [x] `sessions_ended` on `user.password_changed` is the count of sessions the change ended → the delete it ran in the same transaction
