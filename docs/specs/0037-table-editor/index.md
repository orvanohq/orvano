# 0037. Table editor: a Rows tab with a paged grid, filter and sort chips, and a row sheet over the management row twins

**Date**: 2026-12-09
**Status**: In Progress

## Summary

This spec builds the table editor, the console screen where a project member browses and changes a table's rows. Opening a table now lands on a new Rows tab: a grid of the table's rows with filter and sort chips, paging and an exact row count; clicking a row opens a side sheet to edit it, "Insert row" opens the same sheet empty, and selected rows can be deleted. Relation cells show a readable value from the related row and enum cells show a badge. Everything reads and writes through the Rows API's management twins (spec 0032), where members skip the table's rules (viewers read, developers change). The only server change is one small read only endpoint that gives every table's estimated row count in one call, for the table panel.

## Requirements

**User stories**:

- As a developer, I want to open a table and see its rows in a dense grid, so that I can check my app's data at a glance.
- As a developer, I want to filter, sort and page the rows, so that I can find the rows I care about in a big table.
- As a developer, I want to insert, edit and delete rows from the console, so that I can fix data without writing code or holding a server key.
- As a developer, I want relation cells to show the related row's name and enum cells to show their value as a badge, so that the grid reads like my data, not like IDs.
- As a developer, I want a rough row count beside every table, so that I know which tables are big before I open them.
- As a viewer, I want to browse and filter rows without being offered changes I cannot make.

**Acceptance criteria**:

