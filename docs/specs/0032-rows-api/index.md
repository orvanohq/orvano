# 0032. Rows API: one generic row engine behind `/v1/db/{table}`, with a typed filter grammar, keyset cursors and every statement under the caller's rules

**Date**: 2026-12-08
**Status**: Accepted

> Amended 2026-12-09 by [spec 0033](../0033-agent-tokens/index.md): the management twins carry `.AllowsAgents(...)` with `database.read` for reads and `database.write` for changes, so an agent token (and `orvano db rows` signed in with one) reaches them; without `admin` it runs under the rules.

> Amended 2026-12-09 by [spec 0037](../0037-table-editor/index.md): handed row 33 is done. The console's Rows tab reads and changes rows through the `table_row.*` twins (members skip the rules) and builds the same `filter`, `sort` and `select` strings.

> Amended 2026-12-09 by [spec 0038](../0038-server-transactions/index.md): handed row 32 is done. `RowEngine.CreateAsync` takes the IDs a transaction made, `UpdateAsync` and `DeleteAsync` take a guard filter, and the checks `RowRequests.RunAsync` runs are shared with `TransactionRunner`. A `json` value nests at most 32 levels, not 64: a 64 level value passed the check, then failed as a `500` in the read back, the event payload and the response.

> Amended 2026-12-09 by [spec 0036](../0036-typed-models-sdk-queries/index.md): handed row 37 is done: the SDK builders send this spec's `filter`, `sort`, `select`, `limit` and `cursor` through `row.*`, with one encoding rule per value kind.

> Amended 2026-12-10 by [spec 0042](../0042-realtime-connection-events/index.md): handed row 49 is done: realtime checks `db.row.*` with `CanRead` on `row.owner_id`, and uses `old_owner_id` for `db.row.left`.

> Amended 2026-12-31: a body whose string or name holds half a surrogate pair (`"\ud800"`) or bytes that are not UTF-8 is not valid JSON and answers `400` `request.invalid` (AC-3). `0001-01-01T00:00:00Z` is stored as that time, not as `-infinity`; a row an earlier version stored as `-infinity` (and any `infinity`) still answers as the first (last) time, a filter on that time finds it, and its cursor holds `-infinity` (`infinity`), so a page neither skips nor repeats it (`InfiniteTime`). `42P01` on a statement looks the database up again: one deleted under the request answers `404` `db.database_not_found`, not `409` `db.schema_changed` (AC-16, [spec 0094](../0094-multiple-databases/index.md) AC-11).

## Summary

This spec adds the Rows API: the automatic REST endpoints every table gets, so an app can list, read, create, update and delete rows and insert many at once without writing a server. A list takes a small filter language (`status.eq.published,views.gt.10`), a sort, a `select` that can pull in a related row one level deep, a cursor for paging, and a separate count. Orvano turns all of that into parameterized SQL (values sent apart from the SQL text, never pasted in) against the table's schema document, and runs every statement through the caller runner of spec 0030, so Postgres row level security (the database filtering rows per caller) decides what each caller sees. Each change writes a `db.row.*` event and an audit row; the console, the CLI and later the MCP server and server transactions reuse the same engine.

## Requirements

**User stories**:
- As an app developer, I want every table I create to have list, get, create, update, delete and bulk insert endpoints at once, so that I ship features without writing a backend.
- As an app developer, I want to filter, sort, page and count rows and pull an author's name into each post, so that one request fills one screen.
- As an app user, I want the rows I create to belong to me and other users' private rows to stay invisible, so that I can trust the app with my data.
- As an agent or a person reading an error, I want each mistake (a misspelt column, a bad filter, a value of the wrong type) to name the field and the fix, so that I can correct it without reading docs.
- As a developer on the console or the CLI, I want to read and change rows with my membership, so that I can fix data without a server key.
- As a contributor building server transactions (32), the table editor (33), typed SDK queries (37) and the MCP tools `query_rows` and `insert_rows` (39), I want one engine that parses a query, checks it against the schema and runs it in a transaction I hand it, so that I never write row SQL again.

**Acceptance criteria**:
- **AC-1**: `GET /v1/db/{table}` answers `200` `DbRowPage`: `data` holds the rows the caller may read, in `id` ascending order when no `sort` is given, `limit` 1 to 200 (default 50, spec 0006), and `next_cursor` (`null` on the last page). Each row is a JSON object with the selected fields (AC-14) in the wire format of AC-3. A table that does not exist, a name that breaks `^[a-z][a-z0-9_]{0,62}$` or a reserved name answers `404` `db.table_not_found` (the name check is defensive: spec 0028 never makes such a table). Every rows answer carries `Cache-Control: no-store`.
- **AC-2**: `GET /v1/db/{table}/{row_id}` answers `200` with the row (shaped by `select`, AC-14), or `404` `db.row_not_found` when no row has that ID, the caller may not read it, or `row_id` is not a UUID (no SQL runs for a non UUID).
- **AC-3**: Values cross the wire by column type, and a write checks each value against its column (a mismatch is `400` `request.validation_failed`, entry `invalid_type` for a wrong JSON kind, `invalid_value` for a right kind with a bad value, field named by column, `rows[2].title` in a bulk insert). System columns map by name, not by their document type (`uuid` appears only on system columns):

  | Type | Answered as | Accepted on write |
  |---|---|---|
  | `text` | string | string with no `\u0000` |
  | `integer` | number | an integer token within 64 bits, read from the raw token (never through a double), no fraction or exponent |
  | `decimal` | string, Postgres's canonical text | a string or number token matching `^-?[0-9]{1,1000}(\.[0-9]{1,1000})?$` |
  | `boolean` | `true` or `false` | a boolean |
  | `datetime` | UTC, six fraction digits (`2026-12-08T10:15:00.000000Z`) | ISO 8601 with an offset or `Z`, at most six fraction digits, years 0001 to 9999, no space |
  | `json` | the JSON value | any JSON value with no `\u0000` in a string, nesting at most 32 deep (amended by spec 0038: 64 left no room for the row, event and response around the value), and no number of more than 1,000 digits, its exponent written out (amended 2027-01-01, SR-38: every double fits, and a value stored before still reads; the whole body, bulk and transactions included, also takes at most four times `Api:MaxJsonBodyBytes` with every number written out, else a `too_large` entry on `body`, so what is read stays in proportion to the limit on what is sent); JSON `null` stores SQL `NULL`; an update replaces the whole value |
  | `enum` | string | one of the column's `values` |
  | `file`, `relation`, and `id` | lowercase UUID string | a UUID string in any case, stored canonical |
  | `owner_id` | `usr_` ID or `null` | a `usr_` ID or `null` (bypass callers only, AC-5) |
  | `created_at`, `updated_at` | as `datetime` | never (read only) |

  `null` is answered for an empty value and accepted for any column that is not `required`.
