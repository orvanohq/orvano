# 0015. SDK generator: service classes for TypeScript and Dart written from the contract, behind one small seam to the hand written core

**Date**: 2026-12-04
**Status**: Accepted

> Amended 2026-12-06 by [spec 0018](../0018-email-password-sign-in/index.md): the reader also accepts a `202` success answer with no `content`, and reads it like a `204` (`ResponseKind.NoContent`: `void` in both languages, `DryRunResult<null>` in a dry run). The transport seam answers `undefined` (TypeScript) or `null` (Dart) for both. A `202` with content stops the run. The real contract's operation count in `ReaderTests` is 68.

> Amended 2026-12-06 by [spec 0019](../0019-typescript-sdk-core/index.md): the handoff row for feature 21 is done. `exports` stays on `src/` for the workspace and `publishConfig.exports` points at `dist/`, built by `tsc -p tsconfig.build.json` and checked by `test:dist`; both packages lint with ESLint. No console call uses `apiFetch`, which is gone. The core sends no `If-None-Match` and keeps no answer cache, so generated code still never sees a `304`.

> Amended 2026-12-06 by [spec 0020](../0020-dart-sdk-core/index.md) (Dart SDK core): the Dart `ApiCall` gains `final Future<void>? abortTrigger`, and every Dart method, dry run method and walker ends its named parameters with `abortTrigger` (after `idempotencyKey`). Dart models, `Page<T>` and `DryRunResult<T>` get `==` and `hashCode` (lists and `Object?` fields through the seam's new `jsonEquals` and `jsonHash`, which `core.dart` exports); still no `toString` or `copyWith`. The Dart entry classes are `base class ClientServices` and `base class ServerServices`. Reserved Dart names add the parameter `abortTrigger`, the group names `session`, `close`, `endpoint`, `project`, `hashCode`, `runtimeType`, `toString` and `noSuchMethod`, and the hand written type names (`Orvano`, `OrvanoServer`, `HttpTransport`, the `OrvanoException` family, `OrvanoFieldError`, `AuthState`, `AuthEvent`, `AuthSession`, `SessionStorage`, `MemorySessionStorage`, `OrvanoSession`, `AuthLinkResult`, `AuthLinkAction`). The Dart package moves to `sdk: ^3.8.0` with the runtime dependency `http: ^1.5.0`; CI keeps the `dart` job on the newest stable (its format list adds `lib/src/client`, the tests and the docs samples) and adds the jobs "Dart SDK on Dart 3.8" and "SDK integration tests" (the Dart and TypeScript suites against `tools/Orvano.SdkTestServer`). Row 22 of *Handed to later specs* is done.

> Amended 2026-12-08 by [spec 0029](../0029-release-pipeline/index.md): the release stamps the version and removes `private` and `publish_to: none` on copies on the runner, never in the repo, so the committed manifests keep `0.0.0` and stay unpublishable by hand. The npm package is packed with `pnpm pack` (which applies `publishConfig`) and the tarball is published with npm trusted publishing and provenance; the Dart packages publish to pub.dev over OIDC, `orvano_flutter` depending on `orvano: ^<version>`. The README and docs install lines now point to npm (`orvano@next`) and pub.dev.

> Amended 2026-12-08 by [spec 0032](../0032-rows-api/index.md): the reader accepts a named free form object schema (`type: object`, `additionalProperties: true`, no properties) as a map type, `Record<string, unknown>` in TypeScript and `Map<String, Object?>` in Dart (a Dart map body is the named parameter `values`). The fixture contract gains the `Reading` map and `gauge.record`.

> Amended 2026-12-09 by [spec 0035](../0035-mcp-server-v0/index.md): the reader accepts and ignores the operation extension `x-mcp`. Handoff row 39 is done without a generator target: tool shapes come from `Orvano.Wire`'s `McpTools` at runtime, and feature 78 reuses `McpTools` in the CLI.

> Amended 2026-12-10 by [spec 0042](../0042-realtime-connection-events/index.md): the reader skips an operation marked `x-orvano-websocket` (today `realtime.connect`): a WebSocket upgrade has no method to generate.

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): two more targets, `cli` (C#, owns `cli/Orvano.Cli/Generated/`) and `cli-docs` (Markdown, owns `website/src/content/docs/docs/cli/commands/`), driven by the hand written command map `cli/commands.yaml` and its fixture twin `tools/fixtures/sdk-contract/commands.yaml`. A Markdown file carries the generated marker as a YAML comment inside its front matter. A management operation with no home in the map, or with a shape the CLI runtime cannot drive, stops the run.

> Amended 2026-12-13 by [spec 0073](../0073-csharp-sdk/index.md): a C# SDK target, `cs-server` (its own `Language.CSharpSdk`, owns `sdks/csharp/Orvano.Sdk/Generated/` and, from the fixture contract, `sdks/csharp/Orvano.Sdk.Tests/Fixture/Generated/`), on a model that merges the `client` and `server` surfaces into one `ServerServices` with a repeated service path written once. Its files are `Models.g.cs` (with `DryRunResult<T>` and its effects; `Page<T>` stays in the seam), `Errors.g.cs`, `Json.g.cs`, `ServerServices.g.cs` and `Services/<Group>Service.g.cs`, from the Scriban templates in `Templates/cs/`, kept LF by `.gitattributes`. Enum `Known` lists name their members through the model (`{Model}.{Member}`) and services assign `this.<Member>`, so the surface wall test can scan the generated C# for management names. `OutputTests` reads the C# error codes, and `CommandTests` lists `cs-server` before `cli-docs`.

## Summary

Orvano gets its own code generator, `tools/Orvano.SdkGen`. It reads the three contract files and writes the service classes of the TypeScript and Dart SDKs, so a method never has to be written twice and never drifts from the API. The generated code knows nothing about HTTP, sign in or retries: every method describes its call and hands it to one small interface (the seam) that the hand written cores of features 21 and 22 will implement. Console only (`management`) operations go into a private package that is never published, and one console screen moves onto it to prove the whole pipe. CI fails when the committed SDK code is not what the generator would write.

## Requirements

**User stories**:
- As a contributor who adds or changes an endpoint, I want one command that needs only .NET to bring every SDK up to date, so that I never write a method by hand or forget a language.
- As an app developer, I want SDK methods that read like code a person wrote in my language, so that I and my coding agent can guess the next call.
- As a Flutter or web developer, I want to be sure my app ships no admin or server key methods, so that a leaked build cannot be turned against my backend.
- As the author of the SDK cores (features 21 and 22), I want generated code that asks one small interface for everything, so that I can build sessions, retries and errors without touching a template.
- As a console developer, I want typed calls for the management endpoints, so that the hand written types and paths in `console/src/lib/api/` can go away.
- As a reviewer, I want CI to fail when the contract and the SDKs disagree, so that drift never reaches `main`.

**Acceptance criteria** (the contract, each criterion is IDed and independently checkable):
- **AC-1**: From the repo root, `dotnet run --project tools/Orvano.SdkGen -- generate` reads `contract/openapi.json`, `contract/events.yaml` and `contract/errors.yaml` and writes the five targets under *Targets*. It needs the .NET SDK and nothing else: no network, no database, no setting, no environment variable, no Node and no Dart.
- **AC-2**: The output is the same bytes on every run and every machine for the same contract. Every generated file is `UTF-8` with no byte order mark, uses `\n` line ends, ends with exactly one `\n`, has no trailing spaces, and starts with exactly the line `// Generated by Orvano.SdkGen. Do not edit.` (the same line in every target and in the fixture output). No file holds a time, a machine name, a path outside the repo or a tool version.
- **AC-3**: `generate --check` writes nothing, prints the lines in *The command*, and exits `0` when every target is current and `1` otherwise. The `.NET` CI job runs it for the real contract and for the fixture right after the contract check, so a pull request that changes `contract/` without regenerating fails.
- **AC-4**: A client target holds only operations whose `surface` is `client`. A server target adds only `server` operations and reaches the client ones by extending the client classes. The management target holds only `management` operations. A test proves the wall on the real contract and on the fixture in two ways: on the model (the operation and model name sets of each target), and on the written files (no management operation ID or path appears as a string literal under `sdks/ts/orvano/` or `sdks/dart/orvano/`, no type that only management reaches appears there as a whole identifier, and the same for server only ones under a `generated/client/` folder). A management model that is also reached by a client or server operation (such as `ApiKey`) is allowed in both places.
- **AC-5**: Each group becomes one service class per target. Its accessor is the group in the language's casing and nothing else (`api_key` gives `apiKey`, `audit_events` gives `auditEvents`), and each method is the hint's `method` in the language's casing (`get_current` gives `getCurrent`). Nothing is made plural or renamed. Two names that collide after casing, a method name that is a reserved word in the target's language (checked by Dart targets for Dart words and by TypeScript targets for TypeScript words), or a name on the reserved list under *Naming rules* stops the run with an error that names both sides.
- **AC-6**: A TypeScript method takes its path IDs as positional arguments, then the request body as one object, then one object for query and operation header parameters, then the options object last. An argument is optional when nothing in it is required. `signal` is offered on every call and `idempotencyKey` only where the hint `idempotency_key` is true. On a management method whose operation takes the required `Orvano-Project` header, the options argument is required and carries `project`.
- **AC-7**: A Dart method takes its path IDs as positional arguments and every body field, query parameter and operation header parameter as a named parameter (`required` when the contract requires it), plus `idempotencyKey` where the hint is true. A named parameter that is `null` or left out is never sent. On a `PATCH`, every body field the contract allows to be `null` also gets a `bool clear<Field>` parameter that sends the field as `null`; passing a value and its clear flag together throws `ArgumentError` before any request.
- **AC-8**: An operation with `pagination: cursor` gives two methods: the method itself, which answers one `Page<T>`, and `<method>All`, which walks every page and yields items (an `AsyncIterable<T>` in TypeScript, a `Stream<T>` in Dart). The walker takes the same parameters without `cursor`, stops when `next_cursor` is `null`, and passes an error from any page to the caller.
- **AC-9**: A service with at least one operation whose hint `dry_run` is true has a `dryRun` property. It holds one method per such operation with the same name and arguments, minus `idempotencyKey`, and answers `DryRunResult<T>` where `T` is the normal answer (`null` in TypeScript and `void` in Dart for a `204`). The normal methods have no dry run argument.
- **AC-10**: Model types follow *Type rules*: a trailing `Body` is dropped from schema names, a `<T>Page` schema becomes `Page<T>`, TypeScript fields keep the wire names and `date-time` stays `string`, a typed ID is a template literal type in TypeScript (``type ProjectId = `prj_${string}` ``) and `String` in Dart, and Dart models have camelCase fields, `DateTime` for `date-time`, a `fromJson` factory and, when a request reaches them, `toJson`. A Dart `fromJson` ignores fields it does not know.
- **AC-11**: An enum that a response can reach never breaks on a value it does not know: every generated Dart enum has an `unknown` member that `fromJson` falls back to (sending `unknown` throws `StateError`), and in TypeScript such a field is typed as the known literals or any `string`. Enums that only requests or parameters reach are closed in TypeScript. An inline string enum on a query parameter (as `actor_type` of `audit_events.list`) is a closed inline union in TypeScript and a Dart enum named `<Group><Method><Param>` sent as its `value`.
- **AC-12**: Every target always writes one error code file. It holds the codes named in `x-orvano-errors` of the operations the target can call (a server target: client and server together) plus every platform code, meaning every code of `errors.yaml` that no operation declares (spec 0007 puts those behind `default`, such as `internal.error` and `request.validation_failed`). It is the open type `OrvanoErrorCode` in TypeScript (the known literals `| (string & {})`) and the constants class `OrvanoErrorCodes` in Dart (codes stay `String`), each code with its catalog `title` as the doc comment. Each method's doc comment holds the operation's `summary`, its `description` when there is one, the role or scope it needs, a warning when `secret_response` is true, and its error codes.
- **AC-13**: Generated code imports only the seam and other generated files of its own target (a server target also its client target). It never names a header, a host, a credential or an HTTP client. Every method makes exactly one `request` call with the `ApiCall` fields of *The seam*, each filled from the contract as *Value sourcing* says.
- **AC-14**: The reader accepts exactly the constructs listed under *What the reader accepts*. Anything else in a schema or operation that a target reaches stops the run with exit `1` and one line per problem, each naming the file, the JSON pointer and the construct. The same holds for: an operation with no `x-orvano-sdk` block, a hint that disagrees with the operation (`dry_run` or `idempotency_key` against the header parameters, `pagination: cursor` without the `cursor` parameter or a page shaped answer), and an `x-orvano-errors` code that `errors.yaml` does not list. Nothing is written when a problem is found.
- **AC-15**: `events.yaml` and `errors.yaml` are parsed and checked on every run: `version` is `1`, event types and error codes are unique, every error has `code`, `status`, `title` and `docs_path`, and every event has a payload schema that uses only the keywords listed under *What the reader accepts* (keys directly under `properties` are property names, not keywords, so a property named `type` or `id` is fine). No event code is written to any target in this feature.
- **AC-16**: Each target owns its output folder. A run removes every file in that folder it did not write in that run, and `--check` reports such a file as drift. A file in an owned folder that does not start with the generated header line stops the run with exit `1` and is not touched. The generator never writes or removes anything outside the owned folders.
- **AC-17**: The packages `sdks/ts/orvano` (`orvano`), `sdks/ts/management` (`@orvano/management`) and `sdks/dart/orvano` (`orvano`) exist with a manifest marked not for publishing, an MIT `LICENSE`, a short `README.md`, the hand written seam, and entry files that export the generated code. `pnpm typecheck` and `pnpm -r test` pass for both TypeScript packages, and `dart analyze --fatal-infos` and `dart test` pass for the Dart package. CI runs all four.
- **AC-18**: Package tests call the fixture's generated services through a fake transport and check the `ApiCall` each one makes: the path with encoded IDs, the query without missing values, the body, the operation header, `authenticated`, `projectScope`, `idempotent`, `dryRun` and `secretResponse`; that the walker stops at a `null` cursor and yields every item in order; that a dry run method sets `dryRun` and sends no idempotency key; and, in Dart, the clear flag rules of AC-7 and the `unknown` enum rule of AC-11.
- **AC-19**: The console's projects page calls the generated `project` service of `@orvano/management` through a transport that wraps `apiFetch`: the list, the walk over every project and the create, as *Console* describes. The console's existing Playwright and axe tests pass with no change to any test or fixture file, and `deploy/orvano.Dockerfile` still builds the console.
- **AC-20**: The generated folders, the fixture output folders and `tools/fixtures/sdk-contract/` are LF on every platform through `.gitattributes`, so `--check` gives the same answer on a Windows checkout. The generated folders are listed in `.prettierignore` and are left out of the `dart format` check. Hand written files under `sdks/ts/` are checked by Prettier in CI and before a commit, and hand written Dart files by `dart format` in CI.
- **AC-21**: `Orvano.SdkGen` and `Orvano.SdkGen.Tests` are in `Orvano.slnx` under `/tools/`, build with warnings as errors, and an architecture test proves that the tool references no project under `server/` or `cli/` and that none references it.
- **AC-22**: A fixture contract under `tools/fixtures/sdk-contract/` covers every row of *Fixture coverage*. Its generated output is committed inside the SDK packages' `test/fixture/generated/` folders, is compiled by the same type checks as the real output, and `generate --fixture --check` proves it current.
- **AC-23**: `tools/Orvano.SdkGen/README.md` explains the command, the targets, the naming and type rules a server author must know and how to change a template. `contract/README.md` and `CONTRIBUTING.md` say to run the generator after `contract export`. The earlier documents under *Where this spec changes earlier documents* are amended.

## Decision

**Chosen option**: Option 1: Orvano's own generator with a strict reader, one language neutral model, Scriban templates that own the layout, and a one function seam to the hand written core.

`tools/Orvano.SdkGen` turns the committed contract into TypeScript and Dart service classes and models that hold no transport logic at all, and the SDK cores plug in behind a single `request` function.

No installed skill shaped this design. The console step follows `console/AGENTS.md`.

**Decisions made with the engineer**:
- **Management operations**: a private workspace package, `@orvano/management`, never published. Runner up: an `orvano/management` entry point, which would ship admin methods to every app developer.
- **What this feature creates under `sdks/`**: package skeletons plus the seam. Runner up: generated files with no package, checked against a stub in the tool's tests.
- **Events**: read and checked now, emitted by the first feature that delivers events to an SDK. Runner up: an event map in every package now.
- **Errors**: one code type per package plus the codes in each method's doc comment. Runner up: typed errors per method.
- **TypeScript arguments**: path IDs, then body, then parameters, then options. Runner up: one object for everything.
- **Dart arguments**: named parameters, with a clear flag per field that may be cleared on `PATCH`. Runner up: a wrapper type for such fields.
- **Dry run**: a `dryRun` view on each service. Runner up: a twin method per call.
- **Paging**: one page plus a walker. Runner up: one page only.
- **TypeScript fields and dates**: wire names and ISO strings, no runtime mapping. Runner up: camelCase with generated mappers.
- **Type names**: `Body` dropped and `Page<T>` generic, by rule. Runner up: contract names as they are.
- **IDs**: template literal types in TypeScript, `String` in Dart. Runner up: strong types in both.
- **Enums**: open on responses, with `unknown` in Dart. Runner up: strict everywhere.
- **Formatting**: templates own the layout and generated folders are left out of formatter checks, so regenerating needs only .NET. Runner up: run Prettier and `dart format` from the generator.
- **OpenAPI reading**: an own small reader on `System.Text.Json`. Runner up: `Microsoft.OpenApi`.
- **Service names**: the group as it is. Runner up: rename the server groups to plural.
- **Project on management calls**: a required call option. Runner up: a scoped client.
- **The seam**: one `request` function. Runner up: HTTP verb helpers.
- **Server entry point**: client plus server operations. Runner up: server operations only.
- **Stale files**: the generator owns its folders. Runner up: a manifest file.
- **TypeScript tests**: `node --test`. Runner up: Vitest.
- **Console**: one screen as proof. Runner up: no console change.
- **References**: none.

**Decisions made in this spec** (pick, why, runner up):
- **Arguments are parsed by hand**, as `ContractCommand` does, so usage errors exit `2` exactly like `contract export`. Runner up: System.CommandLine, whose parse errors exit `1`.
- **Templates are embedded resources** of the tool, one folder per language, so the tool runs from any build output. Runner up: loose files found at run time.
- **`Page<T>` and the walker helper are hand written in the seam**, not generated: they are fixed shapes the core also needs. Runner up: emit them per target.
- **Each service class keeps its own private transport**, also when a server class extends a client class. Runner up: a protected field, which Dart cannot do without the `meta` package.
- **Dart models get no `==`, `hashCode`, `toString` or `copyWith`.** Less code, and `toString` on a model that holds a secret is a leak. Runner up: generate value equality, which feature 22 may add.
- **Between client and server, a model is emitted in the lowest target that reaches it** (client before server), and the server target imports it. Runner up: a copy in each folder.
- **A name that is reserved in the language gets the suffix `Value`** for a field or parameter (`in` gives `inValue`); a reserved method name is an error. Runner up: a trailing underscore, which the Dart name lint refuses.
- **Inline enums**: an inline union in TypeScript; in Dart a named enum, `<Owner><Field>` (the owner is the model name, or the request schema name without `Request`, or `<Group><Method>` for a parameter). Runner up: refuse inline enums, which would need server changes first.
- **Every error code of an operation is listed in its doc comment**, also the ones most operations share. Runner up: hide shared codes, which makes unrelated files change when one operation is added.
- **No new `x-orvano-sdk` field.** Every decision above is a rule over what the contract already says.
- **The management target emits its own full model set** and imports only the seam from `orvano`, so the private package never depends on which models the public one happens to hold. Runner up: import shared models from `orvano`, which couples the two packages' type lists.
- **A server class overrides `dryRun` through a getter.** Every service keeps its dry run object in a private field and exposes it as a `dryRun` getter; a server class keeps its own private field and overrides the getter (`override get` in TypeScript, `@override` in Dart) with the server dry run type, which extends the client one. A redeclared field would fail `overridden_fields` in Dart and TS2612 in TypeScript. Runner up: separate `dryRun` and `serverDryRun` properties.
- **The root `package.json` is renamed `orvano-repo`**, because the TypeScript SDK takes the name `orvano` in the same workspace and pnpm filters and `workspace:*` must resolve to one package. Nothing references the root name today. Runner up: name the SDK package something else for now, which breaks the design spec's npm name.
- **Exact versions are looked up at build time.** The builder pins `lints`, `test` and the `dart-lang/setup-dart` commit to the current stable releases on the day of the build (exact versions in `pubspec.yaml`, a commit SHA with its tag in a comment, as every other action in `ci.yml`). `pubspec.lock` is not committed, as is usual for a Dart library; the exact pins keep resolution stable. Runner up: commit `pubspec.lock`.
- **The Dart package's lowest SDK is `^3.10.0` for now** and generated Dart uses only Dart 3.0 language features, so feature 22 can lower it. Runner up: track the newest stable.
- **TypeScript packages export their `.ts` sources** and the console compiles them (`transpilePackages`); the real build belongs to feature 21. Runner up: a `tsc` build to `dist/` now (kept as the fallback under *Console*).
- **No docs site page.** Nothing here can be used by an app developer before feature 21. The contributor docs are the tool's README and `CONTRIBUTING.md`.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, *Admin vs client surface* | `management`: "console, CLI and MCP only, in no SDK" | In no published SDK. The private package `@orvano/management` holds them for the console |
| Design spec, *Console* | Uses only the public API through the `orvano` TypeScript SDK | Through `orvano` and the private `@orvano/management`, both generated from the same contract |
| Design spec, *Generator* | Reads `openapi.json` and `events.yaml` | Also reads `errors.yaml`. No new hint field. The fixed names under *Names the generator relies on* are part of the contract |
| Design spec and spec 0001, repo layout | `sdks/ts/orvano/`, `tools/Orvano.SdkGen/` | Adds `sdks/ts/management/`, `tools/Orvano.SdkGen.Tests/` and `tools/fixtures/sdk-contract/`. `pnpm-workspace.yaml` gains `sdks/ts/*` |
| Spec 0007, *Handed to later specs*, row 17 | May add fields to `x-orvano-sdk` | Adds none. Owns the drift check as `generate --check` |
| Scope, features 21 and 22 | Design the core | The core implements the seam of this spec and takes over the items under *Handed to later specs* |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `tools/Orvano.SdkGen/` | The tool: `Program.cs`, `GenerateCommand.cs`, `Contract/` (the reader and its records), `Model/` (the language neutral model and the naming rules), `Targets/` (the target table, `TypeScriptTarget`, `DartTarget`), `Templates/ts/*.sbn` and `Templates/dart/*.sbn` (embedded), `Output/` (the file set, write and check), `README.md` |
| `tools/Orvano.SdkGen.Tests/` | xunit v3 tests: reader, model, naming, output ownership, the surface wall, determinism |
| `tools/fixtures/sdk-contract/` | The fixture contract: `openapi.json`, `events.yaml`, `errors.yaml`, hand written |
| `sdks/ts/orvano/` | `package.json`, `tsconfig.json`, `LICENSE`, `README.md`, `src/index.ts`, `src/server.ts`, `src/core/` (the seam), `src/generated/client/`, `src/generated/server/`, `test/`, `test/fixture/generated/` |
| `sdks/ts/management/` | The same shape with `src/index.ts`, `src/generated/`, `test/`, `test/fixture/generated/` |
| `sdks/dart/orvano/` | `pubspec.yaml`, `analysis_options.yaml`, `LICENSE`, `README.md`, `lib/orvano.dart`, `lib/server.dart`, `lib/src/core/` (the seam), `lib/src/generated/client/`, `lib/src/generated/server/`, `test/`, `test/fixture/generated/` |
| `console/` | `package.json` (the dependency), `next.config.ts` (`transpilePackages`), `tsconfig.json` (`allowImportingTsExtensions`), `src/lib/api/transport.ts` (new), `src/lib/api/client.ts` (keeps a given idempotency key), `src/projects/projects.ts` |
| `deploy/orvano.Dockerfile` | The console stage copies the two SDK `package.json` files before the install and `sdks/ts` before the build |
| `Orvano.slnx`, `Directory.Packages.props` | The two projects under `/tools/`; `Scriban` added; `YamlDotNet` is already pinned |
| `pnpm-workspace.yaml`, `package.json`, `pnpm-lock.yaml`, `.prettierignore`, `lint-staged.config.mjs`, `.gitattributes` | `sdks/ts/*` in the workspace; the root package renamed `orvano-repo`; the lockfile regenerated with `pnpm install` (CI and the image install with `--frozen-lockfile`); `sdks/ts` added to the Prettier commands and the staged file rule; the generated and fixture folders ignored by Prettier; `text eol=lf` for every owned folder, both fixture output folder sets and `tools/fixtures/sdk-contract/*` |
| `.github/workflows/ci.yml` | Two check steps in the `.NET` job; a new `dart` job; the web job now also covers the SDK packages |
| `server/tests/Orvano.ArchitectureTests/` | The reference rule for the tool (AC-21) |
| `contract/README.md`, `CONTRIBUTING.md` | The regenerate step |

### The pipeline

1. **Read**: `ContractReader` loads the three files into records. `openapi.json` is read with `System.Text.Json` (`JsonNode`), the two YAML files with YamlDotNet into the same node shape. Every problem is collected, not thrown, so one run lists them all.
2. **Model**: `SdkModelBuilder` turns the records into one language neutral model per target: services, methods, parameters, models, enums, error codes. Surface filtering, reachability, renaming and collision checks happen here, once, for both languages.
3. **Render**: a target casts the model into its language (casing, type names, reserved words) and renders Scriban templates into an in memory file set (relative path to text).
4. **Write or check**: `OutputWriter` compares the file set with the owned folder, then writes, removes or reports.

No step reads a clock, an environment variable or anything outside the contract folder and the owned folders.

### The command

`generate [--check] [--fixture] [--target <id>]... [--root <dir>]`

- `--root` is the repo root (default: the current folder). The contract is `<root>/contract`, or `<root>/tools/fixtures/sdk-contract` with `--fixture`.
- `--target` limits the run to the named targets and may repeat. Without it every target of the chosen layout runs.
- Anything else exits `2` and prints `Usage: Orvano.SdkGen generate [--check] [--fixture] [--target <id>]... [--root <dir>]`.

| Case | Standard output or error | Exit |
|---|---|---|
| Generate, file differs or is missing | `wrote <path>` | `0` |
| Generate, file is the same | `unchanged <path>` | `0` |
| Generate, file no longer produced | `removed <path>` | `0` |
| Check, all current | `The SDKs are current.` | `0` |
| Check, a file differs | `<path> is out of date (first difference at line <n>).` | `1` |
| Check, a file is missing | `<path> is missing.` | `1` |
| Check, a file is no longer produced | `<path> is no longer generated.` | `1` |
| Check failed, last line | `Run: dotnet run --project tools/Orvano.SdkGen -- generate` (with `--fixture` when the fixture failed) | `1` |
| A contract problem | `<file>#<JSON pointer>: <what is wrong>` per problem | `1` |
| A file without the header in an owned folder | `<path> is not a generated file. Move it out of <folder>.` | `1` |
| No contract at the root | `No contract at <path>. Run from the repo root or pass --root.` then the usage line | `2` |
| An unknown target | `Unknown target <id>. Targets: <the list>.` then the usage line | `2` |

Paths are printed relative to the root with `/`. The compare is on bytes.

### Targets

| Target | Language | Operations | Owned folder | Seam import |
|---|---|---|---|---|
| `ts-client` | TypeScript | `client` | `sdks/ts/orvano/src/generated/client/` | `../../core/index.ts` (relative, computed per file) |
| `ts-server` | TypeScript | `server`, on top of `ts-client` | `sdks/ts/orvano/src/generated/server/` | the same |
| `ts-management` | TypeScript | `management` | `sdks/ts/management/src/generated/` | `orvano` |
| `dart-client` | Dart | `client` | `sdks/dart/orvano/lib/src/generated/client/` | `package:orvano/src/core/core.dart` |
| `dart-server` | Dart | `server`, on top of `dart-client` | `sdks/dart/orvano/lib/src/generated/server/` | the same |

With `--fixture` the same five targets write to `test/fixture/generated/` of the same package (`client/`, `server/`, or the folder itself for management). The table lives in code (`Targets/TargetTable.cs`); there is no config file.

Files in one TypeScript target: `index.ts`, `models.ts`, `errors.ts`, `services/<group in kebab case>.ts`. In one Dart target: `<target>.dart` (`client.dart`, `server.dart`; `management.dart` does not exist since management is TypeScript only), `models.dart`, `errors.dart`, `services/<group in snake case>.dart`. The entry, models and errors files are always written, even when a target has no operation (an empty `models.ts` holds only the header and `export {};`), because hand written entry files import them. A service file exists only for a group with operations.

**Where models live.** The client target emits every model a client operation reaches. The server target emits only the models server operations reach that the client target does not hold, and imports the rest from the client target. The management target emits every model management operations reach, on its own, and imports only the seam from `orvano`.

**The server target on top of the client target.** For a group with server operations the server target writes `<Group>ServerService`. It extends `<Group>Service` of the client target when the group also has client operations, and stands alone when it does not. A group with only client operations has no file in the server target. The server target's entry file builds every group of both surfaces (the server class where one exists) and exports every client model again; its `errors` holds the full code set. `<Group>ServerDryRun` extends `<Group>DryRun` the same way, and the server class overrides the `dryRun` getter with it, as *Decisions made in this spec* says.

**Entry file of a target.** TypeScript: `create<Surface>Services(transport)` returns an object with one property per group, and `<Surface>Services` is its type (`createClientServices`, `createServerServices`, `createManagementServices`). Dart: a class `<Surface>Services` with a constructor that takes the transport and one `final` field per group. The hand written cores turn these into the client the user sees.

### The seam

Hand written in this feature, implemented by features 21 and 22. Generated code may use nothing else from the core.

TypeScript, `sdks/ts/orvano/src/core/` (`transport.ts`, `page.ts`, `index.ts`), exported from the package root:

```ts
export type ApiCall = {
  readonly operation: string; // the operation ID, "project.create"
  readonly method: "GET" | "POST" | "PUT" | "PATCH" | "DELETE";
  readonly path: string; // "/v1/projects/prj_...", IDs already encoded
  readonly query?: Readonly<Record<string, string | number | boolean | null | undefined>>;
  readonly headers?: Readonly<Record<string, string>>; // operation headers only
  readonly body?: unknown;
  readonly authenticated: boolean;
  readonly projectScope: "none" | "optional" | "required";
  readonly project?: string; // set only by a management call
  readonly idempotent: boolean;
  readonly dryRun: boolean;
  readonly secretResponse: boolean;
};

export type CallOptions = { readonly signal?: AbortSignal };
export type WriteOptions = CallOptions & { readonly idempotencyKey?: string };

export interface Transport {
  request<T>(call: ApiCall, options?: WriteOptions): Promise<T>;
}

export type Page<T> = { data: T[]; next_cursor: string | null };

export function walkPages<T>(
  fetchPage: (cursor: string | undefined) => Promise<Page<T>>,
): AsyncGenerator<T>;
```

Dart, `sdks/dart/orvano/lib/src/core/` (`transport.dart`, `page.dart`, `core.dart` exporting both):

```dart
enum ProjectScope { none, optional, required }

final class ApiCall {
  const ApiCall({
    required this.operation,
    required this.method,
    required this.path,
    this.query = const {},
    this.headers = const {},
    this.body,
    this.authenticated = true,
    this.projectScope = ProjectScope.none,
    this.idempotent = false,
    this.idempotencyKey,
    this.dryRun = false,
    this.secretResponse = false,
  });
  // one final field per parameter; query and headers are Map<String, String>
}

abstract interface class Transport {
  /// Answers the decoded JSON body, or null for 204.
  Future<Object?> request(ApiCall call);
}

final class Page<T> {
  const Page({required this.data, required this.nextCursor});
  factory Page.fromJson(Map<String, Object?> json, T Function(Object? item) item);
  final List<T> data;
  final String? nextCursor;
}

Stream<T> walkPages<T>(Future<Page<T>> Function(String? cursor) fetchPage);
```

What the transport owes generated code (the contract features 21 and 22 implement, and the fake transports in tests follow):

- It sends `method` to `path` on the instance it was built for, with `query` (entries that are `null` or `undefined` are left out), `headers` and the JSON `body`.
- `authenticated: false` means the call must work with no credential.
- `projectScope` tells whether `Orvano-Project` applies. A `project` on the call wins; else the transport uses the project it was built with; `required` with neither is the transport's error to raise before sending.
- `idempotent: true` means the call accepts `Idempotency-Key`: the transport sends the caller's key or makes one. `dryRun: true` means it sends `Orvano-Dry-Run: true` and no idempotency key.
- `secretResponse: true` means the answer must not be logged or cached.
- A `204` answers `undefined` (TypeScript) or `null` (Dart). A problem answer is turned into the core's error; generated code never sees it.
- A `304` (only `contract.*` can send one, after an `If-None-Match`) is the core's to handle: generated code always expects the success body, so a core that sends `If-None-Match` must answer from its own cache.

`walkPages` calls `fetchPage(undefined)`, yields each item of `data` in order, then calls again with `next_cursor` until it is `null`.

### What the reader accepts

The rule: every key of an object the reader visits must be in the list for its place. A listed key is judged (used, checked or knowingly ignored); a key not listed is refused. From `openapi.json`, for anything a target reaches:

| Where | Keys accepted, and what is allowed |
|---|---|
| Document | `openapi` (`3.1.x`), `info`, `servers`, `paths`, `components`, `tags`; `components` holds `schemas`, `parameters`, `headers`, `responses`, `securitySchemes`. Only reached entries are judged |
| Path item | The HTTP method keys `get`, `post`, `put`, `patch`, `delete` |
| Operation | `operationId` (equal to `<group>.<method>` of its hint), `summary`, `description`, `tags` (ignored), `x-orvano-sdk` (the seven fields of spec 0007, no others), `x-orvano-errors`, `x-orvano-role`, `x-orvano-scope`, `security` (empty or not), `parameters`, `requestBody`, `responses` |
| Parameter | `$ref` to `#/components/parameters/<Name>`, or inline with `name`, `in` (`path`, always required; `query`; `header`), `required`, `description`, `schema`. The schema is a string, integer, number, boolean, an inline string enum, or a `$ref` to a string schema |
| Request body | `required`, `description`, `content` with `application/json` (and `application/merge-patch+json` beside it, ignored), whose `schema` is a `$ref` to an object schema |
| Responses | Exactly one of `200` or `201` whose `content` has only `application/json`, or `204` with no `content`. A response holds `description`, `headers` (ignored), `content` with `schema` (a `$ref` or `{}`), or is a `$ref` to `#/components/responses/`. `304`, every `4xx` and `5xx` and `default` are not judged |
| Object schema | `type: object`, `properties`, `required`, `additionalProperties: false`, `description` |
| Property schema | `$ref`; `type` of `string`, `integer`, `number`, `boolean`; `type` as a list of `null` and one of those (either order); `oneOf` of exactly `{type: null}` and one `$ref` (either order); `type: array` (or the list of `null` and `array`) whose `items` is any of these; `enum` of strings; `{}` |
| Annotations on any schema (kept for docs or ignored) | `description`, `format`, `pattern`, `minimum`, `maximum`, `minLength`, `maxLength`, `minItems`, `maxItems`, `default`, `writeOnly`, `readOnly`, `const` on a string |

Refused, with the pointer in the error: any key not listed, and in particular `allOf`, `anyOf`, any other `oneOf`, `not`, `discriminator`, a schema valued `additionalProperties`, an inline object as a property, an array or object in a parameter, a body that is not a `$ref`, two success answers, a `$ref` that does not resolve, path level `parameters`.

The two YAML catalogs accept: at the top `version`, `envelope` (events) or `type_base` and `problem` (errors), and `events` or `errors`; an event holds `type`, `summary`, `description`, `resource`, `payload`; an error holds `code`, `status`, `title`, `description`, `default_hint`, `docs_path`, `type`. Their schemas use the same schema keys as above plus `items`, `type` lists and `enum`.

A schema nothing reaches is never judged. `events.yaml` and `errors.yaml` are judged only by AC-15.

### Names the generator relies on

The server already writes these; from now on renaming one is a contract change that breaks the generator loudly.

Fixed parameters are recognised by their `$ref` name under `#/components/parameters/`, never by header name.

| Name | Meaning |
|---|---|
| Parameters `IdempotencyKey`, `DryRun`, `Csrf` | Never part of a method. The first two must agree with the hints (AC-14). `Csrf` is ignored |
| Parameters `Project`, `ProjectOptional` | `projectScope` `required` and `optional`. Never an argument in a client or server target |
| Parameters `Cursor`, `Limit` | The paging parameters |
| The schema `ProjectId` | Types `project` in a management options object. It must exist |
| A schema whose name ends in `Page` and that is the answer of a `pagination: cursor` operation | Must be exactly `data` (an array whose `items` is one `$ref`) and `next_cursor` (string or `null`), both required. Becomes `Page<T>`, where `T` is the `items` reference after the `Body` rule (`ApiKeyBodyPage` gives `Page<ApiKey>`, `AuditEventPage` gives `Page<AuditEvent>`), and is not emitted. Any other schema ending in `Page` is an ordinary model |
| The schema `DryRunResult` | Must have `dry_run`, `status`, `result` (`{}`) and `effects`. Emitted generic in `result`. It and what it reaches count as reached by every target with a dry run operation |
| A trailing `Body` on a schema name | Dropped |

### Naming rules

| Thing | TypeScript | Dart |
|---|---|---|
| Service class | `<Group>Service`, `<Group>ServerService` | the same |
| Dry run class | `<Group>DryRun`, `<Group>ServerDryRun` | the same |
| Accessor, method, argument | camelCase of the snake_case name | the same |
| Walker | `<method>All` | the same |
| Model | The schema name after the rules above | the same |
| Field | The wire name | camelCase |
| Parameters object | `<Group><Method>Params`, exported from the service file | none (named parameters) |
| Operation header parameter | The header without a leading `Orvano-`, with `-` as word break, in snake_case (`Orvano-Invitation-Token` gives `invitation_token`, `X-Trace` gives `x_trace`) | the same in camelCase |
| Error code constant | none (string literals) | camelCase of the code with dots as word breaks (`api_key.expired` gives `apiKeyExpired`) |
| Enum member | the literal | camelCase of the value with dots as word breaks |
| File | kebab case | snake case |

A group or method name is split on `_`; acronyms get no special treatment. Reserved names that stop the run when a schema or group would produce them: the types `Page`, `Transport`, `ApiCall`, `CallOptions`, `WriteOptions`, `ProjectScope`, `OrvanoErrorCode`, `OrvanoErrorCodes`; a method named `dryRun`; Dart enum members `unknown`, `values`, `index`, `name` and `value` (they clash with `Enum` or the `value` field).

### Type rules

| Contract | TypeScript | Dart |
|---|---|---|
| `string` | `string` | `String` |
| `string`, `format: date-time` | `string` | `DateTime` (`DateTime.parse`; sent as `toUtc().toIso8601String()`) |
| `integer` | `number` | `int` |
| `number` | `number` | `double` (read through `num`) |
| `boolean` | `boolean` | `bool` |
| `[null, T]`, or `oneOf` of `null` and a `$ref` | `T \| null` | `T?` |
| Property not in `required` | `name?: T` | `T?` |
| `array` of `T` | `T[]` | `List<T>` |
| `{}` | `unknown` | `Object?` |
| Named string schema whose `pattern` is `^<p>_[0-9a-hjkmnp-tv-z]{26}$` or `^(<p1>\|<p2>)_…$` | `` type X = `<p>_${string}` `` (a union for several) | `String`, no type emitted |
| Any other named string schema | `type X = string` | `String`, no type emitted |
| Named string enum | `type X = "a" \| "b"` | `enum X` with `value`, `fromJson`, `unknown` |
| Enum field in a model a response reaches | `X \| (string & {})` | `X` |
| Object schema | `type X = { … }`, one property per line | `final class X` with `final` fields and a `const` constructor with named parameters |

- A Dart request body schema is flattened into named parameters and gets no class. An object nested inside a request body gets a class with `toJson`.
- A Dart `fromJson` reads each field with a cast (`json['id'] as String`), so a wrong shape throws `TypeError` for the core to wrap. It ignores unknown fields.
- TypeScript models are `type` aliases. No classes, no mappers, no runtime code in `models.ts`.
- `DryRunResult<T>`: `result: T` in TypeScript; in Dart `fromJson` takes a function that reads `result`.

### Method shape

TypeScript, in order: path IDs (typed with their ID type), `body` (when the operation has one; optional when its schema requires nothing, and then `{}` is sent), `params` (when the operation has query or operation header parameters; optional when none is required), `options`.

| Operation | `options` type |
|---|---|
| Hint `idempotency_key` false | `CallOptions` |
| Hint `idempotency_key` true | `WriteOptions` |
| Management, parameter `Project` | the above `& { project: ProjectId }`, required |
| Management, parameter `ProjectOptional` | the above `& { project?: ProjectId }` |
| A dry run method | as the operation, with `CallOptions` in place of `WriteOptions` |

Dart, in order: path IDs as positional `String`, then named parameters: body fields, query parameters, operation header parameters, clear flags, `idempotencyKey` (when the hint is true and the method is not a dry run). A name used twice among them stops the run.

Layout rules the templates follow, so no line width is ever computed: a signature with more than one parameter puts each on its own line with a trailing comma; the `ApiCall` literal has one field per line; a union with more than three members has one member per line; imports are sorted by path and names inside an import by ordinal; services and methods keep the order of the contract; models, enums and error codes are sorted by name by ordinal.

In Dart the `ApiCall` literal always names every field, defaults included, so a reader sees the whole call as in TypeScript.

Doc comments (`/** */` in TypeScript, `///` in Dart) keep contract text as written (backticks stay); a line break in the text becomes a new comment line, and a blank line between parts becomes an empty comment line. They hold, in order: `summary`; `description`; `Needs the role <role>.` from `x-orvano-role`; `Needs the scope <scope>.` from `x-orvano-scope` unless it is `none`; `Shows a secret once. Do not log or store the answer.` when `secret_response`; `Errors: <codes in backticks, as the contract lists them>.` A `*/` in contract text is written `*\/`. A parameter's `description` becomes the doc comment of its field or a `[name]` line in Dart.

What a generated method looks like (illustration; the templates are the source of truth once they exist):

```ts
// Generated by Orvano.SdkGen. Do not edit.
import { walkPages } from "orvano";
import type { CallOptions, Page, Transport, WriteOptions } from "orvano";

import type { CreateProjectRequest, DryRunResult, Project } from "../models.ts";

/** Query parameters of `project.list`. */
export type ProjectListParams = {
  /** How many items the page holds at most. */
  limit?: number;
  /** The next_cursor of the previous page. Leave it out for the first page. */
  cursor?: string;
};

export class ProjectService {
  readonly #transport: Transport;
  readonly #dryRun: ProjectDryRun;

  constructor(transport: Transport) {
    this.#transport = transport;
    this.#dryRun = new ProjectDryRun(transport);
  }

  /** The same changes as a dry run: nothing is changed, each answers a `DryRunResult`. */
  get dryRun(): ProjectDryRun {
    return this.#dryRun;
  }

  /**
   * List the projects of the organization.
   *
   * Needs the role viewer.
   * Errors: `api_key.expired`, `api_key.invalid`.
   */
  list(
    params: ProjectListParams = {},
    options?: CallOptions,
  ): Promise<Page<Project>> {
    return this.#transport.request<Page<Project>>(
      {
        operation: "project.list",
        method: "GET",
        path: "/v1/projects",
        query: { limit: params.limit, cursor: params.cursor },
        authenticated: true,
        projectScope: "none",
        idempotent: false,
        dryRun: false,
        secretResponse: false,
      },
      options,
    );
  }

  /** Every item of `list`, page after page. */
  listAll(
    params: Omit<ProjectListParams, "cursor"> = {},
    options?: CallOptions,
  ): AsyncIterable<Project> {
    return walkPages((cursor) => this.list({ ...params, cursor }, options));
  }
}
```

```dart
// Generated by Orvano.SdkGen. Do not edit.
import 'package:orvano/src/core/core.dart';

import '../models.dart';

class WidgetService {
  WidgetService(Transport transport)
      : _transport = transport,
        _dryRun = WidgetDryRun(transport);

  final Transport _transport;
  final WidgetDryRun _dryRun;

  /// The same changes as a dry run: nothing is changed, each answers a `DryRunResult`.
  WidgetDryRun get dryRun => _dryRun;

  /// Change a widget.
  ///
  /// Errors: `widget.not_found`.
  Future<Widget> update(
    String widgetId, {
    String? name,
    DateTime? expiresAt,
    bool clearExpiresAt = false,
    String? idempotencyKey,
  }) async {
    if (expiresAt != null && clearExpiresAt) {
      throw ArgumentError('Pass expiresAt or clearExpiresAt, not both.');
    }
    final json = await _transport.request(
      ApiCall(
        operation: 'widget.update',
        method: 'PATCH',
        path: '/v1/widgets/${Uri.encodeComponent(widgetId)}',
        query: const <String, String>{},
        headers: const <String, String>{},
        body: <String, Object?>{
          if (name != null) 'name': name,
          if (expiresAt != null) 'expires_at': expiresAt.toUtc().toIso8601String(),
          if (clearExpiresAt) 'expires_at': null,
        },
        authenticated: true,
        projectScope: ProjectScope.none,
        idempotent: true,
        idempotencyKey: idempotencyKey,
        dryRun: false,
        secretResponse: false,
      ),
    );
    return Widget.fromJson(json as Map<String, Object?>);
  }
}
```

TypeScript code must be erasable syntax only (no `enum`, no parameter properties, no namespaces), because Node runs the tests on the `.ts` files directly. Relative imports carry the `.ts` ending.

### The packages

- The root `package.json` is renamed from `orvano` to `orvano-repo` before the SDK packages join the workspace.
- **`sdks/ts/orvano`**: `package.json` with `"name": "orvano"`, `"private": true`, `"type": "module"`, `"sideEffects": false`, `"license": "MIT"`, `exports` of `"."` to `./src/index.ts` and `"./server"` to `./src/server.ts`, the scripts `typecheck` (`tsc --noEmit`) and `test` (`node --test "test/**/*.test.ts"`), and `typescript` and `@types/node` as its only dev dependencies, at the versions the lockfile already holds. No runtime dependency. `tsconfig.json`: `strict`, `noUncheckedIndexedAccess`, `module` and `moduleResolution` `nodenext`, `target` `ES2022`, `lib` `ES2022` and `DOM`, `noEmit`, `allowImportingTsExtensions`, `erasableSyntaxOnly`, `verbatimModuleSyntax`; it includes `src` and `test`. `src/index.ts` exports the seam and the client target; `src/server.ts` exports the seam and the server target.
- **`sdks/ts/management`**: the same, with `"name": "@orvano/management"`, the dependency `"orvano": "workspace:*"`, and `src/index.ts` exporting the management target.
- **`sdks/dart/orvano`**: `pubspec.yaml` with `name: orvano`, `publish_to: none`, `environment: sdk: ^3.10.0`, no dependency, and `lints` and `test` as dev dependencies pinned to exact versions (the current stable releases on the day of the build). `pubspec.lock` is in the package's `.gitignore`. `analysis_options.yaml` includes `package:lints/recommended.yaml`. `lib/orvano.dart` exports the seam and the client target; `lib/server.dart` exports the seam and the server target (it is the one import a server needs, so nobody imports both).
- Each package has the MIT `LICENSE` text of `cli/LICENSE` and a `README.md` that says the package is not published yet and which folders are generated.

### Console

- `console/package.json` gains `"@orvano/management": "workspace:*"`. `next.config.ts` gains `transpilePackages: ["orvano", "@orvano/management"]` in `shared`. `console/tsconfig.json` gains `allowImportingTsExtensions: true`.
- `src/lib/api/transport.ts` exports `consoleTransport` (a `Transport`) and `management = createManagementServices(consoleTransport)`. The transport: refuses a path that does not start with `/v1/` and strips `/v1`; appends `query` with `URLSearchParams`, leaving out `null` and `undefined`; passes `method`, `body`, `signal`, `call.headers` and `project: call.project` to `apiFetch`; adds `Orvano-Dry-Run: true` when `dryRun`; adds `Idempotency-Key` only when `options.idempotencyKey` was given (else `apiFetch` makes one). It throws for `PUT`, which `apiFetch` does not know.
- `apiFetch` changes in one way: it keeps an `Idempotency-Key` header it was given and makes a fresh one only when none came, and it sends none when `Orvano-Dry-Run` is `true`.
- `src/projects/projects.ts`: `useProjectsQuery` calls `management.project.list({ cursor: pageParam ?? undefined }, { signal })`; `useAllProjects` collects `management.project.listAll({ limit: 200 }, { signal })` with a `for await` loop into an array (not `Array.fromAsync`, which the console's `lib` setting may not type); `createProject` calls `management.project.create({ name })`. The three functions return the generated `Project` and `Page<Project>`. The hand written `ProjectBody` stays for the files that still use it: a generated `Project` can be passed where a `ProjectBody` is wanted, but not the other way round (its IDs are template literal types), so a caller that hands a `ProjectBody` into a generated call narrows it first or moves to `Project`. Every other console call stays on `apiFetch` until feature 21.
- **If the source exports do not work** (Next or `tsc` refuses a workspace package that exports `.ts`): give both TypeScript packages a `build` script (`tsc` to `dist/` with `rewriteRelativeImportExtensions`), point `exports` at `dist/`, drop `transpilePackages`, and say so in the build report. Nothing else in this spec changes.

### CI, hooks and images

- `.NET` job, after "Check the contract is current": `dotnet run --project tools/Orvano.SdkGen --no-build -c Release -- generate --check`, then the same with `--fixture`.
- Web job: its Prettier step becomes `prettier --check console website sdks/ts`; `pnpm typecheck`, `pnpm -r test` and `pnpm build` already walk every workspace package, so they now cover both SDK packages. Its name becomes "Console, docs and TypeScript SDK lint, typecheck and build".
- New job `dart`, "Dart SDK analyze and test", in `sdks/dart/orvano`: `dart-lang/setup-dart` pinned to the commit of its current release (looked up at build time, tag in a comment) like every other action, with Dart `3.13`; `dart pub get`; `dart format --output=none --set-exit-if-changed` over the hand written paths only, listed one by one (`lib/orvano.dart`, `lib/server.dart`, `lib/src/core`, and the hand written files directly under `test`, never `test/fixture`); `dart analyze --fatal-infos`; `dart test`.
- `.prettierignore` gains `sdks/ts/*/src/generated/` and `sdks/ts/*/test/fixture/`. `lint-staged.config.mjs` adds `sdks/ts` to the Prettier rule. The root `format` and `format:check` scripts add `sdks/ts`. There is no hook for Dart, since a contributor may not have Dart.
- `deploy/orvano.Dockerfile`, console stage: copy `sdks/ts/orvano/package.json` and `sdks/ts/management/package.json` before `pnpm install`, and `sdks/ts` before the console build. The .NET stages restore single projects and are not affected.

### Fixture coverage

The fixture is a small invented API (groups such as `widget` and `gadget`) that obeys spec 0007. It must hold at least:

| Case | Why |
|---|---|
| One group with client and server operations, one with only server, one with only client, one management group | The surface wall and class inheritance (AC-4) |
| A group with dry run operations on both the client and the server surface | The `dryRun` getter override (AC-9) |
| A model reached by both a server and a management operation | The model placement rule and the wall (AC-4) |
| An inline string enum on a query parameter | The parameter enum rule (AC-11) |
| An error code no operation declares | Platform codes in every error file (AC-12) |
| A cursor list with extra query parameters, on the client surface | The page, the walker and the parameters object (AC-8) |
| `POST`, `PATCH` and `DELETE` with `dry_run` and `idempotency_key` true, one answering `204` | Dry run view, write options, `void` answers (AC-9) |
| A `PATCH` body with a field that may be `null`, one that may not, and a `date-time` | Clear flags (AC-7) |
| A body whose schema requires nothing | The optional body argument (AC-6) |
| Two path IDs in one path | Argument order and encoding |
| A required and an optional operation header parameter | The header rule |
| An anonymous operation, one with `Project`, one with `ProjectOptional` | `authenticated` and `projectScope` |
| An operation with `secret_response` true | The flag and the doc line |
| A named enum in a response, an inline enum in a request, an inline enum in a response | Enum rules (AC-11) |
| Every row of *Type rules*, a nested object in a request, a field named `in`, an answer of `{}` | Type mapping, `toJson`, reserved words |
| `x-orvano-role`, `x-orvano-scope` and several error codes, one used by only one surface | Docs and error files (AC-12) |
| A summary that holds `*/` | Comment escaping |

Refused constructs are tested one by one in `Orvano.SdkGen.Tests` with small inline documents, not in the fixture.

### Value sourcing

| Value | Source |
|---|---|
| `ApiCall.operation` | `operationId` |
| `ApiCall.method`, the fixed parts of `path` | The path item key and the HTTP method |
| Path IDs in `path` | The positional arguments, in the order the `{…}` parts appear, encoded with `encodeURIComponent` or `Uri.encodeComponent` |
| `query` | Each `in: query` parameter by its wire name, from the parameters object or the named parameter; Dart turns values into strings (`toString`, ISO time) and leaves out `null` |
| `headers` | Each `in: header` parameter that is not a fixed parameter (by `$ref` name), under its exact header name |
| Error codes of a package | The union of `x-orvano-errors` over its operations, plus every catalog code no operation declares |
| `project` option type | The TypeScript type of the schema `ProjectId` |
| `body` | The body argument as given (TypeScript), or a map built from the named parameters by wire name (Dart); `{}` when a required body has no field set |
| `authenticated` | `security` is present and not empty |
| `projectScope` | `required` when the operation refers to the parameter `Project`, `optional` for `ProjectOptional`, else `none` |
| `project` | `options.project`, management target only |
| `idempotent` | The hint `idempotency_key`; always false on a dry run method |
| Idempotency key | `options.idempotencyKey` or the named parameter; when absent the transport decides |
| `dryRun` | True only in a method of a dry run class, which exists for hint `dry_run` true |
| `secretResponse` | The hint `secret_response` |
| Answer type | The schema of the one success answer after *Type rules*; `Page<T>` for a page schema; `void` for `204` |
| Which target holds a method | The hint `surface` |
| Service and method names | The hints `group` and `method` |
| Walker exists | The hint `pagination` is `cursor` |
| Error code doc text | `title` from `errors.yaml` |
| Doc text | `summary`, `description`, `x-orvano-role`, `x-orvano-scope`, the parameter `description` |
| TypeScript ID prefix | The schema's `pattern` |
| Dart inline enum name | The owner and field, as under *Decisions made in this spec* |
| Output folder and seam import | The target table |
| Tool versions for the packages | The lockfile (TypeScript, `@types/node`); `lints`, `test` and the `setup-dart` commit looked up at build time and pinned exactly; Dart `3.13` in CI |

### Key invariants

- The contract is the only input. The same contract gives the same bytes.
- A management operation never reaches a published package, and a server operation never reaches a client folder.
- Generated code holds no transport logic: one `request` per method, nothing about headers, hosts or credentials.
- The generator never guesses. A construct it does not know stops the run and writes nothing.
- An owned folder holds only generated files, and every generated file is in an owned folder.
- The seam changes only through an amendment to this spec, because three cores and every template depend on it.
- The tool reads no server code and no server code reads the tool.

### Security model

- The tool runs on a contributor's machine and in CI. It reads three committed files and writes inside five known folders under the root. It opens no socket, reads no secret and no environment variable.
- The surface wall (AC-4) is the security property of this feature: an app developer's bundle must not hold admin or server key methods. It is enforced in the model builder and proven by a test over the written files.
- `secret_response` travels to the transport on every call, so a core can keep secrets out of logs and caches. Generated Dart models have no `toString`, so printing a model shows no secret.
- Contract text ends up in comments and string literals only, always escaped for the language, so no summary or code can change generated code.
- A file without the generated header in an owned folder is never deleted, so a wrong `--root` cannot wipe hand written work.
- New dependencies: `Scriban` (tool only) and `lints` and `test` (Dart, dev only). All pinned.
- No compliance scope applies.

### Configuration required

None. No setting, no environment variable, no credential.

### Observability

One line per file written, unchanged or removed, and the lines of *The command*. Nothing else.

### Critical test scenarios

- Happy path: generating from the repo contract twice gives the same bytes and `--check` then exits `0`; every one of the 38 real operations is accepted by the reader, verifies **AC-1**, **AC-2**, **AC-3**, **AC-14**
- Drift: changing one summary in a copy of the contract makes `--check` exit `1` and name the file and line; an added file in an owned folder is reported and removed, verifies **AC-3**, **AC-16**
- A hand written file in an owned folder stops the run and is still there afterwards, verifies **AC-16**
- Surface wall: no management ID, path or management only type under the published packages; no server only one in a client folder, verifies **AC-4**
- Naming: casing, the walker name, a collision after casing, a reserved method name and a reserved type name each give the named error, verifies **AC-5**
- Each refused construct, each hint disagreement and an unknown error code stop the run with its pointer and write nothing, verifies **AC-14**
- A catalog with a duplicate event type, a duplicate error code or `version: 2` stops the run; no target holds an event type, verifies **AC-15**
- The fixture output matches the committed fixture folders and compiles in all three packages, verifies **AC-22**, **AC-17**
- Fake transport, TypeScript: the `ApiCall` of a list, a create, a nested path, a header parameter and an anonymous call; the options types refuse a missing `project` at compile time (a type test); the walker; the dry run view, verifies **AC-6**, **AC-8**, **AC-9**, **AC-13**, **AC-18**
- Fake transport, Dart: named parameters, `null` left out, a clear flag sends `null`, a value with its clear flag throws `ArgumentError`, `fromJson` ignores an extra field, an unknown enum value reads as `unknown` and cannot be sent, verifies **AC-7**, **AC-10**, **AC-11**, **AC-18**
- Types: every row of *Type rules* in both languages on the fixture, verifies **AC-10**
- Errors and docs: each target's code file holds exactly its declared codes plus the platform codes, also a target with no declared codes; a method comment holds the role, the secret warning and the codes; `*/` is escaped and a multi line description keeps its lines, verifies **AC-12**
- Server override: the server class's `dryRun` answers the server dry run type and `dart analyze --fatal-infos` stays clean, verifies **AC-9**, **AC-17**
- Console: the projects page lists, walks and creates through `management.project` and every existing Playwright and axe test passes untouched; the image builds, verifies **AC-19**
- Tooling: Prettier and `dart format` skip generated folders and check hand written ones; `.gitattributes` makes the owned folders LF; the reference rule fails when the tool references a server project, verifies **AC-20**, **AC-21**
- Docs: the README, `contract/README.md` and `CONTRIBUTING.md` name the command, verifies **AC-23**

### Handed to later specs

| Feature | What it takes over, and what this spec already fixed for it |
|---|---|
| 21. TypeScript SDK core | Implements `Transport` (credential, project, idempotency keys and retries, CSRF for a session, problem answers as the error class typed with `OrvanoErrorCode`, any `304` from its own cache). Builds the client the user sees from `createClientServices` and `createServerServices`, makes `orvano/server` throw in a browser, owns the package build and publishing fields, adds ESLint, moves every remaining console call to `@orvano/management` and deletes the hand written console types |
| 22. Dart SDK core | Implements `Transport`, builds the client from `ClientServices` and `ServerServices`, decides cancellation, value equality on models and the lowest Dart SDK. Done by [spec 0020](../0020-dart-sdk-core/index.md) |
| 36 and 67. CLI | A new target that writes the command tree |
| 39. MCP server | The `x-mcp` tag and a target for tool definitions (done by spec 0035: the tag exists, and tool shapes come from `McpTools` in `Orvano.Wire`, so there is no generator target) |
| 52. Realtime in the SDKs, and webhooks | The event templates and the rule for which events an SDK may see. The reader and the event records exist |
| 69. C# SDK | A `dotnet-server` target on the same model |
| 37. Typed models | `orvano types` is its own generator in the CLI; nothing here |
| 40. Release pipeline | Publishing with provenance; removes `private` and `publish_to: none` |
| 90. Docs site complete | SDK reference pages |

## Build plan

Tracer Bullet: first one thin thread from the contract to a rendered console page with the drift check in CI, then each strand thickened.

1. The thread: the tool and test projects in `Orvano.slnx` with the reference rule; a reader for the constructs today's management operations use; the model builder; the root package renamed, the TypeScript seam and both TypeScript package skeletons in the workspace with the lockfile regenerated; the `ts-management` target with models and plain methods; `generate` and `generate --check` with the write and compare steps; the check step in the `.NET` job; the console transport, the `apiFetch` change and the projects page on `management.project.list` and `create`; the Dockerfile change, satisfies **AC-1**, **AC-3**, **AC-13**, **AC-19**, **AC-21**
2. The strict reader: every accepted and refused construct, the hint agreement checks, the fixed names, both catalogs with their checks, all problems collected in one run, satisfies **AC-14**, **AC-15**
3. Names and types: casing, renaming, collisions, reserved words, the full type table for TypeScript, open enums, the error code file and the doc comments, satisfies **AC-5**, **AC-10**, **AC-11**, **AC-12**
4. TypeScript complete: the parameters object and options types, the walker (and `useAllProjects` on it), the dry run view, the `ts-client` and `ts-server` targets with inheritance and the surface wall test, satisfies **AC-4**, **AC-6**, **AC-8**, **AC-9**
5. Dart: the seam and the package skeleton, both Dart targets, models with `fromJson` and `toJson`, named parameters with clear flags, enums with `unknown`, the walker and the dry run view, satisfies **AC-7** and the Dart half of **AC-4**, **AC-8**, **AC-9**, **AC-10**, **AC-11**, **AC-12**
6. Ownership and the fixture: owned folders with removal and the header guard, determinism, the fixture contract, `--fixture`, its committed output and the package tests on fake transports, satisfies **AC-2**, **AC-16**, **AC-18**, **AC-22**
7. CI and formatting: the `dart` job, the web job changes, `.prettierignore`, `.gitattributes`, the staged file rule and the root scripts, satisfies **AC-17**, **AC-20**
8. Docs and close: the tool README, `contract/README.md`, `CONTRIBUTING.md`, and the amendments to the design spec, spec 0001, spec 0007 and the scope notes of features 21 and 22, satisfies **AC-23**

## Consequences

**Positive**:
- From now on a feature adds SDK methods by adding an endpoint and running two commands. Nothing is written twice.
- An app bundle cannot hold admin methods, by construction and by test.
- Features 21 and 22 start from a fixed, small interface and working generated code, and can change everything behind it freely.
- Any contributor with .NET can regenerate every language. The drift check needs no Node or Dart.
- The console gets typed calls from the contract, and the hand written types have an end date (feature 21).

**Negative / tradeoffs**:
- The templates own the layout, so generated code may differ slightly from what Prettier or `dart format` would write, and line breaking rules are fixed rather than width aware.
- The strict reader means a server feature that uses a new schema construct (a map, a union) must extend the generator in the same pull request.
- The real contract gives Dart only four methods today. Until features 18 to 20 add client operations, the fixture is what proves the Dart templates.
- TypeScript users read snake_case fields and string dates. That is the price of no runtime mapping.
- `clear<Field>` flags follow the contract's nullability, so a field the server marks nullable but refuses to clear still gets a flag (see Follow up).
- Inline enums get long names in Dart until the server names them.
- The seam is now a three way contract (templates, TypeScript core, Dart core). Changing it later costs an amendment and a regeneration of everything.
- The console is in a mixed state (one file on generated calls, the rest on `apiFetch`) until feature 21.
- CI gains a Dart toolchain and one more job.

**Neutral**:
- Two packages are named `orvano` (npm and pub). Neither is published before feature 40. The repo root package becomes `orvano-repo`.
- `@orvano/management` repeats the model types `orvano` also holds (such as `ApiKey`), so the two packages' types are separate even when the shapes match.
- `Page<T>` and the error class live in the hand written core, not in generated code.
- Server authors get three new habits: run `generate` after `contract export`, name schemas `<Thing>Body` and `<Thing>BodyPage`, and pick group and method names as they should read in an SDK.

## Follow-up

- [x] Feature 21 (`/architect typescript sdk core`): implement the seam and take over its row under *Handed to later specs* (spec 0019).
- [ ] Feature 22 (`/architect dart sdk core`): implement the seam and take over its row.
- [ ] Tighten `PATCH` request types in the server so only fields that can really be cleared are nullable (`UpdateProjectRequest.name` and its like), so Dart offers no `clearName`.
- [ ] Consider a contract lint that every enum is a named schema, so Dart enum names read well.
- [ ] `/sync`: record the regenerate command, the owned folders and the "generated code holds no transport logic" rule in `AGENTS.md`, and add `sdks/` and `tools/` context files.
