# Verify: unified logs page · spec 0071 · updated 2026-12-14

_Steps derived from spec 0071 acceptance criteria. `/check verify` runs these against a real Orvano (AppHost plus the console); `/test` locks the durable ones._

## UI / manual

- [x] Sign in as an admin, open a project, click **Logs** in the rail → the page opens at `/console/project/logs/?project=…`, title "Logs · Orvano", Search pressed, Time "Last hour" → AC-1
- [x] Make a few API calls in the project (open other pages, call a missing function) and press **Refresh** → the new `api` entries show with method, route, status, duration and error code in words → AC-4, AC-5
- [x] The first `GET /v1/logs` (browser network panel) carries `since` and `until` exactly one hour apart, both whole seconds, `limit=100`, no `order` → AC-4 (value sourcing: the anchor)
- [x] With more than 100 entries in range, **Load more** sends the same parameters plus `cursor` and appends below; with none left the list ends with "No more entries in last hour." → AC-4
- [x] Change Service, Level, Function and Order → each lands in the address and in the next call under the API's name; the Function select lists the project's functions by name and sends the `fnc_` ID → AC-2, AC-3 (value sourcing: `function.list`)
- [x] Choose Custom, type a From after the To and press **Apply range** → "The start must be before the end." and no call; fix it → the call carries both times in UTC matching the typed local times and the zone note names the browser's zone → AC-2, AC-3 (value sourcing: browser zone)
- [x] Open the page with `&service=nope&function=hello` → one notice names both and the call sends neither → AC-3
- [x] Click **Show this request** on a failed call → `request_id` in the address, Time disabled with "A request ID searches every kept day", Live disabled, the call has no `since` or `until`, and the explain panel shows the summary, the call, the error's title, description, hint and **Read about this error** → AC-5, AC-7
- [x] Type a malformed request ID and press **Show request** → a message beside the field and no call → AC-2
- [ ] Search a request ID of a call made a second ago, before its flush → "No entry for this request in the kept days yet" and **Try again** works a few seconds later → AC-7
- [x] **Details** on an entry → the sheet lists every field, the run links to the function's Runs tab, Escape returns focus to the Details button → AC-5
- [x] Switch to **Live**, make calls → entries arrive within a few seconds, oldest at the top; **Pause** stops the reads, **Resume** reads at once; hiding the browser tab stops the reads → AC-6, AC-9
- [x] On a function's Logs tab, **Open in Logs** opens the page live with the function, level and search → AC-10
- [ ] Sign in as a viewer → the whole page reads the same, no control changes anything → AC-11
- [x] Keyboard only: reach every filter, the mode buttons, Load more, Details and the sheet; focus is visible; both themes look right → AC-12

## Commands

- [x] Search 24 hours with `Logs__Search__MaxRange=01:00:00` on the server → the `logs.range_too_wide` hint shows its detail and hint, tied to Time → AC-8
- [x] Fire more than 60 searches in a minute (Refresh quickly, or a script) → "Too many log searches", "Wait n seconds", **Try again** disabled until the wait passes → AC-8
- [x] `pnpm --filter @orvano/console lint` and `pnpm --filter @orvano/console test:e2e` pass → AC-13
- [x] `pnpm --filter @orvano/website build` and `test:e2e` pass; `/docs/start/logs/` has **The Logs page** section → AC-14

## Acceptance-criteria coverage

- AC-1 page · AC-2 filters · AC-3 address · AC-4 search and Load more · AC-5 entries and sheet · AC-6 Live · AC-7 explain · AC-8 hints · AC-9 one follower · AC-10 Open in Logs · AC-11 viewer · AC-12 keyboard and themes · AC-13 suites · AC-14 docs
