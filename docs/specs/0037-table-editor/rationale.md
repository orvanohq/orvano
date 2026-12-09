# 0037. Table editor: rationale

## Context

The table editor is the console's most used screen: the place a developer checks what their app wrote, fixes a bad value, adds a test row or deletes junk. Spec 0034 laid out the console's Database area (the table panel, the mono table heading, the Schema, Permissions and Indexes tabs) and handed this feature three things: Rows goes first in the tab strip, the landing route with `?table=` becomes the grid, and row counts join the panel. Spec 0032 built the Rows API with management twins under `/v1/db/tables/{table}/rows`, where project members skip the table's rules (viewers read, developers change), and a `filter`, `sort` and `select` grammar with keyset cursors and a separate count.

The forces: the screen must work on any table shape a migration can make (up to 100 columns of ten types, relations to other tables, enums, JSON), on tables of any size, and for a viewer as well as a developer. It must meet WCAG AA like every console screen, which rules out shortcuts in keyboard and screen reader support that spreadsheet widgets often take. A project can hold 500 tables, and a console session gets 600 requests a minute, so anything done per table on every page load is a risk. A member is not an app user: spec 0030 never reads a console session on the client endpoints, so the console cannot see rows "as a user" without a new mechanism.

The values crossing the wire have sharp edges the editor must respect: decimals are strings, integers past 2^53 lose digits in a browser, datetimes carry microseconds and an offset, JSON `null` stores SQL `NULL`, and relation values are bare UUIDs that mean nothing to a person. Keyset paging has no page numbers. The API's filter language has no OR and its values need quoting when they hold commas, brackets or quotes.

Left undecided, the build would invent: how a person edits a value (in place or in a form), what a relation cell shows, where the panel's counts come from, how Previous works without offsets, and what a member is told about the rules they skip.

## Options considered

### Option 1: Read only grid, filter and sort chips in the address, a row side sheet, estimated panel counts from one new endpoint

A plain HTML table shows a page of rows; every change happens in one side sheet (view, insert, edit, delete) with a labelled input per column. Filters and sort are built in popovers and kept in the address as the API's own strings. Previous walks back a cursor stack. The panel's counts come from one new read only endpoint that answers Postgres's live estimate for every table.

**Pros**:
- Accessible with standard parts (a table, buttons, a dialog), no custom grid keyboard model.
- Every type gets a proper input, including JSON, datetimes and a relation search.
- Shareable, reload safe views; the address holds exactly what is sent.
- One request for all counts, cheap at any number of tables.

**Cons**:
- Editing one cell takes three actions (open, change, save).
- A small server change (one endpoint, contract, SDK) in a feature that could otherwise be console only.
- Counts in the panel are estimates.

### Option 2: An editable spreadsheet grid (ARIA grid) with inline cell editing

Cells are editable in place with arrow key navigation, Enter to edit and Escape to cancel, as a spreadsheet; a sheet only for JSON and inserting.

**Pros**:
- Fastest for data entry and small fixes; feels like a spreadsheet.

**Cons**:
- The ARIA grid pattern (roving focus, edit mode, announcements per cell) is a large, fragile piece of work to meet WCAG AA, and virtualized grids often fail it.
- Long text, JSON and relation pickers do not fit in a 36 pixel cell; most types fall back to a popup anyway.
- Many saves per minute (one per cell) against the same rate limit.

### Option 3: Console only, exact counts per table

The same grid and sheet as Option 1, but the panel calls `table_row.count` for every table.

**Pros**:
- No server, contract or SDK change.
- Exact numbers.

**Cons**:
- One full scan per table on each panel load; 500 tables would take most of a minute's request budget and load the database for a number few people need exactly.

### Option 4: Console only, no panel counts

The same grid and sheet; the panel shows no counts, the open table shows its exact count above the grid.

**Pros**:
- No server change, no estimates to explain.

**Cons**:
- Leaves the mockup and spec 0034's hand over unmet; a person cannot see which tables are big before opening them.

## Rationale

Option 1 fits the forces best. The editor has to handle every type a migration can make and meet WCAG AA; a form in a side sheet does both with parts the console already uses (spec 0034's dialogs, the audit log's sheet), while an inline grid (Option 2) spends most of its effort on a keyboard model and still needs popups for half the types. The engineer chose the sheet; inline editing stays on the Deferred list for when the grid has proven itself.

For the counts, the 500 table limit and the 600 a minute session budget decide it: per table exact counts (Option 3) do not scale, and no counts (Option 4) drops what the mockup and the hand over ask for. One endpoint reading `pg_stat_user_tables` costs a single cheap query and adds one operation to the management contract. The engineer chose estimates, with the open table's exact count shown above the grid where precision matters. `n_live_tup` beats `pg_class.reltuples` because it is current within about a second of a commit and needs no analyze; its weakness (a reset after a crash) is honest under the word "estimate".

Keeping filter and sort as the API's own strings in the address follows spec 0032's hand over ("the grid's filter and sort build the same strings") and makes a view a link. Members skip rules on the twins by spec 0032's design; rather than invent a way to act as a user, the tab states the fact and links to the rules, and a "view as user" preview goes to the Deferred list.

## Evidence: what the earlier specs settle

| Question | Settled by |
|---|---|
| Endpoints for reading and changing rows from the console | Spec 0032 AC-19: the `table_row.*` twins, viewer reads, developer changes, members skip rules |
| Wire values per type | Spec 0032 AC-3 |
| Filter, sort, select grammar and limits | Spec 0032 AC-9 to AC-14, AC-22 |
| Paging | Spec 0032 AC-12 (keyset, `next_cursor`), AC-13 (separate count) |
| The area's layout and routes | Spec 0034 AC-1, its hand over to 33 |
| Schema changes from the Rows tab | Spec 0034's `useMigrationFlow` and Add column dialog |
| Datetime and integer input rules | Spec 0034's _Defaults_ |
| Look and feel | `docs/design/mockups/TableEditor.png`, the design system tokens |
