# Scope: SDKs

The generator and the packages for TypeScript, Next.js, Dart, Flutter and C#. Each is a hand written core plus service classes generated from the contract. Service features in other files add their own SDK calls as they land. Part of the [Orvano scope](index.md).

## M2 (Phase 1: Foundation)

### 17. SDK generator · done
Orvano's own generator, so SDK code reads like hand written code and every surface stays in sync with the contract.
**Done when:** `tools/Orvano.SdkGen` reads the contract and the event catalog and writes service classes for TypeScript and Dart; method names, grouping and the client or server surface come from the `x-orvano-sdk` hints; CI regenerates and fails on drift.
**From spec 0007:** this feature owns the CI check that the SDKs are regenerated whenever `contract/` changes. It reads `openapi.json`, `events.yaml` and `errors.yaml` (so it needs a YAML reader) and may add fields to `x-orvano-sdk`, but never renames the existing ones.
Spec [0015](../specs/0015-sdk-generator/index.md) · code in `tools/Orvano.SdkGen/`, `sdks/`
- [x] Design it (spec): `/architect sdk generator`
- [x] Build it: `/develop sdk generator`
  - [x] The thread: the tool, the TypeScript seam and packages, the management target, `generate --check` in CI, the console projects page on generated calls (AC-1, AC-3, AC-13, AC-19, AC-21)
  - [x] The strict reader and both catalogs (AC-14, AC-15)
  - [x] Names, types, enums, error codes and doc comments; TypeScript client and server targets with paging and dry run (AC-4 to AC-6, AC-8 to AC-12)
  - [x] Dart: the seam, the package and both targets (AC-7, and the Dart half of AC-4, AC-8 to AC-12)
  - [x] Ownership, the fixture, CI, formatting and docs (AC-2, AC-16 to AC-18, AC-20, AC-22, AC-23)
- [x] Verify it: `/check verify sdk generator`

### 21. TypeScript SDK core · done
The `orvano` npm package: one package for browser, React Native, Node, Bun and Deno. The console is built on it.
**Done when:** the package signs in, keeps and refreshes a session, retries safely and calls generated services with nothing beyond `fetch` and `WebSocket`; `orvano/server` exposes the server key surface and throws in a browser; integration tests run against a real Orvano.
**From spec 0015:** the core implements the `Transport` seam in `sdks/ts/orvano/src/core/` (credential, project, idempotency keys and retries, CSRF for a session, problem answers as the error class typed with `OrvanoErrorCode`, any `304` from its own cache) and builds the client from `createClientServices` and `createServerServices`. It also makes `orvano/server` throw in a browser, owns the package build and publishing fields, adds ESLint, moves every remaining console call to `@orvano/management` and deletes the hand written console types.
Spec [0019](../specs/0019-typescript-sdk-core/index.md) · code in `sdks/ts/orvano/`, `console/src/lib/api/`
- [x] Design it (spec): `/architect typescript sdk core`
- [x] Build it: `/develop typescript sdk core`
  - [x] The thread: `createTransport`, problem errors, idempotency keys, the session store and `createClient` (AC-1, AC-2, AC-3, AC-6, AC-8, AC-15)
  - [x] Retries, timeouts and the session in full: refresh, sign out, stores, events, email links (AC-4, AC-5, AC-7, AC-9 to AC-13)
  - [x] `orvano/server`, the package build and ESLint (AC-14, AC-16, AC-17)
  - [x] The console fully on `@orvano/management` (AC-18)
  - [x] Docs, amendments and the integration suite on the shared test server (AC-19, AC-20)
- [x] Verify it: `/check verify typescript sdk core`

### 22. Dart SDK core · done
The pure Dart `orvano` package, for Dart servers and as the base of the Flutter SDK.
**Done when:** the package works in client mode and server key mode, covers auth sessions and generated services, and passes integration tests against a real Orvano.
**From spec 0015:** the core implements the `Transport` seam in `sdks/dart/orvano/lib/src/core/` and builds the client from `ClientServices` and `ServerServices`. It decides cancellation, value equality on models and the lowest Dart SDK.
Spec [0020](../specs/0020-dart-sdk-core/index.md) · code in `sdks/dart/orvano/`, `tools/Orvano.SdkTestServer/`
- [x] Design it (spec): `/architect dart sdk core`
- [x] Build it: `/develop dart sdk core`
  - [x] The thread: `Orvano` and `OrvanoServer` on a real transport, the shared test server tool and the first integration tests in CI (AC-1 to AC-3, AC-21, AC-22)
  - [x] Errors, idempotency keys, retries, timeouts and cancellation (AC-4 to AC-8, AC-17, part of AC-19)
  - [x] Sessions, refresh, sign out, auth state and links (AC-9 to AC-16, AC-22)
  - [x] Model equality, the generator changes and the Dart 3.8 floor in CI (AC-18 to AC-20)
  - [x] Docs page, samples and amendments (AC-23)
