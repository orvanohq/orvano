# Verify: audit log · spec 0014 · updated 2026-12-03
_Steps derived from spec 0014 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

## UI / manual

Run the AppHost (`dotnet run --project server/src/Orvano.AppHost`), claim the instance, make a few changes (create and rename a project, create a key), then open `/console/audit-log/`.

- [x] As an admin, the page shows Time, Actor, Action, Target and Project, newest first, 50 rows at a time, with "Load more" while more exist → AC-16
- [x] An empty log reads "No events yet."; a filter that matches nothing reads "No events match these filters." with "Clear filters"; a failed load shows the error and "Try again" → AC-16
- [x] Signed in as a developer or viewer, the page reads "Only admins can read the audit log." and the network panel shows no `/v1/audit_events` call → AC-16
- [x] Project, Actor type, Action and Time sit in the bar; Actor ID, Target type, Target ID and Request ID sit under "More filters" with a count of the ones set → AC-17
- [x] Each filter appears in the address under the API's name; reload, back and a pasted link show the same list → AC-17
- [x] Type `Bad!` as the action: a message shows beside the field and no list call is sent until it is fixed → AC-17
- [x] Choose "Last 7 days", then "Load more": both calls send the same `occurred_from` (UTC with `Z`); a Custom range typed in local time is sent as UTC with `Z` → AC-17, AC-19
- [x] Choose a row (its action link, or a click elsewhere on the row): the sheet shows every field, the Before and After table (or "Created with" / "Removed"), copy buttons for the event, request, actor and target IDs, and the address holds `?event=aud_…` → AC-18
- [x] Open a cold address `?event=<an older event's id>` not on the first page: the sheet still opens → AC-18
- [x] `?event=aud_nope` and an unknown valid ID both read "This event no longer exists. It may have been trimmed."; the malformed one makes no call → AC-18
- [x] "Filter by this actor" on a member row sets `actor_id` and clears `actor_type`; on a "Not signed in" row it sets `actor_type=anonymous` and clears `actor_id`; "Filter by this target" sets `target_type` (and `target_id` when there is one); "Filter by this request" sets `request_id`; every other filter stays and the sheet closes → AC-18
- [x] "Refresh" goes back to the first page; leaving and coming back to the tab reloads only while one page is loaded and no sheet is open → AC-19
- [x] The whole page works by keyboard; closing the sheet puts focus back on the row's action link (or Refresh when the row is gone); actor types show as text with an icon → AC-20
- [x] At 375px wide, the table shows Time, Actor and Action only → AC-16
- [x] A project deleted after its events were written shows its ID and "(deleted)"; a project past the first page of the project list shows its name (value source: `useAllProjects`) → AC-9, AC-16
- [x] The Time column shows the browser's local time with the UTC time as its title; "Updated" shows when the list last loaded (value sources: `occurred_at`, `dataUpdatedAt`) → AC-16

## Commands

