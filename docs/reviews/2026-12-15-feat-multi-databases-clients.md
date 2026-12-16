# Review, feat/multi-databases (clients half), 2026-12-15

**Reviewed by**: Sonnet 5.5 (fresh reviewer, read only)
**Scope**: about 180 files under console, cli, sdks, tools, deploy, skills, templates, examples and website/samples, branch vs main (generated code skipped)
**Verdict**: Changes requested

## Summary
The client half moves almost everything to the new database aware paths, channels and keys. Query keys include the database, the delete flow needs the typed name, the default database is never offered for delete, config as code makes an agent ask for approval, and the three SDKs have the same shape. The headline problems are two docs samples that still call MCP tools without the now required `database` argument, a delete dialog whose cancel path probably sends focus to the page heading, recents in the palette that forget which database a table belonged to, and missing CLI tests for the new flags and the `databases` commands.

## Major
### 🟠 MCP samples call tools without the required `database` argument, `website/samples/typescript/mcp-client.ts:49`
**Problem**: `plan_migration` (line 49), `apply_migration` (73), `insert_rows` (75) and `query_rows` (79) are called with no `database`. `mcp-explain-error.ts:31` calls `query_rows` with `{ table: "no_such_table" }` only. AC-22 makes `database` required on every table tool, and the docs page `start/mcp.mdx` already says so.
**Why it matters**: These samples compile, so the docs build passes, but anyone who runs them gets a validation error from the first tool call. The explain error sample would still "fail" but for the wrong reason, so it teaches the wrong thing. It breaks AC-27 (every sample moves to the new names).
**Suggested fix**: Add `database: "default"` to each call, and add a line saying where the name comes from. Search all `website/samples` and `skills` for other tool calls that take a table.

### 🟠 Delete dialog likely returns focus to the heading on cancel, `console/src/database/databases/databases-page.tsx:191`
**Problem**: `onCloseAutoFocus` reads `deleting?.name` to find the row's Delete button. `deleting` is set to `null` by the same close that triggers the handler, and Radix calls the latest handler after the re render, so `deleting` is already `null`. The code then falls through to focusing the page heading even when nothing was deleted.
**Why it matters**: Pressing Cancel or Escape moves a keyboard user from the row they were on to the top of the page (WCAG 2.4.3 focus order). The test only covers focus after a real delete (`databases.spec.ts:225`). I did not run it, so this needs a quick check, but the logic reads that way.
**Suggested fix**: Keep the name of the opener in a ref set when the dialog opens (not state that is cleared on close), and use it in `onCloseAutoFocus`. Add a Playwright case: open Delete, press Escape, expect the same row's Delete button focused.

### 🟠 Palette recents forget the database of a table, `console/src/palette/command-palette.tsx:733`
**Problem**: A recent table is stored as kind `table` with only the table name as `key` (`recents.ts`). When it is shown again, the code looks the name up in the tables of the currently open database. A table `events` chosen in `analytics` shows as a recent while `default` is open, and its link goes to `default`'s `events` if that exists. If it does not, the recent is dropped as "gone" although it still exists in `analytics`.
**Why it matters**: One database's table is opened under another database. That is the exact mix up the feature must avoid, and it can send an edit to the wrong database.
**Suggested fix**: Store the database in the recent (for example key `analytics/events` or a `database` field) and build the link from it. Check existence against that database, or drop table recents that belong to a database that is not open.

### 🟠 No CLI tests for `--database` on the db commands or for `orvano databases`, `cli/Orvano.Cli.Tests`
**Problem**: `ConfigDatabasesTests` covers plan, apply and pull well. But nothing exercises `db migrate new|status|up --database analytics` writing to `orvano/migrations/analytics/`, `db pull --database`, `db rows --database`, `types --database` (the path), a bad `--database` value (`DbCommands.DatabaseOf`), or `databases delete` (typed name, `--confirm`, `--yes`, agent token going to `request_delete`). `MigrateTests` only had its paths changed to `/v1/db/default/...`.
**Why it matters**: AC-24 is the CLI contract, and folder handling for existing projects (default stays in the root, others in a subfolder) is easy to break. These are the paths users type.
**Suggested fix**: Add tests through `Cli.RunAsync` for each flag above, including that `default` still reads the root folder and ignores subfolders, and that `databases delete default` and a missing `--confirm` are refused.

## Minor
### 🟡 Rows grid keeps its page cursors when only the database changes, `console/src/database/rows/rows-tab.tsx:371`
The `RowsGrid` key is `table|filter|sort|size`. Opening the same table name in another database by editing `?database=` or using browser history keeps the old cursor stack, so the first read uses a cursor from the other database. Query keys do include the database, so data does not mix, but the paging state does. Add `database` to the key.

### 🟡 Migration flow keeps an open plan if `database` changes under it, `console/src/database/review/use-migration-flow.tsx:145`
`options` follows the current database, but a plan already held in `live` belongs to the old one. Apply or discard would then call the new database's path with the old plan ID and get `db.migration_not_found`. The modal review blocks the switcher, so only history navigation reaches it. Discard the plan, or pin its database, when `database` changes.

