# 0007. Rationale: Contract pipeline

The build spec is [index.md](index.md). This file holds the reasoning. `/develop` does not need it.

## Context

Orvano's first design principle is "contract first": one OpenAPI document plus one event catalog is the source of truth, and the SDKs, the CLI, the MCP tools and the docs are generated from it. Until feature 9 that contract is an empty folder. Every feature after it adds endpoints, events and error codes, and every surface that people and agents touch is built from what the contract says. A contract that is wrong, or late, or that describes an API the server does not have, makes all of those surfaces wrong at once.

The design spec fixes the outline: OpenAPI 3.1 generated from the C# endpoints with `Microsoft.AspNetCore.OpenApi`, committed at `contract/openapi.json`, with `events.yaml` and `errors.yaml` beside it, a CI failure on drift, and contract tests that run from the OpenAPI document. It does not say how the files get made, what a contract test checks, what format the two catalogs have, or which hints an operation carries.

Forces that shape the answer:

- **The host has no product endpoint yet.** `MapProjectsEndpoints` maps nothing. The first real `/v1` endpoints arrive with features 12 and 14. The pipeline has to be proven without them and has to bind them from their first commit.
- **No event registry exists.** There is one payload record with a `Type` constant, and the outbox writer takes any name that fits a pattern. A catalog that "names every event" has nothing to read from.
- **`ErrorCatalog` exists and is complete by construction** (spec 0006): a code that is not registered cannot be sent. It lacks the one text the docs page has, when each code happens.
- **Self hosted, one process.** An instance can be older than the docs site. There is no hosted control plane to ask which API a server has.
- **Agents copy what they see.** The SDK generator (feature 17) is Orvano's own so that SDK code reads as hand written. It needs stable names and grouping from the contract, not from guesses after the fact.
- **The app starts by migrating a database.** The host's first hosted service connects to Postgres. A generator that needs a running database is a generator people skip.
- **Generated files in Git must be stable.** If the bytes depend on the machine, the order of registration or a library's taste in quoting, every pull request carries noise and the drift check cries wolf.
- **`/v1` path segments are `snake_case`** (spec 0006), which refuses a dot, so `/v1/openapi.json` is not a legal path here.

Not deciding means each of features 12 to 16 ships endpoints with no operation IDs and no checked schemas, feature 17 retrofits all of them, and the first SDK is generated from a document nobody has ever tested against the server.

## Options considered

### Option 1: One contract builder inside the host, run by a host command, served by the instance and checked on every test response

One builder in `Orvano.Infrastructure` makes all three documents from the composed host. The host's `contract export` command writes them (with `--check` for CI), three `/v1/contract` endpoints serve them, and the integration test client checks each response against them. Events and errors come from registries that the writers enforce.

**Pros**:
- One code path for the committed files, the served documents and the tests, so the three cannot disagree.
- Needs no database, so it runs anywhere the code builds.
- The check runs on tests that already exist. A new endpoint is covered by having any test at all, plus one contract case.
- An instance can describe itself.

**Cons**:
- Contract mode has to start the host in an unusual way, which leans on host internals.
- The host binary gains a command that only contributors use.
- The strict check adds friction to every response change.

### Option 2: Build time generation with MSBuild, catalogs written by hand

`Microsoft.Extensions.ApiDescription.Server` writes `openapi.json` on every build. `events.yaml` and `errors.yaml` are kept by hand, with a test that compares them to the code.

**Pros**:
- No command to remember: building is generating.
- The least code to write for the OpenAPI part.

**Cons**:
- It runs `Program.cs` behind a fake server on every build, so startup code needs guards, and every build pays for it.
- It covers one file of three. Two hand written catalogs is the "written twice" the design spec forbids.
- Orvano's ordering rules and lint would still need a second step after it.

### Option 3: A separate generator project, with fuzz tests against a running instance

`tools/Orvano.ContractGen` references the host and writes the files. Contract testing is a Schemathesis job that makes requests from the document against a running instance.

**Pros**:
- The host binary stays free of contributor commands.
- Fuzzing finds inputs no hand written test tries.

**Cons**:
- A second entry point that composes the host can drift from the real one, which is the exact failure this feature exists to stop.
- Schemathesis brings Python into CI and needs sign in, which does not exist until features 12 and 15.
- Fuzzing says nothing until there are real endpoints, so the pipeline would ship unproven.

### Option 4: A snapshot test only

An integration test boots the test host, generates the files and compares them with the committed ones. Setting an environment variable makes it rewrite them.

**Pros**:
- The smallest design: no command, no contract mode.
- It reuses the test host as it is.

**Cons**:
- Regenerating needs Docker and Postgres, for a task that touches neither.
- A test that rewrites files in the repo is a surprise, and it cannot run in the image or for a self hoster.
- It gives no served document and no check on responses.

## Rationale

Option 1 is chosen because the central risk here is disagreement: between the file and the server, between the file in Git and the document an instance serves, and between what a test asserts and what the contract promises. Only one builder, used by the command, the endpoints and the tests, removes all three at the source. Options 2 and 3 each add a second place where the host or a catalog is described, and Option 4 leaves the served document and the response check out.

The force "the app starts by migrating a database" decides the shape of the command. A start is needed, because ASP.NET Core only fills its endpoint list when the web host's own service runs. So contract mode starts the host with a server that does nothing, without Orvano's hosted services, and with a cleared configuration holding one placeholder connection string (building the middleware validates the database options, though nothing ever connects). That is the uncomfortable part of this design, and it is fenced in: one method does it, and a test runs the real command as a process with no database setting, so an upgrade that breaks it fails loudly.

The force "no product endpoint yet" is answered twice. The served contract gives the host three real endpoints, which makes the whole thread real from the first commit: a route in code, a committed path, a CI check, a document through Caddy and a checked response. The harder shapes (bodies, pages, patches, secrets, dry runs) are proven on the probes, the way feature 8 proved itself.

The force "agents copy what they see" is why operation IDs and the hint block land now and not with feature 17. Every endpoint from feature 12 on is born with a stable name. Summaries come from `WithSummary` because that text is written for callers, lives in endpoint metadata that a convention test can read, and does not depend on XML comments crossing project lines.

The force "generated files must be stable" explains three small calls that look fussy: one canonical JSON tree with fixed ordering, a YAML writer of our own that always quotes strings, and `info.version` as the constant `v1`. The release pipeline sets the product version from a git tag at build time, so a version inside the contract would make every release build disagree with the committed file.

The two registries follow from "complete by construction". `ErrorCatalog` already has that property. Events get it by making the outbox writer take a definition: an event that is not in the catalog cannot be written, so the catalog cannot miss one. The event grammar widens to three parts because the design spec's own examples (`db.row.created`) need it.

What the engineer chose against the grain of nothing: every pick in the interview matched the recommendation. One correction to something said during it: the validator option mentioned an AGPL project. Orvano is Apache 2.0. The instruction in the spec (read the license of JsonSchema.Net first, and fall back to a small checker of our own) stands either way.
