# Verify, projects & platforms (feature 14, spec 0012), 2026-12-01

**Branch**: `feat/projects-platforms` at `82ecccb` (8 commits from `98bc04e`), working tree clean apart from `.claude/launch.json`
**Steps**: `docs/specs/0012-projects-platforms/verify.md` (16 UI, 23 Commands, 10 Value sourcing)
**Build approach**: Tracer Bullet (root `AGENTS.md`; the scope row sets no override), so every layer had to be real: API, Postgres, the event pipeline, the console and Compose.

## /check verify projects & platforms · PASS

**All 49 steps met with evidence, all 20 acceptance criteria met, every specced surface built.**

The first run ended BLOCKED on 2 Value sourcing steps that had no live path and no test. Both now have a test (added after the run, not committed), and both pass:
- **Value sourcing, platform endpoints** ("the test identify stage with no organization gets `404`"): `ProjectResolutionTests.A_caller_with_no_organization_finds_no_project_even_a_real_one` sends `GET /v1/platforms` from a test caller with a role but no organization, naming a real project with a platform, and gets `404 project.not_found`. There is still no live path: removing a member also deletes the account, so its session answers `401 auth.required` (`w/vs7.out`).
- **Value sourcing, signing key**, second half ("a row copied under another ID does not open"): `SigningKeyTests.A_private_key_copied_under_another_key_id_does_not_open` opens a real project's stored private key with a fresh `sgk_` ID as the context and gets `SecretProtectionException` with `AuthenticationFailed`. The first half passed live: the row ID `01a2356b-517f-7bb8-a041-b7c6beb467ed` encodes to exactly its `kid` `sgk_01m8tppmbzfewa0gdqrtzb8szd`.

After the two tests: `dotnet test --solution Orvano.slnx` → 1050 passed, 0 failed; `dotnet format --verify-no-changes` on both files is clean.

Nothing failed. No surface is missing and nothing is unapplied (every table, schema, role and page in the spec exists on a fresh database).

Next: Alpha is this project's default tier and feature 14 sets none, so `Verify it` was the last box. You can mark the feature `done` (and set spec 0012 to `Accepted`), or run `/check review` first.

## How it ran

- A fresh Postgres 17 container and the real `orvano` host (`dotnet run --no-build --no-launch-profile`, console export served from `console/out`, the pipeline on, `Projects:DeleteLockTimeout` 1 second; a second start with `Projects:MaxPlatformsPerProject` 2). The instance was claimed with the logged setup token; an admin, a developer and a viewer were made through the real invite and accept flow.
- API calls with curl as each role with real session cookies and CSRF headers; database state read with `psql` after each call.
- The console driven in the built in browser against the same host, signed in as each role.
- Suites: `dotnet test --solution Orvano.slnx` (1048 passed, 0 failed), a focused run of `CorsTests`, `RoleCoverageTests`, `RoleMatrixTests`, `ContractCaseTests` and `SigningKeyTests` with `--output Detailed` (49 passed), `pnpm --filter @orvano/console build` then `test:e2e` (152 passed), `pnpm --filter @orvano/website build` then `test:e2e` (60 passed), `samples:check` (passed), `contract export --check` ("The contract is current."), `deploy/smoke-test.sh` ("Smoke test passed.").
- Evidence files (scratch, not committed) sit in the session scratchpad under `w/` (`c1.out`, `c3.out`, `c5.out`, `c8.out`, `c10.out`, `c11.out`, `c13.out`, `c18.out`, `vs.out`, `vs7.out`) plus the host, suite and smoke logs.

## Spec conformance

