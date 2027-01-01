# 0036. Typed models and SDK queries: one server side type generator behind `/v1/db/types`, and a chained query builder in both SDKs over the Rows API

**Date**: 2026-12-09
**Status**: Accepted

> Amended 2026-12-09 while building: the Dart files are `lib/src/db/query.dart` (`RowQuery`, `TableQuery`, `OrvanoDb`), `table.dart` (`OrvanoTable`, the column classes, `OrvanoFilter`, `OrvanoRelation`, `RowInsert`, `RowUpdate`), `row_json.dart` (`RowJson`, the static read, write, equality and hash helpers the generated file calls, in place of top level `jsonEquals` and `jsonHash`), `encode.dart` and `db.dart` (the exports). The generated Dart file's ignore line is `// ignore_for_file: type=lint, unused_import`, since a schema with no `datetime` or `json` column uses little of the import. A write on a builder that holds filters, an order, a limit or a cursor throws `TypeError` in TypeScript and `StateError` in Dart. A `lang` left out answers the platform's `required` field error, a wrong or repeated one `invalid_value` whose detail names `ts` and `dart`; the problem's `hint` is the platform's own. Of AC-17's lists, only the agent operation lists (`ContractDocumentTests`, `AgentTokenScenarioTests`) and `ContractCases` name operations; `ContractCatalogTests`, `RoleCoverageTests` and `ReaderTests` cover every operation without a list. Names are claimed in table name order, so `post_inserts` takes `PostInsert` and `posts` gets `PostInsert2`; that case and `post` beside `posts` live in `TypesUnitTests`, not the golden fixture. `sdks/ts/orvano/tsconfig.types.json` compiles the golden under `exactOptionalPropertyTypes`, `noPropertyAccessFromIndexSignature` and `noUnusedLocals` as part of `typecheck`. `types` stays a reserved table name (spec 0032): `GET /v1/db/types` with a key now answers `403` `auth.forbidden` like `GET /v1/db/schema`, and every other method still `404` `db.table_not_found` (`RowsHardeningTests`). `ci-changes.sh` maps `examples/flutter/lib/orvano_types.dart` to the `dart` and `sdk_integration` jobs, whose tests import it.

> Amended 2026-12-09 by [spec 0035](../0035-mcp-server-v0/index.md): `schema.types` also carries `.McpTool("generate_types", "Generate row types", ...)`, so the MCP server lists it as the tool `generate_types` (for a token with `database.read`) and runs it in process through the same endpoint; no second generator exists.

> Amended 2026-12-13 by [spec 0073](../0073-csharp-sdk/index.md): `lang=cs` exists (`CsTypesWriter`, `TypesLanguage.CSharp`, `OrvanoTypes.cs`), so the decision "No `--lang cs` in v1" is superseded; a wrong or repeated `lang` names `ts`, `dart` or `cs`. The C# SDK's public type names join `TypeNames`' reserved list (checked by `TypeNamesSdkTests` over `sdks/csharp/Orvano.Sdk`). `fixture-schema.json` gains the tables `systems`, `json_objects`, `format_exceptions` and `orvanos`, which name .NET and SDK types, so the TypeScript and Dart goldens were regenerated with them, and the C# goldens are `sdks/csharp/Orvano.Sdk.Tests/Types/OrvanoTypes.cs` and `website/samples/csharp/OrvanoTypes.cs`.

> Amended 2026-12-31: a Dart class member named `override` is written `override$` (AC-3), since `@override` inside a class that declares `override` names the member; an enum value and a `Tables` member keep the name. A row's `==` reads its own `other` field as `this.other` (AC-5). `fixture-schema.json` gains the tables `marks`, `to_strings` and `prints`.

## Summary

This spec makes app code typed from the database to the screen. Orvano gains one type generator, on the server, that turns a project's live schema into a TypeScript or Dart file of row types; `orvano types --lang ts|dart` prints or writes that file, and the MCP tool `generate_types` (feature 39) calls the same code. Both SDKs gain `db.from('posts').select(...).eq(...)`, a chained query builder (a query you build step by step) that sends the Rows API's `filter`, `sort` and `select` strings (spec 0032). In TypeScript, giving the client the generated `Database` type once makes every table name, column, filter value and selected field checked by the compiler; in Dart, generated table objects do the same.

## Requirements

**User stories**:
- As an app developer, I want `orvano types --lang ts` or `--lang dart` to write row types from my project's live schema, so that my code knows every table and column without me typing them by hand.
- As an app developer, I want `db.from('posts').select('id,title,author_id(name)').eq('published', true).order('created_at', { desc: true }).limit(20)` to be checked by the compiler, so that a misspelt column or a wrong value type fails before it ships.
- As a Flutter developer, I want typed `Post` objects and typed filters in Dart, so that I get the same safety without a type system that can read strings.
- As an AI agent connected over MCP, I want `generate_types` to hand me the same file the CLI writes, so that the code I write matches the schema I just migrated.
- As a contributor building the MCP server (39), I want one call that generates types for a project in process, so that I never copy the generator.

