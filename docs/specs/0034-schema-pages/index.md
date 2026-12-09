# 0034. Schema, permissions and migrations pages: console tabs where every change is planned, reviewed and then applied

**Date**: 2026-12-08
**Status**: Accepted

> Amended 2026-12-09 by [spec 0037](../0037-table-editor/index.md): handed row 33 is done. Rows is the first table tab at `/project/database/?table=`, the panel and landing links open it, the panel and landing show estimated row counts from `schema.stats`, and the Rows tab's "Add column" reuses the Schema tab's dialog.

## Summary

This spec builds the console's Database area for changing a table's shape and rules. A table list sits on the left, and each table has three tabs: Schema (its columns), Permissions (its four rules) and Indexes. A Migrations page lists every migration with what it changed. Every edit you make there (add a column, change a rule, drop an index) is first planned on the server as a migration (spec 0028), shown to you with its SQL and warnings in a review dialog, and only runs when you press Apply. A change that deletes data asks you to type the name of what goes. It uses only the endpoints specs 0028 and 0030 already built, so the server, the contract and the SDKs do not change.

## Requirements

**User stories**:

- As a developer, I want to add, change, rename and drop columns, indexes and tables from the console, so that I can shape my data without writing operation JSON by hand.
- As a developer, I want to set who may read, create, update and delete a table's rows with a few checkboxes, so that my data is safe without learning the rule syntax.
- As a developer, I want to see the exact SQL and every warning before anything runs, and to try it first without keeping the result, so that a change never surprises me.
- As a developer, I want a drop to ask me to type the name, so that a careless click cannot delete a table or a column.
- As a project member, I want one page listing every migration with what it changed, who planned and applied it and when, so that I can see how the schema got here and apply or discard a plan an agent or the CLI left.
- As a viewer, I want to read the schema, the rules and the history without being offered changes I cannot make.

**Acceptance criteria**:

