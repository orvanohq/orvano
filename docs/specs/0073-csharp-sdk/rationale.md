# 0073. C# SDK: rationale

## Context

Feature 69 (`docs/scope/sdks.md`) asks for `Orvano.Sdk`, server side C# from the same generator and pattern as the TypeScript and Dart SDKs, done when it covers the server key surface for every v1 service, `orvano types --lang cs` writes typed models, and integration tests pass. The server, the CLI and the tools are already C#, so many Orvano users run .NET backends and expect a first party client.

Four things constrain it. The generator (spec 0015) reads only `contract/` and references no repo project, so the SDK's models must come from the contract. `Orvano.Wire` is shared with the MIT CLI but holds server internals (event payloads, sandbox policy, MCP types) that a public package should not carry. The package should work under Native AOT and trimming, which many .NET services use now, so JSON must not rely on reflection. And spec 0036 decided "no `--lang cs` in v1" only because no C# SDK existed; this feature is what it waited for.

The session ran autonomously (the user chose that for feature sessions on 2026-12-11): each design question below was answered with the recommendation, recorded here.

## Options considered

### Option 1: standalone package, generated from the contract, source generated JSON

A new `cs-server` SdkGen target writes records, enum structs, services and a `JsonSerializerContext` into `Orvano.Sdk/Generated/`, over a small hand written seam that mirrors the Dart core's transport rules.

**Pros**: one source of truth (the contract); AOT safe; idiomatic C#; the same seam pattern the other SDKs use, so a contract change regenerates three SDKs with no hand edits.
**Cons**: a third template set to keep in step; presence tracking needs a small custom serializer hook.

### Option 2: share `Orvano.Wire` and hand write the services

Reference Wire for IDs and errors, write services by hand.

**Pros**: no new generator target.
**Cons**: publishes server internals; breaks spec 0015's "generated from the contract" rule; falls behind the API the moment an endpoint lands.

### Option 3: generate with an off the shelf OpenAPI generator (NSwag, Kiota)

**Pros**: no template work.
**Cons**: does not know `x-orvano-sdk` (surfaces, dry runs, idempotency, project scope), brings runtime dependencies, and Kiota's and NSwag's AOT support is partial; the surface wall would need a second filter.

## Rationale

Option 1 is the only one that keeps the contract as the single source and the surface wall in one place (the model builder), while staying AOT safe with no dependency outside the shared framework. The seam copies the Dart transport's rules (retry only safe calls, the same passing failures and jitter, the same header ownership) so the three SDKs behave alike against one server, and the integration suite runs against the same test server the others use.

Each smaller call, with its runner up:

