# 0007. Contract pipeline: three files generated from the code, served by the instance and checked on every test response

**Date**: 2026-11-29
**Status**: Accepted

> Amended 2026-12-01 by [spec 0008](../0008-event-pipeline/index.md): the event envelope gains `resource` (a string or null) and `actor` (`type`, and `id` as a prefixed `acc_`, `usr_`, `key_` or `agt_` ID, or null for `system`), so it is `EventEnvelope(Id, Type, Resource, OrganizationId, ProjectId, Actor, OccurredAt, Payload)`; `EventDefinition<T>` gains an optional `resource` noun, allowed only on a 3 part type; each `events.yaml` entry gains `resource`. The catalog `version` stays `1`.

> Amended 2026-12-01 by [spec 0010](../0010-instance-admin-console-sign-in/index.md): the OpenAPI document gains a `session` security scheme (an API key in the cookie `__Host-orvano_session`); every operation that needs a caller carries `security: [{"session": []}]` and anonymous ones `security: []`, and every unsafe operation that needs a caller takes the shared `Orvano-Csrf` header parameter. `x-orvano-sdk` is unchanged. The three contract endpoints are anonymous. `ContractCases` now run against a host on a real database, so a case can claim the instance first.

> Amended 2026-12-01 by [spec 0011](../0011-members-roles/index.md): every operation with `.RequiresRole()` carries `x-orvano-role` (`viewer`, `developer` or `admin`), the lowest role that may call it; `RoleCoverageTests` checks it against the endpoints. The shared header `Orvano-Invitation-Token` is a request header parameter of `invitation.preview`.

> Amended 2026-12-02 by [spec 0012](../0012-projects-platforms/index.md): every operation marked `.RequiresProject()` lists a required `Orvano-Project` header parameter (`#/components/parameters/Project`, a project ID pattern).

> Amended 2026-12-02 by [spec 0013](../0013-api-keys/index.md): the contract adds the `bearer` security scheme on every `client` and `server` operation that needs a caller (`session` stays on `management` ones, which alone carry the CSRF header), `x-orvano-scope` on each of them, the parameter `ProjectOptional` (an optional `Orvano-Project`) on `server` operations marked `.RequiresProject()`, the four key refusals on every operation that needs a caller, and the scope list as the enum of `scopes` in the key create request.

> Amended 2026-12-05 by [spec 0015](../0015-sdk-generator/index.md): the SDK generator adds no field to `x-orvano-sdk` and reads all three files. It owns the drift check as `generate --check`, which CI runs right after `contract export --check`.

> Amended 2026-12-05 by [spec 0016](../0016-sessions-tokens/index.md): the `bearer` scheme describes both server keys and end user access tokens (ES256 JWTs), and `x-orvano-sdk` sets `idempotency_key` to false on an operation marked `.IgnoresIdempotencyKey()`.

> Amended 2026-12-09 by [spec 0035](../0035-mcp-server-v0/index.md): `x-mcp` exists. An operation marked `.McpTool(name, title, description, destructive)` exports `x-mcp` `{ tool, title, description, read_only, destructive, idempotent }`, and `ContractLint` runs `McpTools.Lint` on the document. `/mcp` is not in the contract.

## Summary

This spec builds the pipeline that turns the server's own code into one machine readable contract: `contract/openapi.json` (every `/v1` endpoint), `contract/events.yaml` (every event) and `contract/errors.yaml` (every error code). One command in the `orvano` host writes the three files, CI fails when they are out of date, and a running instance serves the same data under `/v1/contract`. Every response in the integration tests is checked against the contract, so the files cannot quietly drift away from what the server really does. The SDKs, the CLI, the MCP tools and the docs are all generated from these files later, so this is the one place where "what the API is" gets written down.

## Requirements

