# 0015. SDK generator: rationale

The decision record for [spec 0015](index.md). `/develop` does not need this file.

## Context

Orvano promises one contract that drives every surface. Since feature 9 the contract exists as three committed files, and every endpoint since has carried its `x-orvano-sdk` hints. Nothing reads them yet. The console calls the API through a small hand written client with hand written types, and no SDK exists.

Milestone M2 builds sign in and the first SDKs. Every feature after that adds endpoints that must appear in TypeScript and Dart at once, and later in C#, the CLI and MCP. If the path from contract to SDK code is not fixed first, each of those features either writes methods by hand or waits.

The forces:

- **Agents copy what they see.** SDK code must read like code a person wrote in that language, or coding agents learn a foreign idiom from it.
- **The cores do not exist yet.** Sessions, retries and error handling are designed in features 21 and 22, after this one. Whatever is generated now must not assume how they work.
- **Every contributor regenerates.** From here on, any endpoint change means regenerating. The repo's rule so far is that a server contributor needs .NET and Docker only.
- **Three surfaces, one wall.** Operations are `client`, `server` or `management`. A Flutter or browser bundle must never hold the other two. Yet today 34 of 38 operations are `management`, and the console, which may use only the public API through the SDK, needs exactly those.
- **Self hosters upgrade the server first.** An SDK built against an older contract will meet a newer server, with new fields, enum values and error codes.
- **`PATCH` has merge rules** (spec 0006): a field left out stays, a field sent as `null` is cleared. Each language must be able to say both.
- **The contract is narrow on purpose.** The contract builder writes a small, regular subset of OpenAPI 3.1, and spec 0007 checks every endpoint against it.

Not deciding means the first SDK feature invents its own generator shape under time pressure, and the console keeps a second, hand kept copy of the API.

## Options considered

### Option 1: Own generator, strict reader, one neutral model, templates that own the layout, a one function seam

A .NET console app reads the three files with its own reader, which accepts exactly what the contract builder writes. It builds one language neutral model and renders Scriban templates per language. Generated methods only describe a call and pass it to a `Transport` interface that the hand written core implements. Output is final text; formatters do not touch it.

**Pros**:
- Full control over how code reads in each language.
- Needs only .NET to run, so the drift check sits beside the contract check.
- Generated code does not depend on any core design, so features 21 and 22 are free.
- An unknown construct fails loudly, never as subtly wrong code.

**Cons**:
- Orvano owns a generator: every new schema construct is work here.
- Layout is by fixed rules, not by the formatters, so it can differ slightly from formatted code.
- The seam is a contract of its own that later changes must respect.

### Option 2: A generic OpenAPI generator with custom templates

Use OpenAPI Generator, Kiota or a similar tool, and replace its templates.

**Pros**:
- The OpenAPI parsing and many edge cases are already solved.
- Known to many contributors.

**Cons**:
- The design spec rules it out for a reason that holds: these tools shape code around their own runtime and model, and templates only bend that so far. The result reads foreign.
- They know nothing of `x-orvano-sdk`, surfaces, dry run views or `events.yaml`; all of it would live in template logic.
- A JVM or another runtime in every contributor's tool chain, and their upgrades change output.

### Option 3: Own generator that emits complete clients, formatted by Prettier and `dart format`

As Option 1, but generated code includes the HTTP calls, headers and error mapping, and the generator pipes output through the language formatters.

**Pros**:
- Output is exactly formatter shaped.
- No seam to design; the SDK works as soon as it is generated.

**Cons**:
- Decides sessions, retries and errors inside templates, before the cores are designed, and repeats that logic in every generated file.
- Regenerating and the drift check need Node and Dart at pinned versions on every machine, for every server change.
- A transport fix means regenerating every method.

### Option 4: Generate types only, write services by hand

Generate model types from the schemas (as `openapi-typescript` does) and write every service method by hand on top.

**Pros**:
- The smallest generator.
- Hand written methods read exactly as wanted.

**Cons**:
- Every endpoint is written by hand in each language, which is the duplication the contract exists to remove.
- Method names, surfaces and paging can drift from the hints with nothing to catch it.
- The CLI tree and MCP tools could not come from the same tool later.

## Rationale

Option 1 is the only one that meets all the forces at once. The cores are not designed, so generated code must not hold transport logic: that rules out Option 3 and leads straight to a seam. One `request` function is the smallest seam that still lets a core do everything (credentials, project, idempotency keys, CSRF, errors), and it keeps header names and dry run handling out of hundreds of generated methods. Every contributor regenerates, so the tool must run on .NET alone: that rules out formatter driven output and outside generators, and it is why templates own the layout and generated folders are left out of formatter checks. The contract is narrow and Orvano controls both ends, so a strict own reader costs little and turns every surprise into a build error instead of wrong code.

The surface wall and the console's need pull against each other only if "SDK" means one package. A private `@orvano/management` package resolves it: the same templates, the same seam, never published. The console proof on one screen is the tracer bullet: it shows a C# endpoint reaching a rendered page through generated code before the rest is thickened.

The per language choices follow one rule: no runtime work that the language does not already do. TypeScript reads JSON as it is, so its types are the wire shape (names, ISO strings) and cost nothing at run time; a generic key mapper would also be unsafe for free form JSON such as table rows. Dart must decode JSON into classes anyway, so it gets camelCase, `DateTime` and named parameters, which is how Dart packages read. Because Dart named parameters cannot tell "left out" from `null`, clearing a field on `PATCH` gets an explicit flag, which keeps the common call short. Responses stay open to newer servers (ignored fields, `unknown` enum values, error codes as strings with known constants), because self hosters upgrade the server before the apps.

Things left for later on purpose: events are read but not emitted, since no SDK receives one before realtime; the C#, CLI and MCP outputs are new targets on the same model; and the model has no maps or unions until a feature needs them and can show the real shape.
