# Verify: Projects and platforms · spec 0012 · updated 2026-12-02

_Steps derived from spec 0012 acceptance criteria and its Value sourcing table. `/check verify` runs these; `/test` locks the durable ones._

Run the AppHost (`dotnet run --project server/src/Orvano.AppHost`), claim the instance, and sign in to the console as the admin. Invite a developer and a viewer for the role steps.

## UI / manual

- [x] As a developer, open `/console/` with no projects → "No projects yet." with "New project" in the header and the empty state → AC-15
- [x] As a viewer, open `/console/` with no projects → "Ask a developer or an admin to create one.", no "New project" → AC-15
- [x] Choose "New project", type `  recipes-dev ` and create → the address becomes `/console/project/overview/?project=prj_…` and the top bar shows `recipes-dev` with the ID as its title text → AC-1, AC-15, AC-16
- [x] Back on `/console/`, the card shows the name as a link, the full ID with a copy button, "Created <date>", and no usage numbers, health badge, update banner or AI card; the header reads "1 project on this instance. Dev and production are separate projects." → AC-2, AC-15
- [x] Create a second project named `RECIPES-DEV` → the dialog shows "A project already has this name" on the field → AC-1
- [x] Open `/console/project/settings/?project=prj_01jf8k2m4q0000000000000000` (a well formed ID that does not exist) → the address is replaced with `/console/` and Back does not return to it → AC-16
- [x] Open `/console/project/settings/?project=nope` → replaced with `/console/` → AC-16
- [x] On Settings, rename the project → "Saved.", the top bar and the card show the new name → AC-3, AC-17
- [x] On Settings, add a web platform `HTTPS://App.Example.com:443/` → the table shows `https://app.example.com`; add `http://staging.example.com` → it is marked "Not encrypted"; add `http://localhost` → not marked → AC-10, AC-17
- [x] Add a web platform `https://*.example.com` → the identifier field shows the server's rule → AC-10, AC-17
- [x] Edit a platform (no Type field) and remove one after the confirm dialog → AC-9, AC-17
- [x] The Members section lists every member read only, with a "Manage members" link to `/console/members/` → AC-17
- [x] As a viewer, Settings shows the name as text, the platforms without controls, and no Delete project → AC-13, AC-17
- [x] As a developer, Settings has rename and platform controls but no Delete project → AC-13, AC-17
- [x] As the admin, Delete project: the button stays disabled until the exact name is typed (a case change does not count); confirm → `/console/` without the card → AC-4, AC-17
- [x] Every control on Projects and Settings works by keyboard, and both pages pass axe in light and dark (`pnpm --filter @orvano/console test:e2e`) → AC-15, AC-17

## Commands

