# Verify, API keys (feature 15, spec 0013), 2026-12-02

**Branch**: `feat/api-keys` at `08bc642` (7 commits from `main`), working tree clean apart from `.claude/launch.json`
**Steps**: `docs/specs/0013-api-keys/verify.md` (11 UI, 27 Commands, 25 Value sourcing)
**Build approach**: Tracer Bullet (root `AGENTS.md`; the scope row sets no override), so every layer had to be real: API, Postgres, the key stage, the console, the docs site and Compose.

## /check verify api keys · PASS (after one fix)

**All 63 steps met with evidence, all 22 acceptance criteria met, every specced surface built.**

The first run ended FAIL on AC-21 (below). On the engineer's go, two changes were made. They are not committed:
- `server/src/Orvano.ServiceDefaults/Extensions.cs` now adds `.AddMeter("Orvano.Projects")`.
- `ApiKeyMetricsTests.A_key_refused_by_the_lookup_limiter_is_counted_as_limited` uses a manual clock, sends 60 unknown keys from one address and a 61st, and asserts `orvano.api_keys.rejected reason=limited`.

After the fix:
- `ApiKeyMetricsTests` and `ApiKeyIdentifyTests` passed, 10 of 10 (`w/fix-tests.log`), and `dotnet format --verify-no-changes` on both files is clean.
- I ran the fixed host against a fresh database with the same local OTLP receiver. The export now carries the `Orvano.Projects` meter, and the counts match the calls exactly (`w/c25-fixed.out`): `orvano.api_keys.created` `rolled=false` 2 and `rolled=true` 1, `orvano.api_keys.revoked` 1, and `orvano.api_keys.rejected` with `invalid` 61, `expired` 1, `revoked` 1 and `limited` 1. The 61 `invalid` are `ork_bad` plus 60 unknown keys; the 61st unknown key was the `limited` one.
- The same line also exports spec 0012's `orvano.projects.*` and `orvano.cors.refused`. The export showed `orvano.projects.created`.

Next: feature 15 is `Beta`, so `Test it` remains. Run `/test api keys` next, or mark the feature `done` if you choose to skip it. Commit the fix with the feature.

The first run's failure, kept for the record:
- **AC-21, specced but not applied** (Commands step 25). The three key counters, `orvano.api_keys.created`, `orvano.api_keys.revoked` and `orvano.api_keys.rejected`, are created on the `Orvano.Projects` meter (`ProjectsMetrics.cs:8`), but that meter is never added to the OpenTelemetry metrics pipeline. `server/src/Orvano.ServiceDefaults/Extensions.cs:61` adds `Orvano.Api`, `Orvano.Pipeline`, `Orvano.Secrets` and `Orvano.Auth` only. So the counters are recorded inside the process and never leave it, and the *Handed to later specs* row "Operations: alerts on `orvano.api_keys.rejected`" cannot work.
  - Evidence (`w/c25.out`): the host ran with `OTEL_EXPORTER_OTLP_ENDPOINT` pointed at a local OTLP receiver, exporting every 3 seconds. It then did a create, a roll, a revoke and all four refusals (`expired`, `invalid`, `revoked`, and 2 `lookups_limited` after 60 unknown keys). 23 exports arrived: they carry `Orvano.Api` (for example `orvano.api.problems` with `api_key.lookups_limited`), `Orvano.Pipeline` and `Orvano.Secrets`, and no `Orvano.Projects` data at all. As a control, one failed sign in showed up as `orvano.auth.sign_ins` in the next export.
  - `orvano.auth.scope_denied` is on the registered `Orvano.Auth` meter, so it is fine.
  - `ApiKeyMetricsTests` passes, because a `MeterListener` hears every meter whether it is exported or not. It also never asserts `rejected reason=limited`, the fourth reason the step asks for. The code does count it (`ApiKeyIdentifyStage.cs:61` passes `"limited"`), but no test or export shows it.
  - Fix: add `.AddMeter("Orvano.Projects")` in `Extensions.cs`, and add the limited case to `ApiKeyMetricsTests`. The same gap hides spec 0012's `orvano.projects.*` and `orvano.cors.refused`. Its verify passed AC-19 on a `MeterListener` alone, so this is older than feature 15.

## How it ran