- **Server only**: the row says "server side C#". A user session client (refresh, storage of tokens) is a large hand written piece with no .NET app asking for it yet; `OrvanoServer` already exposes the `auth` client group for flows a backend runs for its users, as Dart's does.
- **`net10.0` only**: today is after .NET 8's and 9's end of support (November 2026), so multi targeting buys only unsupported runtimes and doubles the AOT and analyzer matrix.
- **Records plus `System.Text.Json` source generation**: the generator already knows every model, so it can list them in one context; that is AOT safe and keeps generated code close to the TypeScript size. Hand written readers per model (Dart's approach) are needed in Dart only because Dart has no source generated JSON in the core library.
- **Presence tracking for optional nullable fields**: `PATCH` bodies distinguish "leave alone" from "clear". In C#, an object initializer calls exactly the setters named, so a setter that records a bit gives that distinction with plain syntax. One `JsonTypeInfo` modifier in the seam (`ShouldSerialize`) honours it for every model; it is AOT safe because modifiers work on source generated metadata.
- **Body as one parameter**: C# cannot spread a record into named parameters, and flattening would lose presence; TypeScript passes the body object the same way.
- **Open enums**: a server may add a value in a minor release; a `readonly record struct` with a converter reads any string and still offers named values.
- **Typed rows by hand in the types file**: the types file lands in the user's project, which may not enable source generators the same way, and its writes need presence too; reading and writing `JsonObject` through `RowJson` helpers is plain code that is AOT safe anywhere.
- **Fixed `Orvano.Types` namespace**: a namespace parameter would change the contract for every language; a `using Orvano.Types;` line is cheap.
- **Two test projects**: the unit project compiles the fixture golden (tables `authors`, `posts` and so on) and the integration project compiles the test server's file (`notes`); both declare `Orvano.Types.Tables`, so they cannot share an assembly.
- **Trusted publishing**: the release already publishes npm and pub.dev with the job's OIDC token and no stored secret; nuget.org supports the same through `NuGet/login`, which keeps the "no long lived publish secret" property of spec 0029.
- **Deferred**: realtime (a protocol client is a feature of its own, spec 0048), tus uploads (the single request upload works up to the bucket limit) and a DI package (an `HttpClient` option already plugs into `IHttpClientFactory`).

## Cross check

The drafted spec was cross checked on another model before the build. Every finding was applied, as the project asks:

- **Its own language value**: `cs-server` gets `Language.CSharpSdk`; the CLI keeps `Language.CSharp`. A switch on the language can then never send the CLI's command map to the SDK target.
- **One merged model**: the C# package holds both groups, so its model emits what the client and the server reach, imports nothing, and builds the server services on the client ones (Dart instead imports client models from its client package).
- **Reserved BCL names**: the generated code names `Task`, `Uri`, `JsonNode` and others unqualified, so a schema with such a name would break it; the generator refuses it instead.
- **Presence and equality**: stated in AC-4, and `RespectNullableAnnotations` on, so a `null` in a non nullable property is a response error like a missing one.
- **Secret answers**: TypeScript retries a change that answers a secret shown once only after an answer proving it never ran; C# does the same.
- **Enum filters**: an enum struct is a valid filter value (`IOrvanoValue`), and only an empty `In` throws; the 100 value cap stays the server's (spec 0036).
- **File columns**: a row answer carries `{id, url, expires_at}` (spec 0051), so the row property is `OrvanoFileLink`, while writes and filters take the `fil_` ID.
- **Shadowing**: a table can be named like a BCL type (`systems` gives `Systems`, not `System`, but `format_exceptions` gives `FormatException`), so the types file writes every outside type `global::` qualified, and a test uses such names.
- **Test server convention**: the CLI suite's rule (skip without the default file, fail when `ORVANO_TEST_SERVER` names a missing one) replaces a new variable.
- **CI order**: the CLI integration step ends with `logout`, which revokes the `cli_token` the C# suite reads for `schema.types`, so the C# step runs first; the types compare covers only `notes`, which the test server creates.
- **Shard**: `ci-test-shards.py` fails a project in the `other` shard that reports no tests, and the integration project skips its server tests there, so it also holds checks of its committed types file that always run.
- **Docs plumbing**: the docs component, the Ai module's embedded docs, Prettier and `.dockerignore` all need the new sample folder.
- **NuGet**: `NuGet/login` pinned by SHA like every action, deterministic packs, and the policy's caveats in `RELEASING.md`.

Departures from Dart, kept on purpose: `MaxAttempts` is checked to 1 to 10 (Dart allows any positive), and an infinite `Timeout` is refused (an `HttpClient` default of 100 seconds would hide it otherwise). The `auth` user session operations stay on `OrvanoServer` for parity with Dart's; with a key they answer `401`, which the docs say.

## References

- Spec 0015 (SDK generator), 0019 and 0020 (TypeScript and Dart cores), 0029 (release pipeline), 0036 (typed models), 0048 (realtime SDKs), in this repo.
- .NET support policy (end of support dates for .NET 8 and 9), Microsoft.
- `System.Text.Json` contract customization and source generation, Microsoft docs.
- nuget.org trusted publishing (`NuGet/login`), NuGet docs.
