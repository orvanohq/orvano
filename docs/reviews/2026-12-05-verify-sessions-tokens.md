# Verify, sessions and tokens (feature 18, spec 0016), 2026-12-05

**Branch**: `feat/sessions-tokens`, from commit `f7829be`, plus the fix below
**Steps**: `docs/specs/0016-sessions-tokens/verify.md` (7 UI, 26 Commands, 6 Value sourcing)
**Build approach**: Tracer Bullet (root `AGENTS.md`; the scope row sets no override). So every strand had to be real: a server key, a real session, real ES256 tokens, real Postgres, the real console.

## /check verify sessions and tokens · PASS

**39 of 39 steps met with evidence. All 24 acceptance criteria met, and every specced surface is built.** One failure was found and fixed during the run (below). The Compose smoke step could not run on this machine, because Docker Hub did not answer (`docker pull docker/dockerfile:1` hung). CI ran it on [orvanohq/orvano#37](https://github.com/orvanohq/orvano/pull/37) (run 47623757468): "Compose smoke test" passed, which closed the step.

Next: feature 18 is `Beta`, so `/test` comes after this.

### Found and fixed

- **AC-6: a refresh whose database lookup failed answered `500` `internal.error`.** The spec says a lookup the database cannot answer gets `503` `service.unavailable` with `Retry-After: 5`. The access token stage did this already; `SessionRefresher` had no such catch. Seen live: with `EXECUTE` on `auth.find_user_session` revoked from the app login, `POST /v1/auth/sessions/refresh` answered `500`. Fixed in `SessionRefresher.RefreshAsync`: a database failure logs a warning and answers `503` with `Retry-After: 5`. New test: `UserTokenIdentifyTests.The_database_failing_during_a_refresh_token_lookup_answers_service_unavailable`. Rechecked live after the fix: `503 service.unavailable`, `Retry-After 5`, one warning in the log; with the grant back, `200`.

### One step reworded

The `verify.md` outage step said to revoke `EXECUTE` on `auth.find_user_session` and call with an access token. That function serves refresh tokens only; an access token reads its key and session under the project wall (`UserSessionLookup.ReadForTokenAsync`). The step now covers both paths: revoke `SELECT` on `auth.user_sessions` for an access token, and `EXECUTE` on the function for a refresh. Both answer `503`.

## How it ran

- A fresh Postgres 17 container (`orvano-verify-sessions-pg`, port 55432) and the real `orvano` host (`dotnet run --no-build --no-launch-profile`, Development, logs at `Debug`) on `http://localhost:5199`, serving the console build from `console/out`.
- A small OTLP receiver on port 4318 (`http/protobuf`, a 3 second export interval) kept every metrics export.
- The instance was claimed with the logged setup token. Two projects were made, with keys holding `auth.read`, `auth.write` and `database.read`.
- Two scripts drove the API with `curl` and `jq` and read the database with `psql`. A Node helper decoded tokens, checked their signature against the JWKS with WebCrypto (ECDSA P-256), forged bad tokens, and turned prefixed IDs into UUIDs.
- A second run set `Auth:UserSessions:AccessTokenLifetime` to one minute, for the expired token check.
- The console was driven in the built in browser, signed in as the admin. A viewer was invited and accepted through the API.
- The docs sample `server-sign-in.ts` ran against the live host (a copy with another email, since the first run already made that user).
- Evidence (ledgers, bodies, logs, metric exports) is in the session scratchpad, not committed.

Suites:
- `dotnet test --solution Orvano.slnx`: 1359 of 1359 passed before the fix. After it, `UserTokenIdentifyTests`: 3 of 3.
- `pnpm --filter @orvano/console exec playwright test signing-keys api-keys`: 47 passed, including axe in light and dark on the section and both dialogs, and the viewer view.
- `pnpm --filter @orvano/website lint`, `typecheck`, `build` and `test:e2e` (60 passed).
- `contract export --check`: "The contract is current." `generate --check`: "The SDKs are current."

## Highlights of the evidence

- AC-3: the header was `{"alg":"ES256","kid":"sgk_…","typ":"JWT"}`, the claims exactly `aud, exp, iat, iss, sid, sub`, with `exp - iat = 900`. WebCrypto reported "signature valid" against the JWKS key.
- AC-6: 60 lookups with an unknown `kid` all answered `401`; the 61st answered `429` `auth.token_lookups_limited` with `Retry-After 59`. A good token seen before still answered `200` during the lockout. The next minute was clean.
- AC-9: ten parallel refreshes with one token all answered `200`, with one new refresh token between them. The old token 11 seconds later answered `401` `auth.refresh_token_reused` and deleted the session.
- AC-12: the 51st start left 50 sessions and ended the one refreshed longest ago (`evicted`). Ten parallel starts at the cap still left 50.
- AC-13: two parallel starts on a project with no current key both answered `201`, with one current key and one `signing_key.created`.
- AC-15: a rotation set the old key's `retires_at` to exactly 1200 seconds after the new key. With `revoke_previous` at the five key limit, one key was left, an old token answered `401` `auth.token_invalid`, and its session's refresh answered `200` with the new `kid`.
- AC-17: the `Debug` log (over 100,000 lines) held no refresh token, no access token, no `Authorization` value and no private `d`. No event, audit, outbox or idempotency row held one either.
- AC-18: as `postgres_app` with project A set, project B's users and sessions read `0`, and an update and a delete touched `0` rows. Deleting project B removed its users, sessions and keys.
- AC-21: in the console, the sections read General, Platforms, API keys, Signing keys, Members, Delete project. A keyboard rotation turned the old key into "Retiring until Dec 5, 2026, 11:41 PM" and gave focus back to "Rotate key". Ticking "Revoke the previous key now" showed the warning and the "Rotate and revoke" button. Revoking the retiring key removed its row. The current key never offers a revoke. A viewer reads `GET /v1/signing_keys` (`200`) and gets `403` `auth.role_required` on a rotation.
- AC-23: the receiver got all five spec 0016 counters, with the tags `method`, `grace`, every end `reason`, every rejection `reason` (`malformed`, `expired`, `invalid`, `session_ended`, `limited`, `refresh_invalid`, `refresh_reused`) and `revoke_previous`.

## For /check review

- A sample run twice with the same email answers `409` `user.email_taken` the second time. That is expected for a sample, but a reader who runs it twice may be surprised.
- The console's signing keys table is wider than a narrow viewport, so the revoke button sits behind a horizontal scroll (`TableScroll`). It works and is reachable by keyboard.

Left behind: the container `orvano-verify-sessions-pg` is stopped at the end of this run (remove it with `docker rm orvano-verify-sessions-pg` when convenient). The earlier leftover `orvano-verify-sdkgen-pg` was removed.