| AC | Verdict | Evidence |
|---|---|---|
| AC-1 | met ✅ | `POST /v1/projects {"name":"Store"}` as developer → `201`, `Location: /v1/projects/prj_01m8tppmaqe7jvxx69cyfz29xh`; row, schema `prj_…`, roles `…_owner` and `…_api` (no login), one `project.created` and one audit row with actor "Verify developer". Blank → `too_short`, 64 chars → `too_long`, `\u0007` → `invalid_format`, `STORE` → `409 project.name_taken`, still 1 row. Console: `  recipes-dev ` stored as `recipes-dev`; `RECIPES-DEV` shows "A project already has this name" on the field |
| AC-2 | met ✅ | `GET /v1/projects?limit=2` as viewer → Wiki, Blog with a cursor; next page → Store with `next_cursor: null`; unknown ID → `404 project.not_found` |
| AC-3 | met ✅ | `PATCH {"name":"Shop"}` → `200`, new `updated_at`, one `project.renamed` with `previous_name: "Store"`, audit `before`/`after`; same name again → `200`, still 1 event and 1 audit row; `{"name":null}` → `400` code `required`; `blog` → `409 project.name_taken` |
| AC-4 | met ✅ | Admin delete → `204`; row, platforms, schema (with a table in it), both roles, the data key and the signing key all 0; one `project.deleted`, audit `before: {"name":"Blog","platforms":1}`; second delete → `404`; `Blog` created again → `201` |
| AC-5 | met ✅ | With `ACCESS SHARE` held on `"prj_…".notes`: delete → `409 project.busy` after 1.03 to 1.05 s, nothing changed; dry run delete under the same lock → `200` in 0.02 to 0.03 s, envelope lists `project.deleted`, everything still there |
| AC-6 | met ✅ | One `auth.signing_keys` row per project: `ES256`, JWK `kty EC`, `crv P-256`, `kid` = `sgk_` ID, no `d`; private key stored as a 229 byte envelope that starts with the data key ID; `signing_key.created` and audit rows with actor `system`; no event, audit row or log line holds a private key. Key row deleted by hand, host restarted → "Queued a signing key for 1 projects that had none" and the key came back. Twice delivery and the open with the protector: `SigningKeyTests` (passed) |
| AC-7 | met ✅ | After delete: `signing_key.deleted`, no key row, no orphan `core.data_keys` row. Live create then delete ran the pipeline in between (end state correct); the "job after the project is gone" order itself: `SigningKeyTests.A_key_job_that_runs_after_its_project_is_gone_makes_no_key_and_no_data_key` (passed) |
| AC-8 | met ✅ | `/v1/platforms`: no header → `400 project.required`; `nope` → `400 id.invalid` naming `Orvano-Project`; `mem_…` → `id.wrong_type`; unknown → `404 project.not_found`; no session → `401 auth.required` for all four; `GET /v1/projects` with a bad header → `200` |
| AC-9 | met ✅ | Create (`201`, `Location`), list oldest first, get, update, delete (`204`), each with its event and audit row; project A's platform under project B's header → `404 platform.not_found` for get, patch and delete; viewer create → `403 auth.role_required` |
| AC-10 | met ✅ | `HTTPS://App.Example.com:443/` stored as `https://app.example.com`; `https://APP.example.com` and `COM.EXAMPLE.SHOP` (android) → `409 platform.identifier_taken`; same origin on another project → `201`; wildcard, path, bad bundle id, unknown type → `400` with the rule in `detail`; `PATCH` with `type` → `400 request.unknown_field`; ios identifier checked by the ios rule; limit 2 → third `409 platform.limit_reached` (also shown in the console dialog) |
| AC-11 | met ✅ (test probe) | No `client` endpoint exists yet, as the step says. `CorsTests` (passed): exact origin, exposed headers, `Vary: Origin`, never `*` or credentials, `localhost` matches 5173, unknown origin runs without the header, `Vary` on a `401`. Live: a management request with a registered origin and `Orvano-Project` gets no CORS header |
| AC-12 | met ✅ (test probe) | `CorsTests` (passed): preflight for any project's origin, the real request judged by its own project, a platform change and a project delete seen at once. Live: `OPTIONS /v1/projects` and `/v1/platforms` from a registered origin → `405` with no CORS header |
| AC-13 | met ✅ | Live: viewer `PATCH` project → `403 auth.role_required`, developer `DELETE` project → `403`, viewer platform create → `403`; contract roles viewer/developer/admin as specced; `RoleCoverageTests` (3) and `RoleMatrixTests` passed |
| AC-14 | met ✅ | Dry run create → `200` with the body and `project.created`, then no row, schema, role or event; same `Idempotency-Key` twice → one project, identical bodies; dry run delete as in AC-5 |
| AC-15 | met ✅ | Developer empty state: "No projects yet." with "New project" in the header and the empty state; viewer: "Ask a developer or an admin to create one." and no "New project"; card has the name link, full ID with copy button, "Created Dec 1, 2026", nothing else; header "1 project on this instance. Dev and production are separate projects."; axe and keyboard in `test:e2e` (152 passed) |
| AC-16 | met ✅ | Create lands on `/console/project/overview/?project=prj_01m8tpzkfsfdr9p8pwhz82z0vt`, top bar `recipes-dev` with the ID as title text; `?project=prj_01jf8k2m4q0000000000000000` and `?project=nope` replaced with `/console/`, history length unchanged, Back stays on `/console/` |
| AC-17 | met ✅ | Admin: rename → "Saved." and the top bar updates; web platforms added (http marked "Not encrypted", `http://localhost` not); wildcard shows the server's rule on the field; edit has no Type field; remove asks first; Members read only with "Manage members" → `/console/members/`; delete enabled only on the exact name (empty, `RECIPES-STAGING` and a trailing space stay disabled), then `/console/` with no card. Viewer: name as text, no platform controls, no Delete project. Developer: rename and platform controls, no Delete project |
| AC-18 | met ✅ | `contract export --check` → "The contract is current."; all five platform operations carry the `Orvano-Project` parameter; `ContractCaseTests` has a passing case for each of the ten operations |
| AC-19 | met ✅ | `CorsTests.The_projects_cors_and_signing_key_instruments_are_recorded` (a `MeterListener`, passed) sees all five instruments; no live OTLP collector was run. Logs show "Created the signing key … for the project …" with IDs only |
| AC-20 | met ✅ | `deploy/smoke-test.sh` → "Smoke test passed." including "POST /v1/projects -> 201, POST and GET /v1/platforms with Orvano-Project, DELETE the project -> 204 and then 404"; `website/dist/docs/start/projects-and-platforms/` built with `create-project.ts` (typechecks); `/docs/concepts/project-isolation/` has "Deleting a project" |