- A fresh Postgres 17 container and the real `orvano` host (`dotnet run --no-build --no-launch-profile`, Production, logs at `Debug`, the console export served from `console/out`, `Projects:ApiKeys:LastUsedInterval` 1 minute, `DefaultRollGrace` 1 hour). The host was restarted for `MaxApiKeysPerProject` 2, then 1, then with the OTLP export.
- The instance was claimed with the logged setup token. A developer and a viewer joined through the real invite and accept flow. Projects `alpha`, `beta`, `gamma`, `paging`, `limits` and `limit-one` were made through the API.
- API calls with curl, as each role with real cookies and CSRF headers, and as keys with `Authorization: Bearer`. The client address was set with `X-Forwarded-For` (loopback is a trusted proxy). Database state was read with `psql` after each call.
- The console was driven in the built in browser against the same host, signed in as developer, viewer and admin.
- Suites:
  - `dotnet test --solution Orvano.slnx`: 1082 of 1086. The 4 failures are `ReferenceRuleTests`. They read `.claude/worktrees/sync-projects-platforms-e12fa4/cli/Orvano.Cli`, a stale worktree with no `obj/project.assets.json`. They are not caused by this change.
  - A focused run of the 13 key, role, contract, wall, resolution and delete classes: 99 of 99 passed. `FindApiKeyAllowListTests`: 6 of 6.
  - `pnpm --filter @orvano/console build`, then `test:e2e`: 178 passed, including 26 API key tests with axe in light and dark.
  - `pnpm --filter @orvano/website lint`, `typecheck` (which runs `samples:check`) and `build`: all passed. `test:e2e`: 60 passed.
  - `contract export --check` → "The contract is current."
  - `deploy/smoke-test.sh` → "Smoke test passed." It includes "POST /v1/api_keys -> 201, GET /v1/api_key with the key -> 200, DELETE the key, then 401 api_key.revoked".
- Evidence files (scratch, not committed) are in the session scratchpad under `w/`, with screenshots in `w/shots/`.
- One harness note: the first two limiter runs (`c13.out`, `c13b.out`) never sent `X-Forwarded-For`, because of a bug in my curl helper. They are void. `c13c.out` is the valid run.

## Spec conformance