- [x] Verify it: `/check verify dart sdk core`

### 25. Next.js helpers · Beta · done
The `orvano/next` entry point for server rendering with cookie sessions.
**Done when:** `orvano/next` gives `createServerClient()` for Server Components, Server Actions and Route Handlers, cookie sessions (web sessions use `httpOnly` cookies on the app's own domain, to the cookie contract of spec 0016), a middleware that refreshes tokens and `<OrvanoProvider>`; a sample app signs in and reads data on the server.
Spec [0023](../specs/0023-nextjs-helpers/index.md) · code in `sdks/ts/orvano/src/next/`, `examples/next/`
- [x] Design it (spec): `/architect next.js helpers`
- [x] Build it: `/develop next.js helpers`
  - [x] The thread: the server client, cookies and sign in in the sample (AC-1 to AC-5)
  - [x] The proxy and the two route handlers (AC-7 to AC-11)
  - [x] Client components: the provider, the browser client and its refusals, email links (AC-6, AC-12 to AC-15)
  - [x] The package, lint, the sample's Playwright suite in CI (AC-16 to AC-19)
  - [x] Docs, samples and amendments (AC-20)
- [x] Verify it: `/check verify next.js helpers`
- [x] Test it: `/test next.js helpers`

### 26. Flutter SDK · Beta · done
The `orvano_flutter` package, with the native pieces a mobile app needs.
**Done when:** the package wraps the Dart SDK with native Google and Apple sign in, secure token storage, deep link handling for magic links and `AuthStateBuilder`; a sample app signs in on iOS and Android.
**From spec 0020:** builds on the Dart core's `SessionStorage` (secure storage implements it), `session.changes` (under `AuthStateBuilder`), `session.handleLink` (deep links; clearing the link is the app's) and the `httpClient` parameter (native HTTP clients).
Spec [0025](../specs/0025-flutter-sdk/index.md) · code in `sdks/dart/orvano_flutter/`, `examples/flutter/`, `server/src/Modules/Orvano.Modules.Auth/OAuth/`
- [x] Design it (spec): `/architect flutter sdk`
- [x] Build it: `/develop flutter sdk`
  - [x] The thread: the ID token endpoint, `native_client_ids`, the package with secure storage and Apple, the `flutter` CI job (AC-1, AC-4, AC-7, AC-10 to AC-12, AC-14, AC-21)
  - [x] Token checks in full, single use, limits and no leaks (AC-2, AC-3, AC-8)
  - [x] App scheme redirects, the test server and stub, the Dart integration cases (AC-5, AC-6, AC-9)
  - [x] The package in full: Google, the browser flow, links, `AuthStateBuilder` (AC-13 to AC-19)
  - [x] The sample app, the APK build and the floor job, docs and amendments (AC-20 to AC-22)
- [x] Verify it: `/check verify flutter sdk`
- [x] Test it: `/test flutter sdk`

## M6 (Phase 2: Core services)

### 69. C# SDK · in-progress
`Orvano.Sdk` for server side C#, from the same generator and pattern as the other SDKs.
**Done when:** the package covers the server key surface for every v1 service; `orvano types --lang cs` writes typed models; integration tests pass.
Spec [0073](../specs/0073-csharp-sdk/index.md) · code in `sdks/csharp/`, `tools/Orvano.SdkGen/`, `server/src/Modules/Orvano.Modules.Database/Types/`
- [x] Design it (spec): `/architect c# sdk`
- [x] Build it: `/develop c# sdk`
  - [x] The thread: package, seam, `cs-server` target, `OrvanoServer`, unit tests, one integration round trip (AC-1, AC-2, AC-3, AC-5, AC-6)
  - [x] Models in full, retries and errors (AC-4, AC-7, AC-8)
  - [x] `CsTypesWriter`, `lang=cs`, `orvano types --lang cs`, goldens (AC-10, AC-11, AC-12)
  - [x] The query builder and the full integration suite (AC-9, AC-13)
  - [x] Docs, AOT check, CI and release (AC-14 to AC-17)
- [x] Verify it: `/check verify c# sdk`
- [ ] Test it: `/test c# sdk`

## Deferred
- **Per SDK mirror repos**: read only copies, if SDK users ask for them
- **Only truly clearable fields nullable on `PATCH`** (from spec 0015): so Dart offers no `clear<Field>` flag the server would refuse
- **A lint that every enum is a named schema** (from spec 0015): so Dart enum names read well
- **Flutter web and desktop** (from spec 0025): the page redirect flow, storage and the browser flow on Flutter web, macOS, Windows and Linux
- **Clear a session restored after an iOS reinstall** (from spec 0025): a first run flag, if users report it
