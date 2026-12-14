# 0071. Unified logs page: rationale

## Context

The console's Logs page is a stub. The design spec promises "unified search across API, functions and sites; filter by request id", and the server side exists: spec 0065 built the tenant log stream and its one bounded search, `log.list` (filters `since`, `until`, `service`, `level`, `request_id`, `function`, `q`, `order`, a cursor bound to every filter and to the resolved range); spec 0067 added `log.explain`, which turns one request ID into the request's logged call, the error catalog's entry for its code and its function lines. Spec 0068 built a function's live log on the functions console with a careful follow rule (a run's lines reach the stream when the run ends, up to five minutes late, so a naive "since the last entry" poll misses them).

Four forces shape the page. First, the search is bounded on purpose: 24 hours at most without a request ID, a 5 second statement timeout, 60 searches a minute per caller and project, 4 at once per process; the page has to show those limits as guidance, not as failures. Second, the cursor binds every filter and the resolved range, so the console must resolve a relative range once per search and send exactly the same parameters on every later page. Third, log messages are tenant text (function output) and must render as text only. Fourth, the parallel features 78 and 69 change the contract and the SDKs at the same time, so a server change here would mean a rebase race on every pinned list.

The feature is Alpha, in `console/` (Next.js static export, spec 0003), with the console's rules: WCAG AA in both themes, every call through the SDK, filters in the address.

## Options considered

### Option 1: Console only, Search and Live modes, shared follower, explain panel (chosen)

A page with a filter bar kept in the address; Search runs a bounded `log.list` with **Load more**; Live runs the functions console's follower, moved to a shared folder and given a filter object; a request ID also reads `log.explain`.

**Pros**:

- No server, contract or SDK change, so no pinned list churn beside features 78 and 69.
- One follower for the whole console; the hard follow rule of spec 0068 is reused, not rewritten.
- A request ID gives the cause and the fix from the server's own error catalog, not only raw lines.

**Cons**:

- Two modes to explain; Search is a snapshot until **Refresh**.
- Live polling spends the caller's search budget.

### Option 2: Search only

A filter bar and a paged result list, no live mode.

**Pros**:

- Smallest page; one state machine.

**Cons**:

- A developer testing their app wants to watch entries arrive; they would have to open each function's tab or the CLI, and the project's own API requests have no live view at all.

### Option 3: Live only, like the function tab, for the whole project

The function tab's view with more filters and no time range.

**Pros**:

- Reuses the most code.

**Cons**:

- Only the server's last hour: no "what happened at 3 a.m.", which is most of what a log search is for, and no paging through a range.

### Option 4: Add a server side follow or count operation first

A `log.follow` push operation, or counts per service for a summary bar.

**Pros**:

- Cheaper live updates; a histogram of errors.

**Cons**:

- A contract change with every pinned list while two other features change them; spec 0068 already chose polling for the same reason, and the counts belong to feature 86's usage counts.

## Rationale

Option 1 answers both jobs a logs page has: look back over a range (Search) and watch now (Live), and the request ID lookup is the feature's own promise ("filter by request id"), made more useful by `log.explain`. Every piece already exists on the server, so the console change stays small and safe beside the parallel features. Moving the follower instead of copying it keeps one implementation of a rule that took a spec to get right.

The design questions, answered from the settled design spec and the earlier specs (this feature ran autonomously; the parent session left only real product gaps for the person):

- **Paging "both ways"** (spec 0065's handover line): the cursor binds the order, so "both ways" means both orders: **Newest first** and **Oldest first**, each with **Load more**. A previous page button over a cursor stack was considered; with a list that only grows, scrolling back is the previous page.
- **Relative ranges**: resolved once per search to fixed `since` and `until` from the browser clock, as the audit log page does, because the cursor binds the resolved range; the server checks only the length, so a skewed clock shifts the window but never fails it. **Refresh** resolves again.
- **Request ID and time**: a request ID search sends no range, since the server then searches its whole retention by index; showing a time filter that does nothing would mislead, so it is disabled with a note.
- **Function filter by ID in the address**: the API takes the `fnc_` ID, and a deleted function's entries stay in the stream for days after its name is gone; the select shows names.
- **Entry details in a sheet from state**: no operation reads one entry by ID, so `?entry=` could not reopen a sheet after a reload.
- **A 1,000 entry view**: the same cap as the live view; past it a narrower search is the better tool.
- **Busy and rate limits**: the server asks for a 1 second wait on `logs.busy`, so one quiet retry is kind; a `429` is the person's own budget, so it is shown with its wait rather than retried behind their back.

## Cross check

A read only pass on another model (Sonnet) read the draft against the server code. Its fixes, all applied: a bad filter answers `400` `request.validation_failed` with field errors, not `422`; the cursor also binds the caller, so a restart after `pagination.cursor_invalid` keeps the shown entries until the new page lands; every page sends the same `limit`; the request ID check, the project source, the function list hook, the time formatters, the anchor in whole seconds and a missing `Retry-After` are named; TanStack's default retries and refetches are turned off so the search budget is spent only when the person asks; custom times and request IDs apply on a button, not per keystroke; the follower depends on its filters' text, not an object's identity, and `src/logs/` imports nothing from `src/functions/`; Live is disabled with a request ID, since the follow rule assumes the server's last hour; a missing catalog entry and `functions_truncated` are settled; the mode switch, the status line and the Details buttons' names are specified for screen readers.

## References

Project sources: [spec 0065](../0065-tenant-logs/index.md) (the stream and `log.list`), [spec 0067](../0067-mcp-full-tool-set/index.md) (`log.explain`), [spec 0068](../0068-functions-console/index.md) (the follower), [spec 0014](../0014-audit-log/index.md) (the audit log page's filters in the address and resolved range), `docs/design/spec.md` (Console, Logs).