- **AC-1**: Rows is the first tab of every table (`databaseTabs`: Rows, Schema, Permissions, Indexes). Its route is the Database landing route `/console/project/database/` with `?table=`: without `table` the route shows the landing table list (spec 0034, AC-2), with `table` it shows the Rows tab inside `TablePage` (heading, table actions, tab strip, "Table not found" for an unknown or malformed name). A client component, `DatabaseRoute`, reads `table` with `useSearchParams` (inside Suspense) and renders the landing without it and the Rows tab with it; `TablePage` keeps its "no `table` replaces the address with the landing" effect for the Schema, Permissions and Indexes routes, and on the Rows tab it never fires (the Rows tab renders only with a `table`). The tab strip only renders with a table, so the existing `tab.route === path` test marks Rows current exactly when a `table` is given. The table panel's table links and the landing's table links open the Rows tab. Renaming a table from the Rows tab keeps the person on the Rows tab under the new name; dropping it lands on the landing page (spec 0034, AC-6). The route's `<title>` stays "Database" (one static route serves both; `databaseNav.rows` borrows the Database entry's title and adds none of its own, and `subNav` and `isCurrent` treat its route as the Database route itself). The header holds "Add column" (the Schema tab's dialog, developers) and "Insert row" (the primary button, developers), as the mockup shows.
- **AC-2**: The table panel shows each table's estimated row count from `schema.stats` beside its name (right aligned, tabular figures): below 10,000 as digits with separators ("8,931"), from 10,000 in `Intl.NumberFormat("en", { notation: "compact" })` form ("12K", "1M", "3.4M"), each with screen reader text "about <n> rows" in full digits. Under the list a caption says "Row counts are estimates." The landing table gains a "Rows" column with the same estimate. While `schema.stats` loads, and when it fails, no counts show and nothing else changes (no error state: the panel stays usable). The estimates are fetched again after every row change made in the console (a migration apply already invalidates them, _Data model_).
- **AC-3**: `GET /v1/db/schema/stats` (`schema.stats`, tagged `management`, `.RequiresRole(Viewer)`, `.AllowsAgents(ApiScopes.DatabaseRead)`, `.RequiresProject()`) answers `200` `SchemaStats` `{ "tables": [ { "name": "<table>", "row_estimate": <integer> } ] }` with `Cache-Control: no-store`: every table of the project's schema document exactly once, in the document's order (the order `schema.get` answers), with `row_estimate` the table's live row estimate from Postgres statistics (`pg_stat_user_tables.n_live_tup` for the project's schema), `0` when Postgres holds no statistics row for it. A project with no tables answers `{ "tables": [] }`. It reads no row and writes no event, audit row or log line with a table's contents; as a `GET` it takes neither `Idempotency-Key` nor `Orvano-Dry-Run`. It never answers a table of another project (the statistics query filters by the project's own schema name, and only names in the document are answered, so a view or another relation of the same schema never shows). A missing project answers as every `RequiresProject` endpoint does. It joins the agent operation lists in `AgentTokenScenarioTests` and `ContractDocumentTests` and gets a `ContractCases` row; as a `management` endpoint it carries no scope mark (`ScopeCoverageTests` is not involved).
- **AC-4**: The grid reads the current page with `table_row.list(table, { select, limit, filter?, sort?, cursor? })`. Columns show in this order: `id`, the user columns in schema order, then `owner_id`, `created_at`, `updated_at`. Each header shows the column name and, muted, its type as the Schema tab names it (`uuid`, `text`, `integer`, `decimal`, `boolean`, `datetime`, `json`, `enum`, `file`, and `→ <target>` for a relation). The grid is a `table` with a visually hidden caption "Rows of <table>", inside a labelled region that scrolls on both axes and is reachable by keyboard; header cells stay visible while the region scrolls down. The `id` cell holds a button named "Open row <id>" (full ID) that opens the row sheet (AC-10); a mouse click anywhere on a row but its checkbox does the same. Developers and admins see a checkbox per row ("Select row <id>") and a header checkbox ("Select all rows on this page", mixed when some are).
- **AC-5**: Cells render by column type, never colour alone, and never more than one line (longer text is cut visually with an ellipsis while the full text stays in the cell for screen readers). Values are the API's wire values as the SDK parsed them; an `integer` past ±9,007,199,254,740,991 is rounded by the browser's JSON parser and shows rounded (spec 0032 documents this), and the sheet never sends a field the person did not change, so such a value is never written back rounded:

  | Type | Cell |
  |---|---|
  | `text` | The text, newlines shown as spaces; an empty string shows `""` muted in mono |
  | `integer`, `decimal` | Right aligned, tabular figures, the value as answered (a decimal is the API's string) |
  | `boolean` | A check icon with the visible word `true`, or a dash icon with `false` |
  | `datetime`, `created_at`, `updated_at` | The wire string (UTC, six fraction digits) shown as local time in the audit log's format (`formatTime`) inside `<time dateTime>` with the UTC time (`formatUtc`) as its title; a value `Date` cannot show (a year before 100) shows the wire string as it is |
  | `json` | The compact JSON text in mono |
  | `enum` | A badge (brand subtle background, brand ink text) with the value |
  | `relation` | AC-6 |
  | `id`, `file` | The UUID in mono |
  | `owner_id` | The `usr_` ID in mono |

  A `null` shows `NULL` muted in mono for every type.
- **AC-6**: A relation cell shows the related row's display value in a neutral chip. The display column of a target table is, among its user columns in schema order: the first `text` column holding a single column unique index alone; else the first required `text` column; else the first `text` column; else `id`. The grid's `select` is `*` plus one keyed expansion `<key>:<column>(id,<display>)` per relation column whose target's display column is not `id`, for the first 10 such columns in schema order (the API's limit); `<key>` is `ref_<column>` cut to 60 characters, then, while it names a column of the table or another key, the shortest of `_2`, `_3`, … appended that makes it free (so it never passes 63 characters and always matches `^[a-z][a-z0-9_]{0,62}$`). When the whole `select` would pass the API's 2,048 characters, expansions are dropped from the last one until it fits. A display column that no longer exists (the schema moved) makes the list answer `db.column_not_found` or `db.schema_changed`, handled by AC-17's schema refetch. A relation column without an expansion (display `id`, or past the tenth) shows the UUID in mono in the chip. A non null relation whose expansion answers `null` (the target row is gone) shows the UUID. The chip's accessible text is the display value; its title holds the related row's ID.
- **AC-7**: Paging. The page size is 50 by default, with a "Rows per page" select of 25, 50 and 100. "Next" sends the page's `next_cursor` and is disabled when it is `null`; "Previous" goes back through the cursors of the pages already seen (kept in the page's state) and is disabled on the first page. Changing the table, the filter, the sort or the page size starts again at the first page. The range shows above the grid as "1–50 of 1,204 rows", the total from `table_row.count(table, { filter })` with the grid's filter; while the count loads or when it fails the range shows without a total ("Rows 1–50"); an empty page shows "0 rows". After paging, a polite status region announces the new range and focus stays on the pressed button: Previous and Next use `aria-disabled` (not `disabled`) so a button that just became unavailable keeps focus, and pressing it then does nothing. While the next page loads the current one stays on screen (`placeholderData: keepPreviousData`), so the grid never unmounts. When a change leaves the current page empty (the last rows of the last page deleted), the grid goes back one page, at most once per change, and on the first page shows the empty state. A `pagination.cursor_invalid` answer on a page past the first (the schema moved, so `select` changed) starts again at the first page with the notice "The rows changed, so the grid went back to the first page."
- **AC-8**: Filters. Each condition shows as a chip ("published is true", "title contains leek", "views ≥ 10", "cuisine is one of French, Thai", "author_id is empty") with a remove button named "Remove filter <chip text>". "+ Filter" opens a popover with a column select, an operator select offering only what the column's type allows (_Filter operators_), and a value input that fits the type (AC-13's inputs; `is one of` for an enum is a checkbox list of its values; `is empty` and `is not empty` take no value); "Add filter" checks the value as AC-13 does and adds the chip. "Clear filters" removes them all. At most 20 conditions: "+ Filter" is disabled at 20, and "Add filter" refuses (on the value field) a condition that would make the string longer than 4,096 characters. The conditions build the API's `filter` string joined by `,`: `<column>.<op>."<value>"` with `\"` and `\\` escaped in the value, `<column>.in.("<a>","<b>")` for `is one of`, and the bare `<column>.is_null.true` or `.is_null.false`. The address holds `filter` through `URLSearchParams` (which encodes `+`, `,` and `"`), and its decoded value equals the string sent, so a reload or a shared link shows the same rows; the console parses it back into chips with the grammar of spec 0032 AC-9, accepting bare values too (`published.eq.true` from a hand written link shows as "published is true"). The parser never repairs a value: a datetime whose `+` arrived as a space is sent as it is and the server's refusal shows per AC-17. A quoted empty value (`title.eq.""`, only reachable from the address) shows as `title is ""`. A `filter` in the address that does not parse is dropped from the address (replace, no history entry) and a notice says "The filter in the address could not be read and was cleared."
- **AC-9**: Sort. The "Sort" button shows the current order ("Sort: created_at ↓", or "Sort: none" for the default `id` order) and opens a popover with a column select (every column but `json` ones), a direction (Ascending, Descending) and "Clear sort". The grid sends one sort key (`created_at` or `-created_at`) and the sort sits in the address as `sort`. A `sort` in the address with up to 3 keys is sent as given and the button lists each key ("Sort: status ↑, created_at ↓"); one that does not fit the grammar of spec 0032 AC-11 is dropped like a bad filter. The header of the first sort key carries `aria-sort` (`ascending` or `descending`).
- **AC-10**: The row sheet opens from the grid and by address: `?row=<uuid>` (a side sheet, as the audit log's `?event=`). It reads the row with `table_row.get(table, id, { select })` (the grid's `select`), showing a loading state, and "Row not found" (with the ID) for a `404` `db.row_not_found` or a value that is not a UUID. Its title is "Row" with the ID in mono below; its description names the table. The read only system fields (`id` with a copy button, `created_at`, `updated_at`) show at the top. A viewer sees every column as a read only list of names and values (AC-5's rendering, relations with their display value). On open, focus moves to the first editable field (a viewer: the sheet's Close button). The sheet scrolls on its own, with its buttons in a footer that stays in view. `row` is independent of the page: it survives a filter, sort or page change. Closing the sheet removes `row` from the address and, through `onCloseAutoFocus` (with the default prevented), focuses the open button of the row with that ID found again in the grid after any refetch, or the page heading when the row is not on the page (a deep link, a deleted row).
- **AC-11**: "Insert row" opens the same sheet empty, titled "Insert row": one field per user column in schema order (AC-13) plus `owner_id` (optional, a `usr_` ID). Required columns with no default are marked "Required"; a column with a default shows "Default: <default>" (spec 0034's _Defaults_ rendering) as its help text. An empty field is left out of the body, so the column takes its default or `NULL`. "Insert" validates every field (AC-13), sends `table_row.create(table, body, { select })`, and on `201` closes the sheet, shows "Row inserted." in the page's status region, and refetches the page, the count and the estimates; focus returns to "Insert row". The button is disabled while the request runs.
- **AC-12**: For a developer the row sheet is a form with the same fields as AC-11, filled with the row's values. "Save" is disabled until a field differs from the value the sheet loaded, and sends `table_row.update(table, id, body, { select })` with only the changed fields: a cleared field sends `null`. On `200` the sheet closes, "Row saved." shows in the status region, the page and the count are refetched, and focus returns to the row's open button. The sheet works on the row as it was loaded; a refetch while it is open does not change its fields.
- **AC-13**: Field inputs by column type (each with a label, the column name in mono, and its errors on the field):

  | Type | Input | Checked before sending | Sent as |
  |---|---|---|---|
  | `text` | Text area (grows to 6 lines) | No `\u0000` | The string |
  | `integer` | Text field (`inputMode="numeric"`) | A whole number within ±9,007,199,254,740,991 | A JSON number |
  | `decimal` | Text field | `^-?[0-9]{1,1000}(\.[0-9]{1,1000})?$` | The string |
  | `boolean` | Select: True, False (and None when optional) | | `true`, `false` or `null` |
  | `datetime` | Text field taking ISO 8601 with an offset or `Z` (spec 0034's rule), with a "Now" button filling the current time | Parses, years 0001 to 9999 | The string |
  | `json` | Mono text area | Parses as JSON, no `\u0000` | The parsed value |
  | `enum` | Select of the column's values (and None when optional) | | The value |
  | `relation` | The relation picker (AC-14) | | The target row's ID |
  | `file` | Text field | A UUID | The string |
  | `owner_id` | Text field | `userIdPattern` | The `usr_` ID |

  A required column with no default refuses an empty value on insert ("Required"); on edit, clearing a required column is refused the same way. An empty text field means "no value" (leave out on insert, `null` on edit); the empty string cannot be entered here.
- **AC-14**: The relation picker is a combobox (shadcn Command in a Popover): it shows the chosen row's display value (or "None"), and its search field asks the target table with `table_row.list(target, { filter, select: "id,<display>", sort: "<display>", limit: 10 })`, debounced by 250 ms, where `filter` is `<display>.contains."<typed>"`, or `id.eq."<typed>"` when the typed text is a UUID (the only search when the display column is `id`). Each option shows the display value and the short ID; "None" is offered first for an optional column. While searching it shows "Searching…", with no match "No rows match", and on an error "The search failed."
- **AC-15**: Server answers in the sheet. `request.validation_failed` entries whose `field` equals a column name (`owner_id` included; single row bodies name the column alone, spec 0032 AC-3) show on that field, with the entry's `detail`; any other entry, `request.unknown_field` and `request.invalid` show in an alert at the top of the sheet with each detail. `db.relation_not_found` shows on its field ("No row in <target> has this ID"). `db.unique_violation` shows in the alert ("Another row already has this <columns>") and marks those fields. `db.schema_changed` refetches the schema and says the table changed and to check the fields and try again. `db.row_locked` says another change holds the row and to try again. `db.row_not_found` on save says the row no longer exists, refetches the page and keeps the sheet open with only "Close". Any other problem shows its title and hint in the alert. The sheet stays open on every error, with the person's input kept.
- **AC-16**: Delete. In the sheet, developers see "Delete row", which asks in a confirm dialog ("Delete this row? This cannot be undone.") and sends `table_row.delete`. With rows selected, a bar above the grid shows "<n> selected" with "Delete" and "Clear selection"; Delete asks "Delete <n> rows? This cannot be undone." and sends one `table_row.delete` per row, one after another, in grid order. While it runs the dialog shows "Deleting <i> of <n>…", its buttons, Escape and the overlay do nothing, and there is no cancel. A failure does not stop the run: afterwards the dialog closes and the page says "Deleted <k> rows." in the status region, or, when some failed, an alert "Deleted <k> of <n> rows." listing each failed row's ID with its problem's detail (`db.row_referenced` names the referencing table and column; a `429` shows "Too many requests; try again in <n> seconds" from `retryAfter`; an already missing row, `db.row_not_found`, counts as deleted). Focus moves to the page heading (the selected rows are gone). The page, the count and the estimates are refetched and the selection is cleared. Selection holds only rows of the current page and is cleared when the page, filter, sort, page size or table changes, and after every row change refetches the page.
- **AC-17**: States. Loading shows skeleton rows under the real header. A table with no rows shows "No rows yet" (with "Insert row" for developers); a filter that matches nothing shows "No rows match" with "Clear filters". A failed list shows the problem's title and hint with "Try again"; a `400` from the filter or sort (`db.column_not_found`, `request.validation_failed` on `filter` or `sort`) shows "The filter or sort could not be used", the hint, and "Clear filters and sort" (`pagination.cursor_invalid` is AC-7's); `db.query_timeout` shows its hint (narrow the filter or add an index) with "Try again"; `db.schema_changed` refetches the schema and the rows once. A row sheet that fails to load shows the problem with "Try again".
- **AC-18**: Access. Members reach rows only through the management twins, where they skip the table's rules (spec 0032 AC-19): every row of the table shows, whatever the Permissions tab says. The Rows tab says so under the toolbar ("You see every row. Project members skip this table's rules; app users see only what the Permissions tab allows.") with a link to the Permissions tab. A viewer sees the grid, filters, sort, paging and the read only sheet, and no checkboxes, "Insert row", "Add column", "Table actions", "Delete" or "Save"; `TablePage` takes the read access note's text from the tab (a prop), and on the Rows tab it reads "You have read access. Developers and admins change rows and the schema." A viewer sees it above the bypass note, both shown. Developers and admins see every control; `owner_id` is editable for them (the twins let a bypass caller set it). A `403` is handled by the console transport (spec 0011).
- **AC-19**: The Rows tab matches the design system and the `TableEditor` mockup (table panel with counts, mono heading with "Database" above, Add column and Insert row, the tab strip, the filter chips, "+ Filter" and the Sort button on one line with the range at the right, dense 36 pixel rows with borders, Previous and Next under the grid; rows highlight on hover; there is no column menu, column resizing or column hiding, which the mockup does not show), uses only token colours, truncates a long header (`→ <target>`) with its full text available to screen readers, and meets WCAG AA: every control has a label, focus is visible and returns as the console rules say, status and errors are announced, nothing relies on colour alone. The console Playwright suite runs axe in light and dark on the Rows tab with rows of every type, with the filter popover open, the sort popover open, the row sheet (edit and insert, with a field error), the relation picker open, the delete confirm dialog, and the empty state, with no WCAG A or AA violations.
- **AC-20**: Close. `contract/` gains `schema.stats` with its contract case and the `SchemaStats` and `TableStats` schemas, `contract export --check` passes, the SDKs are regenerated (`@orvano/management` gains `schema.stats`) and `generate --check` passes. The docs page `/docs/database/rows/` gains an "In the console" section (the Rows tab, filters, sort, paging, the row sheet, delete, members skip rules), and `/docs/database/tables-and-migrations/` says the panel's counts are estimates from `schema.stats`. The console Playwright suite covers AC-1 to AC-18 against mocked answers.

## Decision

**Chosen option**: Option 1: a Rows tab on the landing route with a read only `table` grid, filter and sort kept in the address as the API's own strings, keyset paging with an exact count, and one side sheet for viewing, inserting and editing a row; plus one new `schema.stats` endpoint for the panel's estimated counts.

The grid is a plain table, not an editable spreadsheet grid: every change goes through the row sheet, which is simpler to make accessible and handles long text, JSON and relations well. The grid builds the same `filter`, `sort` and `select` strings an app sends, so what the console shows is what the API answers.

**Implementation skills**: `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) · `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`)

Calls made here (the engineer's picks first, then the rest, each with its runner up):

- **Estimated counts from one new endpoint** (engineer's pick): `schema.stats` answers every table's `n_live_tup` in one cheap read, so a 500 table project costs one request, not 500 scans against a 600 a minute session limit. The open table still shows an exact count from `table_row.count`. Runner up: one `table_row.count` per table, exact but a full scan each.
- **A row side sheet for insert and edit** (engineer's pick), inline cell editing deferred. Runner up: inline cells plus the sheet, much more work to meet WCAG AA as an ARIA grid.
- **A search picker for relations** (engineer's pick), searching the target's display column. Runner up: paste the ID.
- **Members skip rules, as spec 0032 set**: the console calls only the management twins, so a member sees and changes every row; viewers read, developers change; the tab says so and links to the Permissions tab. A "view as an app user" preview (running the grid under a chosen user's rules) is deferred: it needs a new way to act as a user that no spec has. Runner up: call the client endpoints with the member's session, which spec 0030 refuses (a session cookie is never read there, so the member would be a guest).
- **`schema.stats` lives at `/v1/db/schema/stats`**: `schema` is a reserved table name (spec 0028), so the path cannot collide with a table or a row route, while `/v1/db/tables/stats` would be `table.get` for a table named `stats`. Runner up: an extra field on `schema.get`, which mixes live statistics into the versioned schema document that typed models (37) read.
- **`n_live_tup` as the estimate**: kept current by Postgres within about a second of each commit and needs no `ANALYZE`, where `pg_class.reltuples` is `-1` until the first vacuum or analyze and stays stale after a big delete. It resets to 0 after a crash until autovacuum runs; the console calls the numbers estimates. Runner up: `reltuples`.
- **The Rows tab on the landing route** (spec 0034's hand over): `/project/database/` with `?table=` is the grid, without it the list. Runner up: a `rows/` sub route, which leaves the landing with `?table=` meaning nothing.
- **Filter and sort in the address as the API's strings**: a link or reload shows the same rows, the console needs one small parser of spec 0032's grammar to rebuild the chips, and the string is exactly what is sent. Runner up: chips as JSON in the address, a second format to keep in step.
- **Every filter value quoted**: the grammar's quoting is always valid, so a value with a comma, a bracket or a quote needs no special case. Runner up: bare values when safe, two code paths.
- **One sort key from the console**, up to 3 accepted from the address: one key covers the screen; the API's three are kept for links. Runner up: a multi key sort editor.
- **Default order `id` ascending** (spec 0032's default, roughly creation order). Runner up: newest first, which the mockup shows only as a chosen sort.
- **Page size 50 with 25, 50, 100**: dense rows fill a screen at 50; 200 (the API maximum) makes the grid slow to render with 100 columns. Runner up: a fixed 50.
- **Previous by a cursor stack** in the page state, not in the address: keyset paging has no page numbers, and a stack is exact for the pages seen. Runner up: page cursors in the address, which go invalid as soon as the filter changes.
- **Display column by a fixed rule**, not a stored setting: no schema change and no setting to explain; a table without a text column shows IDs. Runner up: a per relation display setting, which needs a new schema field.
- **Expansion keys `ref_<column>`**, made unique against the table's columns, since the API refuses a key that repeats a field. Runner up: the default key (the column without `_id`), which collides with a column of that name.
- **Only changed fields on save, a cleared field sends `null`**: PATCH merges (spec 0032 AC-6), so an untouched column never moves. Runner up: send the whole row, which overwrites a change made meanwhile to another column.
- **No optimistic concurrency**: the API has no `If-Match` yet (deferred in spec 0032); the last save wins, column by column. Runner up: compare `updated_at` before saving, which needs a server change for a race the console rarely meets.
- **Delete selected rows one request at a time**: there is no bulk delete endpoint, a page holds at most 100 rows, and a partial failure is reported per row. Runner up: a new bulk delete endpoint, server work for a rare action.
- **Insert never offers the empty string**: an empty field means "no value", as spec 0034 decided for defaults. Runner up: a per field "empty string" toggle, a control most never need.
- **Datetime as ISO text with "Now"**, as spec 0034's defaults: keeps the offset and the microseconds a `datetime-local` input drops. Runner up: `datetime-local`, friendlier but lossy.
- **Integers within JavaScript's safe range only**, as spec 0034: a larger value would be rounded silently by JSON in the browser. Runner up: send integers as strings, which the API refuses (spec 0032 AC-3).
- **No unsaved change prompt**: closing the sheet discards its fields, as every console dialog does. Runner up: a "Discard changes?" prompt.
- **The sheet always reads the row with `table_row.get`**, even when opened from the grid: it works the same for a deep link and shows the latest values. Runner up: reuse the grid's row, stale by up to a page load.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0032, handed to 33 | Done: the grid uses the `table_row.*` twins (members skip rules) and builds the same `filter`, `sort` and `select` strings |
| Spec 0034, handed to 33 | Done: Rows is the first tab at `/project/database/?table=`, the panel and landing links open it, counts join the panel (as estimates, from `schema.stats`), "Add column" reuses the Schema tab's dialog |
| Spec 0028, API | Adds `schema.stats` (`GET /v1/db/schema/stats`) beside `schema.get` |
| `docs/design/spec.md`, Database console | The table editor edits rows in a side sheet; inline cell editing is deferred |
| `docs/scope/database.md` | Row 33 links this spec; Deferred gains "Inline cell editing in the grid", "CSV import and export", "View rows as an app user", "Saved grid views and column choices", "A bulk delete endpoint" |
| `console/AGENTS.md` | The Rows tab files in the `src/database/` row and the grid's patterns. For `/sync` |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Database/Schema/SchemaEndpoints.cs` | `schema.stats` mapped beside `schema.get`, its handler |
| `server/src/Modules/Orvano.Modules.Database/Schema/SchemaStats.cs` | The `SchemaStats` and `TableStats` bodies (XML docs), the statistics query |
| `server/tests/Orvano.IntegrationTests/` | `DbSchemaStatsTests` (estimates reach the inserted count, document order, another project never appears, roles and agents); a `ContractCases` row; `schema.stats` in the agent operation lists of `AgentTokenScenarioTests` and `ContractDocumentTests` |
| `contract/`, `sdks/` | Regenerated |
| `console/src/shell/nav.ts` | `databaseNav.rows` (route `/project/database/`) first in `databaseTabs`; `subNav` unchanged in meaning |
| `console/src/app/(console)/project/database/page.tsx` | Renders the landing without `table`, the Rows tab with it |
| `console/src/database/table-panel.tsx`, `landing.tsx`, `table-page.tsx` | Links to Rows, the estimates, the Rows tab's `aria-current` rule, the note's text by tab |
| `console/src/database/stats.ts` | The `schema.stats` query (`useTableStats`), `formatEstimate` |
| `console/src/database/rows/` | `rows-tab.tsx` (toolbar, grid, paging, selection bar), `rows.ts` (queries, keys, `gridSelect`, `displayColumn`, the cursor stack), `filter.ts` (operators per type, chip text, building and parsing `filter` and `sort`), `filter-popover.tsx`, `sort-popover.tsx`, `cells.tsx` (AC-5 and AC-6), `row-sheet.tsx` (view, insert, edit, delete), `row-fields.tsx` (AC-13 inputs and their Zod rules), `relation-picker.tsx`, `delete-rows.ts` (the sequential delete and its report), `row-errors.ts` (AC-15 mapping) |
| `console/src/components/ui/command.tsx` | `shadcn add command`, adjusted to the tokens |
| `console/tests/` | `fixtures.ts` (a default `GET /v1/db/schema/stats`, empty rows pages, sample rows of every type, `row()` builder), `database-rows.spec.ts`, `database-row-sheet.spec.ts`, `a11y.spec.ts` (the Rows tab states and open parts); the landing and panel tests for links and counts |
| `website/src/content/docs/docs/database/rows.mdx`, `tables-and-migrations.mdx` | "In the console" section; the estimates line |

### Data model

No stored data and no migration. The server reads Postgres statistics; the console holds:

| Thing | Shape | Lives in |
|---|---|---|
| Estimates | `SchemaStats` | TanStack Query, key `[...databaseKey(project), "stats"]`, `staleTime` 30 seconds |
| A page of rows | `Page<DbRow>` | Key `[...rowsKey(project, table), "list", { filter, sort, select, limit, cursor }]` |
| The count | `DbRowCount` | Key `[...rowsKey(project, table), "count", filter]` |
| One row | `DbRow` | Key `[...rowsKey(project, table), "row", id]` |
| Cursor stack | `(string \| undefined)[]`, index 0 is the first page | The Rows tab's state, reset by its key (table, filter, sort, size) |
| Selection | `Set<string>` of row IDs | The Rows tab's state |
| Filter, sort, open row | `filter`, `sort`, `row` | The address |

The Rows tab's inner component is keyed by `` `${table}|${filter}|${sort}|${size}` ``, so changing any of them remounts it and clears the cursor stack and the selection; the address's `row` is outside that key. The list query uses `placeholderData: keepPreviousData` and the default `staleTime` of 0 (Previous shows the cached page and refetches it); the count query uses `retry: false` and `staleTime` 30 seconds, and both pass TanStack's `signal` so a superseded request is cancelled. `rowsKey(project, table)` is `[...databaseKey(project), "rows", table]` (the `"rows"` segment keeps a table named `stats` or `schema` from meeting the other keys), so a migration apply, which already invalidates everything under `databaseKey(project)` (spec 0034), refetches the rows and the estimates too. Every row change invalidates `rowsKey(project, table)` and the stats key.

`SchemaStats` (contract schema, `Orvano.Wire` style XML docs on the server body):

| Field | Type | Meaning |
|---|---|---|
| `tables` | `TableStats[]` | Every table, in schema document order |
| `tables[].name` | string | The table name |
| `tables[].row_estimate` | integer, at least 0 | Postgres's live row estimate |

### Filter operators

Operators the "+ Filter" popover offers per column type (each maps to spec 0032's ops; `is empty` is `is_null.true`, `is not empty` `is_null.false`):

| Column type | Operators (chip words) |
|---|---|
| `text` | is (`eq`), is not (`neq`), contains (`contains`), is empty, is not empty |
| `integer`, `decimal`, `datetime`, `created_at`, `updated_at` | = (`eq`), ≠ (`neq`), > (`gt`), ≥ (`gte`), < (`lt`), ≤ (`lte`), is empty, is not empty |
| `boolean` | is true (`eq."true"`), is false (`eq."false"`), is empty, is not empty |
| `enum` | is, is not, is one of (`in`), is empty, is not empty |
| `relation`, `file`, `id` | is, is not, is empty, is not empty (value: a UUID; a relation also takes the picker of AC-14) |
| `owner_id` | is, is not, is empty, is not empty (value: a `usr_` ID) |
| `json` | is empty, is not empty |

A chip reads `<column> <operator words> <value>` (a relation shows the display value picked, else the UUID; a datetime the local time). A chip parsed from the address whose column or operator the table no longer has still shows (as `<column>.<op>.<value>`) and is sent; the server's answer then shows per AC-17.

### Flows

**Open a table**: the panel link goes to `/project/database/?project=…&table=posts`. The page reads `schema.get` (cached), finds the table, builds `select` (AC-6) and, in parallel, the list (first page) and the count. `schema.stats` loads with the panel.

**Filter**: Add filter appends a condition, builds the string, replaces `filter` in the address (a history entry, so Back undoes a filter), which changes the query key and resets the cursor stack and selection.

**Page**: Next pushes `next_cursor` onto the stack and reads that page; Previous pops. The count is not read again on paging (its key does not hold the cursor).

**Open a row**: the open button pushes `row=<id>` into the address; the sheet reads `table_row.get`; closing replaces the address without `row` and focuses the opener (found by the row ID) or the heading.

**Insert, save, delete**: as AC-11, AC-12 and AC-16. After each success: invalidate the table's row keys and the stats key; the status region speaks the outcome.

### API surface

New:

| Name | Method and path | Role and marks | Inputs | Success | Errors |
|---|---|---|---|---|---|
| `schema.stats` | `GET /v1/db/schema/stats` | `management`, `.RequiresRole(Viewer)`, `.AllowsAgents(ApiScopes.DatabaseRead)`, `.RequiresProject()` | `Orvano-Project` | `200` `SchemaStats`, `Cache-Control: no-store` | `401`, `403` `auth.role_required`, `auth.scope_required`, `project.required`, `project.not_found`, `project.mismatch` |

It is mapped in the same `management` `db` group as `schema.get`, in `SchemaEndpoints.MapSchema`, and reads the way `schema.get` does: one app login connection and transaction from `NpgsqlDataSource`, `DbMetaSql.UseProjectAsync`, then `SchemaStore.ReadAsync` for the document. When the document has no tables (version 0, which is also what an unprovisioned project reads) it answers `{ "tables": [] }` without another statement. Otherwise, in the same transaction, it runs `SELECT relname, n_live_tup FROM pg_catalog.pg_stat_user_tables WHERE schemaname = $1` with `ProjectSchema`'s name for the project as a parameter. This reads Postgres's statistics catalog, which every login may read, and no row of a project table, so it is catalog SQL and not tenant SQL: it does not open `ICallerDatabase` (as `schema.get` does not). It answers the document's tables in order, `0` for a name with no statistics row, and ignores statistics rows for names not in the document.

Used (spec 0032 and spec 0028), each with `{ project }`:

| Operation | Used by | Role |
|---|---|---|
| `schema.get` | Every page | viewer |
| `table_row.list` | The grid, the relation picker | viewer |
| `table_row.count` | The range | viewer |
| `table_row.get` | The row sheet | viewer |
| `table_row.create` | Insert | developer |
| `table_row.update` | Save | developer |
| `table_row.delete` | Delete, delete selected | developer |
| `migration.*` | Add column and the table actions (spec 0034) | developer |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Every page | Project, table | `?project=`, `?table=` matched against `schema.get` |
| Panel and landing | Estimated count | `schema.stats` `row_estimate` by table name |
| Server estimate | Row estimate | `pg_stat_user_tables.n_live_tup` for schema `ProjectSchema.Name(projectId)`, else `0` |
| Grid | Columns, order, types, relation targets | The table in `schema.get` (system columns flagged `system`) |
| Grid | `select` | `*` plus AC-6's expansions, from the table and each target's display column |
| Grid | Display column of a target | AC-6's rule over the target table's columns and indexes in `schema.get` |
| Grid | Rows, `next_cursor` | `table_row.list` |
| Grid | `limit` | The "Rows per page" select (default 50) |
| Grid | `filter`, `sort` | The address (`filter`, `sort`), built by the popovers |
| Range | First and last row numbers | The stack depth times the page size, plus the page's row count |
| Range | Total | `table_row.count` with the same `filter` |
| Cells | Local time | The browser's time zone through `formatTime`; the title in UTC through `formatUtc` |
| Relation chip | Display value | The expansion `ref_<column>.<display>`; else the UUID |
| Row sheet | The row | `table_row.get` with the grid's `select`, `id` from `?row=` |
| Insert | Body | The filled fields of AC-13, empty ones left out |
| Insert | Help text "Default: …" | `column.default` in `schema.get`, rendered as spec 0034's _Defaults_ |
| Save | Body | Fields that differ from the loaded row; cleared ones as `null` |
| Picker | Options | `table_row.list` on the target with the typed text |
| Delete report | Failed rows and reasons | Each `table_row.delete` answer (`OrvanoApiError.detail`) |
| Field errors | Which field | `OrvanoApiError.errors[].field` (a column name) |
| Every control | Can change | `hasRole(useRole(), "developer")` |

### Key invariants

- The console reads and writes rows only through the `table_row.*` twins; it never calls the client row endpoints and never sends SQL.
- The `filter` and `sort` the grid sends are exactly the ones in the address.
- A save sends only fields the person changed; an insert sends only fields the person filled.
- A change is never sent without a press of Insert, Save or a confirmed Delete.
- `schema.stats` answers only the calling project's tables and reads no row.

### Security model

- Members skip table rules on the twins (spec 0032 AC-19, spec 0030 `ICallerDatabase`): viewers read every row, developers and admins change every row and may set `owner_id`. The server checks the role on every call; the console's role checks only hide controls.
- The tab tells members they see more than app users do, and links to the rules, so a member does not mistake the grid for what an app user sees.
- Row values show only in the console's memory (TanStack cache) and the address holds no value but the filter the person typed. A filter value in the address can hold data (an email searched for); it stays in the browser's history like any console address, and is never sent anywhere but the API.
- `schema.stats` exposes counts only, to viewers and agents with `database.read` of that project, who can already read every row.

### Configuration required

None.

### Observability

None new on the console. `schema.stats` is counted by the API's request metrics; it adds no meter.

### Docs site

`/docs/database/rows/` gains "In the console": open a table on the Rows tab, filters and sort (kept in the address), paging and the count, the row sheet for viewing, inserting and editing, deleting one or many rows, relation and enum cells, and that members skip the table's rules. `/docs/database/tables-and-migrations/` says the panel's counts are estimates (`schema.stats`). No new page or sample, so the sidebar test is unchanged.

### Critical test scenarios

- Navigation: the panel and landing links open Rows; Rows is first and current only with a table; a rename keeps Rows; an unknown table shows Table not found; the landing still lists tables, verifies **AC-1**
- Estimates: panel counts in digits and compact form with screen reader text, the caption, the landing column, no counts on a stats failure, verifies **AC-2**
- Server: `schema.stats` estimates reach 3 after 3 inserts (polled), tables in document order, a table with no statistics row answers 0, another project's tables never appear, a viewer and an agent with `database.read` read it, an agent without the scope is refused, a contract case, verifies **AC-3**
- Grid: column order and headers, every cell type, `NULL` and `""`, relation chips with the display rule and a missing target, more than 10 relations, the `select` sent, verifies **AC-4**, **AC-5**, **AC-6**
- Paging: Next and Previous over three mocked pages, the range with and without a count, page size change resets, the announcement, an emptied last page goes back, verifies **AC-7**
- Filters: each operator per type builds the right string with quoting (a comma, a quote and a backslash in a value), `is one of`, remove a chip, clear, 20 limit, a reload rebuilds the chips, a bad address filter is cleared with the notice, verifies **AC-8**
- Sort: pick a column and direction, `aria-sort`, a three key address sort shown, clear, verifies **AC-9**
- Row sheet: open by click, by keyboard and by `?row=`; not found; viewer read only; focus returns, verifies **AC-10**
- Insert and edit: every input, client errors, only changed fields sent, cleared fields as `null`, Save disabled with no change, success messages and refetches, verifies **AC-11**, **AC-12**, **AC-13**
- Relation picker: search by text, by UUID, None, no match, error, verifies **AC-14**
- Server errors: a field error, an unknown field in the alert, a unique violation marking fields, a relation not found, schema changed, row gone on save, verifies **AC-15**
- Delete: one from the sheet; three selected with one `db.row_referenced` failure reported, verifies **AC-16**
- States: loading, empty table, no match, list error, bad filter, timeout, verifies **AC-17**
- Viewer: no change controls, the read access note, the bypass note for everyone, verifies **AC-18**
- axe in light and dark on every listed state, verifies **AC-19**
- `contract export --check`, `generate --check`, the docs build, verifies **AC-20**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| 35. Read only SQL console | Sits beside Rows in the Database area; can reuse `cells.tsx` to render result values |
| 37. Typed models and SDK queries | Nothing new; `schema.stats` is outside the schema document |
| 39. MCP server | `schema.stats` is reachable by agents with `database.read` if a tool wants table sizes |
| 49 and 50. Realtime | The grid could refetch on `db.row.*` events for the open table |

## Build plan

1. The thread: `databaseNav.rows` first in `databaseTabs`, the landing route rendering the Rows tab with `?table=`, panel and landing links to Rows, the grid reading `table_row.list` with text and system columns, Next and Previous with the cursor stack, the range with `table_row.count`, fixtures and a Playwright test, satisfies **AC-1**, **AC-4**, **AC-7**
2. Cells: every type, `NULL` and `""`, the display column rule, `gridSelect` with keyed expansions, relation chips, enum badges, satisfies **AC-5**, **AC-6**
3. Filter and sort: operators per type, the popovers, chips, the string builder and parser, the address, `aria-sort`, satisfies **AC-8**, **AC-9**
4. The row sheet: open by address and click, view for viewers, insert and edit forms with every input and its Zod rules, the relation picker (`shadcn add command`), server error mapping, satisfies **AC-10**, **AC-11**, **AC-12**, **AC-13**, **AC-14**, **AC-15**
5. Delete from the sheet and delete selected, with the report, satisfies **AC-16**
6. Server: `schema.stats` with its bodies, integration and contract tests, contract export and SDK regeneration; the panel and landing estimates, satisfies **AC-2**, **AC-3**
7. States, roles, the bypass note, axe across the Rows tab, satisfies **AC-17**, **AC-18**, **AC-19**
8. Close: the docs sections, the `--check` runs, every suite, amendments to specs 0028, 0032, 0034 and `docs/design/spec.md`, the scope's Deferred items, satisfies **AC-20**

## Consequences

**Good**:

- The console's most used screen works on any table the moment a migration applies, through the same engine and strings as an app.
- Links to a filtered view are shareable and survive a reload.
- The panel's counts cost one cheap request whatever the number of tables.
- The sheet gives every type, JSON and relations included, a proper labelled input, which keeps the screen within WCAG AA.

**Bad**:

- No inline cell editing: changing one value takes a click to open the sheet, a change and Save.
- The panel's counts are estimates: they lag a moment after a change and read 0 after a database crash until autovacuum runs.
- Members see every row, so the grid is not what an app user sees; the tab says so, but a "view as user" preview waits for a later feature.
- The exact count scans every matching row on each filter change, slow on very big tables.
- Deleting many rows is one request per row, at most a page at a time.
- Last save wins: two members editing the same column of one row overwrite each other.

**Neutral**:

- One new read only endpoint, so the contract and the management SDK change; the public SDKs do not.

## Follow-up

- [x] Amend specs 0028 (`schema.stats` beside `schema.get`), 0032 (handed to 33 done), 0034 (handed to 33 done) and `docs/design/spec.md` (Database console line) in `/develop`'s close
- [x] Add the Deferred items to `docs/scope/database.md` and link this spec from row 33
- [x] Cross check (another model) applied: the route branching (`DatabaseRoute`), the Rows tab remount key and query settings, `schema.stats` on the app login like `schema.get` (catalog SQL, not tenant SQL) and its test lists, `select` key length and the 2,048 character cap, exact filter strings (`in`, `is_null`, bare values from links, no repair of a `+`, the 4,096 limit), rounded big integers, field error matching, focus on open, close, paging and bulk delete, the bulk delete run (no cancel, `429` reported), the viewer's notes, `pagination.cursor_invalid` back to the first page, mockup parts that do not exist
- [ ] `/sync`: the Rows tab files and patterns in `console/AGENTS.md`, `schema.stats` in `server/AGENTS.md`
