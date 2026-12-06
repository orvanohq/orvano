# SDKs

## Overview

The Orvano SDK packages, MIT licensed, none published yet. Each package is a hand written core folder (the seam) plus generated folders written by `tools/Orvano.SdkGen` from `contract/` (feature 17, [spec 0015](../docs/specs/0015-sdk-generator/index.md)). The real cores that send requests and keep sessions come with feature 21 (TypeScript) and feature 22 (Dart). Each package's README maps its folders.

| Package | Path | What it is |
|---|---|---|
| `orvano` (npm) | `ts/orvano/` | `orvano` exports the seam and the client services, `orvano/server` the seam and the server services |
| `@orvano/management` (npm, private) | `ts/management/` | The `management` operations, for the console only; never published, so no app bundle holds admin methods. It imports the seam from `orvano` |
| `orvano` (pub) | `dart/orvano/` | `package:orvano/orvano.dart` (seam and client services) and `package:orvano/server.dart` (seam and server services) |

## Commands

```bash
dotnet run --project tools/Orvano.SdkGen -- generate                 # from the repo root: rewrite every generated folder from contract/
pnpm --filter orvano --filter @orvano/management typecheck
pnpm --filter orvano --filter @orvano/management test
cd sdks/dart/orvano && dart pub get && dart analyze --fatal-infos && dart test
```

## Conventions

- Never edit a `generated/` folder (`src/generated/`, `lib/src/generated/`, `test/fixture/generated/`): change the contract or a template in `tools/Orvano.SdkGen/Templates/`, then regenerate. CI fails on drift (`generate --check`) and a run refuses a file without the generated header.
- Hand written code lives in `ts/orvano/src/core/`, `dart/orvano/lib/src/core/`, the entry files and `test/`. Every generated method calls the one seam there (`Transport`, `ApiCall`, `Page<T>`, `walkPages`); it knows nothing about HTTP, sign in or retries.
- The `Transport` seam answers `undefined` (TypeScript) or `null` (Dart) for a `204` or a `202`; the real cores must treat both as no body.
- The tests run the fixture output (`test/fixture/generated/`, from `tools/fixtures/sdk-contract/`) through a fake transport, so they need no server.
- Formatting: Prettier covers the hand written TypeScript only (`.prettierignore` skips the generated folders); `dart format` checks the hand written Dart files CI names, since the generated files keep the templates' layout. Generated Dart keeps to Dart 3.0 syntax.
- `ts/*/src/generated/` and the Dart generated folders stay LF (`.gitattributes`), so `generate --check` agrees on every platform.
- A `management` operation never reaches `ts/orvano` or `dart/orvano` (the surface wall, `tools/AGENTS.md`).
- The TypeScript packages export their `.ts` sources directly (`exports` points at `src/`); a package build, ESLint and publishing fields come with feature 21.
- The `orvano` image copies `sdks/ts` because the console imports `@orvano/management` (`deploy/orvano.Dockerfile`).

## Agent skills

- [dart-run-static-analysis](../.claude/skills/dart-run-static-analysis/): `dart-lang/skills`, `dart analyze` and `dart fix` (CI runs `--fatal-infos`; never hand fix a generated file)
- [dart-add-unit-test](../.claude/skills/dart-add-unit-test/): `dart-lang/skills`, `package:test` tests (tests here use the fake transport, not mockito)
- [dart-write-documentation](../.claude/skills/dart-write-documentation/): `dart-lang/skills`, `///` doc comments on the public Dart API

Declined: the Dart MCP server (`dart mcp-server`)

## Related specs

- [0015 SDK generator](../docs/specs/0015-sdk-generator/index.md)

_Drafted by /sync from the introducing change, worth a quick human pass._