- **AC-4**: `POST /v1/db/{table}` with a JSON object answers `201` with `Location: /v1/db/{table}/{id}` and the new row shaped by `select`. Orvano sets `id` (UUIDv7, made in .NET), `created_at` and `updated_at` (the transaction time). A column left out takes its default from the schema document (or `NULL`); a `required` column with no default left out, and a `required` column sent as `null` (even one with a default), is `required`. The body is walked by Orvano against the table's columns (exact, case sensitive keys): a field that names no column answers `400` `request.unknown_field` with a `hint` naming the closest column within edit distance 2, else listing the columns; `id`, `created_at` and `updated_at` are `request.validation_failed` entry `read_only`; a body that is not an object is entry `invalid_type` on `body`; a duplicate key is `400` `request.invalid`. When the caller may create the row but not read it (create rule wider than read), the answer is `201` with `{"id": "<uuid>"}` only and the same `Location`.
- **AC-5**: `owner_id` is set on create. Under rules it is always the caller's user (`null` for a guest or an agent without `admin`), and a body holding `owner_id` at all, on create or update, answers `400` entry `read_only` before any SQL runs. A bypass caller (server key, project member, agent with `admin`) may send `owner_id` as a `usr_` ID or `null` on create and update; left out on create it is `null`. It is checked for shape only (no existence check, no foreign key). Any caller that may read a row sees its `owner_id`.
- **AC-6**: `PATCH /v1/db/{table}/{row_id}` merges: a column left out stays, a column sent as `null` is cleared (a `required` column answers `required`), and the answer is `200` with the row shaped by `select`. Every successful update writes, even when the values are equal: `updated_at` moves to the transaction time and the event and audit row are written. An empty object answers `400` `request.validation_failed` entry `required` on `body`. A row that does not exist or that the caller may not read answers `404` `db.row_not_found`; a row the caller reads but may not update answers `403` `db.permission_denied`. Read only columns, unknown fields and values follow AC-3 and AC-4. No `Location` header.
- **AC-7**: `DELETE /v1/db/{table}/{row_id}` answers `204`. A missing or unreadable row answers `404` `db.row_not_found`; a readable row the caller may not delete `403` `db.permission_denied` (told apart by a `SELECT 1` after the delete touched nothing); a row still referenced by a `restrict` relation `409` `db.row_referenced` naming the referencing table and column (never a row). `cascade` and `set_null` run as Postgres runs them, as the table owner (spec 0030's limit), and write no events or audit rows for the child rows they touch.
- **AC-8**: `POST /v1/db/{table}/bulk` with `{ "rows": [ ... ] }` (1 to 1,000 objects; empty is `too_short`, more is `too_long`) checks every row first and answers every validation failure at once (up to 100 across all rows, fields `rows[i].<column>`; a row that is not an object is `invalid_type` on `rows[i]`), then inserts all rows in one transaction or none. Rows may hold different columns; an omitted column takes its default. A database refusal (`23505`, `23503`) stops at the first and names no row index. It answers `201` with `{ "data": [ ... ] }` in input order, each shaped by `select` (a row the caller may not read is `{"id": "<uuid>"}`), and the rows' IDs ascend in input order. Each row gets its own `db.row.created` event and audit row. Other rules are AC-3 to AC-5 per row. No `Location` header.
- **AC-9**: `filter` is one string of conditions joined by `,` (AND), each `<column>.<op>.<value>`: the column a name of this table (a column may repeat, for a range), the op one of `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `in`, `contains`, `is_null` (lowercase only), and the value either bare (no `,`, `(`, `)`, `"`; not empty; never trimmed) or in double quotes (`\"` and `\\` escapes; `""` is the empty string). `in` takes a parenthesised list of 1 to 100 such values (`tags.in.(a,"b,c")`); `is_null` takes `true` or `false`. `eq.null` compares with the text `null`. A string that does not parse answers `400` `request.validation_failed` with `in: query`, field `filter` and the character position in `detail`; a condition with an unknown column answers `400` `db.column_not_found` naming each unknown column with the closest one in the `hint`.
- **AC-10**: Each op works by column type, with the value parsed as AC-3 parses a write (a datetime's `+` must be sent as `%2B`; a space is refused with a hint saying so): `eq`, `neq` and `in` on every type but `json`; `gt`, `gte`, `lt`, `lte` on every type but `boolean`, `json` and `owner_id`; `contains` on `text` only (not `enum`), a case insensitive substring match with `%`, `_` and `\` matched literally; `is_null` on every column. An `enum` value outside `values` is refused. `neq` and comparisons never match `NULL` (SQL semantics); comparisons are made by Postgres (its collation), and `enum` compares as text, not in declared order. An op that does not fit its column's type, or a value that does not parse as it, answers `400` entry `invalid_value` on `filter[<n>]` (the condition's position, counted from 0).
- **AC-11**: `sort` is up to 3 comma separated columns, each optionally prefixed by `-` for descending (`sort=-created_at,title`); `json` columns cannot be sorted; `id` is always appended as the last key (ascending), so the order is total. `NULL` sorts as the largest value (last ascending, first descending), written explicitly as `NULLS LAST` and `NULLS FIRST`. An unknown column is `db.column_not_found`; a repeat, a `json` column or a fourth column is `request.validation_failed` on `sort[<n>]`.
- **AC-12**: Paging is keyset (no `OFFSET`): `next_cursor` encodes the last row's sort keys (`NULL` and booleans included) in wire format. A walk by cursor returns exactly once every row that the caller may read for the whole walk and whose sort keys do not change, never returns a row twice unless its sort keys changed during the walk, and may miss rows inserted behind the cursor. A cursor used with another path, `filter`, `sort` or `select` answers `400` `pagination.cursor_invalid` (spec 0006's fingerprint), as does a tampered one (wrong key count or types). A page whose last row's sort values would make a cursor longer than 8 KiB answers `400` `request.validation_failed` on `sort` (`too_long`: a sort value is too long to page by).
- **AC-13**: `GET /v1/db/{table}/count` with an optional `filter` answers `200` `DbRowCount` `{ "count": <integer> }`: the number of rows matching it that the caller may read.
- **AC-14**: `select` lists the fields to answer: column names, `*` (every column, system columns first, then the schema document's order), and relation expansions `<column>(<fields>)` or `<key>:<column>(<fields>)` one level deep, where `<column>` is a `relation` column and `<fields>` are the target table's column names (system columns and `owner_id` included) or `*` (no expansion inside). Fields are answered in this order: columns as listed (`*` expanded in place), then expansions in request order. The expansion is answered under `<key>`, or the column name without its `_id` suffix (`author_id(name)` gives `author`, and does not also answer `author_id` unless selected); a relation column whose name does not end in `_id` needs a key. The expanded value is an object of the chosen fields, or `null` when the column is `null`, or (under rules) the related row is not readable; the lateral join runs under the caller's role, so a target table with no read rule always gives `null`. Only selected fields are answered: `id` too only when selected or under `*`; sort keys that are not selected are read for the cursor and never answered. An empty `select`, a key that repeats another answered field, an expansion of a column that is not a relation, more than 10 expansions, or a nested expansion answers `400` `request.validation_failed` on `select`; an unknown column `db.column_not_found`. `select` works on list, get, create, update and bulk insert.
- **AC-15**: A write that sets a `relation` column checks the target first: under rules the target row must exist and be readable by the caller, under bypass it must exist; otherwise the answer is `422` `db.relation_not_found` naming the field (a hidden parent answers exactly like a missing one). A bulk insert checks each relation column's distinct values in one statement.
- **AC-16**: Postgres refusals map to problems that name no hidden row and no value: `23505` `409` `db.unique_violation` naming the unique index's columns; `23503` on a delete `409` `db.row_referenced`, on an insert or update `422` `db.relation_not_found` (a target deleted meanwhile); `42501` `403` `db.permission_denied`; `57014` (15 seconds under rules, 60 under bypass, spec 0005) `503` `db.query_timeout`; `55P03`, `40P01` and `40001` `409` `db.row_locked` (retry); `42703`, `42P01`, `23502` and `23514` (the table changed between reading the schema and running the statement) `409` `db.schema_changed`; `22003`, `22007`, `22008`, `22021`, `22023` and `22P02` `400` `invalid_value` on the column when it can be named, else on `body`; `54000` `400` `too_long` on the column. Any other Postgres error is a `500`. The Postgres error path logs only `SqlState`, `ConstraintName` and `TableName`, never `MessageText`, `Detail`, `Where` or a parameter.
- **AC-17**: Every statement runs through `ICallerDatabase.BeginAsync` (spec 0030): users, guests and agents without `admin` under rules as `prj_<s>_api`, keys, members and agents with `admin` as `prj_<s>_owner`. Every value is an Npgsql parameter; every identifier comes from the schema document (never from the request text), checked against the name rule and double quoted; the only text a request adds to SQL is a fixed op, sort direction or placeholder. Over HTTP with real tokens, user B lists, gets, counts, updates and deletes none of user A's rows under an owner rule, expands none of A's rows through a relation, and cannot learn whether a hidden row exists through a relation check. A unique violation (it names columns) and a `restrict` reference (it names a table and column) are the two documented exceptions of spec 0030.
- **AC-18**: Each create, update and delete writes one event and one audit row in its transaction: `db.row.created` `{ table, row }`, `db.row.updated` `{ table, row, changed, old_owner_id }` and `db.row.deleted` `{ table, row }`, each with `resource` set to the table (topic `db.<table>.created`, spec 0008), where `row` is every column of the new (or, on delete, the old) row in the wire format of AC-3 and `changed` lists the body's keys, sorted. The audit row has the event's action and time, target type `row`, target ID the row's UUID, and a `diff` built with `AuditDiff` with only the keys `table`, `id`, `owner_id` and `columns` (created) or `changed` (updated), never a value. A guest's write records the actor as `anonymous` in both the event and the audit row.
- **AC-19**: The management twins `GET` and `POST /v1/db/tables/{table}/rows`, `GET /v1/db/tables/{table}/rows/count`, `POST /v1/db/tables/{table}/rows/bulk`, and `GET`, `PATCH` and `DELETE /v1/db/tables/{table}/rows/{row_id}` behave exactly like their client endpoints for project members, who bypass rules: viewer reads (list, get, count), developer changes. A session needs `Orvano-Csrf` on changes; a CLI login may call them. Each twin is mapped from the same endpoint definition as its client endpoint, and a test pins that each pair differs only by path, surface and access mark.
- **AC-20**: The seven client endpoints are tagged `client`, carry `.AllowsGuests().RequiresProject()` and one scope mark: reads `database.read`, changes `database.write`. A guest (no credential, `Orvano-Project` set) runs under rules as a guest; a user token passes the scope mark (spec 0013); a bad or expired token answers `401`; a key or agent token without the scope `403` `auth.scope_required`; a console session cookie is never read there (spec 0030), so a member's browser call runs as a guest; a key or user token on a management twin `403` `auth.forbidden`.
- **AC-21**: Every change supports `Orvano-Dry-Run` and `Idempotency-Key` (spec 0006): a dry run runs the statements and rolls back, answering the envelope with the result it would send and the events in `effects.events` (the same shape on client endpoints and twins); an `Idempotency-Key` replay answers the saved response without running again. A guest's answers are not saved (any anonymous caller's), so a guest's retried create may create twice; a bulk answer larger than `Api:Idempotency:MaxStoredBodyBytes` follows spec 0006 AC-14 (the docs suggest `select=id` on big bulks).
- **AC-22**: Limits hold, each a `400` `request.validation_failed` entry (`too_long` for lengths and counts): `filter` at most 4,096 characters and 20 conditions, `in` 1 to 100 values, `sort` 3 columns, `select` 10 expansions and 2,048 characters, bulk 1 to 1,000 rows (and spec 0006's 1 MiB body). A repeated or empty `filter`, `sort` or `select`, and any query parameter an endpoint does not take (list: `filter`, `sort`, `select`, `limit`, `cursor`; count: `filter`; get and changes: `select`), answers `400` `request.validation_failed` entry `unknown_field` (or `invalid_value` for a repeat or empty value) with `in: query`. A column added or renamed by a migration is usable on the very next request (the schema is read by version, never stale).
- **AC-23**: The CLI gains `orvano db rows list|get|count|insert|update|delete <table>` over the management twins, with `--filter`, `--sort`, `--select`, `--limit`, `--cursor` and `--all` on `list`, `--data <json>` or `--file <path|->` on `insert` (an object creates one row, an array of 1 to 1,000 uses bulk) and `update` (an object only), and spec 0031's `--json`, `--dry-run`, exit codes and printed hints.
- **AC-24**: `contract/` gains the 14 operations (`row.*` and `table_row.*`), the three events, the schemas `DbRow`, `DbRowPage`, `DbRowBulkInsert`, `DbRowBulkResult` and `DbRowCount`, and the new error codes; each operation has a contract case; `contract export --check` passes. The SDK generator accepts a named schema that is a free form object (`additionalProperties: true`, no properties) as a map type (`Record<string, unknown>` in TypeScript, `Map<String, Object?>` in Dart). The SDKs are regenerated (`generate --check` passes): the public TypeScript and Dart SDKs gain the `row` service, `@orvano/management` the `table_row` service. The docs site gains `/docs/database/rows/` with one compiled TypeScript sample, and `/docs/cli/reference/` the `db rows` commands. The meter `Orvano.Database` counts row requests and their outcomes.
- **AC-25**: A caller under rules for whom the table is closed (no principal in any of the four lists can match them, for a row they own, a row with no owner or a row of another user) gets `404` `db.table_not_found` from every endpoint, before the query or body is read, so no column name or hint reaches them. A caller who can reach the table but whose rules can never allow this write (create, update or delete) gets `403` `db.permission_denied` before the body is checked. Bypass callers skip this check.

## Decision

**Chosen option**: Option 1: one generic row engine in the Database module that parses `filter`, `sort` and `select` into a typed query, checks it against the cached schema document, builds parameterized SQL with keyset paging, and runs it in a transaction the caller hands it, exposed as `client` endpoints under `/v1/db/{table}` and as `management` twins under `/v1/db/tables/{table}/rows`.

**Implementation skills**: `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`)

Calls made here (engineer's picks first, then the rest, each with its runner up):
- **Events carry the full row** (engineer's pick): realtime (49, 50), webhooks and function triggers push without reading the row again, and realtime checks rules with the evaluator on `owner_id`. Events live 24 hours (spec 0008); a row is bounded by the 1 MiB body. Runner up: IDs only, which makes every delivery read the row and loses a deleted row's values.
- **Audit diffs name columns, never values** (engineer's pick): app users' data never sits in the append only audit log, which cannot be scrubbed for 90 days. Runner up: before and after values.
- **Management twins and CLI commands now** (engineer's pick): the table editor (33) builds only UI, and `orvano db rows` works with a CLI login. Each twin is mapped from its client endpoint's definition, so the pairs cannot drift. Runner up: client and server endpoints only, leaving 33 to add twins.
- **`col.op.value` filters joined by AND** (engineer's pick), one `filter` string with quoting; `or(...)` groups are deferred. The generator refuses array query parameters, and the chained SDK style (37) builds this string easily. Runner up: JSON in `filter`.
- **Closed tables look missing** (from the cross check): a caller under rules who can match no principal on a table gets `404` before anything is parsed, so guests cannot list tables or learn column names from hints; a write the rules can never allow is `403` before the body is checked. Runner up: answer an empty list, which tells a guest the table exists and hands out column names in hints.
- **Row IDs are plain UUIDs on the wire**; `owner_id` is a `usr_` ID. A user table has no Orvano prefix to give, and relation values must equal the target's `id`; `owner_id` names an Orvano user, so it follows spec 0005's prefixed IDs. Runner up: plain UUID for `owner_id` too, which hides that it is a user.
- **`decimal` answered as a string**, accepted as a string or a number token, read with `::text`: `numeric` is exact and a JSON number in JavaScript is not. `integer` stays a JSON number (documented: beyond 2^53 JavaScript loses digits). Runner up: decimals as numbers, which silently round money.
- **Schema names start with `Db`** (`DbRow`, `DbRowPage`): a Dart `Row` would clash with Flutter's `Row` widget in every app that imports both. Runner up: `Row`, shorter but ambiguous in Flutter.
- **A separate count endpoint** (`row.count`): `Page<T>` stays exactly `{data, next_cursor}` (spec 0006 and the convention test), and the cost of a count is asked for on purpose. Runner up: `count=true` on list, which needs a new page shape in every SDK.
- **Keyset cursors on the sort keys plus `id`**, through the existing `PageRequest`, widened to carry `NULL` and booleans and to take a per call length limit (8 KiB for rows): stable under inserts and deletes and fast at any depth. The keyset predicate is generated per cursor value (`= $v` or `IS NULL`), so indexes stay usable. Runner up: `OFFSET`, which skips or repeats rows while the table changes and slows with depth.
- **Default order `id` ascending** (roughly creation order, UUIDv7; exact inside one bulk insert): stable, indexed by the primary key, and the order a spreadsheet grid expects. Runner up: newest first, which most Orvano lists use but which surprises a table view.
- **Expansion names drop `_id`** (`author_id(name)` gives `author`), with an explicit `key:` form for any other name, forward relations only. Runner up: expanding by target table name, which is ambiguous when two columns point at one table. Reverse expansion is deferred.
- **Canonical values come from Postgres, not .NET**: under rules `INSERT ... RETURNING` fails when the caller may create but not read, so the insert never uses `RETURNING`. Instead, before the insert, one statement with no table access (`SELECT $1::numeric::text, $2::jsonb::text, $3::timestamptz, now()`, only for the `decimal`, `json` and `datetime` values present or defaulted) gives Postgres's own canonical forms and the transaction time, and `RowValues` builds the event row from them. A test pins the built row JSON equal to a bypass read for every type. The answer reads the row back only when `PermissionRules.CanRead` says the caller may (the evaluator spec 0030 proves equal to the policies). Runner up: canonicalize in .NET, which drifts from Postgres on decimals, `jsonb` key order and time zones.
- **Update locks and reads first**: `SELECT ... FOR UPDATE` applies the read and update policies, so it returns the row only when the caller may update it; it gives the old `owner_id`, then a `SELECT 1` in the same transaction tells `404` from `403` before the `UPDATE ... RETURNING *`. Under rules the new row is always readable (read depends only on `owner_id`, which cannot change). Runner up: a bare `UPDATE`, which cannot tell a hidden row from a forbidden one.
- **Relation targets checked under the caller's rules** before the write (handed from spec 0030), so a hidden parent answers as missing. Runner up: rely on the foreign key, which runs as the owner and leaks existence.
- **`id` made in .NET** (`Guid.CreateVersion7()`, the same layout as `orvano_uuid_v7()`; a bulk insert makes its IDs and sorts them, so they ascend in input order), so the insert needs no `RETURNING` and a dry run can name the row. Runner up: the SQL default, which needs `RETURNING`.
- **Schema read by version**: each request reads `db_meta.schemas.version` inside its transaction (through `RunAsPlatformAsync`) and parses the document only when the version moved (`SchemaCache`, per project, bounded, immutable entries). This costs one extra round trip per request; measure it in the thread. Runner up: parse the document every request, slow for a 500 table project.
- **Batch writers for bulk**: `IOutboxWriter` and `IAuditWriter` gain `WriteManyAsync`, one round trip per 500 rows. Runner up: a loop of single writes, about 2,000 round trips for 1,000 rows.
- **Guests write as `anonymous`**: the outbox, the event log and the dead events gain the actor type `anonymous` (with no ID), as the audit log already has. Runner up: record a guest as `system`, which lies about who acted.
- **One engine, handed a transaction**: `RowEngine` takes an open `TenantTransaction` and the `PermissionCaller`, writes no HTTP concerns (no `Location`), and takes the dry run state from the transaction, so server transactions (32) run several writes in one, and the MCP tools (39) call it directly. Runner up: endpoints that own their transactions, which 32 would have to unpick.
- **Unknown body fields use `request.unknown_field`**, unknown columns in `filter`, `sort` and `select` use `db.column_not_found` (the design spec's example), each with the closest name in the `hint`. Runner up: one code for both, which breaks spec 0006's body rule.
- **Unknown query parameters are refused**: someone used to PostgREST sends `?title=eq.x`, which would otherwise be silently ignored and answer every row. Runner up: ignore them, as other Orvano lists do.
- **No per project concurrency limit in v1**: every query is bounded by its role's statement timeout and the rate limit tiers; `contains` and an unfiltered `count` scan, and the docs say so. Runner up: a per project limit on concurrent rows requests, which needs a shared counter and a new option.
- **CLI row commands are hand written** in `Commands/Db/` like spec 0031's `db migrate`, over the management twins, since a CLI login may call only `management`. Runner up: wait for generated CLI commands (a later feature).

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Database, API bullet | The filter is `col.op.value` joined by `,` (AND); count is `GET /v1/db/{table}/count`; row IDs are UUIDs and `owner_id` a `usr_` ID; management twins under `/v1/db/tables/{table}/rows`; `select` expansion is forward, keyed by the column without `_id` (spec 0032) |
| `docs/design/spec.md`, CLI table | Adds `orvano db rows list\|get\|count\|insert\|update\|delete` (spec 0032) |
| Spec 0006, *Lists* and *Pagination* | Rows answer a `Page` like every list; a count is its own endpoint (`row.count`). `PageRequest` and its cursor carry `null` and boolean keys, `ToPage` takes `object?[]`, and the cursor length limit is per call (default 1,024, rows 8 KiB) |
| Spec 0006, validation codes | Adds the entry code `read_only` (a field the caller may not send) |
| Spec 0008, actor | The envelope's `actor.type` gains `anonymous` (with `id` `null`), for a guest's row write; `core.outbox_events`, `core.events` and `core.dead_events` checks allow it |
| Spec 0014, actions | Adds `db.row.created`, `db.row.updated`, `db.row.deleted`; their `diff` names columns and never holds a value |
| Spec 0015, generator | Accepts a named free form object schema (`additionalProperties: true`, no properties) as a map type |
| Spec 0028, handed row 31 | Done: the Rows API reads `db_meta.schemas` by version, sets `owner_id` and never writes `id`, `created_at`, `updated_at` from a request |
| Spec 0030, handed row 31 | Done: `.AllowsGuests()`, `ICallerDatabase`, `owner_id` on create, relation checks, `RETURNING` rules, `23505` and `42501` mapping, the guest actor |
| Spec 0031, commands | Adds `orvano db rows` (hand written, over the management twins) |
| `docs/scope/database.md` | Row 31 links this spec; row 33 notes the twins exist; Deferred gains "OR filters", "Reverse relation expansion", "Filters on JSON paths and expanded relations", "Sort by an expanded column", "Upsert", "Optimistic concurrency (`If-Match`)", "Events for cascaded changes", "A per project limit on concurrent row requests" |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Database/Rows/` | `RowEndpoints` (one definition per operation, mapped on the client group and as a management twin), `RowEngine` (list, get, count, create, update, delete, create many on a given transaction), `FilterParser`, `SortParser`, `SelectParser` (to `RowQuery`), `RowQueryParameters` (the allowed query parameters per operation), `RowBody` (walks a JSON body against the columns), `RowSql` (SQL from a checked query), `RowValues` (wire to Npgsql and back per column type, the canonicalizing statement, the built row), `RowCursor` (keyset predicate), `TableAccess` (the closed table and impossible write checks), `SchemaCache`, `RowErrors` (Postgres to problems), bodies (`DbRowBulkInsert`, `DbRowBulkResult`, `DbRowCount`) |
| `server/src/Modules/Orvano.Modules.Database/DatabaseErrors.cs`, `DatabaseMetrics.cs`, `DatabaseModule.cs` | New codes, the row counters, wiring |
| `server/src/Orvano.Wire/Events/DatabaseEvents.cs` | `RowCreated`, `RowUpdated`, `RowDeleted` (resource noun `table`) |
| `server/src/Orvano.Infrastructure/Core/Writers.cs`, `Core/Migrations/` (`InitialCore` regenerated) | `WriteManyAsync` on both writers; the anonymous actor in the outbox; the widened actor checks |
| `server/src/Orvano.Infrastructure/Api/Paging/PageRequest.cs` | `null` and boolean cursor keys, a per call cursor length limit |
| `server/src/Orvano.Infrastructure/Api/Contract/` | The `DbRow` map schema and the envelope's `anonymous` actor |
| `server/src/Orvano.Wire/Errors/` | The `read_only` entry code |
| `tools/Orvano.SdkGen/` | The map type (reader, TypeScript and Dart targets, fixture, tests) |
| `cli/Orvano.Cli/Commands/Db/` | `RowsCommands` and its six subcommands; tests in `cli/Orvano.Cli.Tests` |
| `server/tests/` | `RowsUnitTests` (parsers, SQL, values, cursor), `Orvano.IntegrationTests/Rows*Tests.cs` (`RowsThreadTests`, `RowsQueryTests`, `RowsWriteTests`, `RowsIsolationTests`, `RowsManagementTests`), `ContractCases` rows |
| `contract/`, `sdks/` | Regenerated |
| `website/src/content/docs/docs/database/rows.mdx`, `website/samples/typescript/query-rows.ts`, `website/astro.config.mjs`, `website/tests/docs.spec.ts`, `website/src/content/docs/docs/cli/reference.mdx` | The docs page after Permissions, its sample, the sidebar test, the CLI reference |

### Data model

No new table. The Rows API reads and writes the project's own tables (spec 0028) and reads `db_meta.schemas`.

**`DbRow`** (contract schema): a JSON object whose keys are column names (or expansion keys) and whose values follow AC-3. Free form in the contract; typed by feature 37.

**`SchemaCache`** (memory, per instance): project to an immutable entry `(version, document, per table lookups: columns by name, relation targets, unique indexes and foreign keys by constraint name, the parsed `PermissionRules`)`, at most 1,000 projects (least recently used out; eviction is safe because entries never change). Every request reads `SELECT version FROM db_meta.schemas WHERE project_id = $1` inside its transaction and parses the document only when the version differs from the cached one. A project with no row is version 0 with no tables.

**Event payloads** (`Orvano.Wire/Events/DatabaseEvents.cs`, resource noun `table`; the table name, at most 63 characters, is a valid resource):

| Type | Payload |
|---|---|
| `db.row.created` | `table` (string), `row` (object, every column) |
| `db.row.updated` | `table`, `row` (every column after), `changed` (string array, sorted), `old_owner_id` (`usr_` or `null`) |
| `db.row.deleted` | `table`, `row` (every column before) |

**Audit rows**: action the event type, target type `row`, target ID the row's UUID (text), `diff`:
- created: `AuditDiff.Of(null, [table, id, owner_id, columns])` where `columns` is the sorted list of columns given in the request
- updated: `AuditDiff.Of([table, id, owner_id: old, changed], [table, id, owner_id: new, changed])`
- deleted: `AuditDiff.Of([table, id, owner_id], null)`

### Query grammar

```
filter     := condition ( "," condition )*
condition  := column "." op "." value
op         := "eq" | "neq" | "gt" | "gte" | "lt" | "lte" | "in" | "contains" | "is_null"
value      := scalar | "(" scalar ( "," scalar )* ")"        -- the list form only for in
scalar     := bare | quoted
bare       := one or more characters other than , ( ) "
quoted     := '"' ( any character but " and \  |  "\" ( '"' | "\" ) )* '"'

sort       := key ( "," key )*            key := [ "-" ] column
select     := item ( "," item )*
item       := "*" | column | [ key ":" ] column "(" field ( "," field )* ")"
field      := "*" | column
```

- A column and a key are `^[a-z][a-z0-9_]{0,62}$`; the op is split at the first two dots, so a value may hold dots. Nothing is trimmed or case folded.
- A field may appear once; `*` with a named column is allowed (the column is already there).
- The parser is hand written (no regular expressions over the whole string), returns a typed `RowQuery`, and reports the first syntax error with its position; checks against the schema then report every failure.

### Order of checks

Each request answers the first failure in this order: route and table name (`404` `db.table_not_found`); for a caller under rules, the closed table check (`404`) and the impossible write check (`403`, AC-25); query parameters allowed (`400`); query syntax (`400`, with position); query against the schema (`400`, every failure); body shape and values (`400`, every failure); row ID (`404` for a non UUID); then the database. A guest sending a bad filter to a closed table gets the `404`, with no hint.

### SQL

Schema `"prj_<s>"` and every identifier come from `ProjectSchema` and the schema document, quoted with `SqlText.Quote`. `$n` are parameters typed per column (`NpgsqlDbType`; arrays for `in`).

| Action | Statements |
|---|---|
| List | `SELECT <cols>[, <hidden sort keys>][, <expansion cols>] FROM "s"."t" AS r [LEFT JOIN LATERAL (SELECT <fields> FROM "s"."target" AS x WHERE x."id" = r."author_id") AS e1 ON true ...] WHERE <filter> [AND <keyset>] ORDER BY <keys> LIMIT $n` (limit plus one) |
| Count | `SELECT count(*) FROM "s"."t" AS r WHERE <filter>` |
| Get | the list shape with `WHERE r."id" = $1` |
| Create | relation checks (`SELECT "id" FROM "s"."target" WHERE "id" = ANY($1)` per relation column), the canonicalizing `SELECT` (no table), `INSERT INTO "s"."t" ("id", "owner_id", <sent columns>) VALUES (...)` (no `RETURNING`; omitted columns take `DEFAULT`), then the get shape when `CanRead` |
| Bulk | the same, one multi row `INSERT` per chunk under 32,000 parameters, with the union of the rows' columns and `DEFAULT` for a cell a row left out |
| Update | `SELECT "owner_id" FROM "s"."t" WHERE "id" = $1 FOR UPDATE`; none: `SELECT 1 FROM "s"."t" WHERE "id" = $1` in the same transaction tells `403` (found) from `404`; relation checks; `UPDATE "s"."t" SET <sent columns> WHERE "id" = $1 RETURNING *`; then the get shape when `select` holds an expansion |
| Delete | `DELETE FROM "s"."t" WHERE "id" = $1 RETURNING *`; none: the `SELECT 1` check for `403` or `404` |

- Filter ops: `eq` `= $n`, `neq` `<> $n`, comparisons, `in` `= ANY($n)` with a typed array, `contains` `ILIKE '%' || $n || '%' ESCAPE '\'` with `\`, `%` and `_` escaped in .NET, `is_null` `IS [NOT] NULL`.
- Order: `ORDER BY` each key as `ASC NULLS LAST` or `DESC NULLS FIRST`, then `r."id" ASC`.
- Keyset for keys `k1..kn` (sort columns then `id`): the OR over `i` of `(k1..k(i-1) equal) AND (ki after)`, generated per cursor value. "Equal" is `ki = $v` for a value and `ki IS NULL` for a `NULL`. "After" ascending is `(ki > $v OR ki IS NULL)` for a value and `false` for a `NULL`; descending is `ki < $v` for a value and `ki IS NOT NULL` for a `NULL`. Comparisons are always made by Postgres.
- Reading: `decimal` columns are selected as `"col"::text`, `json` as `"col"::text` and passed through as raw JSON, `datetime` read as UTC and formatted with six digits, `owner_id` turned into a `UserId`, UUIDs lowercase.
- The canonicalizing statement: `SELECT now()` plus one `$n::numeric::text`, `$n::jsonb::text` or `$n::timestamptz` per `decimal`, `json` or `datetime` value sent or defaulted (a `"now"` default is the transaction time). It reads no table, so it runs under any rules.

### Flows

**A client request**: the pipeline identifies the caller (or none, a guest), resolves the project, checks the scope; the handler calls `ICallerDatabase.BeginAsync`, reads the schema version and the cached document, then runs the checks in the order above, the statements, writes the events and audit rows through `RunAsPlatformAsync` (one batch for bulk), builds the answer, and commits through `TenantTransaction.CommitAsync` (rolls back in a dry run). `ProjectNotProvisionedException` answers `404` `project.not_found`.

**A management twin**: the same endpoint definition mapped on the management group with the role marks; `ICallerDatabase` makes the member a bypass caller.

**The engine for later features**: `RowEngine` methods take `(TenantTransaction, PermissionCaller, StoredSchema, RowQuery or values, CancellationToken)` and return typed results or throw `ApiException`; the event and audit writes happen inside each write method, so a server transaction (32) composes several writes and commits once.

### API surface

Client endpoints, tagged `client`, `.AllowsGuests().RequiresProject()`; changes accept `Idempotency-Key` and `Orvano-Dry-Run`:

| Name | Method and path | Scope | Query or body | Success | Errors |
|---|---|---|---|---|---|
| `row.list` | `GET /v1/db/{table}` | `database.read` | `filter?`, `sort?`, `select?`, `limit`, `cursor` | `200` `DbRowPage` | `404` `db.table_not_found`; `400` `request.validation_failed`, `db.column_not_found`, `pagination.*`; `503` `db.query_timeout`; `409` `db.schema_changed`, `db.row_locked` |
| `row.count` | `GET /v1/db/{table}/count` | `database.read` | `filter?` | `200` `DbRowCount` `{count}` | as list |
| `row.get` | `GET /v1/db/{table}/{row_id}` | `database.read` | `select?` | `200` `DbRow` | `404` `db.table_not_found`, `db.row_not_found`; `400` as list |
| `row.create` | `POST /v1/db/{table}` | `database.write` | `select?`; body `DbRow` | `201` `DbRow` with `Location` | `400` `request.unknown_field`, `request.validation_failed`, `request.invalid`; `403` `db.permission_denied`; `409` `db.unique_violation`, `db.row_locked`, `db.schema_changed`; `422` `db.relation_not_found`; `404` `db.table_not_found` |
| `row.create_many` | `POST /v1/db/{table}/bulk` | `database.write` | `select?`; body `DbRowBulkInsert` `{rows}` | `201` `DbRowBulkResult` `{data}` | as create |
| `row.update` | `PATCH /v1/db/{table}/{row_id}` | `database.write` | `select?`; body `DbRow` | `200` `DbRow` | as create, plus `404` `db.row_not_found` |
| `row.delete` | `DELETE /v1/db/{table}/{row_id}` | `database.write` | | `204` | `404` `db.row_not_found`; `403` `db.permission_denied`; `409` `db.row_referenced`, `db.row_locked` |

Management twins, tagged `management`, `.RequiresProject()`, `Orvano-Csrf` for a session: `table_row.list` (`GET /v1/db/tables/{table}/rows`), `table_row.count` (`GET .../rows/count`), `table_row.get` (`GET .../rows/{row_id}`) with `.RequiresRole(Viewer)`; `table_row.create` (`POST .../rows`), `table_row.create_many` (`POST .../rows/bulk`), `table_row.update` (`PATCH .../rows/{row_id}`), `table_row.delete` (`DELETE .../rows/{row_id}`) with `.RequiresRole(Developer)`. Same inputs, answers and errors.

Routing: the reserved table names of spec 0028 (`tables`, `migrations`, `schema`, `transactions`, `types`) keep `/v1/db/{table}` apart from the management routes, and literal segments (`count`, `bulk`) win over `{row_id}`. A method a management route lacks falls through to the client route and answers as a client request (`POST /v1/db/schema` is `404` `db.table_not_found`). `GET /v1/db/tables/count` stays `table.get` for a table named `count`, and a table named `count` or `bulk` is reachable at `/v1/db/count` and `/v1/db/count/count`. A test walks every reserved name with every method on both surfaces.

### CLI

`orvano db rows <subcommand> <table>`, hand written in `cli/Orvano.Cli/Commands/Db/`, calling the management twins with the stored CLI login and the linked project (spec 0031):

| Command | Calls | Prints |
|---|---|---|
| `list <table> [--filter] [--sort] [--select] [--limit] [--cursor] [--all]` | `table_row.list`; `--all` follows `next_cursor`, with `--limit` as the page size | A table: columns from the first row, values cut at 60 characters, `json` compact; then the next cursor. `--json` prints the page, or with `--all` one JSON array (buffered, with a warning on stderr past 100,000 rows) |
| `get <table> <id> [--select]` | `table_row.get` | The row as indented JSON |
| `count <table> [--filter]` | `table_row.count` | The number |
| `insert <table> (--data <json> \| --file <path\|->) [--select]` | `table_row.create` for an object, `table_row.create_many` for an array (empty or over 1,000 rows is `cli.input_invalid` before any call; `-` reads stdin to the end) | The rows |
| `update <table> <id> (--data \| --file) [--select]` | `table_row.update` (an object only) | The row |
| `delete <table> <id>` | `table_row.delete` | A one line confirmation |

Every command takes `--json` and the changes `--dry-run`; errors print the problem's `hint` and use spec 0031's exit codes (`404` gives 5, `409` gives 7, `400` and `422` give 6, `403` gives 4).

### Error codes

| Code | Status | Meaning |
|---|---|---|
| `db.table_not_found` | 404 | Exists (spec 0028); also for a reserved or badly formed name, and a table closed to the caller (AC-25) |
| `db.row_not_found` | 404 | No such row, or the caller may not read it |
| `db.column_not_found` | 400 | `filter`, `sort` or `select` names a column the table lacks; `errors` lists each, the hint names the closest |
| `db.permission_denied` | 403 | The rules do not let the caller do this, or Postgres refused the row (`42501`) |
| `db.relation_not_found` | 422 | A relation value names no row the caller can read |
| `db.unique_violation` | 409 | A unique index already holds this value; names the columns, not the value |
| `db.row_referenced` | 409 | A `restrict` relation still points at the row |
| `db.row_locked` | 409 | Another request holds the row (`55P03`, `40P01`, `40001`); retry |
| `db.query_timeout` | 503 | The statement passed its timeout; narrow the filter or add an index |
| `db.schema_changed` | 409 | A migration changed the table during the request; retry |

Each with a hint and `docs_url` `/docs/database/rows/`. Shape errors use `request.validation_failed` with spec 0006's entry codes plus `read_only`, `request.unknown_field` for body fields, and `request.invalid` for a duplicate body key.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Every request | Project | `ITenantContext.ProjectId`, or `AnonymousProject` for a guest (spec 0030) |
| Every request | Access, claims, role | `ICallerDatabase` (spec 0030) |
| Every request | Columns, types, required, defaults, relation targets, unique indexes, rules | The schema document for the version read in the transaction (`SchemaCache`) |
| Every request | Closed table, impossible write | `PermissionRules` from the table's `rules`, evaluated for the caller with the owner the caller, `null` and another user |
| List | Order | `sort`, else `id` ascending; `id` always last |
| List | `next_cursor` | `PageRequest.ToPage` from the last kept row's sort keys in wire format |
| Count | `count` | `count(*)` under the caller's rules |
| Create | `id` | `Guid.CreateVersion7()`; bulk sorts its new IDs so they ascend in input order |
| Create | `created_at`, `updated_at` | The column defaults (`now()`); the built event row takes `now()` from the canonicalizing statement, the same transaction time |
| Create | `owner_id` | Rules: `PermissionCaller.UserId`; bypass: the body's `owner_id` or `null` |
| Create | Omitted columns | The column's `default` in the document (`"now"` is the transaction time), else `NULL` |
| Create | Canonical `decimal`, `json`, `datetime` values for the event | The canonicalizing statement |
| Create | Whether to answer the full row | `PermissionRules.CanRead(caller, owner)` |
| Update | `old_owner_id`, `403` or `404` | The `FOR UPDATE` read and the `SELECT 1` check |
| Update | `changed` | The body's keys, sorted |
| Every write | Event `row` | Create: `RowValues` built row; update and delete: `RETURNING *` |
| Every write | Event and audit actor | `ITenantContext.Actor`, or `anonymous` for a guest |
| Every write | Event and audit time | The clock read once per request |
| Expansion | Expanded object | The lateral join under the caller's role, `null` when no row comes back |
| Unique violation | Columns named | `PostgresException.ConstraintName` mapped to the index in the document |
| Restrict violation | Referencing table and column | `ConstraintName` mapped to the relation column in the document |
| Type refusal from Postgres | Column named | The parameter position of the failing statement when Postgres reports it, else `body` |
| Errors | Closest column in the hint | Edit distance (at most 2) over the table's column names |

### Key invariants

- No row SQL runs except through `ICallerDatabase` or a transaction it opened; no identifier in row SQL comes from request text; every value is a parameter.
- Under rules, a caller reads, counts, expands, updates and deletes exactly the rows the table's policies allow, and every created row's `owner_id` is the caller or nobody.
- A request never writes `id`, `created_at` or `updated_at` from its body.
- Every row change through the API has exactly one event and one audit row, with the same action and time, in the change's transaction; no audit diff holds a row value. (Cascaded changes have none.)
- A cursor is valid only for the query that made it.
- A hidden row answers like a missing row on every endpoint and every error path, except the two documented exceptions (a unique violation, a `restrict` reference).
- A table closed to a caller answers like a missing table.

### Security model

- Who reads and writes: app users, guests and agents without `admin` through the client endpoints under the table's rules; server keys and agents with `admin` through the client endpoints, bypassing rules; members through the management twins, bypassing rules, gated by viewer and developer marks.
- Injection: the grammar admits only names checked against the document and values bound as parameters; a quote, a semicolon or a comment in a value is data. A test sends hostile strings in every position.
- Existence leaks closed: closed tables look missing (AC-25); hidden rows answer `404` like missing ones; relation checks run under rules; expansions of hidden rows are `null`. Left open and documented (spec 0030): cascades run as the owner and write no events; a unique index on a secret value tells a caller that the value is taken; a `restrict` reference names the referencing table and column. The docs say to reference a row the caller must be able to read it.
- Guests get the anonymous rate limit (120 a minute per IP); every query is bounded by the role's statement timeout; `filter`, `sort`, `select` and bulk sizes are capped. No per project concurrency limit in v1.
- Event payloads hold row data for at most `Events:Retention` (24 hours by default); audit rows never hold row values. Logs never hold values, filters or SQL parameters: Npgsql parameter logging stays off, and the Postgres error path logs only `SqlState`, `ConstraintName` and `TableName`. A test raises a unique violation and checks the captured logs hold no value.

### Configuration required

None. No new options, secrets or environment variables.

### Observability

Meter `Orvano.Database` gains `orvano.db.rows.requests` (counter, tags `operation`: `list`, `count`, `get`, `create`, `create_many`, `update`, `delete`; `access`: `rules`, `bypass`; `outcome`: `ok`, `not_found` (404), `denied` (403), `invalid` (400, 422), `conflict` (409), `timeout` (503), `error` (500)) and `orvano.db.rows.duration` (histogram, seconds). One `Warning` log per `db.query_timeout` (project, table, operation, filter column names, never values).

### Docs site

`/docs/database/rows/`: the endpoints, values per type, the filter grammar with quoting and examples, sort and the default order, `select` and expansions, cursor paging and the count, `owner_id` and what rules do to each call (create but not read answers the ID only, closed tables look missing), bulk insert (send `select=id` on big bulks), events and audit (columns, not values), errors, limits (`contains` and `count` scan; a guest's retried create may create twice; cascades write no events; unique indexes on secret values), the management twins and `orvano db rows`. Sample `website/samples/typescript/query-rows.ts`, compiled in CI: with a server key it creates two `posts`, lists published ones newest first with `author_id(name)`, counts them, updates one and deletes one.

### Critical test scenarios

- Thread: plan `authors` and `posts` (rules read `any`, create `users`, update and delete `owner`), user A creates a post over HTTP, a guest lists it, A updates and deletes it; events and audit rows present, verifies **AC-1**, **AC-4**, **AC-5**, **AC-6**, **AC-7**, **AC-17**, **AC-18**
- Values: one column of each type written and read back, each refusal (`invalid_type`, `invalid_value`, `required`, `read_only`, unknown field with hint), decimal and datetime canonical forms, JSON `null`, `\u0000`, JSON body edge cases (duplicate keys, not an object, depth 65), verifies **AC-3**, **AC-4**
- Built row equality: for each type and default, the `db.row.created` row equals a bypass read of the same row, verifies **AC-18**
- Filters: every op on every type it allows and refusal on the rest, quoting (commas, quotes, backslashes, dots, empty), `contains` with `%` and `_`, `in` limits, parse errors with position, unknown column hint, unknown and repeated query parameters, verifies **AC-9**, **AC-10**, **AC-22**
- Sort and paging: a randomized model of rows with mixed directions, `NULL`s and duplicates compared with an in memory sort; a walk of 500 rows at limit 7 returns each row once; a long text sort key refused; cursor tampering (wrong types, fewer keys, another table or filter) refused, verifies **AC-11**, **AC-12**
- Count with and without filter, under rules, verifies **AC-13**
- Select: columns only, `*`, an expansion, a keyed expansion, a hidden target and a closed target table give `null`, every refusal, verifies **AC-14**
- Writes: create but not read answers ID only; update and delete `404` against `403` (pinning that `FOR UPDATE` drops rows the update policy refuses); restrict, cascade, set_null; relation to a hidden row refused like a missing one; unique violation names columns; two concurrent updates of one row, and a lock timeout giving `db.row_locked`, verifies **AC-6**, **AC-7**, **AC-15**, **AC-16**
- Bulk: 1,000 rows with mixed key sets, one failure among them fails all with every error listed, events and audit rows per row, IDs ascending in input order, verifies **AC-8**
- Isolation (adversarial): users A and B, guest and agent, owner and label rules; hostile strings in filter values, sort, select and body; B guessing A's IDs on every endpoint; a closed table for a guest (bad filter still `404`, no hint); a timeout under rules; log hygiene, verifies **AC-16**, **AC-17**, **AC-25**
- Access: guest, bad token, key without scope, session on a client endpoint, key on a twin, viewer changing through a twin, twin parity, verifies **AC-19**, **AC-20**
- Routing: every reserved name with every method on both surfaces, a table named `count` and `bulk`, verifies **AC-1**, **AC-19**
- Dry run and idempotency on every change; the `anonymous` actor accepted by `core.outbox_events`, `core.events` and `core.dead_events`; `AuditCoverage` passes for the three event types, verifies **AC-18**, **AC-21**
- Schema moves: add a column between two requests, use it at once; drop a column during a request gives `db.schema_changed`; a 500 table schema served from the cache, verifies **AC-16**, **AC-22**
- CLI: each command against the SDK test server, `--json`, `--dry-run`, `--all`, a hint on error, verifies **AC-23**
- Contract, generator map type, SDK checks, docs build, verifies **AC-24**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| 32. Server transactions | Compose `RowEngine` writes on one `TenantTransaction`; each write already writes its event and audit row |
| 33. Table editor | Use the `table_row.*` twins (members bypass); the grid's filter and sort build the same strings |
| 37. Typed models and SDK queries | `db.from('posts').select(...).eq(...)` builds `filter`, `sort` and `select` strings and calls `row.*`; typed rows replace `DbRow` |
| 39. MCP `query_rows`, `insert_rows` | Call `RowEngine` with the agent's caller; errors already carry hints |
| 49 and 50. Realtime | Read `db.row.*` events, check each subscriber with `PermissionRules.CanRead` on `row.owner_id` (and `old_owner_id` for a row leaving a subscriber's view); cascaded changes have no events |
| M4 Storage | `file` columns answer a bare UUID today; if file IDs get a prefix, change `RowValues` for `file` before v1.0 |

## Build plan

1. The thread: `SchemaCache`, `RowEngine` list and create with text columns, `RowValues` for text, the client group with `.AllowsGuests()`, `owner_id` on create, the closed table check, `db.row.created` with its audit row and the anonymous actor (core checks, envelope), the `DbRow` contract schema and the generator's map type, an integration test where a user creates and a guest lists under rules, satisfies **AC-1**, **AC-4**, **AC-5**, **AC-17**, **AC-18**, **AC-20**, **AC-25**
2. Every column type in `RowValues` (wire both ways, the canonicalizing statement, the built row), the body walker, get, update, delete with `404` against `403`, the other two events, the Postgres error mapping, relation checks, satisfies **AC-2**, **AC-3**, **AC-4**, **AC-6**, **AC-7**, **AC-15**, **AC-16**, **AC-18**
3. The filter and sort parsers, the query parameter rules, typed ops, the keyset cursor with `PageRequest` widened, count, limits, satisfies **AC-9**, **AC-10**, **AC-11**, **AC-12**, **AC-13**, **AC-22**
4. `select` with expansions on every endpoint, satisfies **AC-14**
5. Bulk insert with the batch writers, satisfies **AC-8**, **AC-18**
6. The management twins from the same definitions, routing tests, dry run and idempotency checks, the adversarial isolation suite, log hygiene, metrics and logs, satisfies **AC-16**, **AC-17**, **AC-19**, **AC-21**, **AC-25**
7. The CLI commands and their tests, satisfies **AC-23**
8. Close: contract export and cases, SDK regeneration, the docs page and sample with the sidebar test, the CLI reference, amendments to earlier documents, satisfies **AC-24**

## Consequences

**Good**:
- Every table is an API the moment a migration applies, for apps, keys, the console, the CLI and (soon) agents, from one engine.
- Postgres enforces the rules on every statement, so a bug in the query builder cannot read rows the policies hide.
- Keyset paging stays fast and correct on large, changing tables.
- Events carry the row, so realtime, webhooks and function triggers need no second read.

**Bad**:
- The filter language has no OR and no JSON paths; some screens need two requests or a server function until a later feature adds them.
- Every row change writes an event and an audit row, so a busy table doubles its write volume into `core`; a 1,000 row bulk insert writes 2,000 platform rows.
- A count is a separate request and scans every matching row under the rules, which is slow on big tables; so does `contains`.
- Cascaded deletes and nulls write no events, so realtime and webhooks miss them until a later feature.
- `integer` values past 2^53 lose digits in JavaScript clients unless the app treats them with care.
- Each request reads the schema version first, one extra round trip.
- 14 more operations in the contract and two hand written parsers to keep secure.

## Follow-up

- [x] Amend `docs/design/spec.md` (Database API bullet, CLI table), specs 0006, 0008, 0014, 0015, 0028, 0030 and 0031 as in *Where this spec changes earlier documents* (in `/develop`'s close)
- [x] Add the eight Deferred items to the Database scope; note on row 33 that the twins exist
- [x] Cross check (another model) applied: cursors with `NULL` and booleans and a per call length, honest paging guarantee, closed tables look missing (AC-25), the full Postgres error map with `db.row_locked`, log hygiene, canonical values from Postgres instead of .NET, `::text` reads for decimals and JSON, `Db` schema names (Flutter's `Row`), body walking rules, query parameter rules, `select` semantics, the order of checks, index friendly keyset SQL, bulk details, null and update semantics, filter loose ends, twin parity, routing tests, scopes for users and agents
- [x] `/sync`: the `Rows/` folder and `SchemaCache` in `server/AGENTS.md`, the `db rows` commands in `cli/AGENTS.md`, the map type in `tools/AGENTS.md`
