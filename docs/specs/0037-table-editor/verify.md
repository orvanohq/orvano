# Verify: Table editor · spec 0037 · updated 2026-12-09

_Steps derived from spec 0037 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Last run: 2026-12-09, `/check verify` against a real `orvano` host (Release build, Postgres 17, `Console:RootPath` on a fresh `console/out`), driven headless with Playwright as the claiming admin and an invited viewer, on 3 authors and 30 recipes made through the API. All 18 live steps passed. Notes from the run:

- The estimates read `n_live_tup`, which Postgres flushes about a second after a commit; a manual `ANALYZE` right after a burst of inserts can leave it a few rows off (34 for 30) until the next flush. That is the estimate the spec chose, so the run compares the panel with what `schema.stats` answers.
- Sorting `servings` descending puts the `NULL` row first (Postgres's default for `DESC`, spec 0032).
- The run found body rows at 38.5 pixels, not the 36 the mockup asks for (AC-19): the inline badges sat on the text baseline. The cells now align the badges and the boolean mark to the middle and the body cells drop their vertical padding, so every row measures 36 pixels.

Set up once (recommended): start Postgres and the host with `Console:RootPath` pointing at a fresh `console/out` (or run the AppHost), open the console, claim the instance or sign in as an admin, create a project, and open **Database**. Create two tables through the console: `authors` (`name` text, required, unique) and `recipes` with a column of every type (`title` text required, `servings` integer, `price` decimal, `vegan` boolean, `cooked_at` datetime, `meta` json, `cuisine` enum `French`, `Thai`, `Italian` with default `French`, `author_id` relation to `authors` on delete `restrict`, `photo` file). For the viewer steps, invite a second member as a viewer and sign in as them in another browser profile.

## Navigation and estimates

- [x] The panel and the landing show each table's estimated rows (`about N rows` for screen readers) and "Row counts are estimates."; a table link opens `/project/database/?table=recipes` with **Rows** first and current in the tab strip → AC-1, AC-2, AC-3
- [x] `GET /v1/db/schema/stats` with the console session answers `200` `{tables: [{name, row_estimate}]}` for every table → AC-2
- [x] Rename a table from the Rows tab → after apply the address stays on Rows with the new name → AC-1

## Grid and cells

- [x] The grid shows `id`, the user columns in order, `owner_id`, `created_at`, `updated_at`, each header with its type (`→ authors` for the relation); NULL, `""`, booleans with a word, enum badges and relation chips with the author's name → AC-4, AC-5, AC-6
- [x] The list request sends `select=*,ref_author_id:author_id(id,name)` and `limit=50` → AC-6
- [x] With more rows than a page: **Next** and **Previous** walk the pages, the range reads "1–25 of N rows", and the page size select changes the page → AC-7

## Filter and sort

- [x] **Filter** `title contains` a value with a comma and a quote → one chip, the address holds the API's quoted filter, the grid narrows, a reload keeps it; removing the chip widens again → AC-8
- [x] **Sort** `servings` descending → the grid reorders, the header has `aria-sort="descending"`, the address holds `sort=-servings` → AC-9
- [x] A filter that matches nothing shows "No rows match" with "Clear filters" → AC-17

## Row sheet

- [x] Open a row → the address gains `row=`, the sheet shows every field, focus on the first field; Escape closes and focus returns to the row's button → AC-10
- [x] **Insert row**: an empty title shows "Required", `4.5` in servings is refused; filled correctly with the relation picked through the picker, the row appears and "Row inserted." is announced → AC-11, AC-13, AC-14
- [x] Edit a row: only changed fields are sent, a cleared optional field becomes NULL; "Row saved." → AC-12
- [x] Insert an author whose name already exists → "Another row already has this name" in the sheet's alert, the field marked, input kept → AC-15

## Delete

- [x] Delete one row from its sheet after the confirm dialog → "Row deleted.", focus on the heading → AC-16
- [x] Select several authors where one is still referenced by a recipe (`restrict`) → **Delete** reports "Deleted k of n rows." with the referencing table named → AC-16

## States and roles

- [x] A table with no rows shows "No rows yet" with **Insert row**; the bypass note links to the Permissions tab → AC-17, AC-18
- [x] As the viewer: the grid, filters, sort and the read only sheet work; no checkboxes, Insert row, Add column, Table actions, Delete or Save; both notes show → AC-18

## Accessibility, contract and docs

- [x] `pnpm --filter @orvano/console test:e2e` → `database-rows.spec.ts`, `database-row-sheet.spec.ts` and the Rows axe scans in light and dark pass → AC-19, AC-20
- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` and `dotnet run --project tools/Orvano.SdkGen -- generate --check` → no diff → AC-20
- [x] The docs build shows "In the console" on `/docs/database/rows/` and the estimates line on `/docs/database/tables-and-migrations/` → AC-20

## Acceptance criteria coverage

AC-1 to AC-3 navigation and estimates · AC-4 to AC-7 grid and paging · AC-8, AC-9 filter and sort · AC-10 to AC-15 the sheet · AC-16 delete · AC-17, AC-18 states and roles · AC-19, AC-20 accessibility and close