**Acceptance criteria**:
- **AC-1**: `GET /v1/db/types?lang=ts|dart` (operation `schema.types`, tagged `management`, `.RequiresRole(Viewer)`, `.AllowsAgents(ApiScopes.DatabaseRead)`, `.RequiresProject()`) answers `200` `DbTypes` `{ "lang": "ts" | "dart", "schema_version": <int>, "file_name": "orvano-types.ts" | "orvano_types.dart", "content": "<file text>" }` for the project's schema at the version read in the request's transaction, with `Cache-Control: no-store`. A missing, repeated or other `lang` (`cs` included) answers `400` `request.validation_failed` with `in: query`, field `lang` (`required` or `invalid_value`, the hint naming `ts` and `dart`). A project with no table answers a valid file with no table. A CLI login and an agent token with `database.read` may call it; a key or user token gets `403` `auth.forbidden` (spec 0011's management rule).
- **AC-2**: The content is deterministic: the same schema version gives byte identical text on every machine (`\n` line ends, one final newline, no time, host or path). Its first line is `// Generated by \`orvano types --lang <lang>\` (format 1) from schema version <n>. Do not edit: run it again after a migration.`, where the format number names the shape the SDKs read (it changes only with a spec). Tables appear in ordinal name order, columns in the schema document's order (system columns first). A schema at the limits of spec 0028 (500 tables of 104 columns) still answers in one `DbTypes`.
- **AC-3**: Names follow fixed rules, the same in both languages, over ASCII only (every table and column name is ASCII by spec 0028). A table's base name is the singular PascalCase of its name: split on `_` and skip empty words; singularize the last word by the first matching rule (`ies` to `y` when longer than 3 letters; `sses`, `xes`, `ches`, `shes`, `zzes` drop `es`; `uses` drops `es` when a consonant comes before the `u` (`statuses`, `buses`) and only `s` otherwise (`houses`, `causes`, `uses`); `ss`, `us`, `is` stay; a final `s` drops when the word is longer than 1 letter; a word of digits or any other word stays); then capitalize the first letter of each word and keep digits (`blog_posts` gives `BlogPost`, `categories` `Category`, `posts_2024` `Posts2024`). Tables claim names in ordinal name order (`post_inserts` before `posts`). A table's row name is its base name, unless that is on the reserved list (TypeScript and Dart built in types; Flutter's widgets and painting names; the SDKs' exports; the file's own `Json`, `Database`, `Tables`) or already claimed, when it is `<PascalTable>Row` (`rows` gives `RowsRow`), and any name still taken gets the next free number (`Post2`). Then the table claims, from its final row name, `<Row>Insert`, `<Row>Update`, `<PascalTable>Table` (Dart only) and one name per enum column, `<Row><PascalColumn>` (`PostStatus`); any of these already claimed or reserved gets the next free number. Dart members are lowerCamelCase of the column (`created_at` gives `createdAt`, empty words skipped). Each generated Dart class kind has its own reserved member list: every class reserves Dart keywords and built in identifiers and the members of `Object` (`hashCode`, `runtimeType`, `toString`, `noSuchMethod`); rows add `fromJson`, `toJson`; inserts and updates add `toJson`, `clear`; table classes add `name`, `decode` and every member of the SDK's `OrvanoTable`; enum extension types add `value` and `values`. A reserved member name gets a `$` suffix (`class$`), and a repeat inside one class (`a_b` and `a__b` both give `aB`) gets the next free number in column order. TypeScript keys keep the wire names unchanged. A test pins every rule, including `post_inserts` claiming `PostInsert` before `posts` (which then gets `PostInsert2`).
- **AC-4**: The TypeScript file holds no import and compiles under `strict` with `noUncheckedIndexedAccess` and `exactOptionalPropertyTypes`. It exports `Json`, `Database` (`{ tables: { <table>: { row, insert, update, columns, relations } } }`), and for each table `<Base>`, `<Base>Insert`, `<Base>Update` and one alias per enum column. Types map as: `text`, `file`, `relation`, `id` to `string`; `enum` to a union of its values; `integer` to `number`; `decimal` to `string`; `boolean` to `boolean`; `datetime`, `created_at`, `updated_at` to `string`; `json` to `Json`; `owner_id` to `string | null`. In `row`, a `required` column is never `null` and any other column is `T | null`. In `insert`, a `required` column with no default is required, any other column is optional (`?`), a non `required` column also takes `null`, `owner_id` is optional (bypass callers only, spec 0032 AC-5), and `id`, `created_at`, `updated_at` are absent. In `update`, every column of `insert` is optional. `columns` maps each column to its kind (`text`, `integer`, `decimal`, `boolean`, `datetime`, `json`, `enum`, `file`, `relation`, `id`, `owner_id`); `relations` maps each relation column to its target table (a table may reference itself). A table with only the system columns has `{}` as `insert` and `update`. A relation column whose target is missing from the document (spec 0028 refuses that, so only a damaged document has it) is generated as kind `id` with no `relations` entry. The SDK's `createClient<D extends GenericDatabase>` constraint rejects a file of another format at compile time.
- **AC-5**: The Dart file imports only `package:orvano/orvano.dart`, starts with `// ignore_for_file: type=lint`, passes `dart analyze --fatal-infos` with the package's lints, and exports: `abstract final class Tables` with one `static const` per table; per table a row class `<Base>` (`final` fields, a `const` constructor, `fromJson`, `toJson`, `==`, `hashCode`), `<Base>Insert` and `<Base>Update` (both with `toJson`), and `<PascalTable>Table` with one typed column getter per column and one relation getter per relation column whose name ends in `_id`; and per enum column an `extension type const <Row><PascalColumn>(String value)` with one `static const` per value and a typed `values` list. Types map as: `text`, `file`, `relation`, `id`, `owner_id` and `decimal` to `String`; `integer` to `int`; `boolean` to `bool`; `datetime`, `created_at`, `updated_at` to `DateTime` (UTC); `json` to `Object?`; `enum` to its extension type. `fromJson` reads a missing nullable key as `null` and ignores unknown keys; a missing or wrongly typed required key throws a `FormatException` naming the table and column. `==` and `hashCode` compare `json` fields with the SDK's `jsonEquals` and `jsonHash`. `toJson` writes wire names, `DateTime` as UTC with six fraction digits and `Z` (the AC-14 form), and a relation's expanded row only when it is set. `<Row>Insert` has a named parameter per insertable column (required for a `required` column with no default; `ownerId` included, for bypass callers) and a `clear` set like `<Row>Update`'s, so a nullable column with a default can be created as `null`; a table with only system columns gets an `Insert` with no parameters. A relation getter (and the row's expansion field) exists only for a relation column ending in `_id` whose key, in both wire and camelCase form, names no other column or member of the row; other relation columns cannot be expanded in typed Dart (the map builder can).
- **AC-6**: Generated text never executes schema text: table and column names come from the schema document (always `^[a-z][a-z0-9_]{0,62}$`), and every enum value is written only through the language's string escaper, never inside a comment. TypeScript strings are double quoted, escaping `\`, `"`, every control character and U+2028 and U+2029 as `\u` escapes (`\n`, `\r`, `\t` as such). Dart strings are single quoted, escaping `\`, `'`, `$`, every control character (`\n`, `\r`, `\t`, others as `\u{..}`) and U+2028 and U+2029. Spec 0028 limits enum values to letters, digits, spaces, dots, dashes and underscores, but the escapers do not rely on it. An enum value's Dart constant name is the lowerCamelCase of its ASCII letter and digit runs, `empty` when there are none, prefixed with `v` when it starts with a digit, with the reserved and repeat rules of AC-3 (an enum value `value` or `values` gives `value$`, `values$`). A unit test feeds the writers hostile values (`"; throw 1; "`, `'`, `${x}`, `*/`, `\r`, a newline, `\u0000`, ` `, non ASCII letters) and checks both outputs compile and hold each value exactly.
- **AC-7**: `orvano types --lang ts|dart [--out <file>] [--json]` calls `schema.types` for the linked project with the stored credential (a CLI login or an agent token, spec 0031 and 0033). Without `--out` it writes `content` alone to stdout; with `--out` it writes the file (creating its folders, through a temporary file and a rename) and prints `Wrote <path> (schema version <n>).`; `--json` prints the `DbTypes` answer (with `--out`, it writes the file and prints the JSON). Stdout gets `content` exactly as answered (it ends with one newline). `--out` naming an existing folder is `cli.input_invalid` (exit 6) before any call. `--lang` is required and only `ts` or `dart` (anything else is a usage error, exit 2). The CLI reads `DbTypes` through its own source generated JSON context. Not signed in, not linked and refused calls follow spec 0031's errors, exit codes and hints.
- **AC-8**: `Orvano.Contracts` gains `ISchemaTypes.GenerateAsync(ProjectId project, TypesLanguage language, CancellationToken)`, answering `GeneratedTypes(Language, SchemaVersion, FileName, Content)`, implemented by the Database module with the same code `schema.types` runs and registered in the module. It reads the schema the way `schema.get` does (no caller check: the caller of the interface has already authorized and resolved the project). A project with no schema row (never migrated) answers schema version 0 and a file with no table, exactly like the endpoint; it does not check that the project exists. It is the seam the MCP tool `generate_types` (39) calls, which maps any exception to its own tool error.
- **AC-9**: The TypeScript SDK's `orvano.db.from(table)` answers an immutable query builder (every method answers a new builder) with `select(fields)`, `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `in(column, values)`, `contains`, `isNull(column, isNull = true)`, `order(column, { desc })`, `limit(n)` and `cursor(c)`. Awaiting it, or calling `page()`, answers the existing `Page<T>` (`{ data, next_cursor }`) from `row.list`; `all()` answers an `AsyncIterable<T>` over every page (`walkPages`), starting at the builder's cursor when one is set, with the builder's limit as the page size; `count()` answers a `number` from `row.count` sending only `filter` (the count endpoint refuses any other parameter, spec 0032 AC-22); `toParams()` answers the `{ filter, sort, select, limit, cursor }` it would send for a list, leaving out unset ones. Filters join with `,` in call order; `order` calls join in order as `sort` (`-` for descending); `select` drops whitespace and is sent as given otherwise; no `select` sends none (the server's `*`). A `cursor` is valid only with the same filter, sort and select that made it (spec 0032 AC-12), which the docs say.
- **AC-10**: With `createClient<Database>(...)` (and `createAdminClient<Database>`, `createServerClient<Database>`, `useOrvano<Database>()`), `from` accepts only the `Database`'s table names; filter columns are that table's columns, with ops limited by kind: `eq`, `neq`, `in` on every kind but `json`; `gt`, `gte`, `lt`, `lte` on every kind but `boolean`, `json`, `owner_id`; `contains` on `text` only; `isNull` on every column; `order` on every kind but `json`. A filter value's type follows the kind, never `null`: `text`, `id`, `file`, `relation`, `owner_id` take `string`; `enum` its union; `integer` `number | bigint`; `decimal` `string`; `boolean` `boolean`; `datetime` `string | Date`. A literal `select` string narrows the result, read with whitespace dropped: `*` gives the whole row; a column list gives exactly those keys; `col(fields)` or `key:col(fields)` on a relation column adds the key (the column without `_id`, or the given key) holding the target row's chosen fields (`*` for all of them), always `| null` (a hidden target answers `null`); `*` with expansions gives the row plus the keys; a selected relation column stays `string | null`. A field or key answered twice (`*,title`, a key equal to a selected column or another key), an unknown column, an expansion of a non relation column, a relation column not ending in `_id` without a key, an empty field list or more than 10 expansions fails to compile with a message naming the problem. A non literal `string`, or a select too long for the compiler's recursion limit, gives `Record<string, unknown>` (a test pins a 60 column select). The typing works on the TypeScript the repo pins (5.9) and newer. Without the generic, `from(name: string)` works on `DbRow` (`Record<string, unknown>`) with any column name and the union of all filter value types. `db.from<Post>('posts')` types the rows as `Post` with column names checked against `keyof Post`, values loose, and no select narrowing.
- **AC-11**: The TypeScript builder writes with `find(id)` (`row.get`; answers `null` on `404` `db.row_not_found`, throws any other error), `insert(values)` (`row.create`), `insertMany(values[])` (`row.create_many`), `insertId(values)` (sends `select=id`, answers the new ID), `update(id, values)` (`row.update`) and `delete(id)` (`row.delete`), each typed by the table's `insert`, `update` and selected row types and taking the SDK's `WriteOptions` (idempotency key, abort signal). The builder's `select` shapes `find`, `insert`, `insertMany` and `update`; calling a write on a builder holding filters, an order, a limit or a cursor throws a `TypeError` before sending (a write targets one ID, never a filter). A create is hidden when its answer's keys are exactly `id` while the select asked for anything other than exactly `id` (the caller may create but not read, spec 0032 AC-4): `insert` then throws `OrvanoRowHiddenError` with `ids` (one ID) and `results`; `insertMany` throws it when any row is hidden, with `ids` (every new ID in input order) and `results` (each the row or `{ id }`, in input order, since read rules may hide some rows and not others). The rows exist, and a retry with the same idempotency key replays the same answer. `insertId` never checks. `insertMany` sends one request (1 to 1,000 rows; more is the server's `400`). Dry runs are not offered on the builder (a dry run answers an envelope, not a row); the generated `row.dryRun` methods stay for that. An empty `update` object and a forbidden update pass through as the server's answers (`400` `required`, `403`).
- **AC-12**: The Dart SDK's `orvano.db.from('posts')` answers an immutable `RowQuery` with `select(String)`, `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `inList`, `contains`, `isNull(column, [bool isNull = true])`, `order(column, {bool desc = false})`, `limit` and `cursor`, all taking column names as strings, and the terminals `get()` (`page().data`, a `List<Map<String, Object?>>` of the first page), `page()` (the existing `Page<Map<String, Object?>>`), `all()` (`Stream<Map<String, Object?>>` on the SDK's `walkPages`), `count()`, `find(id)`, `insert(Map)`, `insertMany(List<Map>)`, `insertId(Map)`, `update(id, Map)` and `delete(id)`, with the semantics of AC-9 and AC-11 (`OrvanoRowHiddenException`, with `ids` and `results`, for a hidden create; `find` answers `null` only for `db.row_not_found`). This is exactly the design spec's Dart example.
- **AC-13**: The Dart SDK's `orvano.db.table(Tables.posts)` answers an immutable `TableQuery<Post, PostInsert, PostUpdate>` with `where(OrvanoFilter<Post>)` (filters built on typed columns: `Tables.posts.published.eq(true)`, `Tables.posts.views.gt(10)`, `Tables.posts.title.contains('hi')`, `Tables.posts.status.inList([PostStatus.draft])`, `Tables.posts.body.isNull()`), `order(column, {desc})`, `expand(Tables.posts.author)` (sends `<key>:<column>(*)`, decoded into the row's `author` field), `limit`, `cursor`, and the terminals of AC-12 typed as `Post` (`Page<Post>` through `Page.fromJson(json, ...)` with the table's `decode`), `PostInsert` and `PostUpdate`. Each op exists only on the column classes its kind allows (AC-10's table), so a wrong op or value type fails to compile; filter values are `String` for `text`, `id`, `file`, `relation`, `owner_id` and `decimal`, `int`, `bool`, `DateTime`, or the enum's extension type. Every class the SDK exports for this has an `Orvano` or `Row` prefix (`OrvanoTable`, `OrvanoColumn`, `OrvanoEqColumn`, `OrvanoCompareColumn`, `OrvanoTextColumn`, `OrvanoRelation`, `OrvanoFilter`, `RowInsert`, `RowUpdate`, `RowQuery`, `TableQuery`, `OrvanoDb`), so a Flutter file importing `material.dart` and `orvano.dart` has no clash (Flutter exports `Table` and `Column`). `PostInsert` and `PostUpdate` send only the fields given; a nullable column listed in their `clear` set is sent as `null`; a required column in `clear`, or a column both given and cleared, throws `ArgumentError`.
- **AC-14**: Both SDKs encode filter values the same way: a string (enum values, IDs, decimals, and a datetime given as a string, unchanged) is always double quoted with `\` and `"` escaped; an `integer` value is a safe integer (`Number.isSafeInteger`) or a `bigint` in TypeScript and an `int` in Dart, written as plain decimal digits (any other number throws before sending, so `1e21` never reaches the server); a boolean `true` or `false`; a `Date` or `DateTime` is converted to UTC and written `yyyy-MM-ddTHH:mm:ss.ffffffZ`, quoted (a year outside 0001 to 9999 or an invalid `Date` throws); `in` a parenthesised list of these, 1 to 100 items (an empty list throws before sending). `null` is never a filter value (`isNull` is). The transport URL encodes the whole `filter` value. A JavaScript `Date` (and a `DateTime` on Flutter web) holds only milliseconds, so `eq` against a stored microsecond time can miss; the docs say to compare with a range or the string the server answered.
- **AC-15**: Every entry point keeps working and gains `db`: TypeScript `createClient`, `createAdminClient` (`orvano/server`), `createServerClient` (`orvano/next`) and `useOrvano` (`orvano/next/client`) take an optional `Database` type argument and expose `db`; Dart `Orvano`, `OrvanoServer` and the Flutter package's client expose `db`. The generated `row` service stays as it is. Existing tests of these entry points pass unchanged.
- **AC-16**: The samples prove it end to end: the Next.js sample gains a typed notes page (list, create, toggle `done`, delete through `createServerClient<Database>()` in a Server Component and Server Actions, on the test server's `notes` table) covered by its Playwright suite with an axe scan; the Flutter sample gains a typed notes screen analyzed and built in CI; the docs gain a compiled TypeScript sample and an analyzed Dart sample. The committed `examples/next/orvano-types.ts` and `examples/flutter/lib/orvano_types.dart` equal, after their first line (the header naming the schema version), what `schema.types` answers on the SDK test server (checked by the TypeScript and Dart integration suites), and the CLI integration test runs `orvano types --lang ts --out` and compares the file the same way. Every committed generated types file (these two, the goldens and the docs copies) is excluded from Prettier, ESLint and `dart format` checks, and still compiles in its job.
- **AC-17**: `contract/` gains `schema.types` with `DbTypes` and a contract case; the operation lists in `ContractCatalogTests`, `RoleCoverageTests`, the agent coverage list (spec 0033 AC-10) and `tools/Orvano.SdkGen.Tests/ReaderTests.cs` gain it; both SDKs and `@orvano/management` are regenerated; the docs site gains `/docs/database/typed-queries/` after Rows (types, both builders, the encoding, writes, hidden rows, limits) with the sidebar test updated, and `/docs/cli/reference/` gains `orvano types`.

## Decision

**Chosen option**: Option 1: one type generator in the Database module, exposed as `GET /v1/db/types` and as `ISchemaTypes` for in process callers, plus a hand written query builder in each SDK's seam that turns chained calls into the Rows API's strings and is typed by the generated file.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) · `dart-add-unit-test` (`dart-lang/skills`, `.claude/skills/dart-add-unit-test/`) · `dart-write-documentation` (`dart-lang/skills`, `.claude/skills/dart-write-documentation/`) · `nextjs-app-router-patterns` (`.claude/skills/nextjs-app-router-patterns/`) · `playwright-best-practices` (`.claude/skills/playwright-best-practices/`)

Calls made here (engineer's picks first, then the rest, each with its runner up):
- **The generator is a server endpoint** (engineer's pick): `schema.types` in the Database module, `ISchemaTypes` for MCP (39). One generator, one version, in the contract, reachable by the CLI, agents, MCP and later the console. Runner up: a shared `Orvano.Wire` library the CLI runs locally, which stretches Wire beyond wire types and makes two callers carry generation code.
- **TypeScript is inferred from a `Database` type and `select` narrows** (engineer's pick): `createClient<Database>` once; table names, columns, values and selected fields are all checked. `from<Post>('posts')` stays as the escape hatch the design spec shows. Runner up: inference by table only, which leaves expansions loosely typed.
- **Dart uses generated table objects** (engineer's pick), entered through `db.table(Tables.posts)`, while `db.from('posts')` keeps the design spec's string API on maps. Dart has no union types, so the two need two names. Runner up: a decoder registry behind `from<Post>('posts')`, which fails at run time when a registration is missing.
- **Dart filters live on the column** (`.where(Tables.posts.published.eq(true))`), not `eq(column, value)`: Dart's generics are covariant, so `eq<V>(Column<R, V> c, V v)` infers `V` as `Object` and accepts any value. A method on `Column<R, V>` fixes `V` and makes a wrong value a compile error. Runner up: `eq(column, value)` as in the option text, typed in name only.
- **Singular names by a fixed rule list, `Row` suffix on a clash** (engineer's pick). Runner up: `PostsRow` always.
- **Stdout by default, `--out <file>`** (engineer's pick): `orvano types --lang ts > src/orvano-types.ts` pipes, and the MCP tool returns the same text. Runner up: `--out <dir>` with a fixed name, as the design spec's table reads.
- **Generated Dart `Insert` and `Update` classes with a `clear` set** (engineer's pick). Runner up: maps for writes.
- **Docs samples plus both apps** (engineer's pick): the Next.js sample's Playwright suite and the Flutter sample's CI build prove `orvano/next` and `orvano_flutter` keep working. Runner up: docs samples only.
- **Dart enums are extension types over `String`** (engineer's pick): typed, free at run time, and a value added by a later migration still decodes in old builds. Runner up: a Dart `enum`, which throws on new values.
- **TypeScript keeps wire names, Dart uses lowerCamelCase**: TypeScript objects are the JSON the server sends, so `row.created_at` needs no mapping; Dart classes follow Dart style and map in `fromJson`. Runner up: camelCase in TypeScript too, which needs a runtime mapper on every row.
- **`DbTypes` is JSON with the text inside**: the generator accepts only `application/json` success answers (spec 0015), and `schema_version` and `file_name` ride along for agents. Runner up: `text/plain`, which the contract pipeline refuses.
- **The file names the schema version, not a time**: agents and people see which schema the file matches, and the output stays deterministic. Runner up: no version, which hides staleness.
- **Writes target one ID; a builder with filters refuses a write**: the Rows API updates and deletes by ID only, and a silent `.eq(...).delete(id)` would read as a conditional delete. Runner up: ignore the filters, which invites data loss bugs.
- **A hidden create throws `OrvanoRowHiddenError` with the ID**, and `insertId` exists for tables where callers create but cannot read (a contact form): the return type stays honest for the common case, and the rare case is explicit. Runner up: return `R | { id }` everywhere, which taxes every insert.
- **`find(id)` answers `null` for `db.row_not_found`**: a hidden row and a missing row are the same to a caller (spec 0032), and `null` is the natural shape. Runner up: throw, as `row.get` does.
- **Strings are always quoted in filters**: quoting is always valid in the grammar, so there is no bare value edge case (commas, parentheses, leading spaces, the text `null`). Runner up: quote only when needed, a second rule to keep correct.
- **The SDK drops whitespace in `select`**: the grammar allows none, and the design spec's own example has a space (`'*, author(name)'`). Runner up: send as given and let the server refuse.
- **The builder checks only encoding**: limits (3 sort keys, 20 conditions, 100 `in` values, 10 expansions) stay the server's, answered with hints; the SDK throws only where encoding itself is impossible (an empty `in`, a `null` value, a non finite number). Runner up: mirror every limit, which drifts.
- **Typed Dart rows are full rows; partial selects use maps**: a Dart class cannot change shape per query. Expansions are typed through `expand`, filling a nullable field. Runner up: every field nullable, which makes every read a null check.
- **No `--lang cs` in v1**: the scope's Done when names `dart|ts`; the endpoint refuses `cs` with a hint, and the design spec's CLI row is amended. Runner up: a C# writer now, which no SDK uses yet.
- **The builder and its types are hand written in each SDK's seam**, built on the generated `row` service: the generator stays a contract mirror (spec 0015), and the builder is the same code for every project. Runner up: generate a builder per project, which multiplies code in every app.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, SDKs, "Typed tables" | `createClient<Database>(...)` and `db.from('posts')` are inferred; `from<Post>('posts')` remains; Dart uses `db.table(Tables.posts).where(Tables.posts.published.eq(true))` for typed queries and `db.from('posts')` for maps (spec 0036) |
| `docs/design/spec.md`, CLI table | `orvano types --lang dart\|ts [--out <file>]`: stdout by default; `cs` comes later (spec 0036) |
| `docs/design/spec.md`, Database, typed clients | The generator is `GET /v1/db/types`, shared with the MCP tool (spec 0036) |
| Spec 0015, generator | Nothing in the generator changes; `DbTypes` is an ordinary schema |
| Spec 0019 and 0020, clients | `createClient`, `createAdminClient`, `Orvano` and `OrvanoServer` expose `db` (spec 0036) |
| Spec 0023, Next.js helpers | `createServerClient` and `useOrvano` take an optional `Database` type argument (spec 0036) |
| Spec 0025, Flutter | The client exposes `db`; the sample gains a notes screen (spec 0036) |
| Spec 0028, handed row 37 | Done: types are generated from the schema document behind `schema.get` |
| Spec 0031, commands | Adds `orvano types` (hand written) |
| Spec 0032, handed row 37 | Done: the builders send `filter`, `sort` and `select` to `row.*` |
| Spec 0033, AC-10 | `schema.types` carries `.AllowsAgents(ApiScopes.DatabaseRead)`, one more agent operation |
| `docs/scope/database.md` | Row 37 links this spec; Deferred gains "C# types (`orvano types --lang cs`)" and "Partial selects into typed Dart rows" |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Database/Types/` | `TypeEndpoints` (`schema.types`), `TypeModel` (tables, columns, kinds, relations and names from a `SchemaDocument`), `TypeNames` (singular, Pascal and camel case, the reserved lists, claiming), `TsTypesWriter`, `DartTypesWriter`, `TypeStrings` (the two escapers), `SchemaTypes` (`ISchemaTypes`), `DbTypes` body |
| `server/src/Orvano.Contracts/ISchemaTypes.cs` | `ISchemaTypes`, `TypesLanguage` (`TypeScript`, `Dart`), `GeneratedTypes` |
| `server/tests/` | `TypesUnitTests` (names, mapping, escaping, determinism), the golden test, `Orvano.IntegrationTests/TypesTests.cs` (endpoint, access, agents, `lang` errors, `ISchemaTypes`), a contract case, the count updates (`ContractCatalogTests`, agent coverage) |
| `server/tests/Orvano.UnitTests/Types/fixture-schema.json` | The golden input: `authors`, `posts` (every column type, an enum, a relation, defaults, a column named `class`), `categories`, `statuses`, `rows`, `post_inserts`, an enum with hostile values |
| `sdks/ts/orvano/src/core/db/` | `database.ts` (`GenericDatabase`, kinds, `AnyDatabase`), `query.ts` (the builder), `encode.ts`, `select.ts` (the type level select parser), `db.ts` (`createDb`), `errors.ts` additions (`OrvanoRowHiddenError`) |
| `sdks/ts/orvano/src/core/create-client.ts`, `create-admin-client.ts`, `src/next/server-client.ts`, `src/next/client/hooks.ts` | The `Database` type argument and `db` |
| `sdks/ts/orvano/test/db/` and `test/types/orvano-types.ts` | Builder unit tests on the fake transport, type tests (`@ts-expect-error` lines checked by `typecheck`), the golden file |
| `sdks/dart/orvano/lib/src/db/` | `query.dart` (`OrvanoDb`, `RowQuery`, `TableQuery`), `table.dart` (`OrvanoTable`, the column classes, `OrvanoFilter`, `OrvanoRelation`, `RowInsert`, `RowUpdate`), `row_json.dart` (`RowJson`), `encode.dart`, `db.dart`; `OrvanoRowHiddenException` in `client/errors.dart` |
| `sdks/dart/orvano/test/db/` and `test/types/orvano_types.dart` | Unit tests through the fake transport and the golden file |
| `sdks/dart/orvano_flutter/` | `db` on the client if the package forwards services; its tests |
| `cli/Orvano.Cli/Commands/Types/TypesCommand.cs` | `orvano types`; tests in `cli/Orvano.Cli.Tests` and the integration class |
| `examples/next/app/notes/`, `examples/next/orvano-types.ts`, `examples/next/tests/` | The typed notes page, its types, its Playwright steps |
| `examples/flutter/lib/notes_screen.dart`, `examples/flutter/lib/orvano_types.dart` | The typed notes screen, its types |
| `website/src/content/docs/docs/database/typed-queries.mdx`, `website/samples/typescript/typed-queries.ts` and `orvano-types.ts`, `website/samples/dart/typed_queries.dart` and `orvano_types.dart`, `website/astro.config.mjs`, `website/tests/docs.spec.ts`, `website/src/content/docs/docs/cli/reference.mdx`, `website/src/content/docs/docs/database/rows.mdx` | The page, its samples and their types, the sidebar and its test, the CLI reference, a link from Rows |
| `contract/`, `sdks/*/generated/` | Regenerated |
| `.prettierignore`, the ESLint ignores of `sdks/ts/orvano`, `examples/next` and `website`, `analysis_options.yaml` where a generated Dart file lives | Ignore the committed generated types files (their compile and analyze checks still run). `ci-changes.sh` maps the Flutter sample's types file to the `dart` and `sdk_integration` jobs (see the amendment above); the rest already map |

### Data model

No new table and no migration. The input is the schema document of spec 0028 (`db_meta.schemas`), read by version.

**`TypeModel`** (memory, per call): tables in name order; per table its name, base name, the claimed names, and its columns in document order; per column its wire name, Dart member name, kind (`id`, `owner_id`, `datetime` for `created_at` and `updated_at`, else its type), `required`, whether it has a default, its enum values and enum type name, and its relation target and key (the column without `_id`, only when it ends in `_id` and that key names no other column of the table).

**`DbTypes`** (contract schema): `lang` (`ts` or `dart`), `schema_version` (int32), `file_name` (string), `content` (string).

**`GeneratedTypes`** (`Orvano.Contracts`): `Language`, `SchemaVersion`, `FileName`, `Content`.

### Generated TypeScript (shape, for `posts` and `authors`)

```ts
// Generated by `orvano types --lang ts` (format 1) from schema version 7. Do not edit: run it again after a migration.

/** Any JSON value, as a `json` column holds it. */
export type Json = string | number | boolean | null | Json[] | { [key: string]: Json };

/** The project's tables: pass it to `createClient<Database>(...)`. */
export type Database = {
  tables: {
    posts: {
      row: { id: string; created_at: string; updated_at: string; owner_id: string | null; title: string; body: string | null; status: "draft" | "published"; published: boolean; views: number; price: string | null; meta: Json | null; author_id: string | null };
      insert: { owner_id?: string | null; title: string; body?: string | null; status?: "draft" | "published"; published?: boolean; views?: number; price?: string | null; meta?: Json | null; author_id?: string | null };
      update: { owner_id?: string | null; title?: string; body?: string | null; status?: "draft" | "published"; published?: boolean; views?: number; price?: string | null; meta?: Json | null; author_id?: string | null };
      columns: { id: "id"; created_at: "datetime"; updated_at: "datetime"; owner_id: "owner_id"; title: "text"; body: "text"; status: "enum"; published: "boolean"; views: "integer"; price: "decimal"; meta: "json"; author_id: "relation" };
      relations: { author_id: "authors" };
    };
    authors: { /* ... */ };
  };
};

/** A row of `posts`. */
export type Post = Database["tables"]["posts"]["row"];
export type PostInsert = Database["tables"]["posts"]["insert"];
export type PostUpdate = Database["tables"]["posts"]["update"];
export type PostStatus = NonNullable<Post["status"]>;
```

(Each member is on its own line in the real file; the layout above is compressed.)

### Generated Dart (shape)

```dart
// Generated by `orvano types --lang dart` (format 1) from schema version 7. Do not edit: run it again after a migration.
// ignore_for_file: type=lint

import 'package:orvano/orvano.dart';

/// The project's tables, for `orvano.db.table(...)`.
abstract final class Tables {
  static const posts = PostsTable();
  static const authors = AuthorsTable();
}

extension type const PostStatus(String value) {
  static const draft = PostStatus('draft');
  static const published = PostStatus('published');
  static const values = [draft, published];
}

final class Post {
  const Post({required this.id, required this.createdAt, /* ... */ this.author});
  factory Post.fromJson(Map<String, Object?> json) { /* ... */ }
  final String id;
  final DateTime createdAt;
  final String? ownerId;
  final String title;
  final PostStatus status;
  final String? authorId;
  /// The related `authors` row, when the query expanded it.
  final Author? author;
  Map<String, Object?> toJson() { /* ... */ }
}

final class PostInsert extends RowInsert { const PostInsert({required this.title, this.body, /* ... */ super.clear}); /* toJson */ }
final class PostUpdate extends RowUpdate { const PostUpdate({this.title, this.body, /* ... */ super.clear}); /* toJson */ }

final class PostsTable extends OrvanoTable<Post, PostInsert, PostUpdate> {
  const PostsTable() : super('posts');
  OrvanoTextColumn<Post> get title => const OrvanoTextColumn('title', required: true);
  OrvanoEqColumn<Post, bool> get published => const OrvanoEqColumn('published', required: true);
  OrvanoCompareColumn<Post, int> get views => const OrvanoCompareColumn('views', required: true);
  OrvanoColumn<Post, Object?> get meta => const OrvanoColumn('meta', required: false);
  OrvanoRelation<Post, Author> get author => const OrvanoRelation('author_id', 'author', Tables.authors);
  @override
  Post decode(Map<String, Object?> json) => Post.fromJson(json);
}
```

Column classes by kind: `OrvanoColumn` (`isNull`) for `json`; `OrvanoEqColumn` (adds `eq`, `neq`, `inList`; sortable) for `boolean` and `owner_id`; `OrvanoCompareColumn` (adds `gt`, `gte`, `lt`, `lte`) for `integer`, `decimal`, `datetime`, `enum`, `file`, `relation`, `id`; `OrvanoTextColumn` (adds `contains`) for `text`. Each op is a method on the column (`OrvanoFilter<R> eq(V value)`), never `eq<V>(column, value)` on the query, because Dart's covariant generics would infer `V` as `Object` there.

### Using it

```ts
import { createClient } from "orvano";
import type { Database } from "./orvano-types";

const orvano = createClient<Database>({ url, project });
const { data, next_cursor } = await orvano.db
  .from("posts")
  .select("id,title,author_id(name)")   // data: { id: string; title: string; author: { name: string } | null }[]
  .eq("published", true)
  .order("created_at", { desc: true })
  .limit(20);
const post = await orvano.db.from("posts").insert({ title: "Hello" });
```

```dart
final posts = await orvano.db.from('posts')
    .select('*,author_id(name)')
    .eq('published', true)
    .order('created_at', desc: true)
    .limit(20)
    .get();                                     // List<Map<String, Object?>>

final p = Tables.posts;
final typed = await orvano.db.table(p)
    .where(p.published.eq(true))
    .order(p.createdAt, desc: true)
    .expand(p.author)
    .limit(20)
    .get();                                     // List<Post>
await orvano.db.table(p).update(id, PostUpdate(title: 'New', clear: {p.body}));
```

### API surface

| Name | Method and path | Access | Input | Success | Errors |
|---|---|---|---|---|---|
| `schema.types` | `GET /v1/db/types` | `management`, `.RequiresRole(Viewer)`, `.AllowsAgents(ApiScopes.DatabaseRead)`, `.RequiresProject()` | `lang` (`ts` or `dart`, required) | `200` `DbTypes` | `400` `request.validation_failed` (`lang`); `403` `auth.forbidden`, `auth.role_required`, `auth.scope_required`; `404` `project.not_found`; `400` `project.required` |

`schema.types` is mapped as `db.MapGet("/types", ...)` in `SchemaEndpoints.MapSchema`, beside `/schema` and `/tables/{table}`, so `/v1/db/types` wins over the client route `/v1/db/{table}` (`types` is a reserved table name, spec 0028).

In process: `ISchemaTypes.GenerateAsync(ProjectId, TypesLanguage, CancellationToken)` answers `GeneratedTypes`; a project with no schema row answers version 0 and an empty file (AC-8).

CLI: `orvano types --lang ts|dart [--out <file>] [--json]` over `schema.types`.

SDK builder surface (both languages; Dart names in parentheses where they differ):

| Method | Sends | Answers |
|---|---|---|
| `select(fields)` | `select` | builder |
| `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `in` (`inList`), `contains`, `isNull` | appends a `filter` condition | builder |
| `order(column, { desc })` | appends a `sort` key | builder |
| `limit(n)`, `cursor(c)` | `limit`, `cursor` | builder |
| `where(filter)` (Dart typed only), `expand(relation)` (Dart typed only) | a filter condition; a `select` expansion | builder |
| await or `page()` | `row.list` | `Page<T>` |
| `get()` (Dart) | `row.list` | `List<T>` |
| `all()` | `row.list` page after page | `AsyncIterable<T>` (`Stream<T>`) |
| `count()` | `row.count` with `filter` | `number` (`int`) |
| `find(id)` | `row.get` with `select` | `T \| null` |
| `insert(values)`, `insertMany(values)`, `insertId(values)` | `row.create`, `row.create_many`, `row.create` with `select=id` | the row, the rows, the ID |
| `update(id, values)`, `delete(id)` | `row.update` with `select`, `row.delete` | the row, nothing |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| `schema.types` | Project | `ITenantContext.ProjectId` (`Orvano-Project`) |
| `schema.types` | Tables, columns, types, required, defaults, enum values, relation targets | The schema document at the version read in the transaction (`SchemaStore.ReadAsync`, as `schema.get`) |
| `schema.types` | `schema_version` | The same read |
| `schema.types` | `file_name` | Fixed per language: `orvano-types.ts`, `orvano_types.dart` |
| `schema.types` | Type names | `TypeNames` from table and column names (AC-3) |
| `schema.types` | Whether an insert field is required | `required` and no `default` in the document |
| `schema.types` | Relation key and target | The column name without `_id`; `references` in the document |
| `ISchemaTypes` | Project and language | The caller's arguments |
| `orvano types` | Instance, token, project | Spec 0031's stored credential and `.orvano/link.json` |
| `orvano types` | Output path | `--out`, else stdout |
| Builder | `filter`, `sort`, `select`, `limit`, `cursor` | The chained calls, encoded by AC-14 |
| Builder, typed | Allowed columns, value types, kinds, relation targets | The `Database` type argument (TypeScript) or the generated `Table` and column objects (Dart) |
| Builder | Rows, page, count | The Rows API answers |
| `find` | `null` | A `404` with code `db.row_not_found` |
| Hidden create | The ID or IDs | The `{ id }` answer(s) of `row.create` or `row.create_many` |
| Writes | Idempotency key | `WriteOptions.idempotencyKey`, else the transport's own (spec 0019, 0020) |
| Dart typed expand | Expansion key | The `Relation`'s key from the generator |
| Samples' types | `examples/next/orvano-types.ts`, `examples/flutter/lib/orvano_types.dart` | `schema.types` on the SDK test server (its `notes` table) |
| Golden files | `sdks/ts/orvano/test/types/orvano-types.ts`, `sdks/dart/orvano/test/types/orvano_types.dart`, the docs samples' copies | The generator run on `fixture-schema.json` |

### Key invariants

- Exactly one type generator exists; the endpoint, `ISchemaTypes` and every golden file come from it.
- The same schema version gives the same bytes; no output holds a time, path or host.
- No schema text reaches generated code except names matching the name rule and enum values through an escaper.
- The builder sends only `row.*` operations, and only the strings AC-9 and AC-14 define; it never builds a URL by hand.
- A builder write targets one ID; a builder holding filters, an order, a limit or a cursor never writes.
- The generated `row` service is unchanged; every existing call keeps its behavior.
- The committed sample types equal the live server's answer for the SDK test server.

### Security model

- `schema.types` reveals exactly what `schema.get` does (table and column names, types, enum values; no rules, no data), to the same callers: members from viewer up, CLI logins, and agent tokens holding `database.read` (capped by the issuer's live role, spec 0033). Keys and user tokens cannot call it (management surface), so an app's end users never read the schema through it.
- Generated code is a supply chain surface: a member who can migrate could plant text in an enum value that a teammate's generated file executes. AC-6 closes it: values are only ever written through escapers, never in comments, and hostile values are tested in both languages.
- The builder adds no new power: every call is a Rows API call under the caller's rules (spec 0030, 0032). Types check shapes, not permissions; a typed query on a table the caller may not read still answers `404` or an empty page.
- `OrvanoRowHiddenError` carries only the new ID, which the server already answered.
- No new secret, option or environment variable.

### Configuration required

None.

### Observability

No new meter: `schema.types` is a read like `schema.get`, counted by the request pipeline's standard metrics. The SDKs log nothing.

### Docs site

`/docs/database/typed-queries/`: generating types (`orvano types`, stdout and `--out`, `--json`, when to run it again, the MCP tool), the TypeScript builder with `createClient<Database>`, select narrowing and its limits (a literal string; a dynamic string is loose), the Next.js helpers with the generic, the Dart map builder and the typed `table` builder (`where`, `expand`, `PostInsert`, `PostUpdate` and `clear`), value encoding, writes by ID, `find` and `null`, hidden creates and `insertId`, the name rules and the `Row` suffix, enums as extension types, and `integer` beyond 2^53 in JavaScript. Samples: `website/samples/typescript/typed-queries.ts` (compiled) and `website/samples/dart/typed_queries.dart` (analyzed), each beside a copy of the golden types file. The Rows page links here.

### Critical test scenarios

- Thread: on the SDK test server, `orvano types --lang ts` writes the `notes` types, a TypeScript client typed with them lists, inserts, updates and deletes notes as a signed in user, verifies **AC-1**, **AC-7**, **AC-9**, **AC-10**, **AC-11**
- Golden: the generator on `fixture-schema.json` equals the committed TypeScript and Dart files and their docs copies byte for byte; `ORVANO_UPDATE_GOLDEN=1` rewrites them, verifies **AC-2**, **AC-4**, **AC-5**
- Names: singular rules on `posts`, `categories`, `statuses`, `boxes`, `address`, `analysis`, `data`; clashes (`rows`, `post` beside `posts`, `post_inserts` beside `posts`); Dart keywords (`class`, `is`, `default`), members (`hash_code`, `to_json`), repeats after camel casing (`a_b` and `a__b`), verifies **AC-3**
- Hostile enum values in both languages compile and round trip, verifies **AC-6**
- Compile checks: the TypeScript golden under `strict`, `noUncheckedIndexedAccess`, `exactOptionalPropertyTypes`; the Dart golden under `dart analyze --fatal-infos`, verifies **AC-4**, **AC-5**
- Type tests (TypeScript): every op allowed and refused by kind, wrong value types, unknown table and column, select narrowing for `*`, a column list, an expansion, a keyed expansion, a hidden key error, a non relation expansion error, a dynamic string, the untyped client, `from<Post>`, verifies **AC-10**
- Builder unit tests (both SDKs, fake transport): the exact query strings for every op and value kind, quoting and escaping, whitespace in select, immutability, `all()` paging, `count()` ignoring order and select, `find` null, writes with filters refused, hidden create errors, empty `in` and non finite numbers refused, verifies **AC-9**, **AC-11**, **AC-12**, **AC-13**, **AC-14**
- Dart typed: `where` with each column class, a wrong value type refused by the analyzer (an analyzer test file of expected errors), `expand` decoding, `PostUpdate` with `clear` and its `ArgumentError`s, `fromJson` with missing nullable keys and a bad required key, verifies **AC-5**, **AC-13**
- Access: a viewer, a developer, a CLI login, an agent token with and without `database.read`, a key and a user token on `schema.types`; `lang` missing, repeated, `cs`; an empty project; `ISchemaTypes` equals the endpoint's content, verifies **AC-1**, **AC-8**
- Entry points: `createAdminClient<Database>`, `createServerClient<Database>` in the Next.js sample, `useOrvano<Database>()`, Dart `OrvanoServer.db`, the Flutter client's `db`; existing suites unchanged, verifies **AC-15**
- Samples: the Next.js notes page in Playwright with axe; the Flutter notes screen analyzed and built; committed sample types equal the live answer in both integration suites; the CLI integration test's `--out` file equals `examples/next/orvano-types.ts`, verifies **AC-16**
- Contract, regeneration, docs build and sidebar test, verifies **AC-17**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| 39. MCP server v0 | `generate_types` calls `ISchemaTypes.GenerateAsync` with the agent's project and the `lang` input, and answers `content` (with `file_name` and `schema_version`); the tool needs no generator of its own |
| 41. Private alpha gate | The todo app uses `orvano types` and the typed builders |
| 33. Table editor | May build its grid's `filter` and `sort` strings with the TypeScript builder's `toParams()` on `table_row.*`, or keep its own |
| Console (later) | A "Download types" button calls `schema.types` |
| Server transactions (32) | Nothing here; a typed transaction builder is a later step |

## Build plan

1. The thread: `TypeModel` and `TypeNames` for text columns and system columns, `TsTypesWriter` for them, `schema.types` with its access marks, `DbTypes` and the contract case, `ISchemaTypes`, `orvano types --lang ts` with stdout and `--out`, the TypeScript `db.from()` builder with `eq`, `limit`, `select`, await and `insert` on `createClient<Database>`, and an integration test on the SDK test server that generates the `notes` types and runs the builder, satisfies **AC-1**, **AC-7**, **AC-8**, **AC-9**, **AC-11**
2. Every column kind, the full naming rules and escapers in the TypeScript writer, determinism, the fixture schema and the golden test, the compile check, satisfies **AC-2**, **AC-3**, **AC-4**, **AC-6**
3. The full TypeScript builder: every op, the encoder, `order`, `cursor`, `page`, `all`, `count`, `find`, every write, `toParams`, the filter guard on writes, `OrvanoRowHiddenError`; the kind rules and the type level select parser, with the type tests, satisfies **AC-9**, **AC-10**, **AC-11**, **AC-14**
4. The Dart writer and its golden, then the Dart SDK: `RowQuery` on maps, `Table`, the column classes, `Filter`, `TableQuery` with `where`, `order`, `expand` and the typed writes, `RowInsert` and `RowUpdate` with `clear`, `OrvanoRowHiddenException`, and their tests, satisfies **AC-5**, **AC-6**, **AC-12**, **AC-13**, **AC-14**
5. The entry points: `createAdminClient`, `createServerClient`, `useOrvano`, `OrvanoServer`, the Flutter client, satisfies **AC-15**
6. The samples: the Next.js notes page and its Playwright steps, the Flutter notes screen, both committed types files and the integration comparisons, the CLI integration step, `ci-changes.sh`, satisfies **AC-16**
7. Close: contract export, SDK regeneration, the docs page, samples and sidebar test, the CLI reference, the count updates, the amendments in *Where this spec changes earlier documents*, satisfies **AC-17**

## Consequences

**Good**:
- App code is checked against the live schema in both languages, and agents get the same file through MCP.
- One generator serves the CLI, MCP and later the console, so their output never disagrees.
- The builder is thin: every rule (limits, permissions, validation) stays on the server, with one encoding rule per value kind in each SDK.
- Existing code using `row.*` keeps working; the builder is additive.

**Bad**:
- Types go stale after a migration until someone runs `orvano types` again; nothing in the SDK detects it.
- The type level select parser is the most complex TypeScript in the SDK, and very long select strings can hit the compiler's recursion limits (then the result is loose, not wrong).
- Dart's typed path reads differently from TypeScript's (`where(col.eq(v))` against `.eq('col', v)`), a cost of Dart's covariant generics.
- Dart typed rows are always full rows; a partial select needs the map builder.
- The committed sample types change whenever the SDK test server's tables change (the comparison skips only the header line); a sibling adding a table there must regenerate them.
- Two more files per language to keep byte stable (goldens), and the generator lives in the server, so a CLI on an older server gets that server's output.

**Neutral**:
- `integer` values beyond 2^53 lose digits in JavaScript, as before (spec 0032).
- The singular rule list will name a few tables oddly (`news` gives `New`); the docs say so.

## Follow-up

- [x] Amend `docs/design/spec.md` (SDK typed tables, CLI table, Database typed clients) and specs 0019, 0020, 0023, 0025, 0028, 0031, 0032 and 0033 as in *Where this spec changes earlier documents* (in `/develop`'s close)
- [x] Add "C# types (`orvano types --lang cs`)" and "Partial selects into typed Dart rows" to the Database scope's Deferred list
- [x] Leave a note for the MCP session (feature 39) on the `schema.types` and `ISchemaTypes` seam in the shared notes folder (agreed with that session on 2026-12-09: it adds only the `x-mcp` mark)
- [x] Cross check (another model) applied: number and decimal encoding, filter value types per kind, `Orvano` prefixed Dart exports (Flutter's `Table` and `Column`), reserved member lists per class kind, enum constant names, the Dart quote and escapes, names derived from the final row name in ordinal order, the `uses` rule and empty words, `clear` on Dart inserts, hidden create detection and `insertMany` results, `all()` from the cursor and `count()` sending only `filter`, the select parser's rules and fallback, schema shapes (self references, system only tables, missing targets), Dart equality and `toJson`, `ISchemaTypes` on a project with no schema, the route and count lists, generated files excluded from formatters, no dry run on the builder, CLI details, the format number and header aware comparisons
- [x] `/sync`: the `Types/` folder in `server/AGENTS.md`, `orvano types` in `cli/AGENTS.md`, the `db/` folders and the golden files in `sdks/AGENTS.md`, the notes page in `examples/next/AGENTS.md`, the notes screen in `examples/flutter/AGENTS.md`