**User stories**:
- As the author of the SDK generator (feature 17), I want one committed contract with stable operation IDs, surface tags and paging hints, so that I generate every SDK from files and never from guesses.
- As a coding agent talking to a self hosted instance, I want to fetch the contract from that instance, so that I work from the API it really has and not from newer docs.
- As a contributor adding an endpoint, I want a test to fail when my endpoint and the contract disagree, and a single command that fixes the files, so that I cannot ship a contract that lies.
- As a contributor adding an event or an error code, I want it to reach the catalog by registering it, so that there is no second list to keep in step.
- As a docs reader, I want the errors page to list every code the server can send, so that a `docs_url` never lands on nothing.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: The host command `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export` (the export command; `orvano` is the CLI's binary, not this one) writes `openapi.json`, `events.yaml` and `errors.yaml` into `./contract` (or the folder given with `--output`), prints one line per file (`wrote` or `unchanged`) and exits `0`. It needs no database, no setting and no network, and ignores the environment variables and settings files of the machine it runs on. Running it twice writes the same bytes. Each file is UTF-8 with no byte order mark, `LF` line ends and one final newline.
- **AC-2**: The export command with `--check` writes nothing. It exits `0` when all three files match the code. Otherwise it exits `1`, names each file that is missing or out of date with the first line that differs, and prints the command that fixes it. An unknown argument exits `2` with the usage line. An output folder that does not exist exits `2` with a line naming the folder, then the usage line.
- **AC-3**: `openapi.json` is an OpenAPI 3.1 document that holds every `/v1` endpoint of the host and nothing else: `/healthz`, `/readyz` and the console routes are absent. `info.title` is `Orvano API` and `info.version` is `v1`. Paths, component names and response keys are in a fixed order that does not depend on the order endpoints were mapped. `components.schemas` always holds `Problem`, `FieldError` and `DryRunResult`, also when no operation uses them.
- **AC-4**: Every operation has an `operationId` of the form `<group>.<method>` (both parts lowercase `snake_case`), unique in the document, a `summary` that is not empty, one tag equal to its group, and an `x-orvano-sdk` block with `group`, `method`, `surface` (`client`, `server` or `management`), `pagination` (`cursor` or `none`), `idempotency_key`, `dry_run` and `secret_response`.
- **AC-5**: Every operation lists the codes it declared with `WithErrors` in `x-orvano-errors`, sorted. For each status those codes use, the operation has a response with `application/problem+json` and the `Problem` schema. Every operation also has a `default` response with the same schema, which stands for the platform codes.
- **AC-6**: Every response in the document declares `Orvano-Request-Id` as required and `RateLimit-Limit`, `RateLimit-Remaining` and `RateLimit-Reset` as optional (spec 0006 lets `Api:RateLimits:Enabled=false` remove them). A `201` also declares `Location` as required. Every `POST`, `PATCH` and `DELETE` operation takes the optional request headers `Idempotency-Key` and `Orvano-Dry-Run`. Every paged operation takes the query parameters `limit` (1 to 200, default 50) and `cursor`.
- **AC-7**: Schemas match the wire rules of spec 0006. Field names are `snake_case`. An ID is a string with the pattern of its own prefix. A timestamp is a string with format `date-time`. An enum lists its lowercase `snake_case` names. A field that may be `null` says so in its type. An `Optional<T>` field has the schema of `T` and is not required. `Page<T>` is the schema `<T>Page` with `data` and `next_cursor`. A request body type refuses unknown fields (`additionalProperties: false`). In a response type every field is required, except one the server leaves out when it is `null`.
- **AC-8**: The convention test and the export both fail, naming the endpoint and the rule, for a `/v1` endpoint that has no operation ID, an operation ID that breaks the grammar or repeats, no summary, no described `2xx` response, a request or response body that is not a named type, a `PageRequest` parameter without a `Page<T>` response (or the other way round), or that is hidden from the contract. The export also fails for a `$ref` that points to no component. Two different types that would get the same schema name fail the export, naming both. A test proves each rule by mapping a bad endpoint on purpose, and building the document for such a host never throws: the bad endpoint is reported, not crashed on.
- **AC-9**: An event exists only as an `EventDefinition<T>` that a module registers with `AddEvents`. Startup stops when two definitions share a type, when a type breaks the grammar (2 or 3 lowercase `snake_case` parts joined by dots), or when a summary or description is empty. The outbox writer takes a definition, not a name, and refuses one that is not registered. Creating a project still writes one `project.created` event with the same payload as before.
- **AC-10**: `events.yaml` holds `version: 1`, the schema of the event envelope, and every registered event sorted by type, each with `type`, `summary`, `description`, `resource` (spec 0008) and the JSON Schema of its payload. Today it holds `project.created` with the payload fields `project_id`, `organization_id` and `name`.
- **AC-11**: `errors.yaml` holds `version: 1`, `type_base`, the schema of the problem shape, and every registered error sorted by code, each with `code`, `status`, `title`, `description`, `default_hint`, `docs_path` and `type`. `ErrorDefinition` requires a description, and startup stops when one is empty. Today the file holds the 22 platform codes and `console.not_built`.
- **AC-12**: A running instance answers `GET /v1/contract/openapi`, `GET /v1/contract/events` and `GET /v1/contract/errors` with `200` and `application/json`, with no sign in. The first body is byte for byte the committed `contract/openapi.json`. The other two hold the same data as the two YAML files. Each answer carries an `ETag` and `Cache-Control: no-cache`, and a request whose `If-None-Match` holds that tag answers `304` with no body, also when the tag comes back weak (`W/`) or with the encoding suffix Caddy adds to a compressed answer. The three endpoints are in the contract themselves, with the surface `client`.
- **AC-13**: Every `/v1` exchange an integration test makes through a client from `OrvanoAppFactory` is checked against the contract of that host, and a mismatch fails the test with the operation, the rule and the place in the body. The rules are listed under *The response check*. Each rule has a test that proves it fires.
- **AC-14**: A test reads the operation IDs from the committed `contract/openapi.json` and fails for an operation that has no contract case, and for a contract case whose operation is gone. Every case makes a real call that answers `2xx` and passes the response check.
- **AC-15**: An integration test fails when the files generated from the real host differ from the committed files, with the same message as `--check`. CI runs the export command with `--check` after the build and before the tests. A test runs the command as its own process with no database setting and gets exit `0`.
- **AC-16**: `deploy/smoke-test.sh` fetches `/v1/contract/openapi` through Caddy without compression, finds it equal byte for byte to `contract/openapi.json`, and gets `304` when it sends the `ETag` back. Fetched again with `Accept-Encoding: gzip`, the compressed answer's `ETag` sent back also gets `304`.
- **AC-17**: The code list on `/docs/api/errors/` is rendered from `contract/errors.yaml` at build time, and a docs test finds an element whose `id` equals each code in the file. The hand written list and the unit test `The_errors_docs_page_has_an_anchor_for_every_platform_code` are gone. A new page `/docs/api/contract/` explains the three files, the three endpoints and the hint block, with a compiled sample `fetch-contract.ts` shown through `<Sample>`. `contract/README.md` says how to regenerate.
- **AC-18**: `dotnet publish cli/Orvano.Cli -c Release -r <rid>` still succeeds with no trim or AOT warning, and the existing test suites still pass.

## Decision

**Chosen option**: Option 1: one contract builder inside the host, run by a host command, served by the instance and checked on every test response

One builder in `Orvano.Infrastructure` produces the three documents from the composed host. The host's `contract export` command writes them, three `/v1/contract` endpoints serve them, and the integration test client checks every response against them.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Where this spec and the `dotnet-webapi` skill differ, this spec wins: the document is not served by `MapOpenApi`, errors stay on `ProblemWriter`, and summaries come from `WithSummary`, not XML comments.

Your answers, fixed as requirements:

- **First contract**: the shared parts plus whatever real endpoints exist. The harder cases (bodies, pages, patches, dry runs) are proven on the test probes.
- **Generator**: a command in the `orvano` host, with `--check`.
- **Runtime**: the instance serves its contract, public, under `/v1`.
- **Runtime paths**: three JSON endpoints, `/v1/contract/openapi`, `/v1/contract/events` and `/v1/contract/errors`.
- **Contract tests**: every test response is checked against the contract.
- **Strictness**: a field the contract does not name fails, and so does an error code the endpoint did not declare.
- **Validator**: JsonSchema.Net, in test projects only.
- **Events format**: Orvano's own small YAML, with JSON Schema payloads.
- **Event registry**: modules register definitions, and the outbox writer takes a definition.
- **Hints**: operation IDs and the `x-orvano-sdk` block now. `x-mcp` waits for the MCP feature (now added by spec 0035).
- **Errors page**: the list is generated from `errors.yaml`, and `ErrorDefinition` gains a description.
- **Breaking change check**: not yet. It arrives with the v1.0 freeze.
- **References**: none.

Calls made while writing, each with its runner up:

- **`info.version` is the constant `v1`.** Runner up: the product version, which the release pipeline sets from the git tag at build time, so every release build would disagree with the committed file.
- **Summaries come from `WithSummary` and `WithDescription`.** Runner up: XML comments, which do not exist on lambdas and do not flow reliably from module projects into the project that builds the document. XML comments stay for code readers (the AGENTS rule). The contract text is written for callers and agents. So the XML comment source generator that ships with `Microsoft.AspNetCore.OpenApi` is turned off in `Orvano.Infrastructure.csproj` (the project that calls `AddOpenApi`, where `GenerateDocumentationFile` is on), and a test proves a type with an XML summary gets no `description` from it.
- **The host command, not the CLI.** `orvano` is the CLI's binary name, so the export is always written as the full `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export` (`--no-launch-profile` keeps `launchSettings.json` from setting Development and URLs). Runner up: a CLI subcommand, which the CLI cannot do: it references only `Orvano.Wire`.
- **Operation IDs use the standard `WithName("projects.create")`.** Runner up: an Orvano `WithOperation(group, method)`, one more thing to learn for no gain.
- **Paths keep the `/v1` prefix**, and `servers` is `https://{instance}`. Runner up: a server URL ending in `/v1` with the prefix cut from every path, which needs a rewrite step and no longer matches the route patterns.
- **One canonical form.** Each document becomes a JSON tree, the ordering rules run on that tree, and one writer makes the bytes. Runner up: the framework's own order, which follows the order endpoints were mapped.
- **The YAML writer is a small emitter of our own** (block style, every string in double quotes). Runner up: YamlDotNet, whose quoting choices can change between versions and churn the committed files.
- **A dry run is described by a hint, a header parameter and the shared `DryRunResult` schema**, not as a second shape on each `200`. Runner up: `oneOf` on every mutating operation, which OpenAPI cannot tie to the request header anyway and which every generator would have to unpick.
- **Platform codes are covered by one `default` response.** Runner up: listing all 22 on every operation, pages of noise that say nothing about the endpoint.
- **A schema is named after its C# type, and a name clash is an error.** Runner up: names with the namespace in them, which leak the server's folder layout into every SDK.
- **Contract mode starts the host with a server that does nothing**, drops every hosted service that is not ASP.NET Core's own, and drops the startup validators. Runner up: placeholder settings and a normal start, which would try to reach a database.
- **The document is read through `IOpenApiDocumentProvider`** (the keyed service `v1`). Runner up: calling a mapped OpenAPI endpoint in process, an HTTP round trip for nothing.
- **Coverage is a table of contract cases driven by the committed document.** Runner up: counting calls across the whole test run, which depends on test order.
- **A request body is checked only when the answer is `2xx`.** Runner up: checking every request, which would fail every test that sends a bad body on purpose.
- **Caching is `ETag` with `Cache-Control: no-cache`.** Runner up: `max-age`, which would let a client keep an old contract after an upgrade. The tag is compared weakly, because Caddy's `encode` changes the tag of a compressed answer.
- **The catalogs' `problem` schema is copied from the built OpenAPI document** (`components.schemas.Problem`, with its references inlined), so the two can never disagree. Payload and envelope schemas use `JsonSchemaExporter` with the HTTP serializer options (`HttpJsonRules`), not `OrvanoJsonContext`'s options, which lack the nullable and required rules. Runner up: export `Problem` a second time, which gave a different schema.
- **Event types have 2 or 3 parts.** The design spec names `db.row.created`, which the two part guard of spec 0005 refuses. Runner up: keep two parts and rename the design spec's events.
- **The event envelope has `id`, `type`, `organization_id`, `project_id`, `occurred_at` and `payload`.** The actor is left out until feature 10 decides how an actor looks in a delivered event (spec 0008 added `resource` and `actor`). Runner up: no envelope at all, which leaves the SDK generator nothing to type an event with.
- **No security scheme is declared yet.** Features 12, 15 and 18 add theirs. Runner up: declare `bearer` now, a promise the server cannot keep.
- **The docs site reads `errors.yaml` as an Astro content collection** with the `yaml` package. Runner up: a script that writes MDX, a generated file to keep out of Git.
- **Probe endpoints are either contract grade or hidden.** Runner up: lint every probe, which would force names and types onto probes that exist to misbehave.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0005 | `IOutboxWriter.WriteAsync<T>(..., string type, ..., T payload, JsonTypeInfo<T> typeInfo, ...)` | Takes an `EventDefinition<T>` in place of `type` and `typeInfo` |
| Spec 0005 | Event and audit names are `<noun>.<verb>`, letters and `_` only | 2 or 3 parts, digits allowed after the first letter |
| Spec 0006 | `ErrorDefinition(Code, Status, Title, DefaultHint, DocsPath)` | `ErrorDefinition(Code, Status, Title, Description, DefaultHint, DocsPath)` |
| Spec 0006 | The errors page is hand written, with a unit test for its anchors | The list is generated from `errors.yaml`, with a docs test for its anchors |
| Spec 0006 | Endpoint conventions: surface, names, methods | Adds: operation ID, summary, named body types, no hidden endpoint |
| Spec 0006 | `ApiResults.Created<T>` and `ApiResults.NoContent()` return `IResult` | They return `Created<T>` and `NoContent`, so the `201`, `Location` and `204` reach the document |
| Design spec | The contract lives in the repo | A running instance also serves it under `/v1/contract` |
| Design spec | `x-orvano-sdk` holds method name, grouping, surface and pagination style | The exact fields are those under *The hint block* |
| `contract/README.md` | "What lands here" | How to regenerate, and that the files are never edited by hand |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `Directory.Packages.props` | Adds `Microsoft.AspNetCore.OpenApi` (the same 10.0 servicing version as `Microsoft.AspNetCore.Mvc.Testing`), and for tests `JsonSchema.Net` and `YamlDotNet` |
| `.gitattributes` | New: `contract/* text eol=lf` |
| `server/src/Orvano.Wire/Events/EventDefinition.cs`, `EventEnvelope.cs`, `ProjectCreated.cs` | The definition types, the envelope, `ProjectCreated.Definition` |
| `server/src/Orvano.Wire/Contract/ErrorCatalogDocument.cs`, `EventCatalogDocument.cs` | The shapes of the two catalogs |
| `server/src/Orvano.Wire/Errors/ErrorDefinition.cs`, `PlatformErrors.cs`, `OrvanoJsonContext.cs` | `Description`; a description for each platform code; the new types join the context |
| `server/src/Orvano.Infrastructure/Core/EventCatalog.cs`, `Writers.cs` | The catalog, `AddEvents`, the new writer signature, the widened name guard |
| `server/src/Orvano.Infrastructure/Api/Contract/` | `ContractDocument` (names), `AddOrvanoContract`, the three transformers, `WireSchemaRules`, `ContractBuilder`, `ContractLint`, `ContractFiles` (the JSON and YAML writers), `ContractCache`, `ContractEndpoints`, `ContractExporter` |
| `server/src/Orvano.Infrastructure/Api/Conventions/EndpointConventionChecker.cs`, `EndpointConventions.cs` | The new endpoint rules and the `allowHidden` switch; `ApiResults` returns typed results |
| `server/src/Orvano.Infrastructure/Orvano.Infrastructure.csproj` | The OpenAPI XML comment generator turned off |
| `server/src/Orvano.Infrastructure/Api/ApiServiceCollectionExtensions.cs`, `ApiApplicationBuilderExtensions.cs` | `AddOrvanoApi` calls `AddOrvanoContract`; `MapV1` maps the contract endpoints |
| `server/src/Orvano.Infrastructure/Api/Errors/ErrorCatalog.cs` | Refuses an empty description |
| `server/src/Orvano.Host/Contract/ContractCommand.cs`, `Program.cs` | Argument parsing and contract mode; `ConsoleFilesEndpoints.NotBuilt` gains a description |
| `server/src/Modules/Orvano.Modules.Projects/` | `AddEvents(ProjectCreated.Definition)`; the provisioner passes the definition |
| `server/tests/Orvano.IntegrationTests/Support/Contract/` | `ContractChecker`, `ContractCheckingHandler`, `ContractViolationException`, `ContractCases` |
| `server/tests/Orvano.IntegrationTests/Support/OrvanoAppFactory.cs`, `ProbeEndpoints.cs` | Clients pass through the handler; probes become contract grade or hidden; `AddEvents` for `probe.created` |
| `server/tests/Orvano.IntegrationTests/IdBindingTests.cs`, `ApiStartupTests.cs`, `TenancyTests.cs` | Their ad hoc `/v1` endpoints get `ExcludeFromDescription()` (except the deliberate bad hosts); `note.added` gets a definition |
| `server/tests/` | `ContractExportTests`, `ContractDocumentTests`, `ContractCheckerTests`, `ContractCaseTests`, `EventCatalogTests`; the anchor test leaves `ApiConventionTests` |
| `.github/workflows/ci.yml`, `deploy/smoke-test.sh` | The `--check` step; the contract fetch |
| `contract/openapi.json`, `events.yaml`, `errors.yaml`, `README.md` | The generated files; the rewritten README |
| `website/package.json`, `src/content.config.ts`, `src/components/ErrorList.astro` | The `yaml` package, the `errors` collection, the generated list |
| `website/src/content/docs/docs/api/errors.mdx`, `contract.mdx`, `samples/typescript/fetch-contract.ts`, `astro.config.mjs`, `tests/docs.spec.ts` | The page change, the new page and sample, the sidebar entry, the anchor test |

### Data model

No database table changes. The model of this feature is the shape of the three files.

**`contract/errors.yaml`** (and the JSON at `/v1/contract/errors`), from `ErrorCatalogDocument`:

| Field | Type | Notes |
|---|---|---|
| `version` | integer | `1`. Raised only when the shape of this file changes |
| `type_base` | string | `https://orvano.dev/errors/` |
| `problem` | JSON Schema | The schema of `Problem`, with `FieldError` inside it |
| `errors[]` | list | Sorted by `code`, ordinal |
| `errors[].code`, `status`, `title`, `description`, `default_hint` | string, integer, string, string, string | From the definition |
| `errors[].docs_path` | string | A path, never a full URL. The instance adds `Api:DocsBaseUrl` |
| `errors[].type` | string | `type_base` plus `code` |

**`contract/events.yaml`** (and the JSON at `/v1/contract/events`), from `EventCatalogDocument`:

| Field | Type | Notes |
|---|---|---|
| `version` | integer | `1` |
| `envelope` | JSON Schema | The schema of `EventEnvelope` |
| `events[]` | list | Sorted by `type`, ordinal |
| `events[].type`, `summary`, `description` | string | From the definition |
| `events[].resource` | string or null | The definition's resource noun, such as `table` (spec 0008) |
| `events[].payload` | JSON Schema | The schema of the payload type |

**New types in `Orvano.Wire`**:

- `EventDefinition` (abstract): `Type`, `Summary`, `Description`, `PayloadType` (a `Type`), `PayloadTypeInfo` (a `JsonTypeInfo`), and `static bool IsValidType(string?)` with the grammar `^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,2}$`.
- `EventDefinition<T>` (sealed): the constructor takes `type`, `summary`, `description` and a `JsonTypeInfo<T>`, and exposes it as `TypeInfo`. Spec 0008 adds an optional last parameter, `resource`: the noun a 3 part type is about, checked by `IsValidResourceNoun`.
- `ProjectCreated.Definition`: a static `EventDefinition<ProjectCreated>` built from `ProjectCreated.Type` and `OrvanoJsonContext.Default.ProjectCreated`. Summary: "A project was created". Description: "Sent once, when a new project and its database schema exist." The `Type` constant stays, because the audit entry uses it.
- `EventEnvelope(EventId Id, string Type, OrganizationId? OrganizationId, ProjectId? ProjectId, DateTimeOffset OccurredAt, JsonElement Payload)`. Nothing writes or reads it yet. It exists so the catalog can describe it. Spec 0008 makes it `EventEnvelope(EventId Id, string Type, string? Resource, OrganizationId? OrganizationId, ProjectId? ProjectId, EventActor Actor, DateTimeOffset OccurredAt, JsonElement Payload)`, the shape the pipeline delivers.
- `ErrorCatalogDocument(int Version, string TypeBase, JsonElement Problem, IReadOnlyList<ErrorCatalogEntry> Errors)` and `ErrorCatalogEntry(string Code, int Status, string Title, string Description, string DefaultHint, string DocsPath, string Type)`.
- `EventCatalogDocument(int Version, JsonElement Envelope, IReadOnlyList<EventCatalogEntry> Events)` and `EventCatalogEntry(string Type, string Summary, string Description, JsonElement Payload)`.

All of them join `OrvanoJsonContext`. None uses reflection, so `Orvano.Wire` stays AOT safe.

**`ErrorDefinition.Description`** is plain text of one to three sentences that says when the code is sent. A span between backticks is code. The texts for the 22 platform codes are the paragraphs now under each `<ErrorCode>` in `website/src/content/docs/docs/api/errors.mdx`, copied as they are. `console.not_built` gets: "The server has no built console files. Build the console, or use an image that includes it."

### The contract builder

`AddOrvanoContract()` (called by `AddOrvanoApi`) registers the OpenAPI services with `services.AddOpenApi(ContractDocument.Name, ...)`, where `ContractDocument.Name` is `"v1"`, plus `ContractBuilder`, `ContractCache` and `ContractExporter`.

- **What is included**: an endpoint whose route starts with `/v1/` or equals `/v1`. Set through `ShouldInclude`, which tests `ApiDescription.RelativePath` for `v1/` or `v1` (it has no leading slash). An endpoint with `ExcludeFromDescription()` is left out.
- **`ContractBuilder.BuildAsync(ct)`** returns `ContractDocuments(JsonNode OpenApi, EventCatalogDocument Events, ErrorCatalogDocument Errors)`:
  1. Resolves `IOpenApiDocumentProvider` as the keyed service `ContractDocument.Name`, gets the document, writes it as OpenAPI 3.1 JSON and parses that into a `JsonNode`.
  2. Runs the post pass (the `required` and `additionalProperties` rules under *Schemas*), drops every component that nothing references except `Problem`, `FieldError`, `DryRunResult` and what they reach (this also removes any `PageRequest` the framework left behind), then applies the ordering rules below.
  3. Builds the two catalogs from `ErrorCatalog.All` and `EventCatalog.All`. `problem` is `components.schemas.Problem` of step 2 with every `$ref` inlined. `payload` and `envelope` come from `JsonSchemaExporter.GetJsonSchemaAsNode` over the HTTP serializer options (`IOptions<JsonOptions>`, configured by `HttpJsonRules`), with `TreatNullObliviousAsNonNullable = true` and a `TransformSchemaNode` that applies `WireSchemaRules` (IDs, timestamps, required response fields).
- **Ordering rules** (on the JSON tree): `paths` keys sorted ordinal. Inside a path, methods in the order `get`, `post`, `patch`, `delete`. Every map under `components` sorted ordinal by key. `responses` keys sorted, with `default` last. `tags` sorted by name. `x-orvano-errors` sorted. Field order inside a schema is the C# declaration order.
- **`ContractFiles.Render(documents)`** returns the three files as bytes:
  - `openapi.json`: indented JSON, two spaces, `LF`, one final newline, written with `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` so quotes and angle brackets stay readable.
  - `events.yaml` and `errors.yaml`: the first line is `# Generated by "dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export". Do not edit.` Then the tree in block style, two spaces per level, maps in declaration order. A string is always in double quotes with JSON escaping. Numbers, `true`, `false` and `null` are bare. An empty list is `[]` and an empty map is `{}`. A key is bare when it matches `^[A-Za-z_][A-Za-z0-9_]*$`, else double quoted (`"$ref"`).
- **`ContractCache`** (singleton) builds the documents once, on first use, and keeps the JSON bytes of all three with their `ETag`. The runtime JSON of `openapi` is the same bytes as the file. The runtime JSON of the two catalogs is the catalog document written through `OrvanoJsonContext` with the same JSON writer settings.

### OpenAPI rules

**Document** (the document transformer):

- `info`: `title` `Orvano API`, `version` `v1`, `description` "The HTTP API of an Orvano instance. Generated from the server code."
- `servers`: one entry, `url` `https://{instance}`, with the variable `instance` (default `orvano.example.com`, description "The host name of your Orvano instance."). The transformer replaces the whole list (in Development the framework adds the server's own addresses), so it never holds the real host of the instance that serves it.
- `tags`: one per group in use, name only.
- `components.schemas` always gains `Problem`, `FieldError` and `DryRunResult` with what they refer to.
- `components.headers`: `Orvano-Request-Id` (string), `RateLimit-Limit`, `RateLimit-Remaining`, `RateLimit-Reset` (integers), `Location` (string), `Retry-After` (integer), `Idempotency-Replayed` (boolean). Only `Orvano-Request-Id` and, on a `201`, `Location` are `required: true`. The rate limit headers are optional because `Api:RateLimits:Enabled=false` removes them.
- `components.parameters`: `IdempotencyKey` (header `Idempotency-Key`, string, 1 to 255 characters, optional), `DryRun` (header `Orvano-Dry-Run`, boolean, optional), `Limit` (query `limit`, integer, minimum 1, maximum 200, default 50), `Cursor` (query `cursor`, string, optional).
- `components.responses.Problem`: "An error. The `code` says which one.", `application/problem+json` with the `Problem` schema, and the headers `Orvano-Request-Id`, the three rate limit headers and `Retry-After`.
- No `security` and no `securitySchemes` yet.

**Operation** (the operation transformer). Each value and where it comes from is in *Value sourcing*.

- `operationId`, `summary`, `description`, `tags`. When the endpoint has no name, or its name breaks the `<group>.<method>` grammar, the transformer leaves out `operationId`, `tags` and `x-orvano-sdk` and carries on; the convention check reports the endpoint. Building a document never throws for a badly declared endpoint.
- `x-orvano-sdk` (see *The hint block*) and `x-orvano-errors`.
- `POST`, `PATCH` and `DELETE` gain the parameters `IdempotencyKey` and `DryRun`, by reference.
- A handler with a `PageRequest` parameter gains `Limit` and `Cursor`, by reference. Any parameter the framework described for the `PageRequest` argument itself is removed.
- Every response gains the four standard headers. A `201` gains `Location`. Every `2xx` of a `POST`, `PATCH` or `DELETE` gains `Idempotency-Replayed`.
- For each distinct status among the declared errors: a response for that status with `application/problem+json`, the `Problem` schema, the standard headers, and as `description` the codes for that status joined with a comma and a space.
- `default`: a reference to `components.responses.Problem`.
- A `[Description]` attribute on a parameter, a type or a property becomes its `description`. The lint does not require one in this feature.

**Schemas** (the schema transformer and `WireSchemaRules`, which the catalogs share):

- An ID type (`IOrvanoId<T>`) is a named schema (`ProjectId`): `type: string` with `pattern` `^<prefix>_[0-9a-hjkmnp-tv-z]{26}$`. If the framework does not turn a non null reference ID into a component for a type with a custom converter, the post pass moves the schema into `components.schemas` and replaces each inline copy with a `$ref`.
- `DateTimeOffset` is `type: string`, `format: date-time`.
- `Optional<T>`: the converter factory gives such a property the free form schema, so the schema transformer, for a property whose type is `Optional<>`, replaces it with `context.GetOrCreateSchemaAsync(typeof(T))`. Nullability comes from the property's own annotation (`Optional<string?>` allows `null`, `Optional<string>` does not). The property leaves the parent's `required`.
- **Names** (`CreateSchemaReferenceId`): delegate to `OpenApiOptions.CreateDefaultSchemaReferenceId`, which returns null for primitives, strings and collections (they stay inline). Override only two cases: an ID type gets its C# name (the default gives null, because its converter makes it `JsonTypeInfoKind.None`), and `Page<T>` gets `<T>Page`. A clash map runs on the non null names only and throws "Two types are both named '<name>' (<full name A> and <full name B>). Rename one." when a second type asks for a taken name.
- `JsonElement` is the free form schema (`{}`).
- **Marking, in the schema transformer.** For each property, read `JsonPropertyInfo.AttributeProvider`. A property with `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]` gets a temporary extension `x-orvano-omit-null: true`.
- **The post pass, on the tree.** An object schema reachable from a request body that lists `properties` gets `additionalProperties: false`. An object schema reachable only from responses gets `required` set to all its properties minus the marked ones (this also undoes `RespectRequiredConstructorParameters` putting `Problem.errors` in `required`). An object schema reachable from both a request and a response stays closed and keeps the generator's `required`. Last, every `x-orvano-omit-null` extension is removed.

### The hint block

`x-orvano-sdk` on every operation:

| Field | Values | Meaning for a generator |
|---|---|---|
| `group` | `snake_case` | The service class the method belongs to |
| `method` | `snake_case` | The method name, to be cased per language |
| `surface` | `client`, `server`, `management` | Which SDKs carry it (spec 0006, *Endpoint conventions*) |
| `pagination` | `cursor`, `none` | `cursor`: the answer is `<T>Page`, walk it with `cursor` |
| `idempotency_key` | boolean | The call accepts `Idempotency-Key` |
| `dry_run` | boolean | With `Orvano-Dry-Run: true` the call answers `200` with `DryRunResult`, whose `result` is the normal success body |
| `secret_response` | boolean | The answer holds a secret shown once. Do not log or cache it |

Feature 17 adds no field and renames none ([spec 0015](../0015-sdk-generator/index.md)).

### Endpoint rules and the lint

An endpoint author writes, for every `/v1` endpoint: `.WithName("<group>.<method>")`, `.WithSummary("...")`, `.WithSurface(...)`, `.WithErrors(...)` for its own codes, and a typed result (`TypedResults`, `ApiResults` or `.Produces<T>()`) so the success body has a schema. A handler declared as returning `IResult` describes nothing. `.WithDescription("...")` is optional.

`ApiResults.Created<T>(location, resource)` now returns `Created<T>` and `ApiResults.NoContent()` returns `NoContent`, so the response metadata flows into the document. An endpoint with more than one outcome declares them, such as `Results<Ok<Widget>, ProblemResult>`, and lists its error codes with `WithErrors`. A bare error result such as `NotFound` describes a status with no body, while the pipeline answers it with a problem, so the lint refuses it.

`EndpointConventionChecker.Check(sources, allowHidden)` gains these rules (endpoint metadata only):

| Rule | Violation text ends with |
|---|---|
| A `/v1` endpoint has a name | "needs an operation ID (WithName)." |
| The name matches `^[a-z][a-z0-9_]*\.[a-z][a-z0-9_]*$` | "the operation ID '<id>' is not <group>.<method> in snake_case." |
| No two endpoints share a name | "the operation ID '<id>' is used twice." |
| The summary is not empty | "needs a summary (WithSummary)." |
| A handler has a `PageRequest` parameter exactly when its success type is `Page<T>` | "takes PageRequest but does not answer Page<T>." or the reverse |
| Not hidden, unless `allowHidden` | "is hidden from the contract (ExcludeFromDescription)." |

A hidden endpoint skips the first five rules. `allowHidden` is `false` for the real host and `true` only for the test host.

`ContractLint.Check(JsonNode openApi)` (the finished document):

| Rule | Violation text ends with |
|---|---|
| Every operation has at least one `2xx` response | "describes no success response." |
| A request body schema and a `2xx` body schema is a `$ref`, an array of a `$ref`, or the free form schema | "has a body that is not a named type." |
| Every `4xx` and `5xx` response has an `application/problem+json` body (a declared error, not a bare `NotFound`) | "answers <status> without a problem body (return an ErrorDefinition's problem and declare it with WithErrors)." |
| Every `$ref` resolves under `#/components/` | "refers to '<ref>', which does not exist." |

`ContractExporter` runs both checks on the real host before it writes or compares. On a violation it prints every line to standard error, writes nothing and exits `1`. The running server does not run them: the tests and the export are the gates.

### The export command

`ContractCommand` (in `Orvano.Host`) reads the arguments before the host is built:

- `contract export [--check] [--output <dir>]`. Anything else after `contract` exits `2` and prints `Usage: Orvano.Host contract export [--check] [--output <dir>]`.
- `Program.cs`, in order: the health probe check; `ContractCommand.Parse(args)`; `WebApplication.CreateBuilder` (in contract mode with no arguments, `ContentRootPath = AppContext.BaseDirectory` and `EnvironmentName = "Production"`); the same registrations as today; `ContractCommand.Prepare(builder)` in contract mode; `Build`; the same mapping as today; then in contract mode `return await ContractCommand.RunAsync(app, options)`, else `app.RunAsync()`.
- **`Prepare`** (contract mode only), right after `CreateBuilder` and before any registration:
  - Clears `builder.Configuration.Sources` and adds one in memory source holding `ConnectionStrings:orvano` set to an unreachable placeholder (`Host=127.0.0.1;Port=1;Database=orvano;Username=orvano;Password=unused`, the same as `ApiTestHost.UnreachableDatabase`). This is needed: starting builds the middleware, `IdempotencyMiddleware` needs `IdempotencyStore`, that needs `NpgsqlDataSource`, and its factory reads `IOptions<OrvanoDatabaseOptions>.Value`, which validates. Nothing connects to it. Clearing the sources also stops a developer's `Api__*` or `Console__*` environment variables or settings files from changing the output or failing validation. Every placeholder is a named constant in `ContractCommand`.
  - After the registrations and before `Build`: replaces `IServer` with a server that does nothing; removes every `IHostedService` descriptor except `GenericWebHostService` (the web host's own service, which maps the endpoints). It skips keyed descriptors, and treats a factory or instance descriptor (null `ImplementationType`) as one to remove. This drops the database startup, the sweep and telemetry. It removes every `IStartupValidator` and clears the logging providers.
- **`RunAsync`**: starts the app, calls `ContractExporter.RunAsync(services, options, stdout, stderr, ct)`, stops the app, returns the exit code.
- Mapping code must not read a setting that has no default. If one ever does, `Prepare` adds a placeholder for it to the in memory source.
- The set of `/v1` endpoints never depends on the environment or on a setting.

`ContractExporter`:

| Case | Standard output or error | Exit |
|---|---|---|
| Export, file differs or is missing | `wrote <dir>/<file>` | `0` |
| Export, file is the same | `unchanged <dir>/<file>` | `0` |
| Check, all the same | `The contract is current.` | `0` |
| Check, a file differs | `<dir>/<file> is out of date (first difference at line <n>).` | `1` |
| Check, a file is missing | `<dir>/<file> is missing.` | `1` |
| Check failed, last line | `Run: dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export` | `1` |
| A convention or lint violation | One line per violation | `1` |
| The output folder does not exist | `No folder at <path>. Run from the repo root or pass --output.` then the usage line | `2` |

Other files in the folder (`README.md`) are left alone. The compare is on bytes; the line number comes from comparing the two texts line by line.

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/contract/openapi` | `GET` | `If-None-Match` (opt) | `200` the OpenAPI document as JSON, `ETag`, `Cache-Control: no-cache`; `304` | none (surface `client`) | `rate_limit.exceeded` |
| `/v1/contract/events` | `GET` | `If-None-Match` (opt) | `200` `EventCatalogDocument`, `ETag`; `304` | none (surface `client`) | `rate_limit.exceeded` |
| `/v1/contract/errors` | `GET` | `If-None-Match` (opt) | `200` `ErrorCatalogDocument`, `ETag`; `304` | none (surface `client`) | `rate_limit.exceeded` |

- Operation IDs: `contract.get_openapi`, `contract.get_events`, `contract.get_errors`. Summaries: "Get the OpenAPI document of this instance.", "Get the catalog of events this instance can send.", "Get the catalog of error codes this instance can answer with."
- Declared responses: `200` (the first with the free form schema, the other two with their document type) and `304`. No declared errors.
- `ETag` is a strong tag: the first 32 hex characters of the SHA-256 of the body, in double quotes. `If-None-Match` is a comma separated list, compared weakly: each entry matches after dropping a `W/` prefix and a `-gzip`, `-zstd` or `-br` suffix just before the closing quote (Caddy's `encode` in `deploy/Caddyfile` changes the tag of a compressed answer). `*` also matches. A `304` carries `ETag` and `Cache-Control` and no body.
- They are mapped by `MapV1`, so they pass the whole pipeline of spec 0006 and count against the anonymous rate limit.

Internal entry points:

| Surface | Where | Key inputs | Key outputs | Fails with |
|---|---|---|---|---|
| `AddEvents(params EventDefinition[])` | Infrastructure | definitions | they join `EventCatalog` | startup failure on a bad or repeated type |
| `EventCatalog.All`, `IsRegistered(definition)` | Infrastructure | none; a definition | the sorted list; a boolean | none |
| `IOutboxWriter.WriteAsync<T>(connection, transaction, EventDefinition<T> definition, organizationId, projectId, payload, occurredAt, ct)` | Infrastructure | as listed | one outbox row | `InvalidOperationException` "The event '<type>' is not registered. Add it with AddEvents." |
| `WithName`, `WithSummary`, `WithDescription` | ASP.NET Core | text | operation metadata | the convention test |
| `services.Configure<OpenApiOptions>(ContractDocument.Name, ...)` | any module | a transformer | a later feature adds to the document | none |

`EventCatalog` checks the grammar, no repeated type, and a summary and a description that are not empty when it is built. It is registered with `TryAddSingleton` by both `AddOrvanoDatabase` and `AddOrvanoContract`, and `UseOrvanoApi` resolves it next to `ErrorCatalog`, so a bad definition stops startup. `IsRegistered(definition)` is true only for the exact registered instance (reference equality). `WriterGuard.RequireName` now uses `EventDefinition.IsValidType`, so audit action names follow the same grammar. The test events `probe.created` (`ProbeEndpoints`) and `note.added` (`TenancyTests`) get definitions registered with `AddEvents`.

### Value sourcing

| Action | Value produced | Source |
|---|---|---|
| Build the document | `info.title`, `info.version`, `info.description`, `servers` | Constants in `ContractDocument` (`v1` is `ApiPaths.V1` without the slash) |
| Build an operation | `operationId` | The endpoint name (`WithName`) |
| Build an operation | `summary`, `description` | `WithSummary`, `WithDescription` |
| Build an operation | `tags`, `group`, `method` | The operation ID, split at the dot |
| Build an operation | `surface` | `SurfaceMetadata` |
| Build an operation | `pagination` | `cursor` when the handler has a `PageRequest` parameter, else `none` |
| Build an operation | `idempotency_key`, `dry_run` | `true` when the method is `POST`, `PATCH` or `DELETE` |
| Build an operation | `secret_response` | `SecretResponseMetadata` is present |
| Build an operation | `x-orvano-errors`, the error statuses | Every `DeclaredErrorsMetadata` on the endpoint, merged; each definition's `Status` |
| Build a schema | The ID pattern | The type's static `Prefix`, plus the alphabet and suffix length of `OrvanoId` |
| Build a schema | The schema name | The C# type name; `<T>Page` for `Page<T>` |
| Build a schema | `required` in a response type | Every property, minus those with `JsonIgnore` when null |
| Build `errors.yaml` | `code`, `status`, `title`, `description`, `default_hint` | `ErrorCatalog.All` |
| Build `errors.yaml` | `docs_path` | `DocsPath`, or `/docs/api/errors/#<code>` when it is null |
| Build `errors.yaml` | `type`, `type_base` | `ErrorDefinition.Type`, `ErrorDefinition.TypeBase` |
| Build `errors.yaml` | `problem` | `components.schemas.Problem` of the built OpenAPI document, references inlined |
| Build `events.yaml` | `type`, `summary`, `description` | `EventCatalog.All` |
| Build `events.yaml` | `payload`, `envelope` | `JsonSchemaExporter` over the HTTP serializer options for the definition's `PayloadType` and for `EventEnvelope`, with `WireSchemaRules` |
| Serve a contract endpoint | `ETag` | SHA-256 of the response bytes, first 32 hex characters |
| Export | The output folder | `--output`, else `contract` under the current directory |
| Check | "first difference at line" | The generated text and the file text, compared line by line |
| The response check | The platform codes every operation may answer | `PlatformErrors.All` |
| The response check | The contract of the host under test | `ContractBuilder` from that factory's services |
| The contract cases | The list of operations | The committed `contract/openapi.json`, read from the repo root (the first parent folder of the test's base directory that holds `Orvano.slnx`) |
| The process test | The program to run | `server/src/Orvano.Host/bin/<Configuration>/net10.0/Orvano.Host.dll` under the repo root, run with `dotnet` and always with `--output` |
| The errors docs page | The code list | `contract/errors.yaml`, through the `errors` collection |

### The response check

`ContractChecker.Check(document, request, response)` is a pure function in the test support. `ContractCheckingHandler` calls it for every exchange and throws `ContractViolationException` on the first violation. The handler builds the host's document lazily, on the first `/v1` exchange, through `ContractBuilder` from the factory's services, and caches it per factory. Building it in `CreateClient` would change what `StartupValidationFailure()` and the bad host tests see. `OrvanoAppFactory` hides both `CreateClient` overloads with `new` so that every client keeps the redirect and cookie handlers it has today and gains the checking handler closest to the server. A test that needs a raw exchange calls `ContractCheck.Skip(request)`, with a comment that says why.

The handler validates against a strict copy of the document: every object schema that lists `properties` and does not set `additionalProperties` gets `additionalProperties: false`. The whole document is registered with the validator, so `#/components/schemas/...` references resolve.

Rules, for a request whose path starts with `/v1`:

| # | Rule | Applies when |
|---|---|---|
| 1 | A body with `application/problem+json` matches the strict `Problem` schema | Always |
| 2 | The problem's `code` is a platform code or in the operation's `x-orvano-errors` ("undeclared error code") | The request matches an operation |
| 3 | The status is one the operation declares (a `2xx`, `304` or an error status), or the body is a problem | The request matches an operation, and rule 8 does not apply |
| 4 | The `Content-Type` is the declared one and the body matches the strict schema for that status | A declared `2xx` with a JSON body (`application/json` or a `+json` type), and rule 8 does not apply |
| 5 | A `204` or `304` has no body | Always |
| 6 | Every header the response declares as required is present | The request matches an operation |
| 7 | The request body matches the request schema | The answer is `2xx` and the request content is `StringContent` or `ByteArrayContent` with a JSON type (other content is gone once sent, so it is skipped) |
| 8 | With `Orvano-Dry-Run: true` on both sides and status `200`: the body matches `DryRunResult`, `status` is a declared `2xx`, and `result` matches the strict schema of that status, or is `null` when it has none. It replaces rules 3 and 4, because a dry run of a `201` or `204` operation answers `200` | A dry run of a matched operation |

A request that matches no operation (an unknown path, a hidden probe) gets rules 1 and 5 only, and the handler reads the body only when the status or content type means one of them applies, so a held or streaming probe never blocks. Matching is by method and path template.

A violation message has: the method and path, the operation ID, the rule, the JSON pointer of the offending place, and "If the endpoint is right, run the export command (dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export). If the contract is right, fix the endpoint."

**Probes.** These become contract grade (a name, a summary, typed bodies, declared errors): the widget create, patch and delete (`test_widgets.create` with `.WithErrors(ProbeEndpoints.NameTaken)`, `test_widgets.update`, `test_widgets.delete`), the rows list (`test_rows.list`), the author and order creates (`test_authors.create`, `test_orders.create`), the JSON sample (`test_json.get`) and the secret (`test_secrets.create`, with `WithSecretResponse`). Each gets a typed result: `Created<Widget>` through `ApiResults.Created`, `Results<Ok<Widget>, ProblemResult>` for the update (with `.WithErrors(ProbeEndpoints.WidgetNotFound)`, a third registered test code, `404`), `NoContent` for the delete, `Task<Ok<Page<RowItem>>>` for the list, and named records in place of anonymous objects (`new { ok }`, `new { secret }`). Every other probe gets `ExcludeFromDescription()`. So do the ad hoc `/v1` endpoints in `IdBindingTests` (they answer plain text) and in `ApiStartupTests`, except the hosts that map a bad endpoint on purpose. Two new probes lie on purpose: `test_liars.extra_field` answers with a field its type does not have, and `test_liars.undeclared_code` answers with `probe.liar_code` (a second registered test code, `400`) that it did not declare.

**Contract cases.** `ContractCases` maps an operation ID to a function that takes a client and makes one happy path call. `ContractCaseTests` has one theory, fed with the operation IDs of the committed file. Today it has three cases, one per contract endpoint.

**If JsonSchema.Net cannot be used.** Read its license on nuget.org before adding it. Orvano is Apache 2.0, and the package is used in tests only. If its terms do not allow that, write a small checker in the test support for the keywords this generator emits, and nothing more: `type` (also as a list, including `"null"`), `const`, `properties`, `required`, `additionalProperties`, `items`, `enum`, `pattern`, `$ref`, `anyOf`, `oneOf`, `minLength`, `maxLength`, `minimum`, `maximum`, `minItems`, `maxItems`. `format` is not checked.

### Docs site

- `website/package.json` gains `yaml`. `src/content.config.ts` gains the collection `errors`: the `file()` loader on `../contract/errors.yaml`, with a `parser` that returns the `errors` list with `id` set to `code`, and a zod schema for the seven fields.
- `src/components/ErrorList.astro` reads the collection, sorts by code, and groups by the part before the dot. Per group: an `h3` with the area in code font. Per code: `<ErrorCode>` (as today, so the `id` is the code), the description as a paragraph with backtick spans turned into `<code>`, and a line "Default hint:" with `default_hint`.
- `errors.mdx` keeps everything above "The codes" and replaces the hand written list with `<ErrorList />`.
- `tests/docs.spec.ts` gains a test that reads `contract/errors.yaml` and expects an element with each code as its `id` on `/docs/api/errors/`.
- `contract.mdx` (sidebar "Contract", last in the API group): what the three files are and that they are generated; the three endpoints and the `ETag`; the hint block table; how a contributor regenerates. The sample `fetch-contract.ts` fetches `/v1/contract/openapi` and prints each operation ID with its surface.

### CI and smoke test

- `.github/workflows/ci.yml`, in the .NET job, between "Build" and "Test": a step "Check the contract is current" that runs `dotnet run --project server/src/Orvano.Host --no-build --no-launch-profile -c Release -- contract export --check`.
- `deploy/smoke-test.sh`: a step that fetches `/v1/contract/openapi` through Caddy with no `Accept-Encoding`, compares the body with `contract/openapi.json` using `cmp`, reads the `ETag`, sends it back in `If-None-Match` and expects `304`. Then it fetches again with `Accept-Encoding: gzip`, sends that answer's `ETag` back with the same header, and expects `304`.

### Key invariants

- The three files are only ever written by the export command.
- The real host hides no `/v1` endpoint. Every one is in the contract.
- What `GET /v1/contract/openapi` answers is byte for byte what the export writes from the same build.
- An event that is not in `EventCatalog` cannot be written to the outbox.
- An error code that is not in `ErrorCatalog` cannot be sent (spec 0006), so `errors.yaml` is complete by construction.
- The export gives the same bytes on every machine and every run.
- `Orvano.Wire` references no ASP.NET Core and uses no reflection.

### Security model

- The three endpoints are public on purpose. They hold nothing an attacker cannot read in the open source repo: no setting, no host name, no secret. Texts come only from code.
- The document lists `management` operations. That is accepted for the same reason.
- They sit behind the anonymous rate limit (120 a minute per address by default).
- When sign in arrives (features 12, 15 and 18), these three must stay callable with no credentials.
- No regulated data is involved. No audit entry is written, because nothing changes.

### Configuration required

None. The feature adds no setting and no environment variable, and `deploy/compose.yaml` does not change.

### Observability

No new meter, log line or trace. The three endpoints are counted by the `Orvano.Api` meter like any other `/v1` request.

### Critical test scenarios

- Export: in a temporary folder, `export` writes three files; a second run prints `unchanged` three times and leaves the bytes alone; each file ends with one newline and has no `CR`. Verifies **AC-1**.
- Check: with one file edited, `--check` exits `1` and names the file and the line; with one file deleted it says `missing`; `contract nonsense` and a missing folder exit `2`. Verifies **AC-2**.
- No database: the built `Orvano.Host.dll` runs `contract export --check` as a process with no connection string in its environment and exits `0`; run again with `Api__RateLimits__User=0` set (a value that fails validation), it still exits `0` with the same bytes. Verifies **AC-1**, **AC-15**.
- XML comments: a probe request type with an XML `<summary>` gets no `description` in the document. Verifies **AC-7**.
- Drift: the files built from the real host through `ContractBuilder` equal the committed ones. Verifies **AC-15**.
- Document: the real host's document has exactly the three contract paths, no `/healthz`, `info.version` `v1`, and the three shared schemas. Mapping the same endpoints in another order gives the same bytes. Verifies **AC-3**.
- Operations (test host): `test_widgets.create` has its tag, hint block (`surface`, `idempotency_key: true`, `dry_run: true`), the two header parameters, a `201` with `Location`, and `default`. `test_rows.list` has `pagination: cursor`, `limit`, `cursor` and a `...Page` schema. `test_secrets.create` has `secret_response: true`. An endpoint with declared errors has `x-orvano-errors` and one response per status. Verifies **AC-4**, **AC-5**, **AC-6**.
- Schemas (test host): an ID field has its pattern; the patch type has no required field and the schema of the inner type; the enum sample lists `dark_blue`; a nullable field allows `null`; a request type has `additionalProperties: false`; a response type requires every field; `Problem` does not require `errors`. Verifies **AC-7**.
- Lint: one bad endpoint per rule, each mapped in a throwaway host, gives exactly its violation. Two types with one name fail with both full names. The real host gives none. Verifies **AC-8**.
- Events: a repeated type, `Bad.Type`, a four part type and an empty summary each stop startup. Writing a definition that was never registered throws and writes no row. Creating a project writes `project.created` with `project_id`, `organization_id` and `name`. Verifies **AC-9**.
- Catalog files: `events.yaml` and `errors.yaml` parse with YamlDotNet, and the parsed data equals the JSON served at runtime. `errors.yaml` has 23 entries, sorted. An `ErrorDefinition` with an empty description stops startup. Verifies **AC-10**, **AC-11**.
- Runtime: each endpoint answers `200` JSON with `ETag` and `Cache-Control: no-cache`; the same `ETag` back gives `304` with no body, and so do `W/` plus the tag and the tag with `-gzip` before its closing quote; the `openapi` body equals the committed file; `POST` to one answers `405` with `Allow: GET`. Verifies **AC-12**.
- Response check: each rule fires on a made up exchange against a small fixed document (`ContractCheckerTests`); a dry run of `test_widgets.create` and of `test_widgets.delete` passes (rule 8 in place of 3 and 4); the two liar probes fail a live call with "undeclared error code" and with the extra field's pointer; `GET /v1/test/json` with `Api:RateLimits:Enabled=false` passes; the whole existing suite passes through the handler. Verifies **AC-13**.
- Cases: removing a case fails with "No contract case for 'contract.get_errors'"; a case for an unknown operation fails as stale. Verifies **AC-14**.
- Smoke and docs: the smoke test step; the docs anchor test; `pnpm --filter @orvano/website typecheck` compiles `fetch-contract.ts`; the CLI publish. Verifies **AC-16**, **AC-17**, **AC-18**.

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 10. Event pipeline | How the actor appears in a delivered event, added to `EventEnvelope`. May add fields to `EventDefinition`. Every event it adds goes through `AddEvents`. Settled by spec 0008: `actor` and `resource` in the envelope, a `resource` noun on the definition |
| 12, 15, 18. Sign in, keys, sessions | Add `securitySchemes` and per operation `security` with `Configure<OpenApiOptions>(ContractDocument.Name, ...)`, derived from the surface tag. Keep the three contract endpoints open to callers with no credentials. A code every endpoint can answer belongs in `PlatformErrors` |
| 14. Projects & platforms | The `Orvano-Project` header parameter on project scoped operations. The first product operations, each with a contract case |
| 17. SDK generator | Reads the three files (it needs a YAML reader). Adds no field to `x-orvano-sdk`. Owns the check that SDKs are regenerated when the contract changes, as `generate --check` ([spec 0015](../0015-sdk-generator/index.md)) |
| CLI and MCP features | The generated command tree; the `x-mcp` tag and its descriptions for models |
| 40. Release pipeline | Nothing to do: the contract does not hold the product version |
| 90. Docs site complete | The API reference generated from `openapi.json` |
| 101. v1.0 | A breaking change check on `contract/` in CI |

## Build plan

Ordered as a tracer bullet: tasks 1 to 5 run one thin thread from an endpoint in code to a committed file, a CI check, a served document and a checked test response. Tasks 6 to 12 thicken it one rule at a time.

1. Add `Microsoft.AspNetCore.OpenApi` with its XML comment generator turned off, `ContractDocument`, `AddOrvanoContract` (the `/v1` filter, the `info` block and the `servers` list), `ContractBuilder` for the OpenAPI document with the ordering rules, and the JSON writer in `ContractFiles`, satisfies **AC-3**
2. Add `ContractCache` and `GET /v1/contract/openapi` with its name, summary, surface, `ETag` and `304`, mapped by `MapV1`, satisfies **AC-12**
3. Add `ContractExporter` and `ContractCommand` with contract mode in `Program.cs` (the cleared configuration with its placeholder, the do nothing server, the hosted service and validator removal); add `.gitattributes`; commit the first `contract/openapi.json`, satisfies **AC-1**, **AC-2**
4. Add the CI step, the drift test and the process test with no database setting, satisfies **AC-15**
5. Add `JsonSchema.Net` (after the license check), `ContractChecker` with rules 1, 3, 4 and 5, `ContractCheckingHandler` in `OrvanoAppFactory` with the lazy document, `ContractCases` with the theory and the first case, `ExcludeFromDescription()` on the hidden probes and the ad hoc test endpoints, and the smoke test step, satisfies **AC-13**, **AC-14**, **AC-16**
6. Add the endpoint rules to `EndpointConventionChecker` with `allowHidden`, `ContractLint` (including unresolved references), the operation transformer for `operationId`, tags and `x-orvano-sdk` that skips a bad name; make `ApiResults` return typed results and the listed probes contract grade, satisfies **AC-4**, **AC-8**
7. Add the schema transformer and `WireSchemaRules`: IDs, `Optional<T>`, the reference ID rules with the clash map, the omit null marking, the post pass for closed request types and required response fields, the pruning of unused components, the three shared schemas, satisfies **AC-7**, **AC-3**
8. Add the declared errors, the `default` response, the shared headers and parameters to every operation; add checker rules 2, 6, 7 and 8, the two liar probes and `ContractCheckerTests`, satisfies **AC-5**, **AC-6**, **AC-13**
9. Add `Description` to `ErrorDefinition` with the 23 texts and the catalog check; add `ErrorCatalogDocument`, the YAML writer, `errors.yaml` and `GET /v1/contract/errors` with its case, satisfies **AC-11**, **AC-12**, **AC-14**
10. Add `EventDefinition`, `EventEnvelope`, `EventCatalog` (resolved in `UseOrvanoApi`), `AddEvents`, the new `IOutboxWriter` signature, the widened name guard, `ProjectCreated.Definition` and the two test event definitions; add `EventCatalogDocument`, `events.yaml` and `GET /v1/contract/events` with its case, satisfies **AC-9**, **AC-10**, **AC-12**, **AC-14**
11. Add the `errors` collection, `ErrorList.astro`, the changed errors page and its docs test; remove the unit anchor test; write `contract.mdx`, `fetch-contract.ts`, the sidebar entry and the new `contract/README.md`, satisfies **AC-17**
12. Publish the CLI as Native AOT and run every suite, satisfies **AC-18**

## Consequences

**Positive**:
- One source of truth. An endpoint, an event or an error code reaches the SDKs, the CLI, the MCP tools and the docs by existing in code and nowhere else.
- The contract cannot lie for long: a response that disagrees with it fails the test that made it.
- An instance carries its own contract, so an agent on an older server reads the right one.
- Every feature from 12 on gets its operation ID, hints and declared errors checked from its first endpoint, so feature 17 has nothing to go back over.
- "New endpoints have contract tests" becomes a failing test, not a rule to remember.

**Negative / tradeoffs**:
- Every change to an endpoint, an event or an error text now needs the export command before CI passes. That is friction on purpose.
- The strict check fails a test the moment a response gains a field, until the contract is regenerated.
- Contract mode leans on host details: it keeps only `GenericWebHostService`, removes startup validators and feeds a placeholder connection string because building the middleware validates database options. An ASP.NET Core upgrade can break it. The process test catches that.
- The schema mechanics (the reference ID override for ID types, the `Optional<T>` swap, the omit null marking) lean on `Microsoft.AspNetCore.OpenApi` 10 internals that are less settled than the rest of the framework.
- The YAML writer, the lint and the response checker are our code to maintain.
- JsonSchema.Net is a new test dependency whose license must be read first. The fallback is a checker of our own.
- Most rules are proven on probes, because the host has only three real endpoints. A rule may still fit a real endpoint badly when features 12 and 14 arrive.
- `Program.cs` gains a second way to run.
- The integration tests do a schema check per response, so they get a little slower.
- The event envelope is published before the event pipeline is designed. Feature 10 may add to it, and should not have to remove from it.

**Neutral**:
- `IOutboxWriter` and `ErrorDefinition` change shape. Every caller is in this repo and the compiler finds them all.
- The docs site gains its first content collection that reads a file outside `website/`.
- The first `openapi.json` is small: three paths and the shared parts.
- Caddy already compresses answers (`encode zstd gzip`), which is why the tag is compared weakly.

## Follow-up

- [x] Update `docs/design/spec.md`: the instance serves its contract under `/v1/contract`, and the fields of `x-orvano-sdk`.
- [x] Amend spec 0005 in place: the `IOutboxWriter` signature and the event name grammar. Amend spec 0006 in place: `ErrorDefinition.Description`, the generated errors page and the new endpoint rules.
- [x] For `/sync`: add to `server/AGENTS.md` what an endpoint author writes (`WithName`, `WithSummary`, `WithSurface`, `WithErrors`, a typed result, a contract case), that a handler returns a typed result, that events and errors are registered, and to run the export command before a commit that changes any of them. Add `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export` to the root `AGENTS.md` commands.
- [x] Feature 12: do not accept its spec without a test that the three contract endpoints answer with no credentials.
- [x] Feature 17: owns the CI check that SDKs are regenerated when `contract/` changes (design spec, API conventions).
- [x] Feature 101: add a breaking change check on `contract/` before the v1.0 freeze.

The last three are handed off: each is a **From spec 0007** line on its feature in `docs/scope/`, so its own spec picks it up.