| AC | Verdict | Evidence |
|---|---|---|
| AC-1 | met ✅ | Developer `POST /v1/api_keys` with `" Backend "` and `["storage.write","auth.read","storage.write"]` → `201`, `Location: /v1/api_keys/key_01m8x4pjqmfyhrdtak3e7ppvfn`, secret matches the pattern. The row holds hash `0809…b654`, which equals `shasum -a 256` of the answered secret, and hint `byqp`. One `api_key.created` event and one audit row (actor "Verify developer"), all at `05:05:42.643047`. Schema: `bytea` hash with 32 byte check, unique index, hint check, wall policy, `rolled_to_id` FK (`c1.out`) |
| AC-2 | met ✅ | The same `Idempotency-Key` twice → `201`, then `409 idempotency.response_unavailable`, 1 row. A dry run create → `secret: null`, no row. A dry run roll → `secret: null`, no new row, old key unchanged. Leak scan over 68,157 log lines (52,030 at `Debug`) and every row of `core.outbox_events`, `core.events`, `core.audit_events` and `core.idempotency_keys`: no `ork_` string, and no hash of any of the 77 stored keys (hex, base64, base64url). The 5 idempotency rows for creates and rolls (console and curl) are `body_withheld` (`c2.out`, `c2b.out`, `c3-idem.out`). `ApiKeyLeakTests` passed |
| AC-3 | met ✅ | `400` on `name` (`too_short`, `too_long` at 64), on `scopes` (`too_short` for `[]`; `invalid` with "Not a scope: nope.read, db.all"), on `expires_at` (past; more than 10 years); `expires_at: null` → `201`. Repeats were stored once in list order. Limit 2 with 1 key: two creates at once → one `201`, one `409 api_key.limit_reached`; after revoking, a create → `201` (`c4.out`, `c5.out`) |
| AC-4 | met ✅ | The list is newest first. `status=all` adds revoked and expired. `status=dead` → `400` on `status`. A key of alpha asked for under beta → `404 api_key.not_found`. The expired `Grace60` key shows `expired` in list and get, then `revoked` after a revoke (`c6.out`, `vs-status.out`) |
| AC-5 | met ✅ | Rename → `200` and one `api_key.renamed` with `previous_name: "Idem"`, audit before and after. The same name (trimmed) and an empty body write nothing. `null` → `400 invalid_type`. `scopes` or `expires_at` → `400 request.unknown_field`. A revoked key → `409 api_key.not_live` with and without `name` (`c7.out`) |
| AC-6 | met ✅ | Revoke → `204`. The next call with its secret → `401 api_key.revoked`. A second revoke → `204`, still 1 event. The row stays under `status=all` (`c7.out`) |
| AC-7 | met ✅ | A 30 day key backdated 1 day, then renamed and rolled with 3600 → `201`. The new key keeps the renamed name and the scopes, with a 30 day life from now. The old key expires at now plus 1 hour and names the new key in `rolled_to_id`. Both events share one time. Grace 0 → the old secret answers `api_key.expired`. A 10 minute key with 24h grace keeps 10 minutes. No expiry rolls to none. Rolling again → `already_rolled` (also when expired). A revoked key → `not_live`. Two rolls at once → one `201`, one `409 already_rolled`. With limit 2: at the limit → `201`, over it → `limit_reached`. Grace 60 live: works at t0, `api_key.expired` at t+70s (`c9.out`, `c10.out`, `c10b.out`, `c5.out`, `c19.out`) |
| AC-8 | met ✅ | `GET /v1/api_key` with a live key → its body, `RateLimit-Limit: 3000` (Server tier). Two keys count apart (2999, 2998, 2997, then 2999 for the other). The event naming the key as actor is shown by `ApiKeyIdentifyTests.A_live_key_runs_as_itself…` (`api_key:<id>` on `probe.noted`); there is no live `server` endpoint that writes yet (`c11.out`, `vs-status.out`) |
| AC-9 | met ✅ | `ork_short` → `401 api_key.invalid` with `RateLimit-Limit: 120` (anonymous tier). An unknown secret → `invalid`, a revoked key → `revoked`, an expired key → `expired` with "expired at 2026-12-03T05:06:59Z". Each carries `WWW-Authenticate: Bearer error="invalid_token"`. `GET /v1/setup` and `/v1/contract/errors` with a bad key → `200` (`c11.out`, `c7.out`, `c10.out`) |
| AC-10 | met ✅ | 5 revoked and 5 good keys, then 60 unknown from `2001:db8:1::1` and `::2` → all `invalid`. The 61st (a good key from `::abcd`) → `429 api_key.lookups_limited`, `Retry-After: 56` at second 04, `RateLimit-Limit: 120`. A wrong format while limited → `invalid`. `2001:db8:2::1` and `198.51.100.9` are not limited. The next minute is clean. `EXECUTE` revoked from `orvano_app` → `503 service.unavailable`, `Retry-After: 5`, and a warning log (`c13c.out`, `c14.out`) |
| AC-11 | met ✅ | A key on `GET /v1/projects`, `GET /v1/api_keys`, `GET /v1/account/session` and `POST /v1/api_keys` → `403 auth.forbidden` "An API key may call only client and server endpoints…". A session on `GET /v1/api_key` → `403`. The `/v1` route with no surface tag is covered by `ApiKeyAccessTests` (there is no such live route) (`c11.out`) |
| AC-12 | met ✅ | A key with no header → runs in alpha. With alpha → `200`. With beta → `403 project.mismatch`. `prj_nope` → `400 id.invalid`. A key ID as the header → `id.wrong_type` (`c11.out`) |
| AC-13 | met ✅ (test probe) | No live endpoint carries `.RequiresScope` yet, and the contract shows `x-orvano-scope: none` on `GET /v1/api_key`. `ScopeCoverageTests` (5: the real host, the sixteen in order, the planted violations, an unknown scope stops the mapping, the committed contract) and `ApiKeyAccessTests` (exact scope, write without read refused, a key actor with no scope list refused) all passed |
| AC-14 | met ✅ | A key → its body without `secret`. No credential → `401 auth.required`. A session → `403 auth.forbidden` (`c11.out`) |
| AC-15 | met ✅ | With a 1 minute interval: the t0 call wrote `last_used_at`. The t+30s call left it unchanged. The t+70s call on a refused management endpoint wrote it again. `updated_at` never changed and no event was written (the one new event was another key's create). The revoked key's value never changed. A held row and a failing touch are covered by `ApiKeyIdentifyTests` and `ApiKeyMetricsTests` (passed) (`c19.out`) |
| AC-16 | met ✅ | Viewer rename and revoke → `403 auth.role_required`. Dry runs of rename and revoke change nothing. The same `Idempotency-Key` twice on rename, revoke and roll → one change each (roll: `201`, then `409 response_unavailable`). `RoleCoverageTests` (3) and `RoleMatrixTests` passed (`c7.out`, `c2b.out`) |
| AC-17 | met ✅ | Beta with a rolled pair (2 keys) deleted by the admin → `204`, 0 key rows, audit `before: {"name":"beta","api_keys":2,"platforms":0}`. The old secret → `401 api_key.invalid` (`c21.out`) |
| AC-18 | met ✅ | As `orvano_app` with alpha set: `SELECT` sees 0 of beta's keys, `UPDATE 0`, `DELETE 0`. `has_function_privilege('public', …)` → `f`, the app login → `t`. The function is `SECURITY DEFINER`, `STABLE`, `search_path=pg_catalog`. `FindApiKeyAllowListTests` 6 of 6 (`c22.out`) |
| AC-19 | met ✅ | Live: the admin sees General, Platforms, API keys, Members and Delete project. The empty state text is exact. The dialog has 16 scopes in 8 groups, Select all, Clear, 90 days first and No expiry as its own choice. With no scope: "Choose at least one scope." and no POST. Select all with 90 days sent `expires_at` now plus 90 days. A custom 2027-01-15 in Los Angeles time sent `2027-01-16T07:59:59.999Z`. The secret view is read only and survives Escape and an outside click; only Done closes it; the secret is in neither storage. The reopened dialog is empty. The table shows `ork_…f0hs`, two scopes and "+14" (opens the full list), "Never", and the 5 minutes line. Roll: 24 hours first, `grace_period_seconds: 86400`, then "Replaced, works until Dec 3, 2026" with no roll button. Rename by Enter. Revoke through "Revoke Renamed in UI?". The switch by Space shows "Revoked" with no actions. The viewer sees the table and switch, no controls. Axe in light and dark: `test:e2e` (`w/shots/`) |
| AC-20 | met ✅ | "The contract is current." `bearer` scheme; `x-orvano-scope: none` and `ProjectOptional` on `GET /v1/api_key`; 16 value enum on the create request only (`ApiKeyBody.scopes` is a plain string array); the four key refusal codes on every operation that needs a caller; four events and the new codes in `events.yaml` and `errors.yaml`. 7 `ContractCaseTests` cases passed (`c23.out`) |
| AC-21 | met ✅ (after the fix) | The first run failed: no `Orvano.Projects` meter in any OTLP export (`c25.out`). After the fix, all three key counters are exported with every tag and exact counts, and the new test asserts `reason=limited` (`c25-fixed.out`, `fix-tests.log`). `orvano.auth.scope_denied` is covered by `ApiKeyMetricsTests` |
| AC-22 | met ✅ | `/docs/start/api-keys/` built, with `<Sample file="typescript/check-api-key.ts" />`. `samples:check` passed. The smoke key step passed. Amendments are in the design spec and specs 0005, 0006, 0007, 0010, 0011 and 0012. The root `AGENTS.md` lines are left to `/sync`, as the spec says |

Value sourcing: 25 of 25 met. Two of them were proven by a test, not live:
- The exact expiry boundary: `ApiKeyRollTests` advances a manual clock exactly to the old key's `expires_at` and gets `api_key.expired`.
- An event that names the key as actor: `ApiKeyIdentifyTests`.

The rest are live and are in the files above, plus:
- `page.out`: 53 keys → pages of 50 and 3, newest first, no repeats. A live cursor used with `status=all` → `400`.
- `vs-limit1.out`: the limit of 1 is named in the `detail` and `hint`.
- `c13c.out`: `Retry-After: 56` at second 04.
- The console scope list equals the contract enum (`test:e2e`).

Specced surfaces: all present. `projects.api_keys` with its checks, index and wall; `projects.find_api_key`; the six `/v1/api_keys` routes and `GET /v1/api_key`; the API keys section; the docs page and sample; the smoke step.

## Ticks

- Scope: ticked `Verify it` of feature 15 in `docs/scope/platform.md`. `Test it` remains (Beta).
- `verify.md`: all 63 steps ticked. Commands step 25 was ticked after the fix.
- Spec status: unchanged (`In Progress`), because the feature is not `done` yet.

## For /check review

- Spec text: the list cursor code is `pagination.cursor_invalid` (spec 0006 and the contract), but spec 0013's API surface table and `verify.md` say `page.invalid_cursor`, and so does spec 0012. The behavior is right; the specs need a word fix (`/architect`).
- A roll with no body answers `400 request.invalid` "A JSON body is required." `{}` works, and the console sends a body. A client that sends a bare `POST …/roll` will trip on this, although the spec calls every field optional.
- `api_key.limit_reached` reads "already holds 1 live API keys" and "at most 1 live keys" when the limit is 1.
- At a 1110 pixel wide pane, the keys table scrolls sideways once "+14" is open, which hides the actions column.
- A dry run create answers a `secret_hint` for a secret that was never stored. This is harmless, but the hint means nothing.
- `ReferenceRuleTests` scan `.claude/worktrees/`, so any stale agent worktree turns the suite red. The scan should skip that folder.
