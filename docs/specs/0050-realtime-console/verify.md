# Verify: Realtime console · spec 0050 · updated 2026-12-10, verified live 2026-12-11

_Steps derived from spec 0050 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Last run: a Release host on Postgres 17 with `console/out`, driven by a Node script for the API and sockets and headless Playwright for the console (37 API checks, 25 console checks, all passing). The socket counts were read through the API and the tiles' rendering of other counts is covered by the Playwright suite; the write count used the audit log (the outbox and idempotency counts are in `RealtimeInspectorAccessTests`). The run found one fix: the 500 row list now scrolls in its own box under the landmark "Events, newest first".

Set up once (recommended): start Postgres and the host with `Console:RootPath` pointing at a fresh `console/out` (or run the AppHost), sign in to the console as an admin, create a project with a table `notes` (`title` text, read rule `any`, create rule `users`), a bucket `photos`, a web platform and a server key with `database.write` and `storage.write`. Invite a developer and a viewer and sign in as each in another browser profile when a step asks. Keep a `psql` open as a superuser on the same database.

## Connections

- [x] Open **Realtime** as the viewer → a Connections section with Connections, Users, Guests, API keys, Agents, Subscriptions and Presence members, all `0`, and "Counted on the server that answered · updated HH:mm:ss" → AC-1, AC-12
- [x] Connect a guest, a signed in user and a key socket (the realtime sample, or `wscat`), subscribe each to `db.notes`, track presence in one room → within 5 seconds the tiles show 3 connections, one per kind, the subscriptions and 1 presence member; the four kinds sum to Connections → AC-1, AC-12
- [x] Open a socket and never send `auth` → it is not counted; close a socket → the count drops on the next refresh → AC-2
- [x] `GET /v1/realtime/stats` for another project → all zeros; the answer has `Cache-Control: no-store` and `scope: "process"` → AC-1, AC-2
- [x] Hide the tab for 20 seconds (another tab in front) → the network tab shows no stats call while hidden → AC-12
- [x] An agent token with `realtime.read` calls the MCP tool `get_realtime_stats` → the same counts; without the scope → `403` → AC-1

## Live events

- [x] As the viewer → "Live events need the developer role." and no button; `POST /v1/realtime/inspector` answers `403` `auth.role_required` → AC-9, AC-13
- [x] As the developer, choose **Start** → the status says Live; the audit log shows one `realtime_inspector.opened` with the developer as actor and `expires_at` an hour on → AC-3, AC-13
- [x] With the key, insert, update and delete a `notes` row and upload a file to `photos`; sign a user in → the rows appear newest first with time, event type, channel and the row, file or user ID; choosing one opens a sheet with the event's `data` as JSON, Escape returns focus to the row → AC-4, AC-13
- [x] The events carry no actor, no session ID and a deleted row only as `{id}`; no `db.row.left` or `storage.file.left` appears after a rules change → AC-10
- [x] **Pause**, insert two rows, wait, **Resume** → the two rows arrive; pause for over 10 minutes (or restart with `Realtime__InspectorCatchUp=00:00:30`) → a divider "Events were skipped while the inspector was paused or behind" → AC-7, AC-13
- [x] Type `presence.room` in Channel and **Apply** → an inline error and no request; `db.notes` with Events **Deleted** → the list empties and only deleted notes rows come in → AC-5, AC-13
- [x] **Clear** empties the list and reading goes on; **Stop** shows Stopped and **Start again** → AC-13
- [x] Insert 600 rows in one transaction → the list holds 500 and says older ones were dropped; reads come back to back while catching up → AC-7, AC-8, AC-13
- [x] With `Realtime__InspectorLifetime=00:05:00`, wait five minutes → "The inspector stopped after an hour" (the text names the default) with **Start again**; the read answered `410` `realtime.inspector_expired` → AC-6, AC-13
- [x] Copy the cursor from the network tab and read it as the admin, or in another project → `400` `realtime.inspector_cursor_invalid`; demote the developer to viewer and the next read answers `403` → AC-6, AC-9
- [x] An API key, a user token and an agent token on both inspector endpoints → `403`; `/mcp` lists no inspector tool → AC-9
- [x] `POST /v1/realtime/inspector` with `Orvano-Dry-Run: true` → `cursor` `null`, no audit row → AC-3, AC-11
- [x] Count `core.outbox_events`, `core.audit_events` and `core.idempotency_keys` before and after a minute of reading → unchanged; the host log holds no `ins_` cursor and no row value → AC-11
- [x] With axe DevTools (or the Playwright suite) in both themes with reduced motion: the viewer view, events listed, paused and the sheet pass; the status line is text → AC-14

## Contract and docs

- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` and `dotnet run --project tools/Orvano.SdkGen -- generate --check` pass → AC-15
- [x] `/docs/realtime/console/` is in the Realtime sidebar group and its sample compiles (`pnpm --filter @orvano/website typecheck`) → AC-15