- [x] `POST /v1/projects` with `{"name":"Store"}` as a developer → `201`, `Location: /v1/projects/<id>`; the database has the row, schema `prj_<id>`, roles `prj_<id>_owner` and `prj_<id>_api`, one `project.created` event and audit row with the developer as actor → AC-1
- [x] Same call with `{"name":"   "}` → `400` `request.validation_failed`, field `name`, code `too_short`; 64 characters → `too_long`; a control character → `invalid_format` → AC-1
- [x] `GET /v1/projects?limit=2` as a viewer → newest first, `next_cursor` set; the next page ends with `null`; `GET /v1/projects/prj_01jf8k2m4q0000000000000000` → `404` `project.not_found` → AC-2
- [x] `PATCH /v1/projects/<id>` `{"name":"Shop"}` → `200`, new `updated_at`, one `project.renamed` with `previous_name`; the same name again → `200`, no new event; `{"name":null}` → `400` with field code `required` → AC-3
- [x] `DELETE /v1/projects/<id>` as an admin → `204`; row, platforms, schema, both roles and the `core.data_keys` row are gone; one `project.deleted` with `platforms` in the audit `before`; the name is free again; a second delete → `404` → AC-4
- [x] Hold `LOCK TABLE "prj_<id>".<table> IN ACCESS SHARE MODE` in another session with `Projects:DeleteLockTimeout` 1 second → the delete answers `409` `project.busy` and nothing changed → AC-5
- [x] `DELETE /v1/projects/<id>` with `Orvano-Dry-Run: true` while that lock is held → `200` at once, the envelope lists `project.deleted`, and everything still exists → AC-5, AC-14
- [x] `POST /v1/projects` with `Orvano-Dry-Run: true` → `200` with the body and `project.created`; no row, role or schema for that ID → AC-14
- [x] The same `Idempotency-Key` on two creates → one project, the same body twice → AC-14
- [x] After a create, the pipeline leaves one `auth.signing_keys` row: `ES256`, a P-256 JWK whose `kid` is the `sgk_…` ID, a private key that opens with the protector (scope the project, purpose `auth.signing_key`, context the key ID); one `signing_key.created` and audit row; nothing in logs, events or audit rows holds the private key → AC-6
- [x] Delete a key row by hand and restart `orvano` → the startup repair queues the job and the key comes back → AC-6
- [x] Delete the project → `signing_key.deleted` and no key row; create and delete a project before the pipeline runs → no key and no `core.data_keys` row → AC-7
- [x] `GET /v1/platforms` with no `Orvano-Project` → `400` `project.required`; `nope` → `400` `id.invalid` naming `Orvano-Project`; a `mem_…` ID → `id.wrong_type`; an unknown project → `404` `project.not_found`; with no session → `401` `auth.required` for any of them → AC-8
- [x] `GET /v1/projects` with a bad `Orvano-Project` header → `200` (the header is ignored) → AC-8
- [x] The five platform operations with events and audit rows; project A's platform asked for under project B's header → `404` `platform.not_found` → AC-9
- [x] The same type and identifier twice ignoring case → `409` `platform.identifier_taken`; the same origin on two projects → fine; with `Projects:MaxPlatformsPerProject` 2, the third → `409` `platform.limit_reached` → AC-10
- [x] On a `client` endpoint, `Origin: http://localhost:5173` with a project whose platform is `http://localhost` → `Access-Control-Allow-Origin: http://localhost:5173`, the exposed headers, `Vary: Origin`, never `*`, never `Access-Control-Allow-Credentials`; a platform `http://localhost:3000` does not match 5173 → AC-11 (today only through the test probe in `CorsTests`; feature 18 brings the first real `client` endpoint)
- [x] A preflight from an origin of any project → `204` with the allow headers and `Access-Control-Max-Age: 600`; from an unknown origin → `204` with none; to `/v1/projects` → no CORS header → AC-12
- [x] A platform added or removed changes the next request's answer in the same process → AC-12
- [x] `dotnet test --solution Orvano.slnx` → `RoleCoverageTests` and `RoleMatrixTests` pass with the ten new operations → AC-13
- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` → "The contract is current."; the platform operations carry the required `Orvano-Project` header; `ContractCaseTests` has a case for each new operation → AC-18
- [x] A `MeterListener` (or the OTLP exporter) sees `orvano.projects.created`, `orvano.projects.deleted`, `orvano.projects.delete.duration` with `outcome`, `orvano.cors.refused` with `preflight`, and `orvano.auth.signing_keys.created` → AC-19
- [x] `deploy/smoke-test.sh` → "Smoke test passed.", including the project, platform and delete step; `/docs/start/projects-and-platforms/` builds with its `create-project.ts` sample, and `/docs/concepts/project-isolation/` has the deletion part → AC-20

## Value sourcing

- [x] `organization_id` of a created project is the caller's membership organization, not anything in the body → Value sourcing, `project.create`
- [x] One clock reading per change: the row's `created_at`/`updated_at`, the event's `occurred_at` and the audit row's time are equal → Value sourcing, every change
- [x] The actor of the event and audit row is the session's account for requests, `system` for the signing key jobs → Value sourcing, actor
- [x] `project.list` shows only the caller's organization (seed a project in a second organization by SQL; it never appears, and its ID answers `404`) → Value sourcing, visibility
- [x] `previous_name` on two renames at once: each event's `previous_name` is the other's `name` → Value sourcing, `project.renamed`
- [x] A platform update keeps the stored type: sending `type` is refused as an unknown field, and the identifier is checked by the stored type's rule → Value sourcing, `platform.update`
- [x] The platform endpoints' `project_id` comes from `Orvano-Project` only when the caller has an organization: the test identify stage with no organization gets `404` → Value sourcing, platform endpoints
- [x] CORS echoes the request's `Origin` exactly as sent, and on a real request judges only the project in `Orvano-Project` → Value sourcing, CORS
- [x] The signing key's `kid` equals its row ID text, and its protection context is that same text (a row copied under another ID does not open) → Value sourcing, signing key
- [x] The delete dialog compares the typed text with the loaded project's name exactly, in the browser → Value sourcing, delete dialog

## Acceptance-criteria coverage

- AC-1 … Commands 1 to 2, UI 3 and 5 · AC-2 … Commands 3, UI 4 · AC-3 … Commands 4, UI 8 · AC-4 … Commands 5, UI 15 · AC-5 … Commands 6 to 7 · AC-6 … Commands 10 to 11 · AC-7 … Commands 12 · AC-8 … Commands 13 to 14 · AC-9 … Commands 15, UI 11 · AC-10 … Commands 16, UI 9 to 10 · AC-11 … Commands 17 · AC-12 … Commands 18 to 19 · AC-13 … Commands 20, UI 13 to 14 · AC-14 … Commands 7 to 9 · AC-15 … UI 1 to 4 and 16 · AC-16 … UI 3, 6 and 7 · AC-17 … UI 8 to 16 · AC-18 … Commands 21 · AC-19 … Commands 22 · AC-20 … Commands 23