Value sourcing: 8 met ✅ (organization from the membership, the body's `organization_id` refused as unknown; one clock reading across row, event and audit row for create, rename and every platform change; actor `account` for requests and `system` for key jobs; a second organization's project seeded by SQL never listed and `404` on get, patch, delete and as `Orvano-Project`; two concurrent renames chain `Wiki → Alpha → Beta`; platform update keeps the stored type; CORS echo through `CorsTests`; the delete dialog compares exactly in the browser) and the other 2 met ✅ through the two new tests (above).

Specced surfaces: all present. `projects.projects`, `projects.platforms`, `auth.signing_keys`, the five project and five platform routes, the Projects page, project Settings, the docs page and sample, the smoke step.

## Ticks

- Scope: ticked `Verify it` of feature 14 in `docs/scope/platform.md`, and marked the feature `done`.
- `verify.md`: all 49 steps ticked.
- Spec status: `In Progress` → `Accepted`.

## For /check review

- Expected conflicts log at `Error`. A rename to a taken name and a duplicate platform each write two `Error` lines from EF Core (`Microsoft.EntityFrameworkCore.Database.Command` with the SQL, and `Microsoft.EntityFrameworkCore.Update` with the stack) before the handler turns the unique violation into a `409` (`ProjectEndpoints.cs:251`, `PlatformEndpoints.cs:381`). The create path checks first and logs nothing. Operators will see errors for normal user mistakes.
- `platform.identifier_taken` says "a android platform" and echoes the submitted value (`COM.EXAMPLE.SHOP`) rather than the stored form.
- The repair log reads "Queued a signing key for 1 projects that had none".
- Not this feature: on a fresh database EF Core logs `Error` for the missing `__ef_migrations_history` tables before it creates them.