- [x] `dotnet test --solution Orvano.slnx` → all pass, including `AuditImmutabilityTests`, `AuditListTests`, `AuditFilterTests`, `AuditTrimTests`, `AuditCoverageTests` and `AuditTableAllowListTests` → AC-1 to AC-15, AC-23
- [x] As the app login: `UPDATE`, `DELETE` and `TRUNCATE` on `core.audit_events` fail with `42501`; `SELECT` works; grants are exactly `INSERT, SELECT` → AC-1
- [x] As the owner: `UPDATE`, `DELETE`, `TRUNCATE` and `TRUNCATE … CASCADE` fail with `23001` `core.audit_events is append only`, and the rows are unchanged → AC-1
- [x] As the owner with `set_config('orvano.audit_trim', 'on', true)`: deleting an 89 day old row fails, a 100 day old row goes → AC-1, AC-13
- [x] Insert a row with `diff` `{}`, `{"before": null}` or `{"before": 1, "after": "x"}`: refused by `ck_audit_events_diff` (`23514`) → AC-2
- [x] `GET /v1/audit_events` as admin → `200`, newest first by `occurred_at` then `id`; walk with `limit=2` while another change commits: every first call row appears exactly once → AC-3
- [x] `action=api_key.*` matches `api_key.created` and not `api_keyx.created`; `occurred_from` is inclusive, `occurred_until` exclusive; several filters must all match → AC-4
- [x] `actor_id=prj_…` → `400` `request.validation_failed` with `actor_id` `invalid_value` (never `id.invalid`); `target_id` without `target_type` → `required`; three bad filters → three field errors; a deleted project's ID → `200` with an empty page → AC-5
- [x] `GET /v1/audit_events/{id}` → `200` with the list item's body; unknown → `404` `audit_event.not_found`; `aud_nope` → `id.invalid`; a `prj_` ID → `id.wrong_type` → AC-6
- [x] As developer or viewer → `403` `auth.role_required`; no session → `401` `auth.required`; an API key → `403` `auth.forbidden`; reads write no audit row and no event → AC-7
- [x] A failed sign in reads as `{"type":"anonymous","id":null,"name":null}`; the organization setup row as `system`; a key row with `key_…` and its stored name (value source: the actor ID formatted by type) → AC-8
- [x] After deleting a project and removing a member, `project_id=<it>` still finds its rows and the member's rows keep their stored name → AC-9
- [x] A test host that writes a product event with no audit row fails on dispose and names the type; `AuditCoverage.Skip(reason)` turns it off; leftovers of an earlier host never fail a later one → AC-10
- [x] With no `Audit:Retention`, enqueue `audit.trim`: a 400 day old row stays and nothing is written → AC-11
- [x] With `Audit:Retention=120.00:00:00` and rows at 200, 130 and 30 days: the first two go, one `audit_log.trimmed` event and one `system` audit row (target `audit_log`) carry `removed: 2` and the cutoff; a second run writes nothing; 12,000 old rows go in one transaction with one record (value sources: cutoff = clock read minus retention, removed = sum of the function's counts) → AC-12
- [x] `SELECT core.trim_audit_events(now(), 100)` removes only rows older than 90 days; `Audit:Retention=30.00:00:00` stops startup naming `Audit:Retention` → AC-13
- [x] `Audit:QueryTimeout=00:00:01` while the owner holds `LOCK TABLE core.audit_events IN ACCESS EXCLUSIVE MODE` → `503` `audit_event.query_timeout` with a hint naming `occurred_from`; `0` or `61` seconds stops startup → AC-14
- [x] `SELECT indexname FROM pg_indexes WHERE tablename = 'audit_events'` lists the seven `ix_audit_events_*` indexes; the action index uses `COLLATE "C"`; a planted file naming the table outside `Audit/` fails `AuditTableAllowListTests`; `core.audit_events` is on the wall exempt list → AC-15
- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` → "The contract is current."; `contract/` holds `audit_events.list`, `audit_events.get`, `audit_log.trimmed`, `audit_event.not_found` and `audit_event.query_timeout` → AC-21
- [x] `pnpm --filter @orvano/website build` and `lint` pass; `/docs/start/audit-log/` sits after API keys in Start here → AC-22
- [x] `deploy/smoke-test.sh` passes, including `GET /v1/audit_events?limit=1 … -> 200 and one event`; `deploy/README.md` names `Audit__Retention` → AC-22
- [x] A trim with rows to remove makes a measurement on `orvano.audit.rows_trimmed` (meter `Orvano.Audit`, in `OrvanoMeters`), logs one `Information` line with the count and cutoff; a run stopped at its limit logs a `Warning` → AC-23
- [x] `pnpm --filter @orvano/console test:e2e` → `audit-log.spec.ts` passes, axe included in light and dark → AC-16 to AC-20

## Acceptance-criteria coverage
- AC-1 … app login, owner and gate steps · AC-2 … diff check step · AC-3 … list and walk step · AC-4 … filter step · AC-5 … bad filter step · AC-6 … single read step · AC-7 … access step · AC-8 … actor step · AC-9 … gone things steps (UI and command) · AC-10 … coverage step · AC-11 … retention off step · AC-12 … retention on step · AC-13 … floor steps · AC-14 … timeout step · AC-15 … catalog and allow list step · AC-16 … page, states, non admin and mobile steps · AC-17 … filter bar and address steps · AC-18 … sheet steps · AC-19 … range and Refresh steps · AC-20 … keyboard step · AC-21 … contract step · AC-22 … docs and smoke steps · AC-23 … metrics step
