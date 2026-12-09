# Verify: Typed models and SDK queries · spec 0036 · updated 2026-12-09

_Steps derived from spec 0036 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once: start a real Orvano with `dotnet run --project tools/Orvano.SdkTestServer` (it claims the instance, makes a project with the `notes` table, mints a CLI login and agent tokens into `.sdk-test-server.json`). Call the server with `curl`, using the CLI login (`orl_…`) as the person and `agent_token` as the agent. Run the CLI from the repo (`dotnet cli/Orvano.Cli/bin/Debug/net10.0/orvano.dll`) in an empty folder, with `ORVANO_CONFIG_DIR` pointing at a fresh temp folder, `CI=1`, `ORVANO_URL` and `ORVANO_TOKEN` set to the agent token (the CLI integration class logs the server's `cli_token` out, so run it last).

## Server: `GET /v1/db/types`

- [x] As the person, `GET /v1/db/types?lang=ts` → `200`, `Cache-Control: no-store`, `lang: ts`, `schema_version: 1`, `file_name: orvano-types.ts`, the first line the format 1 header → AC-1, AC-2
- [x] As the agent (`database.read`), `?lang=dart` → `200`, `orvano_types.dart`, header plus `// ignore_for_file: type=lint, unused_import` and the one import → AC-1, AC-5
- [x] No `lang` → `400` `request.validation_failed`, `in: query`, field `lang`, code `required`; `lang=cs` and `lang=ts&lang=ts` → `invalid_value`, detail "lang is ts or dart, given once." → AC-1
- [x] With a server key → `403` `auth.forbidden` → AC-1
- [x] Both live answers equal the committed `examples/next/orvano-types.ts` and `examples/flutter/lib/orvano_types.dart` after the first line → AC-16
- [x] `TypesTests` (a viewer, the in process `ISchemaTypes` equal to the endpoint, an empty and a missing project at version 0, a user token and another project's agent refused) → AC-1, AC-8

## Generator

- [x] `TypesGoldenTests`: both goldens equal the generator output for the fixture schema (every column type, an enum with hostile values, a relation, a column named `class`, `rows`), the same text on every run with no `\r` → AC-2, AC-4, AC-5, AC-6
- [x] `TypesUnitTests`: the singular rules, Pascal and camel case, claiming in name order (`post_inserts` takes `PostInsert`, `posts` gets `PostInsert2`), reserved members, enum member names, both escapers with hostile values, an empty schema, and a schema at spec 0028's limits (500 tables of 104 columns) in one file → AC-2, AC-3, AC-4, AC-6
- [x] `TypeNamesSdkTests`: every type name the TypeScript and Dart SDKs and `orvano_flutter` declare is on the reserved list → AC-3
- [x] The TypeScript golden compiles under `strict`, `noUncheckedIndexedAccess`, `exactOptionalPropertyTypes` (`pnpm typecheck` with `tsconfig.types.json`); the Dart golden passes `dart analyze --fatal-infos` → AC-4, AC-5, AC-6

## CLI: `orvano types`

- [x] `orvano types --lang ts > out.ts` → exit `0`, stdout byte equal to the answer's `content`, ending in one newline → AC-7
- [x] `--lang dart --out lib/gen/orvano_types.dart` → creates the folders, prints `Wrote <path> (schema version 1).` → AC-7
- [x] `--json` → the four `DbTypes` keys → AC-7
- [x] `--out afolder` (an existing folder) → `cli.input_invalid`, exit `6`; `--lang cs` and no `--lang` → `cli.usage`, exit `2` → AC-7
- [x] `--dry-run --out dry.ts` → "Dry run: would write …", no file → AC-7
- [x] The CLI integration class runs `types --lang ts --out` against the test server and the file equals the committed Next.js types after the header → AC-16

## TypeScript SDK

- [x] `pnpm typecheck && pnpm lint && pnpm test` in `sdks/ts/orvano` → 186 tests pass; `test/db/typing.ts` holds the `@ts-expect-error` lines (wrong table, column, op by kind, value type, `null`, select problems, more than 10 expansions, a 60 column select) → AC-9, AC-10, AC-11, AC-14
- [x] `pnpm test:integration` → 16 pass, including the committed types equal to the live answer and a typed `createClient<Database>` notes flow → AC-9, AC-11, AC-15, AC-16

## Dart SDK and Flutter

- [x] `dart analyze --fatal-infos && dart test` in `sdks/dart/orvano` → 172 pass, including `query_test`, `typed_test` and the analyzer test of 15 expected errors in `wrong_types.dart.fixture` → AC-12, AC-13, AC-14
- [x] `dart test -P integration` → 19 pass, including the committed Flutter types equal to the live answer and a typed notes flow with `NoteUpdate(clear: {Tables.notes.done})` → AC-12, AC-13, AC-16
- [x] `flutter analyze --fatal-infos && flutter test` in `sdks/dart/orvano_flutter` → 47 pass, including `db` on the client and the query builders beside `material.dart`'s `Table` and `Column` → AC-13, AC-15
- [x] `flutter analyze --fatal-infos && flutter build apk --debug` in `examples/flutter` (the typed notes screen) → AC-16

## Samples and docs

- [x] `pnpm --filter @orvano/example-next test:e2e` (2 workers, as in CI) → 10 pass, including the typed notes page: sign in redirect, add two notes, mark one done, axe scan with no violations, delete both → AC-15, AC-16
- [x] `website/samples/typescript/typed-queries.ts` compiles (`tsc -p website/samples/typescript`) and lints; `website/samples/dart/typed_queries.dart` passes `dart analyze --fatal-infos` → AC-16
- [x] The docs build and their Playwright suite pass (75), with "Typed queries" after "Rows" in the sidebar; `/docs/cli/reference/` lists `orvano types` and `cli.input_invalid` → AC-17
- [x] `contract export --check` → "The contract is current."; `Orvano.SdkGen -- generate --check` → "The SDKs are current."; `schema.types` is in the agent operation lists (`ContractDocumentTests`, `AgentTokenScenarioTests`) and `ContractCases` → AC-17

## Acceptance criteria coverage

AC-1 · AC-2 · AC-3 · AC-4 · AC-5 · AC-6 · AC-7 · AC-8 · AC-9 · AC-10 · AC-11 · AC-12 · AC-13 · AC-14 · AC-15 · AC-16 · AC-17: all exercised above.
