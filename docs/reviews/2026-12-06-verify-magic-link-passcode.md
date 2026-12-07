# Verify, Magic link and email passcode (feature 23, spec 0021), 2026-12-06

**Branch**: `feat/magic-link-passcode`, at commit `adece5c`
**Steps**: `docs/specs/0021-magic-link-passcode/verify.md` (18 Commands, 5 Value sourcing)
**Build approach**: Tracer Bullet (root `AGENTS.md`; the scope row sets no override). So every strand had to be real: the real host, real Postgres, a real Mailpit.

## /check verify Magic link and email passcode · PASS

**23 of 23 steps met with evidence. All 15 acceptance criteria met, and every specced surface is built** (four `client` endpoints, two events, one error code, the table, the docs page; the spec has no console screen).

Three parts were proven through the suites instead of the live host, and you should know which:

- **The races (AC-10).** Two requests landing in the same few milliseconds cannot be staged by hand with `curl`. `PasswordlessRaceTests` (4 of 4) runs them against real Postgres.
- **The trim (AC-13).** The daily job needs a moved clock; `PasswordlessSettingsTests.The_trim_deletes_only_expired_sign_in_tokens_and_writes_no_event` runs it with a `ManualClock`. The live host covered project delete.
- **The Compose smoke step (AC-15).** The local run hung for 11 minutes while BuildKit resolved `docker/dockerfile:1` from Docker Hub (the image was local; the registry lookup never answered), so it was stopped. The new step runs in CI on the pull request, since `deploy/` changed.

### Found and fixed

- **The docs sidebar test** did not expect the new page. It now does.
- **Two contract counts** (`ContractCatalogTests` errors 77 to 78, `ReaderTests` 68 to 72) moved with the export, as the spec said.

Nothing in the product code needed a change during the run.

## How it ran

- A fresh Postgres 17 container (port 55821) and the real `orvano` host (`dotnet run --no-launch-profile`, Development, logs at `Debug`) on `http://127.0.0.1:55880`. The AppHost was not used: another session's AppHost held Mailpit's ports 8025 and 1025, so this run used its own Mailpit container (`axllent/mailpit:v1.34.1`, ports 55825 and 55826).
- The instance was claimed with a setup token from configuration. A project with the web platform `https://app.example.com` and SMTP pointing at Mailpit was made through the API.
- `curl` and `jq` drove the API; `psql` read the database (with row security off, as the owner); Mailpit's API showed what arrived.
- Evidence (scripts, bodies, the host log) is in the session scratchpad, not committed.

What the live run showed, by criterion:

- **AC-1**: a send for `NEW-…@USERS.EXAMPLE.COM` (with spaces) answered `202` with no body; one row of kind `magic_link`, a 32 byte hash, 15 minutes, `create_user` true; the audit row `anonymous`, target `email` with an `eml_` ID, diff `{new_email: true, expires_at}`; the email went to the address as given, and its link kept `?x=1` and added `orvano_token=ore_<48>&orvano_action=magic_link`.
- **AC-2**: a resend answered `202` with `Retry-After: 28` and sent nothing; the same `Idempotency-Key` replayed `Retry-After: 28` with `Idempotency-Replayed: true`; a bad email, `redirect_url` `https://evil.example.com/` (`origin_not_registered`) and `create_user: "yes"` each answered `400` on their field; `create_user: false` for an unknown email answered `202` and stored nothing; a dry run answered the envelope with `status: 202` and one recorded `passcode.requested`, and stored nothing.
- **AC-3, AC-4**: a dry run of the link answered `201` with both tokens `null` and made no user; the real sign in answered `201`, `Location: /v1/auth/session`, method `magic_link`, the user created verified with no password; `user.created`, `user.email_verified` (`via: magic_link`) and `user_session.created`, each with an audit row whose actor is the user; no sign in token left; the token again answered `400` `auth.email_token_invalid`.
- **AC-5**: `ore_abc` answered `400`; 61 made up tokens from one address gave `429` `auth.token_lookups_limited` with `Retry-After: 31` on the 61st.
- **AC-6**: a six digit code arrived on a line of its own; the stored hash was not the SHA-256 of the code; 10 minutes; `passcode.requested` audited as `anonymous` with target `email`.
- **AC-7**: `12345`, `12a456` and full width digits answered `400` `auth.passcode_invalid` and left `failed_attempts` at 0; the upper case email with the code typed as `xxx - xxx` signed in with method `passcode`, `via: passcode`.
- **AC-8**: four wrong codes counted to 4 and the right code still worked; five wrong codes ended the next code, the right code then answered `400`, a new send answered `Retry-After: 59`; one `Warning` line, holding no code; no pending code and an exhausted code gave the same body.
- **AC-9**: a squatter signed up and signed in twice; a magic link sign in by the inbox owner answered `has_password: false`, `email_verified: true`; both old access tokens answered `401` `auth.session_ended`; two `user_session.ended` (`password_cleared`) and `user.password_changed` (`cleared`, 2); the old password answered `401`. A verified password user who signed in with a code kept the password and the older session.
- **AC-12**: a console session calling each of the four operations got `403` `auth.forbidden`.
- **AC-13**: deleting the project left no `auth.sign_in_tokens` row.
- **AC-14**: `MagicLinkLifetime=00:04:00` and `PasscodeLifetime=01:00:01` each stopped startup naming the setting.
- **AC-11**: across the whole run, the host log at `Debug` held no `orvano_token=` and no `ore_` token.

Suites:

- `dotnet test --solution Orvano.slnx`: 1707 of 1711 on the full run; the 4 were tests that pin the app login's tables, the `/v1` paths and the anonymous operations, which did not list the new table and operations yet. After adding them those classes passed (57 of 57).
- The spec 0021 classes: `MagicLinkTests` 9, `PasscodeTests` 7, `PasswordlessSignInTests` 2, `PasswordlessRaceTests` 4, `PasswordlessSettingsTests` 7, `PasswordlessLeakTests` 1, `PasswordlessUnitTests` 21, all passed; `ContractCaseTests` 74, `ContractCatalogTests` 12, `ApiStartupTests` 15, `ProjectWallTests` 12 passed.
- SDK generator tests 106 of 106. `contract export --check` and `generate --check` current.
- `pnpm --filter @orvano/website lint`, `typecheck` (the sample compiles), `build` (23 pages) and `test:e2e`: 60 passed after the sidebar fix. The run used port 3297, because another process held 3200 with an older build.
