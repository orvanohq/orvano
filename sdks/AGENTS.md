# SDKs

## Overview

The Orvano SDK packages, MIT licensed. A release tag publishes `orvano` to npm and `orvano` and `orvano_flutter` to pub.dev, all with the release's version (spec 0029); `@orvano/management` is never published. Each package is a hand written core folder (the seam) plus generated folders written by `tools/Orvano.SdkGen` from `contract/` (feature 17, [spec 0015](../docs/specs/0015-sdk-generator/index.md)). The TypeScript core that sends requests and keeps sessions is in `ts/orvano/src/core/` (feature 21, spec 0019); the Dart core is in `dart/orvano/lib/src/client/` (feature 22, spec 0020). Each package's README maps its folders.

| Package | Path | What it is |
|---|---|---|
| `orvano` (npm) | `ts/orvano/` | `orvano` exports the seam and the client services, `orvano/server` the seam and the server services; `orvano/next`, `orvano/next/proxy` and `orvano/next/client` are the Next.js helpers (spec 0023) |
| `@orvano/management` (npm, private) | `ts/management/` | The `management` operations, for the console only; never published, so no app bundle holds admin methods. It imports the seam from `orvano` |
| `orvano` (pub) | `dart/orvano/` | `package:orvano/orvano.dart` (seam and client services) and `package:orvano/server.dart` (seam and server services) |
| `orvano_flutter` (pub) | `dart/orvano_flutter/` | `OrvanoFlutter` for iOS and Android on top of `orvano` (spec 0025): secure session storage, native Google and Apple sign in, the browser flow to an app scheme, links, `AuthStateBuilder` and `OrvanoProvider`; it re-exports `orvano.dart`, never `server.dart` |

## Commands

```bash
dotnet run --project tools/Orvano.SdkGen -- generate                 # from the repo root: rewrite every generated folder from contract/
pnpm --filter orvano --filter @orvano/management typecheck
pnpm --filter orvano --filter @orvano/management test
pnpm --filter orvano --filter @orvano/management lint   # typescript-eslint strict type checked
pnpm --filter orvano build && pnpm --filter orvano test:dist   # build dist/, pack it, check the exports and a consumer with no DOM lib
pnpm --filter @orvano/example-next test:e2e   # the Next.js sample (examples/next) in Playwright against the shared SDK test server; skips without .sdk-test-server.json, fails in CI
pnpm --filter orvano test:integration   # against the shared SDK test server (spec 0020); skips without .sdk-test-server.json, fails in CI
cd sdks/dart/orvano && dart pub get && dart analyze --fatal-infos && dart test
cd sdks/dart/orvano && dart test -P integration   # against the shared SDK test server (spec 0020); fails with the start command when .sdk-test-server.json is missing
cd sdks/dart/orvano_flutter && flutter pub get && flutter analyze --fatal-infos && flutter test   # the Flutter package (spec 0025)
```

## Conventions