- **AC-1**: The Database area has these routes, all under `/console/project/database/` with `?project=`: the landing (`/`), Schema (`schema/?table=`), Permissions (`permissions/?table=`), Indexes (`indexes/?table=`) and Migrations (`migrations/`). Every page shows the table panel: the heading "Tables", a "New table" button for developers and admins, every table of `schema.get` by name (each a link to its Schema tab, the current one marked with `aria-current="page"`), the schema version ("Schema version 4", "No migrations yet" at version 0), a "Migrations" link (current on the Migrations page) and the note "Schema changes create a migration you can review before it runs." The three table tabs are links in a tab strip (Schema, Permissions, Indexes) with `aria-current="page"` on the current one. The rail's Database item is current on every page of the area. At widths below `lg` the panel stacks above the content and its table list scrolls inside a region at most 16rem tall (at every width the list scrolls on its own). The panel is an `aside` labelled "Tables" and the tab strip a `nav` labelled "Table pages". Each page's `<title>` comes from its `nav.ts` entry (static, without the table name).
- **AC-2**: The landing page lists the tables (name, column count without the four system columns, index count, and a rule summary: "No rules" when all four lists are empty, else who may read in words, "Read: Anyone, signed in users" or "Read: Nobody") each linking to its Schema tab, with an empty state when there are no tables ("No tables yet", with "New table" for developers). A table page with no `table` parameter replaces the address with the landing page; one whose table is not in the schema (a malformed name included) shows a "Table not found" state with a link to the landing page. Loading shows a skeleton; a failed schema read shows an error with "Try again".
- **AC-3**: The Schema tab shows the table name as the page heading (IBM Plex Mono, "Database" above it) and a columns table: name, type as `schema.get` gives it (`text`, `integer`, `decimal`, `boolean`, `datetime`, `json`, `enum` with its values, `file`, `relation` with "→ target" and its on delete; the system columns show their own types, `uuid` for `id` and `owner_id`, `datetime` for `created_at` and `updated_at`), required ("Required" or "Optional"), default (rendered per _Defaults_), and unique ("Unique" when a single column unique index holds just this column). The four system columns come first with a "System" badge and no actions. Developers see "Add column", and on each other column an actions menu named "Actions for column <name>" with "Edit" and "Drop". A header menu ("Table actions") holds "Rename table" and "Drop table".
- **AC-4**: "Add column" opens a dialog with name, type, required, default (an input that fits the type: text field, whole number field, decimal text field, a Yes or No select, a select of the enum's values, a datetime field with a "Now" choice, a JSON text area; none for `file` and `relation`), unique (hidden for `json`, which cannot be indexed), enum values (a list to add and remove, 1 to 100, each matching `^[A-Za-z0-9_][A-Za-z0-9_ .-]{0,62}$`, no repeats) and, for a relation, the target table (every table, this one included) and on delete (`restrict`, `cascade`, `set_null`). It checks the shape rules of spec 0028 before sending (the name pattern, the reserved names and prefixes, a default that parses as its type, distinct enum values, `set_null` only when optional) and shows each problem on its field. The table, column and index limits of spec 0028 (AC-19) are left to the server, whose `limit_reached` entry shows in the dialog's alert. Submitting plans `add_column` with description "Add column <table>.<column>".
- **AC-5**: "Edit" on a column opens a dialog with its name and the fields `alter_column` takes for its type: required; default (set a new one or "No default"); enum values (a reorder counts as a change); relation on delete. The dialog works on the column as it was when the dialog opened. Only changed fields are sent: a new name plans `rename_column`, other changes plan one `alter_column` naming the new name after it, both in one migration ("Change column <table>.<column>"). A cleared default sends `drop_default: true`, a new one `default`, never both. Before sending it refuses, on the field, an enum default no longer in the values and a `set_null` relation made required. "Save" is disabled while nothing changed. The dialog says uniqueness is changed on the Indexes tab (`alter_column` has no `unique`). "Drop" plans `drop_column` ("Drop column <table>.<column>") straight from the menu (AC-13 says where its errors show).
- **AC-6**: "New table" opens a dialog with the table name and zero or more columns, each with the fields of AC-4 (add and remove rows, up to 100, names distinct within the dialog; a relation may point at an existing table or at the new table's own typed name). It plans `create_table` then one `add_column` per column in order ("Create table <table>"). "Rename table" opens a dialog with the new name and plans `rename_table` ("Rename table <table> to <new>"); after apply the schema is refetched first, then the address is replaced with the same tab under the new name, and focus moves to the page heading. "Drop table" plans `drop_table` ("Drop table <table>") from the menu; after apply the address is replaced with the landing page and focus moves to its heading.
- **AC-7**: The Indexes tab lists the table's indexes: name (mono), columns in order, "Unique" or "Not unique", and a "System" badge on system indexes. Developers see "Add index" and, on each index that is not system, "Drop" (planned from the button, AC-13). "Add index" takes 1 to 8 columns in order (a select per position offering every column of the table, system ones included, except `json` ones; add and remove positions; no column twice) and unique, and plans `create_index` ("Add index on <table> (<columns>)"). "Drop" plans `drop_index` ("Drop index <name>").
- **AC-8**: The Permissions tab shows the four actions (Read, Create, Update, Delete), each with checkboxes for "Anyone" (`any`), "Signed out visitors" (`guests`), "Signed in users" (`users`) and "The row's owner" (`owner`), and lists of labels (`label:<label>`) and users (`user:<usr_ id>`, shown as the ID) with an add field and a remove button per entry; each action is a `fieldset` with its action as the `legend`. It explains each principal in a line, says server keys, project members and agent tokens with the `admin` scope skip these rules, says "Signed in users" is as open as sign up is, and shows a callout when all four lists are empty ("No app user or visitor can reach this table yet."). Labels must match `^[a-z0-9][a-z0-9_-]{0,35}$`, user IDs must be well formed `usr_` IDs (`userIdPattern`, the Wire `UserId` format of spec 0005), an entry already in the list is refused, a list holds at most 50, and update or delete with an empty read list shows the `needs_read` message on that action before sending. "Save" (enabled only when a list changed, comparing lists as sets) plans one `set_rules` holding only the changed actions ("Set rules on <table>"); "Reset" restores the saved rules. The console keeps redundant principals as the person ticked them (the server stores them too). A refetch replaces the form only while it has no unsaved change; when the saved rules move under unsaved changes, a note says so and that Save sends only the actions changed here.
- **AC-9**: Every change in AC-4 to AC-8 is planned first (`migration.plan`) and nothing runs until the review dialog's "Apply". The review dialog shows the description, the changes as lines (_Change lines_), every warning with its kind as text and an icon (Destructive, Breaking, May fail, Locks table, Exposes), and the SQL statements numbered in order in a labelled, keyboard scrollable code region with a copy button. Each warning shows its kind as a label (an unknown kind shows as its own text) and the change it belongs to ("Change 2"). It offers "Apply", "Test run" and "Cancel". While Apply or Test run is running, the other two, Escape and the overlay do nothing. "Cancel", Escape and closing discard a plan the console made (`migration.discard`, best effort: a failed discard is ignored, the daily trim removes it); leaving the page with the dialog open discards it the same way. Focus returns to the control that opened the change, or, when that control is gone (a dropped or renamed row), to the page heading (`tabIndex=-1`).
- **AC-10**: When the plan's `confirm` is not empty, the review dialog shows, for each name in it, a field labelled "Type <name> to confirm"; "Apply" stays disabled until every field holds its name exactly (case and spaces matter). Apply sends `{ "confirm": [...] }` with those names; a plan with no names sends `{}`. "Test run" sends the plan's own `confirm` list with `Orvano-Dry-Run: true` (nothing is kept), so it needs no typing.
- **AC-11**: "Test run" answers in the dialog: "Test run passed. Every statement ran and was rolled back." or the failure of AC-12. A dry run takes the same locks as a real apply, and the dialog says so beside the button. A Test run answer is never written into any query cache (it looks applied).
- **AC-12**: Apply outcomes. Success (`200`) closes the dialog, shows "Applied. Schema version <n>." in a status message above the page, refetches the schema and the migrations, and returns focus as AC-9 says. `db.migration_failed` keeps the dialog open, shows "Statement <n + 1> failed" (`errors[0].field` is `sql[n]`, counted from 0, spec 0028), the SQLSTATE and Postgres's message, and marks that statement in the SQL region (a Test run failure shows the same way); the plan stays, so "Apply" and "Test run" can be tried again. `db.plan_stale` and `db.migration_expired` show the reason and a "Plan again" button. For a change made in this dialog it plans the original request again (so a `set_rules` sends only the actions the person changed), then discards the old plan; the new plan replaces it in the dialog. `db.apply_in_progress` says another change is running and to try again in `retryAfter` seconds. `db.migration_not_planned` and `db.migration_not_found` say the plan was applied or discarded elsewhere, close the dialog and refetch.
- **AC-13**: Plan errors. `request.validation_failed` and `db.migration_invalid` keep the change dialog open: each `errors` entry whose field maps to a dialog field (_Field errors_) shows on that field, and any other entry (`name_conflict` on a table, `referenced`, `limit_reached`) is listed in an alert at the top of the dialog with its detail. A change planned straight from a menu or button (Drop column, Drop table, Drop index) shows "Planning the change…" in a polite status region while it runs, and its errors in a dismissible alert above the page heading (in the area frame, so the live region exists before it fills), each entry's detail listed (a drop blocked by a relation reads as `referenced`). `db.limit_reached` shows the hint with a link to the Migrations page filtered to planned (that list also holds stale plans, which do not count toward the limit).
- **AC-14**: The Migrations page lists `migration.list` newest first, 25 a page with "Load more", filtered by `status` in the address (All, Planned, Applied, Expired, sent as no `status`, `planned`, `applied`, `expired`). An unknown `status` value reads as All; there is no filter for stale plans. Each row shows the version (or "Not applied"), the description (or "No description"), the tables it touches, the status as a text badge (Applied, Planned, Expired, and Stale for a planned one with `stale`), a "Destructive" badge when `destructive`, who planned it and when, and who applied it and when (the audit log's `ActorLabel` and time format; an unknown actor type shows as its own text). Each row opens a side sheet addressed by `?migration=mig_…`. Loading, error with "Try again", and empty states ("No migrations yet"; "No migrations match" with "Show all") show.
- **AC-15**: The migration sheet (`migration.get`) shows the diff: the change lines and the numbered SQL, then the warnings, the names to confirm, the base version and version, who planned and applied it with times, and when a plan expires. For a planned migration that is neither stale nor expired, developers see "Apply" (opening the review dialog of AC-9 with it, including the typed names) and "Discard" (a confirm dialog). A stale or expired plan offers "Discard" and "Plan again": Plan again plans the stored operations and description and keeps the old plan (it may be someone else's; it can be discarded on its own), and is not offered for a migration holding `set_rules`, since its stored lists would overwrite rules changed since (the sheet says to make the change again on the Permissions tab). An applied migration is read only. An unknown or malformed ID shows "Migration not found" in the sheet. Closing the sheet removes `migration` from the address and returns focus to its row, or to the page heading when the row is not loaded (a deep link).
- **AC-16**: Roles. A viewer sees every page and the migration sheet read only: no New table, Add column, Edit, Drop, Rename, Add index, Save, Reset, Apply or Discard; the Permissions checkboxes and lists are shown disabled; one note says "You have read access. Developers and admins change the schema." Developers and admins see every control. A `403` from the server is handled by the console transport as today (spec 0011).
- **AC-17**: The pages match the design system and the `TableEditor` mockup's frame (the table panel, the mono table heading with "Database" above it, the tab strip, dense 36 pixel tables, borders not shadows), use only token colours, and meet WCAG AA: every control has a label, focus is visible and returns as the console rules say, warnings and statuses never rely on colour alone, the SQL region is focusable when it scrolls. The console Playwright suite runs axe in light and dark on the landing, Schema, Permissions, Indexes and Migrations pages, on the review dialog of a destructive plan and on the migration sheet, with no WCAG A or AA violations.
- **AC-18**: No server change: `contract export --check` and `generate --check` pass with no diff. The docs pages `/docs/database/tables-and-migrations/` and `/docs/database/permissions/` each gain an "In the console" section describing the pages, the review dialog and typing the name. The console Playwright suite covers the flows of AC-1 to AC-16 against mocked answers.

## Decision

**Chosen option**: Option 1: one migration per change, planned when the change dialog is submitted and reviewed in one shared dialog before it is applied, with the Database area laid out as the `TableEditor` mockup's table panel and tabs.

Each change dialog (column, table, index, rules) builds a list of operations, plans it, and hands the plan to one `MigrationReview` dialog that applies, test runs or discards it. The Migrations page reads the history and reuses the same review to apply a plan made elsewhere. Everything reads one `schema.get` query.

**Implementation skills**: `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Calls made here (each with its runner up):

- **One change, one migration**: each dialog plans on submit, so the review always shows exactly what you just asked for, and a cancelled review leaves nothing behind. Edit column and New table are the two that hold several operations. Runner up: a draft tray collecting many changes into one migration, which needs client side schema simulation to keep later edits valid and is better served by the CLI files.
- **Plan on submit, discard on cancel**: the review shows the server's own SQL and warnings, never a client guess, and open plans do not pile up toward the limit of 100. Runner up: keep cancelled plans and let them expire, which fills the history with noise and hits `db.limit_reached`.
- **Routes**: the landing at `/project/database/`, the table tabs as static sub routes with `?table=` (a static export cannot prerender table names), Migrations at its own route. Feature 33 then adds Rows as the first tab and makes the landing with `?table=` its grid, without moving anything here. Runner up: tabs inside one route by `?tab=`, which breaks the `nav.ts` title and rail rules every other area follows.
- **Table links go to Schema until feature 33**: then they go to Rows, as the mockup shows.
- **One read, `schema.get`**: the panel, every tab, the relation targets and the landing all come from one cached query keyed by project; `table.get` is not called. Runner up: `table.get` per tab, a second request for data already loaded.
- **Test run is the dry run apply** with the plan's own names sent for you, since nothing is kept; Apply alone needs typing. Runner up: no test run, which leaves `may_fail` warnings without a way to check them.
- **Typed names exactly as `confirm` lists them** (`posts`, `posts.title`), one field per name, so the console asks for what the server requires. Runner up: typing the bare column name, which then must be mapped back.
- **"Plan again" replans the stored operations** after a stale or expired answer, then discards the old plan. Runner up: send the person back to the dialog, which loses what they entered.
- **The diff is the change lines plus the SQL**: a migration stores its operations and statements, not a before and after schema, so a line per operation plus the numbered SQL is the honest diff. Runner up: a schema before and after view, which needs the document at every version the server does not keep.
- **Descriptions are written by the console** from a template per change, so the history reads well without a field to fill in. Runner up: an optional description field, one more input for little gain.
- **Rules edited as checkboxes and lists**, saved as one `set_rules` with only the changed actions (merge semantics, spec 0030). Runner up: a text box of principals, which is the syntax the page exists to hide.
- **No row counts in the table panel** (the mockup shows them): no endpoint gives them until the Rows API; feature 33 adds them. Runner up: a new count endpoint here, which belongs with rows.
- **No server change**: every endpoint these pages need exists, so the contract, SDKs and docs samples stay as they are; the docs gain prose only.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document                              | Change                                                                                                                                                                    |
| ------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Spec 0028, handed row 34              | Done: the pages plan, read and apply through spec 0028's operations; "type the name" sends `confirm`; history is `migration.list` with `operations` and `sql` as the diff |
| Spec 0030, handed note for feature 34 | Done: rules are read from `schema.get` and set with `set_rules`                                                                                                           |
| `docs/scope/database.md`, row 33      | Hand over: the Rows tab goes first in `databaseTabs`; the landing with `?table=` becomes the grid; table links in the panel point at Rows; row counts join the panel      |
| `console/AGENTS.md`                   | The `src/database/` row and the review dialog pattern. For `/sync`                                                                                                        |

### Projects and files this feature creates or changes

| Place                                                                                 | What                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| ------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `console/src/shell/nav.ts`                                                            | `databaseNav` (`schema`, `permissions`, `indexes`, `migrations`), `databaseTabs` (the three table tabs) and the `subNav` entry for the Database route                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| `console/src/app/(console)/project/database/`                                         | `page.tsx` (landing), `schema/page.tsx`, `permissions/page.tsx`, `indexes/page.tsx`, `migrations/page.tsx`, and a `layout.tsx` holding the table panel                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| `console/src/database/`                                                               | `schema.ts` (the `schema.get` query, `useSchema`, `findTable`), `operations.ts` (operation builders, descriptions, change lines), `column-shape.ts` (Zod rules mirroring spec 0028's shape rules), `rules.ts` (principals: parse, order, labels for people), `field-errors.ts` (maps `operations[i].x` to form fields), `table-panel.tsx`, `database-frame.tsx` (the panel, the flow provider, the status message and page alert), `table-page.tsx` (heading, tab strip, not found, missing table), `table-pages.tsx` (each tab inside `TablePage`), `routes.ts`, `landing.tsx`, `schema-tab.tsx`, `column-dialog.tsx` (add and edit), `column-fields.tsx`, `new-table-dialog.tsx`, `rename-table-dialog.tsx`, `indexes-tab.tsx`, `index-dialog.tsx`, `permissions-tab.tsx`, `review/` (`migration-review.tsx`, `use-migration-flow.tsx`, `sql-block.tsx`, `change-lines.tsx` with the warning badges, `confirm-names.tsx`), `migrations/` (`migrations-page.tsx`, `migration-sheet.tsx`, `migrations.ts`) |
| `console/tests/`                                                                      | `fixtures.ts` (a default empty `GET /v1/db/schema`, `sampleSchema`, `sampleMigration`), `database-schema.spec.ts`, `database-permissions.spec.ts`, `database-indexes.spec.ts`, `database-migrations.spec.ts`, `a11y.spec.ts` (the new pages and open dialogs)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| `website/src/content/docs/docs/database/tables-and-migrations.mdx`, `permissions.mdx` | An "In the console" section each                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |

### Data model

No stored data. The pages read and change only the server's schema document and migrations (spec 0028, spec 0030). The client holds:

| Thing              | Shape                                                                             | Lives in                                                               |
| ------------------ | --------------------------------------------------------------------------------- | ---------------------------------------------------------------------- |
| Schema             | `Schema` (`version`, `updated_at`, `tables[]` with `columns`, `indexes`, `rules`) | TanStack Query, key `["db", "schema", projectId]`                      |
| Migration page     | `Page<Migration>` per status                                                      | TanStack infinite query, key `["db", "migrations", projectId, status]` |
| One migration      | `Migration`                                                                       | Query key `["db", "migration", projectId, id]`                         |
| A change in review | `{ request: PlanMigrationRequest, plan: Migration, origin: HTMLElement }`         | The review flow's React state only                                     |

### Flows

**Change** (any dialog):

1. The dialog validates its fields with Zod (AC-4 to AC-8), builds `operations` and the description.
2. `management.migration.plan({ description, operations }, { project })`. On an error, AC-13; the dialog stays open.
3. On `201`, the change dialog closes and the review dialog opens with the plan (focus moves to its title).
4. Apply: `management.migration.apply(plan.id, { confirm }, { project })`; Test run: `management.migration.dryRun.apply(plan.id, { confirm: plan.confirm }, { project })`. Outcomes as AC-11 and AC-12.
5. Cancel: `management.migration.discard(plan.id, { project })`, errors ignored; focus returns to the opener (the button or the row's menu trigger, else the page heading when that is gone). The same discard runs when the review flow unmounts with a plan it made still open.
6. After apply: invalidate everything under `["db", projectId]` (schema, migration lists, single migrations); a renamed table refetches the schema, then replaces the address with the same tab under the new name; a dropped table replaces it with the landing page; focus moves to the page heading in both.
7. Cache rule: invalidate the migration lists after every plan, discard and Plan again too (a plan adds a `planned` row). A Test run result is never written to a cache.

Every dialog takes a snapshot of the table (columns, indexes, rules) when it opens and compares against that snapshot, so a refetch while it is open does not move what "changed" means. A change against a table that moved meanwhile answers the server's own error (`db.migration_invalid`), shown in the alert.

**Plan again** (stale or expired): plan `{ description: old.description, operations: old.operations }`; on `201` discard the old one (errors ignored) and show the new plan; on an error show it as AC-13 (in the review dialog's alert, since the change dialog is gone).

**History apply**: the sheet's "Apply" opens the review dialog with the migration as its plan and no `request` (so "Cancel" closes without discarding: the plan was not made here); a stale or expired one offers "Plan again" with its stored operations, keeps the old plan, and is not offered when the operations hold `set_rules` (AC-15).

### Change lines

One line per operation, a marker word for screen readers and a sign for the eye (never colour alone), names in mono:

| Operation        | Line                                                                                                                                                           |
| ---------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `create_table`   | `+ Add table posts`                                                                                                                                            |
| `rename_table`   | `~ Rename table posts to articles`                                                                                                                             |
| `drop_table`     | `− Drop table posts`                                                                                                                                           |
| `add_column`     | `+ Add column posts.title: text, required, default "Untitled", unique` (enum: `values draft, published`; relation: `→ authors, on delete set null`)            |
| `rename_column`  | `~ Rename column posts.title to name`                                                                                                                          |
| `alter_column`   | `~ Change column posts.title: required` (each sent field: `required` or `optional`, `default …`, `no default`, `values …`, `on delete …`)                      |
| `drop_column`    | `− Drop column posts.title`                                                                                                                                    |
| `create_index`   | `+ Add index on posts (author_id, created_at), unique`                                                                                                         |
| `drop_index`     | `− Drop index posts_title_key`                                                                                                                                 |
| `set_rules`      | `~ Set rules on posts: read anyone; create signed in users; update owner; delete owner, label:admin` (each action's list in people words, "nobody" when empty) |
| any other `type` | `• <type> on <table>` (a type the console does not know yet still shows)                                                                                       |

### Defaults

Shown and entered per type: text in quotes, integer and decimal as digits, boolean `true` or `false`, enum as its value, datetime as the ISO string or "Now" (`"now"`), JSON pretty printed in mono (at most 3 lines in the table, full in the dialog). `null` shows "None". Sent as spec 0028's JSON per type:

- **Text**: the field's text; an empty field is no default, so an empty string default cannot be entered here (a stored one shows `""`). At most 1,000 characters, no control character but tab and newline.
- **Integer**: whole numbers within JavaScript's safe range (±9,007,199,254,740,991) only, sent as a JSON number; anything larger is refused on the field rather than rounded. A larger stored default (set through the API) shows as the browser parsed it.
- **Decimal**: `^-?[0-9]{1,1000}(\.[0-9]{1,1000})?$`, sent as the typed string.
- **Boolean**: a Yes, No or None select.
- **Enum**: a select of the column's values (or the values being entered).
- **Datetime**: a mode select (None, Now, A fixed time); a fixed time is a text field taking ISO 8601 with its offset (`2026-12-08T09:30:00Z` or `+02:00`), not `datetime-local`, which has no offset. A stored fixed time shows as the server gives it (UTC, six fraction digits).
- **JSON**: a text area; empty is no default, JSON `null` is refused (spec 0028), at most 10,000 characters serialized, no `\u0000`.
- An edited default is compared with the snapshot by its text; a change the server finds equal answers `no_change`, shown in the alert.

### Field errors

`field-errors.ts` maps a problem's `errors[].field` onto dialog fields per dialog; anything unmapped goes to the dialog's alert (AC-13). `i` is the operation's index in the request.

| Dialog       | Server field                                                                                                                        | Form field                                                                                  |
| ------------ | ----------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------- |
| Add column   | `operations[0].column`, `.column_type`, `.required`, `.default`, `.values` and `.values[j]`, `.references`, `.on_delete`, `.unique` | name, type, required, default, values, target table, on delete, unique                      |
| Edit column  | with a rename: `operations[0].new_name` → name, `operations[1].<field>`; without: `operations[0].<field>`                           | `required`, `default`, `drop_default` → default; `values` → values; `on_delete` → on delete |
| New table    | `operations[0].table`                                                                                                               | table name                                                                                  |
| New table    | `operations[k+1].<field>`                                                                                                           | column row `k`, fields as in Add column                                                     |
| Rename table | `operations[0].new_name`                                                                                                            | new name                                                                                    |
| Add index    | `operations[0].columns` and `.columns[j]` → position `j`; `.unique`                                                                 | the positions, unique                                                                       |
| Permissions  | `operations[0].rules.<action>` and `.rules.<action>[j]`                                                                             | that action's fieldset                                                                      |

### Routes and helpers

- `subNav` lists all four `databaseNav` routes under the Database route, so `railFor` and `isCurrent` know them.
- `tableHref(route, project, table)` beside `projectHref` builds table addresses.
- The Database `layout.tsx` reads `?table=` with `useSearchParams` inside Suspense, as every project page does.

### API surface

No new endpoint. The pages call (spec 0028, spec 0030), each with `{ project }`:

| Operation           | Method and path                                                                     | Used by                     | Role      |
| ------------------- | ----------------------------------------------------------------------------------- | --------------------------- | --------- |
| `schema.get`        | `GET /v1/db/schema`                                                                 | Every page                  | viewer    |
| `migration.list`    | `GET /v1/db/migrations?status&limit&cursor`                                         | Migrations                  | viewer    |
| `migration.get`     | `GET /v1/db/migrations/{id}`                                                        | Migration sheet             | viewer    |
| `migration.plan`    | `POST /v1/db/migrations`                                                            | Every change, Plan again    | developer |
| `migration.apply`   | `POST /v1/db/migrations/{id}/apply` (also with `Orvano-Dry-Run: true` for Test run) | Review dialog               | developer |
| `migration.discard` | `DELETE /v1/db/migrations/{id}`                                                     | Cancel, Discard, Plan again | developer |

Errors the pages handle by code: `request.validation_failed`, `db.migration_invalid`, `db.limit_reached`, `db.confirmation_required` (shown as a generic failure: the console always sends the plan's names), `db.migration_failed`, `db.plan_stale`, `db.migration_expired`, `db.apply_in_progress`, `db.migration_not_planned`, `db.migration_not_found`, `project.not_found` (the project guard's job). Others show the problem's title and hint.

### Value sourcing

| Action         | Value                                                 | Source                                                                                 |
| -------------- | ----------------------------------------------------- | -------------------------------------------------------------------------------------- |
| Every page     | Project                                               | `useProjectId()` (`?project=`)                                                         |
| Every page     | Tables, columns, indexes, rules, version              | `schema.get`                                                                           |
| Table pages    | The table                                             | `?table=` matched against `schema.get` tables by name                                  |
| Schema tab     | "Unique" on a column                                  | An index in the table with `unique`, exactly one column, that column                   |
| Schema tab     | Relation target and on delete                         | `column.references`, `column.on_delete`                                                |
| Landing        | Column and index counts                               | `columns` without `system`, `indexes.length`                                           |
| Every change   | `operations`                                          | The dialog's fields through `operations.ts`                                            |
| Every change   | `description`                                         | The template per change in AC-4 to AC-8                                                |
| Edit column    | Which fields changed                                  | Form values against the column in `schema.get`                                         |
| Permissions    | Changed actions                                       | Each list (normalized order, spec 0030 AC-2) against `table.rules`                     |
| Review         | SQL, warnings, `confirm`, `destructive`, change lines | The plan (`Migration`) the server answered                                             |
| Review         | The typed names to match                              | `plan.confirm`                                                                         |
| Review         | Failed statement and message                          | `OrvanoApiError.errors[0]` (`field` `sql[n]`, `code`, `detail`)                        |
| Review         | Wait time                                             | `OrvanoApiError.retryAfter`                                                            |
| Status message | New version                                           | `Migration.version` in the apply answer                                                |
| Migrations     | Status badge                                          | `status`, and `stale` for `planned`                                                    |
| Migrations     | Who and when                                          | `planned_by.name` (else its `type` in words), `created_at`; `applied_by`, `applied_at` |
| Every control  | Can change                                            | `hasRole(useRole(), "developer")`                                                      |

### Key invariants

- Nothing changes the schema except an "Apply" press on a plan the person has seen in the review dialog.
- Apply for a plan with names to confirm is never enabled until every name is typed exactly.
- Operations are built only from validated fields; the console never sends SQL.
- A plan the console made and the person cancelled is discarded.
- The pages show the server's SQL and warnings, never ones the console computed.

### Security model

- Management surface only, as specs 0028 and 0030 set: viewers read, developers and admins change; the server checks the role on every call and the CSRF header rides on every change (the console transport).
- The project comes from `?project=` and the project guard; every call passes `{ project }`.
- The typed name is a guard against mistakes, not against a hostile member: a developer may change the schema anyway. Agents go through the approval queue later (feature 39).
- No secrets are shown or stored. User IDs in rules are shown as IDs.

### Configuration required

None.

### Observability

None new: the server's `Orvano.Database` meter and the audit log already record every plan, apply and discard.

### Docs site

The "In the console" sections: where the pages are, that each change is shown as a migration with its SQL and warnings before it runs, Test run, typing the name for drops, the Migrations page and applying a plan made by the CLI or an agent; on the permissions page, the four checkboxes, labels and users. No new page or sample, so the docs sidebar test is unchanged.

### Critical test scenarios

- Navigate the area: panel lists tables with the current one marked, tabs switch with `aria-current`, the rail's Database is current, a missing table and an unknown table show their states, verifies **AC-1**, **AC-2**
- Schema tab renders system columns first with badges, relation, enum, defaults and unique, verifies **AC-3**
- Add a column: client errors on a reserved name and a bad default; plan sends `add_column`; review shows SQL and warnings; apply sends `{}`; status message and refetch, verifies **AC-4**, **AC-9**, **AC-12**
- Edit a column with a rename and required: one plan with `rename_column` then `alter_column`; Save disabled with no change, verifies **AC-5**
- Drop a column: review asks to type `posts.title`; Apply disabled until exact; apply sends the name; Test run sends it with the dry run header and shows the pass message, verifies **AC-10**, **AC-11**
- New table with two columns, rename table (address moves), drop table (lands on the landing page), verifies **AC-6**
- Indexes: add a two column unique index, json columns not offered, drop a non system one, system has no Drop, verifies **AC-7**
- Permissions: tick Anyone on read, add `label:admin` to delete, a bad label and a duplicate refused, needs_read shown, Save sends only changed actions, the exposes warning shows in review, verifies **AC-8**, **AC-9**
- Cancel discards the plan and focus returns, verifies **AC-9**
- Apply failures: migration_failed marks statement 2, plan_stale offers Plan again (new plan, old discarded), apply_in_progress shows the wait, verifies **AC-12**
- Plan errors map `operations[2].default` onto the New table dialog's second column and list the rest, limit reached links to planned migrations, verifies **AC-13**
- Migrations page: filter by status in the address, load more, badges, sheet by `?migration=`, apply from the sheet with typed names, discard, stale shows Plan again, unknown ID, verifies **AC-14**, **AC-15**
- Viewer: no change controls on any page, disabled rule inputs, the note, verifies **AC-16**
- axe in light and dark on every page, the destructive review and the sheet, verifies **AC-17**
- `contract export --check`, `generate --check`, the docs build, verifies **AC-18**

### Handed to later specs

| Feature                   | What it takes from here                                                                                                                                                                                                                     |
| ------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 33. Table editor          | Adds Rows as the first entry of `databaseTabs` at `/project/database/?table=`, points the panel's table links at it, adds row counts to the panel, and reuses `MigrationReview` for any schema change it offers (the mockup's "Add column") |
| 37. Typed models          | Nothing new; `schema.get` stays the source                                                                                                                                                                                                  |
| 39 and the approval queue | The review dialog's parts (`change-lines.tsx`, `sql-block.tsx`) render a pending migration in the queue                                                                                                                                     |

## Build plan

1. The thread: `databaseNav` and `subNav`, the area layout with the table panel, the landing, the Schema tab read only, the `schema.get` query and fixtures; Add column (text only) planned, reviewed and applied end to end with a Playwright test, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-9**, **AC-12**
2. Column shapes: every type, defaults, enum values, relations, Zod rules, field error mapping; Edit column, Drop column with typed names, Test run, the apply failure states, satisfies **AC-4**, **AC-5**, **AC-10**, **AC-11**, **AC-12**, **AC-13**
3. Tables and indexes: New table, Rename table, Drop table, the Indexes tab and its dialog, satisfies **AC-6**, **AC-7**
4. The Permissions tab and its rules editor, satisfies **AC-8**
5. The Migrations page and sheet, applying and discarding from history, Plan again, satisfies **AC-14**, **AC-15**, **AC-12**
6. Roles, accessibility and axe across the area, satisfies **AC-16**, **AC-17**
7. Close: the docs sections, the `--check` runs, the console and docs suites, amendments to specs 0028 and 0030 and the scope hand over to row 33, satisfies **AC-18**

## Consequences

**Good**:

- Every console schema change goes through the same plan, review and apply as the CLI and agents, so what a person sees is what runs.
- Drops can't happen by accident, and rules can't open a table to everyone without the `exposes` warning in front of the person.
- No server, contract or SDK change, so this lands without touching the files the parallel features (31, 38) change.
- Feature 33 slots the Rows tab in without moving a route.

**Bad**:

- Each change is its own migration, so shaping a table by hand leaves a long history and moves the version for each step (New table bundles the first columns to soften this).
- Every other open plan goes stale after an apply here (spec 0028), including an agent's.
- A cancelled review whose discard fails leaves a plan until the trim (7 days after it expires).
- The diff shows what each operation sets, not the value it replaced (an `alter_column` line says `required`, not "was optional").
- No row counts in the panel until feature 33.

## Follow-up

- [x] Amend spec 0028 (handed row 34 done) and spec 0030 (feature 34 note done) in `/develop`'s close
- [x] Note the hand over on scope row 33 (Rows tab first, landing with `?table=`, row counts)
- [x] `/sync`: the `src/database/` row and the review dialog pattern in `console/AGENTS.md`
