# 0034. Schema, permissions and migrations pages: rationale

## Context

Specs 0028 and 0030 gave Orvano typed schema changes, planned into stored migrations with their SQL, warnings and names to confirm, and table rules set through the same migrations. Only the API, the CLI (spec 0031) and later MCP reach them. A developer who works in the console can see nothing of a project's tables and change nothing, so the design's promise of a schema editor, permissions and a migration history with diffs is unmet.

The forces: the console is a static export that talks only through the TypeScript SDK; every console page follows the design system, the `TableEditor` mockup's frame and WCAG AA with axe in Playwright; the table editor (feature 33) arrives later and must fit into the same Database area without moving routes. A schema change can lose data or lock a table, so whatever the console offers must show the server's own plan before anything runs, and a drop must ask for the name (spec 0028 already requires the names in `confirm`). Two features run in parallel (Rows API in the Database module, agent tokens in Auth), so a change that touches the server, the contract or the SDKs would collide with them.

Without these pages, every schema change needs hand written operation JSON, and the console cannot even show what a table looks like or who may read it.

## Options considered

### Option 1: one migration per change, planned on submit, reviewed in one shared dialog

Each dialog (column, table, index, rules) builds its operations and plans them when submitted. One review dialog shows the server's plan and applies, test runs or discards it. The history page reuses the dialog for plans made elsewhere.

**Pros**:

- The review is always the server's own SQL and warnings for exactly what was asked.
- Small dialogs, each with a clear description in the history.
- Cancelling leaves nothing behind.

**Cons**:

- A table shaped by hand leaves many migrations and version steps.
- Each apply makes every other open plan stale.

### Option 2: a draft tray, many changes in one migration

Edits collect in a tray of pending operations; one "Review changes" plans them together.

**Pros**:

- One migration and one version step for a batch of edits.
- Closer to how `orvano/migrations/` files hold several operations.

**Cons**:

- The pages must show the schema as it would be after the pending edits, which means simulating the planner in the browser (names, rename effects, drops), and any drift from the server's rules shows wrong state.
- Errors arrive late, after many edits, and map back to edits made minutes ago.
- The tray must survive navigation between tabs and tables.

### Option 3: a JSON operations editor with a preview

A text area for the operation list, with plan and apply buttons.

**Pros**:

- Smallest build; exposes every operation at once.

**Cons**:

- It is the syntax the console exists to hide, and it does nothing for the "add a column" person.
- Validation is only as good as reading error paths.

## Rationale

Option 1 fits the forces best. Showing the server's own plan is the core safety promise of spec 0028, and planning on submit is the only way to show it without the console guessing; Option 2 would either guess (simulate the planner) or plan late with errors far from their cause. Small migrations cost history length and staleness of other open plans, which the New table dialog softens for the most common burst (a table with its first columns), and which the CLI's files serve better for large batches anyway.

The layout follows the `TableEditor` mockup's frame (table panel, mono heading, tabs) so feature 33 adds the Rows tab and grid without moving routes; the static export's rule (no dynamic segments) puts the table in `?table=`, as user pages already put the user in `?user=`.

Keeping to the existing endpoints is both possible (every value the pages show has a source in `schema.get` or a `Migration`) and important while two parallel features change the server, the contract and the SDKs. The two missing pieces, row counts and a before and after schema diff, are deferred honestly: counts belong to the Rows API and feature 33, and a before and after diff would need the server to keep every schema version, which spec 0028 chose not to.