- Never edit a `generated/` folder (`src/generated/`, `lib/src/generated/`, `test/fixture/generated/`): change the contract or a template in `tools/Orvano.SdkGen/Templates/`, then regenerate. CI fails on drift (`generate --check`) and a run refuses a file without the generated header.
- Hand written code lives in `ts/orvano/src/core/`, `dart/orvano/lib/src/core/`, the entry files and `test/`. Every generated method calls the one seam there (`Transport`, `ApiCall`, `Page<T>`, `walkPages`); it knows nothing about HTTP, sign in or retries.
- The `Transport` seam answers `undefined` (TypeScript) or `null` (Dart) for a `204` or a `202`; the real cores must treat both as no body.
- Files (spec 0041): an `ApiCall` carries `form` (a multipart body) instead of `body`, and a download sets `answer: "binary"` (TypeScript) or `binaryAnswer: true` (Dart). TypeScript builds a fresh `FormData` on every attempt (a `Blob` as a file part, text as text, an object as an `application/json` part) and answers a `Blob`; Dart encodes `OrvanoForm` itself (`lib/src/core/upload.dart`, no new dependency) with an exact `Content-Length`, which an idempotent upload needs, sends an `OrvanoUpload.stream` once with no retry, and answers a `Uint8List`. A download holds the whole file in memory in both packages; there is no streaming download yet.
- The tests run the fixture output (`test/fixture/generated/`, from `tools/fixtures/sdk-contract/`) through a fake transport, so they need no server.
- Formatting: Prettier covers the hand written TypeScript only (`.prettierignore` skips the generated folders); `dart format` checks the hand written Dart files CI names, since the generated files keep the templates' layout. Generated Dart keeps to Dart 3.0 syntax.
- `ts/*/src/generated/` and the Dart generated folders stay LF (`.gitattributes`), so `generate --check` agrees on every platform.
- A `management` operation never reaches `ts/orvano` or `dart/orvano` (the surface wall, `tools/AGENTS.md`).
- The TypeScript packages export their `.ts` sources directly (`exports` points at `src/`) inside the workspace; `orvano`'s `publishConfig` swaps in `dist/` (built by `tsconfig.build.json`) for publishing, with the server runtimes (`workerd`, `edge-light`, `worker`, `deno`, `bun`, `node`) before `browser` and `react-native`, which point `orvano/server` at the throwing `server-browser` module.
- `ts/orvano/src/` runs on every runtime: no `node:` import, `process`, `Buffer`, `require`, `__dirname` or `console` (ESLint fails them); reach browser APIs only through `core/runtime.ts`.
- In `ts/orvano/src/core/`: `create-transport.ts` (requests, retries, timeouts, the `Credential` hook), `session.ts` (the user session: store, refresh, sign out, events), `store.ts`, `email-link.ts`, `oauth.ts` (`startOAuth` and its kept PKCE verifier, spec 0022), `create-client.ts` and `create-admin-client.ts` (the two entry points; the user client's `publicFileUrl(bucket, fileId)` builds a public bucket's plain link with no request, spec 0043), `errors.ts`, `options.ts`, `runtime.ts`. The refresh margin, refresh budget and `Retry-After` cap are constants there, not options.
- In `ts/orvano/src/next/` (spec 0023): `server.ts` (the `orvano/next` entry), `proxy.ts`, `client.ts` and `client/` (`"use client"` modules), `server-client.ts`, `route-handlers.ts`, `provider.ts`, `config.ts`, `cookies.ts`, `jwt.ts`, `refresh.ts`, `errors.ts`, and `forwarding.ts` (spec 0026: the `Orvano-Forwarding-Key` and `Orvano-Client-Ip` pair on server calls, the address from `clientIp`, else the `trustedProxyHops`th `X-Forwarded-For` value from the right, else `X-Real-Ip`). Only `src/next/` may import `next` (`next/headers.js`, `next/server.js`, `next/navigation.js`, with the `.js` ending, since Next has no exports map) or `react`; `client/` imports only `react`, `next/navigation.js` and its own siblings, and `proxy.ts` and what it imports never import `react` or the client, server or route handler modules (ESLint fails each). `process.env` is read only for `ORVANO_URL`, `NEXT_PUBLIC_ORVANO_URL`, `NEXT_PUBLIC_ORVANO_PROJECT` and `ORVANO_FORWARDING_KEY` (a server key holding only `auth.forward_client_ip`, never given a `NEXT_PUBLIC_` name); the browser never reads `ORVANO_URL` or the forwarding key.
- `next` and `react` are optional peers of `orvano`, never `dependencies`; `test:dist` checks that, the `"use client"` line in the built client modules, and a Next.js consumer of the three entries.
- `examples/next/` is the Next.js sample (`@orvano/example-next`, a workspace package): its Playwright suite runs in the `sdk-integration` CI job, and `ci-changes.sh` maps `examples/*` to the `web` and `sdk_integration` jobs, except `examples/flutter/`, which only sets `flutter`.
- In `ts/orvano/src/core/db/` (spec 0036): `database.ts` (the `Database` shape, column kinds and the kind rules), `select.ts` (the type level select parser), `query.ts` (`DbQuery`, immutable, awaitable as one page), `encode.ts` (one encoding per value kind) and `db.ts` (`createDb`). Every entry point takes an optional `Database` type argument and exposes `db`. `test/db/typing.ts` holds `@ts-expect-error` lines that `typecheck` checks, and `test/types/orvano-types.ts` is the golden that `tsconfig.types.json` compiles under the strictest options.
- In `dart/orvano/lib/src/db/` (spec 0036): `query.dart` (`OrvanoDb`, `RowQuery` on maps, `TableQuery` typed), `table.dart` (`OrvanoTable`, the column classes, `OrvanoFilter`, `RowInsert`, `RowUpdate`), `row_json.dart` (`RowJson`, the helpers the generated file calls), `encode.dart`, `db.dart`. Every class it exports starts with `Orvano` or `Row`, so Flutter's `Table` and `Column` stay usable; a new public SDK type name must also join the server's reserved list (`TypeNamesSdkTests`). `test/db/analyzer_test.dart` runs `dart analyze` on `wrong_types.dart.fixture` and expects exact errors, and `test/types/orvano_types.dart` is the golden.
- The goldens (`test/types/` in both packages) and the sample types files are written by `server/tests/Orvano.UnitTests/Types/` and the SDK test server, never by hand: Prettier, ESLint and `dart format` skip them, and each still compiles in its job.
- In `dart/orvano/lib/src/client/`: `http_transport.dart` (requests, retries, timeouts, the abort race), `credentials.dart` (the internal key or session hook), `session.dart` (`SessionManager`: storage, adopt by answer shape, one refresh flight, sign out rules, `changes`), `auth_link.dart`, `pkce.dart` (the PKCE verifier and a small SHA-256, so the package keeps `http` as its only dependency; spec 0022), `errors.dart` (the sealed `OrvanoException` family), `orvano.dart` and `orvano_server.dart` (the two entry points; `Orvano.publicFileUrl(bucket, fileId)` builds a public bucket's plain link, spec 0043), `validation.dart`, `seams.dart` (clock, random and delay for tests). The refresh margin, refresh window and `Retry-After` cap are constants there, not options.
- The Dart package's floor is Dart 3.8 (`sdk: ^3.8.0`): hand written Dart uses nothing newer (no dot shorthands). CI runs it on the newest stable and on 3.8 with a `pubspec_overrides.yaml` for an older `test`. `orvanoSdkVersion` in `version.dart` must equal `pubspec.yaml`'s `version` (a test checks it).
- Dart unit tests go through a fake `http.Client` (`test/support/`) or the fake transport; tests against a real server are tagged `integration` in `test/integration/`, which plain `dart test` skips (`dart_test.yaml`).
- Resumable uploads (spec 0045): TypeScript `core/resumable.ts` (`withResumableUpload` wraps the generated `file.upload` on both clients: above `resumableThreshold`, 10 MiB, a signed in user, a key or an agent sends tus chunks of 8 MiB, resumes from `HEAD` after a dropped connection with the waits in `resumeWaits`, and reads the finished upload for its file; a guest always sends one request) and `createTusSender` in `create-transport.ts` (tus requests outside the `Transport` seam, with the same credentials and 401 recovery); `@orvano/management` adds `withResumableBucketUpload` for the console. Dart `lib/src/client/resumable.dart` (`ResumableFileService`, the `file` getter on `Orvano` and `OrvanoServer`), `sendTus` in `http_transport.dart`, and `OrvanoUpload.ranged` in `upload.dart` (reads only each chunk's range; a stream upload resumes only within its last chunk). Flutter `upload_file.dart` (`OrvanoUploadFile.fromFile`). The SDK generator skips the tus operations, so these stay hand written.
- In `dart/orvano_flutter/lib/src/` (spec 0025): `orvano_flutter.dart` (`OrvanoFlutter.initialize`, the sign in methods, one sign in at a time), `secure_session_storage.dart` (key `orvano.session.<project>`), `nonce.dart` (the raw nonce goes to Orvano, its hex SHA-256 to the sheet), `link_results.dart`, `widgets.dart` (`AuthStateBuilder`, `OrvanoProvider`), `errors.dart` (`OrvanoSignInException`) and `seams.dart` (`PluginSeams`, the one place the plugins are called; tests replace it, the library never exports it).
- `orvano_flutter`'s floor is Flutter 3.44 (`flutter: ">=3.44.0"`). CI runs the `flutter` job ("Flutter SDK analyze, test and build": format, analyze and test the package, analyze the sample and `website/samples/flutter/`, build the sample's debug APK) and the `flutter-floor` job ("Flutter SDK on Flutter 3.44"); `ci-changes.sh` sets `flutter` for `sdks/dart/`, `examples/flutter/` and `website/samples/flutter/`.
- Flutter package tests run with no device: the fakes in `test/support/fakes.dart` (a fake server `http.Client`, secure storage, Google, Apple and the browser) stand in through `PluginSeams` and the platform interfaces.
- The committed manifests stay unpublishable: `version` `0.0.0`, `private: true` (npm) and `publish_to: none` (pub), and `orvano_flutter` depends on `orvano` by path. `.github/scripts/release-stamp.sh` sets the version, `orvanoSdkVersion`, `orvano: ^<version>` and a `CHANGELOG.md` entry on copies at release time and fails when a line it expects is missing, so a change to those lines goes with a change to the script. The `release-check` CI job runs `npm publish --dry-run` and `dart pub publish --dry-run` on the stamped copies (spec 0029).
- The `orvano` image copies `sdks/ts` because the console imports `@orvano/management` (`deploy/orvano.Dockerfile`).

## Agent skills

- [dart-run-static-analysis](../.claude/skills/dart-run-static-analysis/): `dart-lang/skills`, `dart analyze` and `dart fix` (CI runs `--fatal-infos`; never hand fix a generated file)
- [dart-add-unit-test](../.claude/skills/dart-add-unit-test/): `dart-lang/skills`, `package:test` tests (tests here use the fake transport, not mockito)
- [dart-write-documentation](../.claude/skills/dart-write-documentation/): `dart-lang/skills`, `///` doc comments on the public Dart API

Declined: the Dart MCP server (`dart mcp-server`)

## Related specs

- [0015 SDK generator](../docs/specs/0015-sdk-generator/index.md)
- [0019 TypeScript SDK core](../docs/specs/0019-typescript-sdk-core/index.md)
- [0020 Dart SDK core](../docs/specs/0020-dart-sdk-core/index.md)
- [0022 Google and Apple sign in](../docs/specs/0022-google-apple-sign-in/index.md) (`startOAuth`, the oauth link)
- [0023 Next.js helpers](../docs/specs/0023-nextjs-helpers/index.md)
- [0025 Flutter SDK](../docs/specs/0025-flutter-sdk/index.md) (`orvano_flutter`, `signInWithIdToken`)
- [0026 Auth abuse protection](../docs/specs/0026-auth-abuse-protection/index.md) (`forwarding.ts`, `auth.rate_limited` and its `retryAfter`)
- [0036 Typed models and SDK queries](../docs/specs/0036-typed-models-sdk-queries/index.md): `db.from` and `db.table`, the goldens
- [0029 Release pipeline](../docs/specs/0029-release-pipeline/index.md): publishing to npm and pub.dev, the stamped versions

_Drafted by /sync from the introducing change, worth a quick human pass._
