# 0071. Unified logs page: one console page that searches and follows a project's log stream over `log.list`, explains a request over `log.explain`, and shares the functions console's follower

**Date**: 2026-12-14
**Status**: In Progress

## Summary

The console's Logs page stops being a stub. You pick a time range and filters (service, level, function, request ID, text) and see the matching entries of your project, newest first or oldest first, with **Load more** to page on. A **Live** switch follows new entries as they arrive, with the same pause and hidden tab behavior as a function's Logs tab, because both use one shared follower. When you filter by a request ID the page also explains that request: what was called, how it answered, and the error catalog's cause and fix. Everything runs on the existing `log.list` and `log.explain` operations, so this is a console only change.

## Requirements

**User stories**:

- As a developer, I want to search every log my project produced across the API and my functions in one place, so that I can find what failed without knowing which service it came from.
- As a developer, I want to paste a request ID and see that request end to end with its cause and fix, so that a user's bug report turns into an answer in seconds.
- As a developer, I want to watch new entries arrive live with my filters, so that I can see what my app does while I test it.
- As a viewer, I want to read and search everything without being able to change anything.

**Acceptance criteria**:

- **AC-1** (the page): the Logs rail destination (`serviceNav.logs` in `nav.ts`, its stub replaced) opens `/console/project/logs/` for every role (viewer and up), reading the project from the guard (`useGuardedProjectId()`, as the Webhooks page does). The page has its header (`PageHeader` with the `nav.ts` title and description), a filter bar (AC-2), a mode switch (a group labelled `Mode` of two toggle buttons with `aria-pressed`, **Search** the default and **Live**, AC-6), the explain panel when a request ID is set (AC-7), and the result list (AC-4 in Search, AC-6 in Live). Every filter, the mode and the order live in the page address (AC-3), so a link to the page reproduces the view.
- **AC-2** (filters): the filter bar holds, each sent to `log.list` under the API's own name:
  - **Time** (a select): `Last 15 minutes`, `Last hour` (the default), `Last 6 hours`, `Last 24 hours`, or `Custom`, which shows **From** and **To** fields (`datetime-local`, read in the browser's time zone with seconds 0, an ambiguous daylight saving hour taking the browser's own reading; each field described by the note naming the zone, for example "Times are in Europe/Berlin", through `aria-describedby`) and an **Apply range** button, so a half typed time never starts a search. A preset is resolved to a fixed `since` and `until` when a search starts (AC-4); a custom range sends its two times as UTC RFC 3339. The time filter is hidden in Live mode (the server's last hour, AC-6) and disabled with the note "A request ID searches every kept day" while a request ID is set: the page then sends no `since` or `until` (a page choice; the server accepts a range with a request ID too, and with none it searches its whole retention, spec 0065 AC-7).
  - **Service**: `All` (sends none), `API` (`api`), `Functions` (`functions`), `Log notices` (`logs`). The choices come from one list, `logServices` in `src/logs/filters.ts`, so a later service (sites) joins by one entry there.
  - **Level**: `All` (sends none) and the four levels with the labels the functions console uses (`levelLabels`: each means that level or above).
  - **Function**: `All` (sends none) or one function of the project by name, from every page of `function.list` (the functions area's `useFunctionsQuery`, `src/functions/functions.ts`, with the page fetching the next page until `hasNextPage` is false); it sends that function's `fnc_` ID. While the list loads or fails, or when the address names an ID the list does not hold (a deleted function), the select shows that ID as its own choice.
  - **Request ID**: a text field with **Show request**, which applies it (a typed ID is checked against `req_` plus 26 lowercase Crockford base32 characters, the format of `OrvanoId`, mirrored as `requestIdPattern` in `filters.ts`; a bad one shows its message beside the field and runs no call), and **Clear** beside it once set.
  - **Search messages**: a text field (`q`) with **Search** and **Clear search**, as on the function Logs tab: trimmed, empty means none, at most 200 characters.
  - **Order** (a select, Search only): `Newest first` (`desc`, the default) or `Oldest first` (`asc`); it stays enabled with a request ID.
  A **Clear filters** button (shown when any filter differs from its default) returns every filter to its default and keeps the mode. Applying any filter starts the view again (Search: a new first page; Live: an empty view and seen set).
- **AC-3** (the address): the page keeps `range` (`15m`, `1h`, `6h`, `24h`, `custom`), `since` and `until` (UTC RFC 3339, only with `custom`, both required), `service`, `level`, `function` (a `fnc_` ID), `request_id`, `q`, `order` (`asc`; `desc` is the default and left out) and `live` (`1`; left out in Search) in the address through `router.replace` with `scroll: false` (no history entry per change); defaults are left out. A value the page cannot read (an unknown service, level, order, mode or range, a malformed `fnc_` or `req_` ID, a `q` over 200 characters or holding a NUL, `custom` without two readable times, or `since` or `until` without `range=custom`) is dropped with one notice naming each, never repaired; the defaults apply in its place. An empty value (`q=`) means none, without a notice. A custom range whose `since` is after its `until` shows the message beside the fields and runs no search (equal times are allowed, as the server allows them); the longest range is the server's setting (`Logs:Search:MaxRange`, 24 hours by default), so the page does not check it and shows the server's `logs.range_too_wide` (AC-8). `order` stays in the address in Live mode, ignored there, and applies again on return to Search. `live=1` with a `request_id` is read as Search with a notice (AC-6).
- **AC-4** (Search mode): the result is a list of entries from `log.list` with every filter of AC-2, the order, `limit` 100 on every page, and the resolved range. The resolved range comes from an anchor, the browser clock in whole seconds when the search starts, kept in component state: `since` is the anchor minus the preset's length and `until` the anchor. **Load more** reads the next page with `next_cursor` and exactly the same parameters (the cursor binds the filters, the order, the caller and the resolved range, spec 0065 AC-6, so a preset is never resolved again for a later page) and appends it below; with no `next_cursor` the list ends with "No more entries in this range". The view holds at most 1,000 entries: after the tenth page of 100 **Load more** is replaced by a note to narrow the range or add a filter. **Refresh** starts the search again from its first page with a new anchor (a custom range keeps its times); the query key holds the parameters and the anchor, so each search is its own query, and the entries already shown stay until the new first page answers. The list shows a loading state while the first page loads, a count in the status line once loaded ("100 entries", "250 entries, more to load"), and an empty state that names the range and says entries reach the stream about a second after they happen. The queries run with `retry` off except AC-8's one `logs.busy` retry, `staleTime: Infinity`, no refetch on focus, mount or reconnect, and a short `gcTime` (1 minute), so Search never polls and never reads a page twice by itself; a filter change or unmount aborts the read in flight.
- **AC-5** (an entry): every entry, in Search and Live alike, is one row (`src/logs/entry.tsx`) showing its time (the browser's zone to the second with `formatTime`, and the UTC time with `formatUtc` as its title, both from `src/audit-log/audit-events.ts`), level as a word (an unknown level shows its own text), service as a word (`serviceLabels`, an unknown service shows its own name), the function's name (a link to that function's page, `functionHref`) when it has a `function_id` the function list knows, else the `fnc_` ID as text, the stream when it has one, and its message rendered as text with control characters shown (`SafeText`, spec 0068 AC-16), at most 6 lines in the row (the sheet shows it whole). An `api` entry also shows method, route, status and duration as text (`POST /v1/... 404 · 12 ms`) and its `error_code`. The request ID, when present, shows with a copy button and **Show this request**, which sets the `request_id` filter (in Live it also switches to Search, AC-6). **Details** (its accessible name names the entry's time, "Details of the entry at 10:00:05 AM") opens a side sheet (`ui/sheet`, from state, not the address, since no operation reads one entry) with every field of the entry (`id`, `at` in both zones, `service`, `level`, `request_id`, `method`, `route`, `operation`, `status`, `duration_ms`, `error_code`, `actor_type` and `actor_id`, `function_id` with its name, `run_id` as a link to the run's sheet on the function's Runs tab (`runHref`) when the function's name is known, else as text, `stream`, `outcome`, the whole message, and `fields` as formatted JSON text), and returns focus to its **Details** button on close, or to the list region when that row is gone.
- **AC-6** (Live mode): **Live** follows the stream with the service, level, function and search filters (no time, no order, no request ID) through the shared follower (AC-9), with the same rules, limits and states as the function Logs tab (spec 0068 AC-10 and AC-18): newest 200 of the server's last hour first, then a poll every 3 seconds while the browser tab is visible, 6 after a poll of several pages, none while hidden and one at once on return; **Pause**, **Resume**, **Clear** and **Jump to end**; at most 1,000 entries; `429` and `logs.busy` wait (status `Waiting`), network and other `5xx` failures retry after 2, 4 and 8 seconds, any other problem stops with its `detail` and `hint` and **Try again**; the overflow, gap and dropped notes. Entries show oldest at the top and the view follows the end unless the person scrolled up, never moving focus. The list is a focusable region (`tabindex="0"`) labelled `Project log`; the empty state says no entry of the last hour matches yet. A request ID names one past request, not a stream, so **Live** is disabled while a request ID is set (its description says to clear the request ID to follow), and **Show this request** in Live switches to Search. Switching to Search unmounts the follower and runs a search with the page's filters.
- **AC-7** (explain a request): while the `request_id` filter holds a valid ID (Search mode), the page reads `log.explain` for it once (and again on **Refresh**, or when the ID changes; never polled) and shows, above the list in a region whose heading names the request ID: the `summary`; the request's method, route, operation, status, duration, error code and caller (`actor_type` and `actor_id`) when `request` is not null, or "Only function output was logged for this request" when it is; when `error` is not null its `code`, `title`, `description`, `hint` and a **Read about this error** link to `docs_url` (a link with `rel="noreferrer"` only when it parses as an `http:` or `https:` URL, else the text), and when `error` is null but the request's `error_code` is set, that code with "No catalog entry for this code". The function lines (and `functions_truncated`) are not shown there: the list below already holds every entry of the request. `404` `logs.request_not_found` shows "No entry for this request in the kept days yet" with its hint (entries arrive about a second late) and **Try again**; any other failure shows AC-8's hint with **Try again**. The explain read and every list read share the caller's search budget (60 a minute per project, spec 0065 AC-7), which the docs name.
- **AC-8** (search problems as hints): a failed first page, later page or explain read shows the problem as a hint in a `role="alert"` box beside the list, never a blank list, and keeps the entries already shown: `422` `logs.range_too_wide` shows its `detail` and `hint`, tied to the time filter through `aria-describedby` (narrow the range, or search by a request ID); `422` `logs.search_too_broad` shows its `detail` and `hint` (narrow the range or add a filter); `429` `rate_limit.exceeded` shows "Too many log searches" with "Wait <n seconds>, then try again" from `Retry-After` (`waitInWords`; 60 seconds when the header is missing), and its **Try again** is disabled until that wait has passed (no countdown announced); `503` `logs.busy` is retried once by the query itself after 1 second (a filter change cancels it), then shows its `detail` and `hint`; `400` `pagination.cursor_invalid` (a session change, or a cursor past its search) starts the search again from its first page with the same anchor once, then shows its hint; `400` `request.validation_failed` shows each of its `errors` whose `field` names a filter beside that filter (`aria-invalid`), and its `detail` otherwise; a network failure shows "Could not reach Orvano". Each has **Try again**, which reads the failed page again with the same parameters. Nothing retries a `429` by itself.
- **AC-9** (one follower): the live follow loop of spec 0068 (`useLogFollow`, `poll`, `place`, the seen set, the generation number and the hidden tab and pause handling, with `logLevels`, `levelLabels`, `readLevel`, `maxEntries` and `FollowState`) moves from `src/functions/logs/follow.ts` to `src/logs/follow.ts`, and `sleep` from `src/functions/deployments/builds.ts` to `src/lib/sleep.ts`, so `src/logs/` imports nothing from `src/functions/`. `useLogFollow(project, filters)` takes a filter object (`function`, `service`, `level`, `q`) and depends on its JSON text, never its identity, so a new object of the same filters does not restart the loop; callers still mount it once per filter with a `key` of every filter. The function Logs tab passes `{ function, level, q }` and behaves exactly as before (its tests pass unchanged). No second follower exists in the console.
- **AC-10** (links into the page): the function Logs tab gets an **Open in Logs** link to `/console/project/logs/?project=<id>&function=<fnc_ID>&live=1` plus its `level` and `q` when set, so a developer can widen a function's live log to the whole project.
- **AC-11** (roles and safety): every role reads the whole page; there is no control that changes anything. The page shows nothing the API does not answer, renders all tenant text as text (never HTML), and puts nothing in the address or browser storage but the filters of AC-3 (no token, key or credential; a log message is never written to the address).
- **AC-12** (accessibility): the page meets WCAG AA in both themes: every filter labelled, keyboard reachable with visible focus, level, service and state shown as words, the list a labelled region (`Log entries` in Search, `Project log` in Live), the explain panel a labelled region, one polite status line that announces state changes and totals only (loading, the count loaded, following, paused, waiting, stopped), never each poll or entry, the sheet with a title and description, focus returned on close, the Live list's auto scroll never moving focus (console AGENTS.md conventions).
- **AC-13** (tests): Playwright tests on the API mock cover every AC above, with axe scans of the page in Search, in Live, with the explain panel, with a hint, and with the sheet open, in both themes for Search. They include the function tab's **Open in Logs** link with its filters, and that a rerender with the same filters does not restart the follower (the count of `log.list` calls over a few seconds). `tests/logs.ts` holds the helpers (`logEntry()`, `explanation()`, `answerLogs`, the last `log.list` query); `tests/fixtures.ts` answers `GET /v1/logs` with an empty page by default. The existing functions tests pass unchanged, and the shell stub test leaves `/project/logs/` out of the stub pages.
- **AC-14** (docs): `/docs/start/logs/` gains a **The Logs page** section (the filters, Search and Live, Load more and the 1,000 entry view, the request explain panel, the hints, and that every member reads it) and `/docs/start/known-gaps/` drops the unified logs page from the Console row's open items. No new code sample: the page's existing compiled sample already shows the same `log.list` walk the console makes.

## Decision

**Chosen option**: Option 1: a console only Logs page with two modes, Search (a bounded, paged `log.list` search kept in the address) and Live (the functions console's follower, moved to a shared `src/logs/` folder and generalized to any filter), plus a request explain panel over `log.explain`.

No server change: `log.list` already takes every filter the page needs and `log.explain` already answers the cause and fix for one request, so the contract, the SDKs and every pinned server list stay untouched.

**Implementation skills**: `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) · `nextjs-app-router-patterns` (`wshobson/agents`, `.claude/skills/nextjs-app-router-patterns/`)

## Rationale

Reasoning, options and the answers to the design questions: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0068, AC-10 and AC-18 | The follower lives in `src/logs/follow.ts` and takes a filter object; the function Logs tab gains **Open in Logs** |
| Spec 0065, follow up for feature 87 | Done: the page is over `log.list`; sites join by a `logServices` entry when the server answers a `sites` service |
| `console/AGENTS.md` | A `src/logs/` row; the `src/functions/` row's `logs/follow.ts` mention points to `src/logs/follow.ts` |
| Spec 0065, AC-6 | Corrects the record: an unknown or malformed filter answers `400` `request.validation_failed` (the server's code since spec 0065 was built), not `422` `validation.failed` |

### Files this feature creates or changes

| Place | What |
|---|---|
| `console/src/logs/` (new) | `follow.ts` (moved from `src/functions/logs/`, generalized), `filters.ts` (the address grammar, Zod, `logServices`, ranges, `readFilters`, `toSearchParams`), `search.ts` (the infinite `log.list` query, the explain query), `logs-page.tsx`, `filter-bar.tsx`, `search-view.tsx`, `live-view.tsx`, `entry.tsx` (one entry, shared by both modes), `entry-sheet.tsx`, `explain-panel.tsx`, `problems.tsx` (AC-8's hints) |
| `console/src/app/(console)/project/logs/page.tsx` | The stub replaced by the page in Suspense |
| `console/src/functions/logs/` | `logs-tab.tsx` imports the shared follower and gains **Open in Logs**; `follow.ts` removed |
| `console/src/functions/deployments/builds.ts`, `console/src/lib/sleep.ts` | `sleep` moves to `src/lib/sleep.ts`; builds and the follower import it there |
| `console/tests/` | `logs.ts`, `logs.spec.ts`, `logs-a11y.spec.ts`; `fixtures.ts` default `GET /v1/logs`; `shell.spec.ts` stub list |
| `website/src/content/docs/docs/start/logs.mdx`, `known-gaps.mdx` | AC-14 |

### Data model sketch

No stored data. The page reads `LogEntry`, `Page<LogEntry>`, `RequestExplanation`, `ExplainedRequest`, `ExplainedError` and `FunctionInfo` through the generated SDK types. Browser state only: the address (AC-3), the TanStack query cache (search pages, the explanation, the function list), the resolved search anchor (the time a preset was resolved, in component state), and the live view's rows and seen set (memory, per mounted view).

### State transitions

Search: `loading → shown ⇄ loading more`, `→ failed (hint) → (Try again) loading`, a filter change or **Refresh** returns to `loading`. Live: as spec 0068 (`following ⇄ paused`, `following → waiting → following`, `following → stopped`, **Try again** to following); switching mode unmounts one view and mounts the other.

### API surface

All existing `management` operations, every call with `{ project }`:

| Operation | Method and path | Used by | Inputs | Outputs | Role | Problems handled |
|---|---|---|---|---|---|---|
| `log.list` | `GET /v1/logs` | AC-4, AC-6 | `since`, `until`, `service`, `level`, `request_id`, `function`, `q`, `order`, `limit`, `cursor` | `Page<LogEntry>` | viewer | `logs.range_too_wide`, `logs.search_too_broad`, `rate_limit.exceeded` (429), `logs.busy` (503), `pagination.cursor_invalid` (400), `request.validation_failed` (400) |
| `log.explain` | `GET /v1/logs/requests/{request_id}` | AC-7 | `request_id` | `RequestExplanation` | viewer | `logs.request_not_found` (404), `logs.search_too_broad`, 429, `logs.busy` |
| `function.list` | `GET /v1/functions` | AC-2, AC-5 | `cursor`, `limit` 50 (`useFunctionsQuery`) | `Page<FunctionInfo>` | viewer | shown as the select's failure; the page still works with IDs |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Search | `since`, `until` for a preset | the anchor: the browser clock in whole seconds when the search starts (kept in state, renewed by **Refresh** and filter changes); `since` is the anchor minus the preset (15 minutes, 1, 6 or 24 hours), `until` the anchor |
| | `since`, `until` for a custom range | the address (`since`, `until`), set from the From and To fields read in the browser's time zone (`Intl.DateTimeFormat().resolvedOptions().timeZone`) |
| | none of them | when `request_id` is set (a page choice: the server then searches its retention) and in Live (the server's last hour) |
| | `service`, `level`, `function`, `request_id`, `q`, `order` | the address, checked by `filters.ts` |
| | `limit` | 100 on every Search page, 200 in Live (spec 0068) |
| | `cursor` | the previous page's `next_cursor` |
| Function select | names and IDs | every page of `function.list` through `useFunctionsQuery` (`src/functions/functions.ts`), the page fetching on while `hasNextPage` |
| Every call | project | `useGuardedProjectId()` (`src/shell/project-guard.tsx`), passed as `{ project }` |
| Request ID check | its format | `req_` plus 26 lowercase Crockford base32 characters (`OrvanoId`), `requestIdPattern`; `fnc_` the same as `functionIdPattern` |
| Entry | function name | the function list by `function_id`, else the ID |
| | run link | `runHref(project, functionName, run_id)` from `src/functions/routes.ts`; without a known name, the run ID as text |
| | times | `at`, shown with `formatTime` and `formatUtc` from `src/audit-log/audit-events.ts` |
| Explain panel | every value | `log.explain`'s `RequestExplanation` |
| Hints | `Retry-After` wait | `OrvanoApiError.retryAfter`, 60 seconds when missing |
| | field messages | `OrvanoApiError.errors` (`field` names the query parameter) |
| | `detail`, `hint` | the problem answered |
| Time zone note | the zone's name | `Intl.DateTimeFormat().resolvedOptions().timeZone` |

### Key invariants

- Every page of one search sends the same parameters as its first page; only `cursor` changes.
- The console never sends `since` or `until` with a `request_id`, never in Live, and never a range it has not resolved.
- Search reads a page only when the person asks (a filter, **Load more**, **Refresh**, **Try again**), plus one `logs.busy` retry and one cursor restart; nothing retries a `429`.
- The follower restarts only on a change of its filters' text, never of an object's identity.
- One follower in the console (`src/logs/follow.ts`); the function Logs tab and the Logs page both use it.
- Tenant text (messages, fields, routes) is rendered only as text, control characters escaped.
- The address holds only the AC-3 filters.

### Security model

Read only: `log.list` and `log.explain` need the viewer role and the server checks every call (spec 0065 AC-5, spec 0067 AC-3); the console shows the page to every role and offers no change. Messages were redacted by `CredentialPatterns` before they were stored; the console adds no redaction of its own and renders them as text. The `q` filter is the person's own search text; the docs say not to search for secrets, since the address keeps it. No secret, token or key is read, shown or put in a URL.

### Configuration required

None: no setting, environment variable or credential.

### Critical test scenarios

- Happy path: the page opens with `Last hour`, newest first; the first `log.list` call carries `since`, `until` one hour apart, `order` absent or `desc`, `limit` 100; entries show with their words; **Load more** sends the same parameters plus the cursor, verifies **AC-1**, **AC-2**, **AC-4**, **AC-5**
- Filters and address: each filter changes the address and the call; a link with every filter reproduces the view; unknown values are dropped with a notice; a custom range with since after until runs no search, verifies **AC-2**, **AC-3**
- Request ID: setting it (typed or by **Show this request**) sends no `since` or `until`, shows the explain panel with the error's title, hint and docs link; a `404` shows the not yet note and Try again, verifies **AC-5**, **AC-7**
- Hints: `logs.range_too_wide`, `logs.search_too_broad`, `429` with `Retry-After` (Try again disabled until it passes), `logs.busy` retried once then shown, `pagination.cursor_invalid` restarting once, `request.validation_failed` on its filter, verifies **AC-8**
- Live: switching to Live polls `log.list` without `since`, `until`, `order` or `request_id`, appends new entries without repeats, pauses and resumes, stops on a hidden tab; Live is disabled with a request ID; switching back runs a search, verifies **AC-6**, **AC-9**
- One follower: the function Logs tab's tests pass unchanged, its **Open in Logs** link carries its filters, and a rerender with the same filters makes no extra reads, verifies **AC-9**, **AC-10**
- Sheet: **Details** opens every field, the run link goes to the function's Runs tab, focus returns, verifies **AC-5**
- Roles: a viewer sees the whole page with no change control, verifies **AC-11**
- Accessibility: axe passes in Search, Live, explain, hint and sheet states, in both themes for Search, verifies **AC-12**

## Build plan

Tracer bullet: a search from the address to the list first, then each strand thickened.

1. Move the follower to `src/logs/follow.ts` with a filter object, point the function Logs tab at it, its tests still green, satisfies **AC-9**
2. The tracer: `filters.ts` (address grammar and `logServices`), `search.ts` (the infinite `log.list` query with a resolved preset), the page replacing the stub with the time and order filters, the entry row and **Load more**, satisfies **AC-1**, **AC-3**, **AC-4**, **AC-5**
3. The filter bar in full: service, level, function (with `function.list`), request ID, search, Clear filters, the dropped value notice, the custom range with its zone note, satisfies **AC-2**, **AC-3**
4. The hints: AC-8's problems in search, page and explain reads, satisfies **AC-8**
5. The explain panel over `log.explain`, **Show this request**, satisfies **AC-7**
6. Live mode over the shared follower, the entry sheet, **Open in Logs** on the function tab, satisfies **AC-5**, **AC-6**, **AC-10**
7. Accessibility pass and the Playwright and axe tests with `tests/logs.ts`, the fixtures default and the shell stub list, satisfies **AC-11**, **AC-12**, **AC-13**
8. Close: the docs section and known gaps, `console/AGENTS.md` sync, satisfies **AC-14**

## Consequences

**Positive**:

- One place answers "what happened" across the API and functions, and a request ID turns into the cause and fix in one step.
- No server change, so the contract, SDKs and pinned lists stay as they are while two other features change them.
- One follower serves both the function tab and the project page, so a fix to following lands in both.
- Sites join by one entry in `logServices` once the server writes a `sites` service.

**Negative / tradeoffs**:

- A 24 hour text search on a busy project can time out (`logs.search_too_broad`); the page can only say so and suggest narrowing.
- Search is a snapshot: new entries show only after **Refresh** or in Live.
- Live polling costs up to 20 searches a minute of the caller's 60 per project, shared with any open function Logs tab and the CLI.
- The view stops at 1,000 entries; a longer read needs a narrower range or the CLI.

**Neutral**:

- The function select reads every page of `function.list`, the same read the functions area makes.

## Follow-up

- [ ] Feature 86 (project overview): link its error counts to this page with `level=error` (handover line in its scope row)
- [ ] Sites (M8): add `sites` to `logServices` when the server writes the service (handover through spec 0065's follow up)
