# Verify: Schema, permissions and migrations pages · spec 0034 · updated 2026-12-08

_Steps derived from spec 0034 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Last run: 2026-12-08, `/check verify` against the AppHost (Postgres 17, the real `orvano`), driven with Playwright as an admin and an invited viewer. The UI steps all passed. Notes from the run:

- `posts` was renamed to `articles` halfway, so the Indexes step ran on `articles` (`articles_owner_id_idx` stands in for `posts_pkey`, which the Indexes tab lists under the table's own name).
- The busy step checked Cancel and Escape during a Test run, which shares the busy state with Apply; the run added a test for Apply itself (Cancel, Escape and an overlay click) to `database-schema.spec.ts`.
- The `Retry-After` wait was not reproduced live (it needs a busy migration lock); `database-schema.spec.ts` covers it with a mocked `409` `db.apply_in_progress` and `Retry-After: 5`.

Set up once (recommended): run the stack (`dotnet run --project server/src/Orvano.AppHost`), open the console, claim the instance or sign in as an admin, create a project, and open **Database** in its rail. For the viewer steps, invite a second member as a viewer and sign in as them in another browser profile. For the history steps, plan one migration outside the console (the CLI's `orvano db migrate up` after `db migrate new`, or `POST /v1/db/migrations` with an API key) and leave it unapplied.

## Pages and navigation

- [x] With no tables: the landing shows "No tables yet" with **New table**, the panel shows "No migrations yet", the note and the **Migrations** link, and the rail's **Database** is current → AC-1, AC-2
- [x] **New table** `posts` with columns `title` (text, required, default `Untitled`), `status` (enum `draft`, `published`, default `draft`), `author_id` (relation to `posts`, on delete `set_null`), `meta` (json) → the review lists `+ Add table posts` and one `+ Add column` line each, the SQL is numbered; **Apply** → "Applied. Schema version 1.", the address moves to `schema/?table=posts` and the heading has focus → AC-6, AC-9, AC-12
- [x] The Schema tab shows `id`, `created_at`, `updated_at`, `owner_id` first with **System** and no menu, then the four columns with their types (`enum` with its values, `relation → posts` with on delete), Required or Optional, the defaults (`"Untitled"`, `draft`, None) → AC-3
- [x] The tab strip switches Schema, Permissions and Indexes with `aria-current`; each tab's browser title is its `nav.ts` title; `schema/` with no `table` goes to the landing; `schema/?table=nope` shows "Table not found" → AC-1, AC-2
- [x] Below the `lg` width the panel stacks above the page and its list scrolls inside a region at most 16rem tall → AC-1

## Changes and the review

- [x] **Add column** `id` → refused on the name; type Integer with default `ten` → refused on the default; a decimal default `1.50` and a fixed datetime `2026-12-08T09:30:00+02:00` are accepted → AC-4
- [x] **Add column** `slug` (text, unique) → planned with one `add_column` and the unique index in the SQL; **Cancel** → the plan is gone from the Migrations page (discarded) and focus is back on **Add column** → AC-4, AC-9
- [x] **Edit** `title`: Save stays disabled until something changes; rename to `headline` and untick Required → one migration "Change column posts.title" with `rename_column` then `alter_column`; clear its default → `drop_default` only → AC-5
- [x] **Drop** `meta` from its menu → "Planning the change…" then the review with a **Destructive** warning and "Type posts.meta to confirm"; **Apply** stays disabled for `posts.Meta`; **Test run** answers "Test run passed…" and the column is still there; type it exactly and **Apply** → gone → AC-5, AC-10, AC-11
- [x] While **Apply** runs, Cancel, Escape and the overlay do nothing → AC-9
- [x] Add a unique index on a column that holds duplicate values, then **Apply** → "Statement N failed" with the SQLSTATE `23505` and Postgres's message, that statement marked **Failed**, the plan still open → AC-12
- [x] Open a review, apply another change from a second tab, then **Apply** in the first → the stale reason and **Plan again**; Plan again shows a new plan and the old one is gone from the Migrations page → AC-12
- [x] **Drop table** on a table another table's relation points at → the page alert lists the `referenced` entry; **Dismiss** clears it → AC-13
- [x] **Rename table** `posts` to `articles` from the Indexes tab → after apply the address is `indexes/?table=articles` and the heading has focus → AC-6

## Indexes

- [x] The Indexes tab shows `posts_pkey` with **System** and no Drop; **Add index** offers every column but `json` ones, refuses the same column twice, and plans "Add index on posts (author_id, created_at)"; **Drop** on it plans `drop_index` → AC-7

## Permissions

- [x] A new table shows "No app user or visitor can reach this table yet."; each action is a fieldset with Anyone, Signed out visitors, Signed in users and The row's owner, plus label and user lists → AC-8
- [x] Tick **Anyone** on Read and add label `admin` to Delete; `Admin`, `admin` twice and `usr_bad` are refused on the field → **Save** plans one `set_rules` with only `read` and `delete`, and the review shows **Exposes** → AC-8, AC-9
- [x] With Read empty, tick **The row's owner** on Update → Save shows the needs_read message on Update and sends nothing; **Reset** brings back the saved rules → AC-8
- [x] Change a rule from a second tab while the first has unsaved changes, then focus the first → the note says the saved rules moved, the unsaved boxes stay → AC-8

## Migrations

- [x] The Migrations page lists every migration newest first with version or "Not applied", description, tables, the status badge (Applied, Planned, Stale, Expired), **Destructive**, who planned it and when, and who applied it → AC-14
- [x] Filter **Planned** → the address has `status=planned`; `status=nope` reads as All; with more than 25 migrations **Load more** shows the rest → AC-14
- [x] Open the plan made outside the console → `?migration=mig_…`, its change lines, numbered SQL, warnings, names to confirm, versions and expiry; **Apply** opens the review with the typed names; **Cancel** there leaves the plan in place → AC-15
- [x] **Discard** asks first, then removes the plan and closes the sheet; a stale plan offers **Plan again** and keeps the old one; a stale `set_rules` plan offers no Plan again and says to use the Permissions tab; `?migration=mig_01jf8k2m4q00000000000000zz` shows "Migration not found" → AC-15

## Roles and accessibility

- [x] As the viewer: every page and the sheet read only, with the note "You have read access. Developers and admins change the schema.", disabled rule boxes, and no New table, Add column, Edit, Drop, Rename, Add index, Save, Reset, Apply or Discard → AC-16
- [x] Keyboard only: every control is reachable with a visible focus ring; the SQL region takes focus and scrolls; closing a dialog returns focus to its opener, or to the heading when that is gone → AC-9, AC-17
- [x] `pnpm --filter @orvano/console test:e2e` → the `database-*.spec.ts` files and the axe scans of the five pages, the destructive review and the sheet in light and dark pass → AC-17, AC-18

## Contract and docs

- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` and `dotnet run --project tools/Orvano.SdkGen -- generate --check` → no diff → AC-18
- [x] The docs build shows an "In the console" section on `/docs/database/tables-and-migrations/` and `/docs/database/permissions/` → AC-18

## Value sourcing

- [x] Tables, columns, indexes, rules and the version → `schema.get` (one query for the panel and every tab)
- [x] The typed names to match → the plan's `confirm`; the failed statement → `errors[0].field` `sql[n]`; the wait → `Retry-After`
- [x] The new version in the status message → `Migration.version` in the apply answer
- [x] Who and when on the Migrations page → `planned_by`, `created_at`, `applied_by`, `applied_at`
- [x] Can change → `hasRole(useRole(), "developer")`
