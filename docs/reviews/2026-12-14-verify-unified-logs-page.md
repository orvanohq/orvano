# Verify, unified logs page (feature 87, spec 0071), 2026-12-14

**Branch**: `claude/unified-logs-page-1ab809` (pushed as `feat/unified-logs-page`)
**Steps**: `docs/specs/0071-unified-logs-page/verify.md`
**Build approach**: Tracer Bullet. Run against the contributor AppHost (Postgres 17, `orvano`, the executor with the `orvano-dev` node22 runtime, the console dev server proxying `/v1`), driven in a real Chromium as the instance admin. The seed was a project `logs-verify` with a Node function `orders` that logs to stdout, writes to stderr on `/fail` and throws on `/crash`, called through `/fn` as a guest, plus a call to a missing function.

## /check verify unified logs page · PASS

**Every step in `verify.md` met live except the viewer step, after five focus fixes. The console suite (lint and every Playwright and axe test) passes with the fixes and their new assertions.**

### Search (AC-1 to AC-5)

- The rail's **Logs** opens "Logs · Orvano" with Search pressed and Time "Last hour". The real stream showed 30 entries, newest first: `api` entries with route, status, duration and `function.not_found`, and the function's stdout, stderr and run lines with the function's name as a link.
- The first read carried `since` and `until` one hour apart in whole seconds and `limit=100`, with no `order`. A call with `?token=ork_abc` showed only the route template, never the query.
- With 127 entries in range, **Load more** sent the same parameters plus `cursor`, appended 22 more (no repeats), and the list ended with "No more entries in last hour."
- Service, Level and Function changed the address with `router.replace` (no new history entry) and the next call under the API's names. The Function filter sends the `fnc_` ID, and `order=asc` read back as "Oldest first".
- `?service=bogus&level=loud&since=…` without a custom range showed one notice naming all three, and the call sent none of them.
- A custom range of four days showed the server's `logs.range_too_wide` detail and hint, tied to Time through `aria-describedby`; the From and To fields showed the address times in the browser's zone (America/Los_Angeles). A backwards range showed "The start must be before the end." and sent nothing. Applying 12:00 to 16:00 local sent `20:00Z` to `00:00Z` and showed the empty state.
- **Details** listed every field. The run link opened the run's sheet on the function's Runs tab, and Escape returned focus to the **Details** button with its ring.

### Request, Live and hints (AC-6 to AC-10)

- **Show this request** on the `/crash` call set `request_id`, disabled Time ("A request ID searches every kept day") and Live, sent no `since` or `until`, and showed the 9 entries of that request with the explain panel (call, status 500, 35 ms, caller). For the missing function call the panel showed "Function not found (function.not_found)", its description and hint, and **Read about this error** with `rel="noreferrer"`.
- A malformed `req_nope` showed "Use a request ID (req_ and 26 letters and digits)." with `aria-invalid` and no call. A well formed unknown ID showed "No entry for this request in the kept days yet" with **Try again**.
- **Open in Logs** on the function's Logs tab opened `?function=fnc_…&live=1`. A new `/fn` call reached Live within a few seconds, oldest at the top. **Pause** stopped every read for 8 seconds (status "Paused"), **Resume** read at once, and focus stayed on the toggle.
- After 59 searches in a minute, **Refresh** showed "Too many log searches", "Wait 34 seconds, then try again." and a disabled **Try again**. Exactly one `429` was sent and nothing retried by itself; after the wait **Try again** enabled and read again.
- No `localStorage` or `sessionStorage` key was written; the address held only the filters.

### Keyboard and themes (AC-12)

- Tab order: Mode, Time, Service, Level, Function, Order, Request ID, Show request, Search messages, Search, Clear filters, Refresh, then each row's function link, copy, Show this request and Details. Each showed its focus style. Light and dark both read well.

### Found and fixed during verify

All five were the same WCAG 2.4.3 problem: a control that disappears or remounts after it is used dropped focus to the page body.

- **Show this request** replaces its own row. Focus now moves to the request's explain panel (a labelled region, `tabindex="-1"`), only when the request changed.
- **Load more** leaves when the last page, or the view's 1,000 entry cap, arrives. Focus now moves to the note in its place ("No more entries in …" or "The view keeps 1,000 entries …"). The button also uses `aria-disabled` while it loads, since a disabled button drops focus too.
- The Request ID and message search forms were keyed by their value, so applying one remounted the form. They now take a new value from the address without a remount, so focus stays on the field or button that applied it.
- **Apply range** had the same problem twice: the form was keyed by the range, and resetting the "Custom chosen" state on apply unmounted it for one render while the address caught up. Both are gone.
- **Clear request** and **Clear filters** leave with their values. Clear request now returns focus to the Request ID field, and Clear filters moves focus to the first filter that stays enabled (Time, or Service).

`tests/logs.spec.ts` now asserts each of these focus targets.

### Not covered live

- **Viewer** (AC-11): not signed in as a viewer here. The page has no change control for any role, the server marks `log.list` and `log.explain` viewer and up (`RoleCoverageTests`), and the mocked test "a viewer reads the whole page" covers the console side.
- **Hidden tab** (AC-6): not switched in this browser pane; the follower is the one feature 61 verified, and its mocked test covers it.
- `logs.busy`, `logs.search_too_broad` and `pagination.cursor_invalid` need server load or a session change to happen for real; their mocked tests cover them.
- **A request searched before its flush** (AC-7): the "not yet" note and **Try again** were seen with a well formed unknown ID; catching a real request inside its one second flush window was not attempted. The mocked test "a request not found yet says so and offers Try again" covers the retry.
