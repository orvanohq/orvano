# Verify: Magic link and email passcode · spec 0021 · updated 2026-12-06

_Steps derived from spec 0021 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones. No console screen ships with this spec (the Users and Sign in methods pages are feature 28), so every step runs against the API._

Set up once: run the stack (`dotnet run --project server/src/Orvano.AppHost`, or the Compose stack), claim the instance, create a project, register a `web` platform `https://app.example.com` on it, save SMTP settings pointing at Mailpit, and send every call below with `Orvano-Project: <project>` and no credential unless a step says otherwise.

## Commands

- [x] `POST /v1/auth/magic_link` with `{"email":" New@Example.com ","redirect_url":"https://app.example.com/sign-in"}` for an email no user has → `202`, no body; one `auth.sign_in_tokens` row of kind `magic_link` holding a 32 byte hash and `expires_at` 15 minutes on; `magic_link.requested` (`user_id` null) and its audit row (actor `anonymous`, target `email` with an `eml_` ID, no address); Mailpit holds an email whose link keeps the path and adds `orvano_token=ore_…` and `orvano_action=magic_link` → AC-1
- [x] Send again within 60 seconds → `202` with `Retry-After` and no new email; the same request with the same `Idempotency-Key` → the stored `202` with `Retry-After` and `Idempotency-Replayed: true`; a bad email → `400` on `email`; `redirect_url` `https://evil.example.com/` → `400` on `redirect_url`; `create_user: "yes"` → `400` on `create_user`; with no SMTP → `409` `auth.email_not_configured`; `create_user: false` for an unknown email → `202`, nothing written, no email; `Orvano-Dry-Run: true` → `202`, nothing written → AC-2
- [x] `POST /v1/auth/magic_link/sign_in` with the link's token → `201`, `Location: /v1/auth/session`, both tokens, session `sign_in_method: magic_link`, the user created with `email_verified: true` and `has_password: false`; `user.created`, `user.email_verified` (`via: magic_link`) and `user_session.created`, each with an audit row naming the user; no sign in token left for that email; the token again → `400` `auth.email_token_invalid` → AC-3, AC-4
- [x] A token sent with `create_user: false` for an email that has no user by the time it is used → `400`, no user → AC-4
- [x] `ore_` plus 47 characters → `400` with no count; 61 made up well formed tokens from one address → the 61st answers `429` `auth.token_lookups_limited` with `Retry-After`; a dry run of a good token → `201` with both tokens `null`, and the token still works → AC-5
- [x] `POST /v1/auth/passcode` with `{"email":"..."}` → `202`; Mailpit holds a six digit code on a line of its own; the stored hash is not the SHA-256 of the code; `passcode.requested` with its audit row → AC-6
- [x] `POST /v1/auth/passcode/sign_in` with the email in upper case and the code typed as `123 - 456` → `201`, method `passcode`, `via: passcode`; `12345`, `12a456` or a full width digit → `400` `auth.passcode_invalid` with no count → AC-7
- [x] Four wrong codes then the right one → `201`; five wrong codes → the right code answers `400`, and a new send within the minute answers `202` with `Retry-After`; one `Warning` names the project and the IP and no code; no pending code, an expired code (after 10 minutes) and a code of another project → the same `400` body → AC-8
- [x] Sign up with a password and no verification, sign in twice with it, then sign in with a magic link → `201`; `has_password: false`, `email_verified: true`; both older sessions answer `401` `auth.session_ended`; `user_session.ended` (`password_cleared`) twice and `user.password_changed` (`reason: cleared`, `sessions_ended: 2`); the old password → `401`. A verified password user who signs in with a code keeps the password and sessions → AC-9
- [x] `dotnet test --project server/tests/Orvano.IntegrationTests -- --filter-class Orvano.IntegrationTests.PasswordlessRaceTests` → all pass (one link or code used twice at once, a sign in for a new email beside a password sign up, a link and a code for one new email at once, a clear racing a password sign in) → AC-10
- [x] `--filter-class Orvano.IntegrationTests.PasswordlessLeakTests` → passes: no link, token, code, token hash or password in logs at `Debug`, bodies, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` or `core.idempotency_keys`, and no audit row holds an end user email → AC-11
- [x] A console session calling each of the four operations → `403` `auth.forbidden`; `RoleCoverageTests`, `ScopeCoverageTests` and `ContractCaseTests` pass → AC-12
- [x] Delete the project → its `auth.sign_in_tokens` rows are gone; run `auth.user_sessions.trim` after a token expired → it is gone, with no event; `ProjectWallTests` pass → AC-13
- [x] Start with `Auth:Passwordless:MagicLinkLifetime=00:04:00` or `PasscodeLifetime=01:00:01` → startup stops naming the setting; `PasswordlessSettingsTests` sees every metric → AC-14
- [x] `contract export --check` and `generate --check` → both current; `ReaderTests` counts 72 operations → AC-15
- [x] `pnpm --filter @orvano/website lint && pnpm --filter @orvano/website typecheck && pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` → `/docs/start/passwordless-sign-in/` builds, sits in the sidebar after Email and password sign in, and `passwordless-sign-in.ts` compiles → AC-15
- [x] `deploy/smoke-test.sh` → the spec 0021 step sends a code, reads it from Mailpit and signs in, then sends a magic link, reads its token from Mailpit and signs in, all through Caddy → AC-15 (passed in CI on the pull request, run 47732975558)
- [x] Specs 0006, 0009, 0016 and 0018, root `AGENTS.md` and the design spec's Methods line each carry the spec 0021 change → AC-15

## Value sourcing

- [x] A token's `expires_at` is its `created_at` plus `Auth:Passwordless:MagicLinkLifetime` or `PasscodeLifetime` → `AuthOptions`
- [x] `Retry-After` on a send is the existing token's `created_at` plus 60 seconds minus now, whole seconds, at least 1 → the `auth.sign_in_tokens` row
- [x] The recipient is the user's stored email when a user has the address, else the address as given, trimmed → `auth.users`, the body
- [x] A new user's `email` is the address stored at the send, through `UserEmail` → the token row
- [x] `sessions_ended` on `user.password_changed` is the count of sessions the clear ended → the delete it ran in the same transaction