### 🟡 Typed name is cleared even when the delete fails, `console/src/components/type-to-confirm.tsx:46`
`setTyped("")` runs on submit, so after a `db.database_busy` answer the person must type the name again. Acceptable, but the busy hint says retry; keep the text on failure.

### 🟡 Stale three part patterns in config fixtures, `tools/fixtures/config/valid/full.json:39`
`db.notes.*` appears in the fixtures (also `export/answers.json`, `expected.json`, several `invalid/` files). AC-16 says the server now refuses such a pattern at save. The offline tests still pass, but the "valid" example is no longer valid against a server. Move them to `db.default.notes.*`.

### 🟡 Existing subfolders under `orvano/migrations/` now fail the plan, `cli/Orvano.Cli/Commands/Config/ConfigPlanner.cs:343`
Any folder there (such as an archive folder someone made) is refused as `unknown_database` or `invalid_database_name`. That is by spec, but the message does not say the folder is simply being read as a database. Mention in the hint that every subfolder is read as a database name.

### 🟡 SDK shape differs slightly, `sdks/ts/orvano/src/core/db/db.ts:24`
C# has `Db.Name` and Dart has `db.name`, TypeScript `DatabaseClient` has no `name`. Add it, or drop it from the others, so AC-25 parity is exact.

### 🟡 Provisioner is not idempotent, `tools/Orvano.SdkTestServer/Provisioner.cs:131`
A re run against a project that already has `analytics` would answer `409` from the create and stop. Fine for a fresh server, but say so in a comment or tolerate `db.database_exists`.

## Nits
- ⚪ `console/src/database/database-frame.tsx:11` imports `EmptyState` out of order between local imports.
- ⚪ `console/src/realtime/channel.ts:3` the doc comment line is longer than the others; wrap it.

## Strengths
- Query keys are built from `dbProjectKey` and `databaseKey(project, database)`, and the project wide reads use names no database can have (`databases`, `backups`, `orvano_buckets`), so caches never share an entry between databases. `databases.spec.ts` has a case that proves it.
- The delete flow asks for the typed name, never shows Delete on `default`, treats "already gone" as done, announces the result in a live region, and has axe cases in both colour schemes.
- Config as code deletes a database only with `database:<name>` confirmed, orders it last, makes an agent use `request_delete` with `Who.Approval`, and never deletes `default`. A subfolder named `default` or with a bad name is refused before anything is sent.
- No old `/v1/db/...` path or old channel form is left in the client code I searched (console, CLI, SDKs, tools, deploy scripts, skills, examples), apart from the fixtures above. The TS and Dart realtime protocol patterns match `contract/realtime.yaml`.
- The SDK test server creates `analytics` through the management API, not the SDK under test, as AC-25 asks.

## Test coverage
- Console: `databases.spec.ts` (440 lines) covers list, create, duplicate name, delete wording and typed name, busy answer, viewer read only, switcher, not found, per database cache, palette and axe. Missing: focus after cancel, a recents case across two databases.
- SDKs: TS, Dart and C# unit tests check the paths for `default` and `analytics`, name validation and the realtime patterns; the integration suites run against both databases.
- CLI: config plan, apply and pull for databases are well tested. The `--database` flag on the hand written db commands and the generated `databases` commands are not (see Major).
- Not run: I read the code and diffs; I did not run the Playwright, node, dart or xunit suites.

## Resolution (2026-12-15, the building session)

- 🟠 MCP samples: fixed. `mcp-client.ts` and `mcp-explain-error.ts` pass `database: "default"`; `samples:check` is clean.
- 🟠 Delete dialog focus: confirmed and fixed. The page keeps the opener's name in a ref; `databases.spec.ts` checks Close and Escape give focus back to the row's Delete button (the new test fails on the old page).
- 🟠 Palette recents: fixed. A recent table keeps its database and opens there from another database (`palette.spec.ts`).
- 🟠 CLI tests: added `DatabasesTests` (`--database` on rows, types and `migrate new`, a bad name refused before any request, `databases delete` for a person and an agent). It found that an agent's delete also sent `?confirm=` to `request_delete`; `OperationCommand` now sends only the reason.
- 🟡 Rows grid key: fixed, the key starts with the database.
- 🟡 Migration flow: fixed. A database change closes the review and the cleanup discards the plan in its own database.
- 🟡 Typed name cleared on failure: left. `TypeToConfirm` is shared by eight other screens; a change there is its own task.
- 🟡 Fixture patterns: fixed, every `db.notes.*` is `db.default.notes.*`.
- 🟡 Migration subfolders: the two plan errors now say every folder in `orvano/migrations/` is read as a database.
- 🟡 SDK shape: fixed. The TypeScript `DatabaseClient` has `name`, with a test.
- 🟡 Provisioner: no change. It makes a fresh project on every run, so the create never meets an existing `analytics`.
- Nits: left as they are.
