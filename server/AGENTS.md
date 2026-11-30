# Server

## Overview

The .NET side of Orvano: the `orvano` host (API, realtime, worker, scheduler, MCP, console files in one process), the `orvano-executor` for sandboxed code, the shared libraries, the contributor AppHost and the tests. Module projects appear under `src/Modules/` only when their first feature lands.

## Key files

| File | Owns |
|---|---|
| `src/Orvano.Host/Program.cs` | Wires every module into the one `orvano` process |
| `src/Orvano.Executor/Program.cs` | The executor process (sandbox arrives with feature 54) |
| `src/Orvano.Wire/` | IDs, error shape, event payloads, JSON context. MIT, AOT safe, shared with the CLI |
| `src/Orvano.Contracts/` | Interfaces and events modules use to talk to each other |
| `src/Orvano.Infrastructure/` | Shared building blocks: outbox writer, jobs, Data Protection keys |
| `src/Orvano.ServiceDefaults/Extensions.cs` | OpenTelemetry, JSON console logs outside Development, the health check service |
| `src/Orvano.ServiceDefaults/HealthEndpoints.cs`, `HealthProbe.cs` | `/healthz` mapping, the shared health response writer, the container `healthcheck` probe |
| `src/Orvano.Infrastructure/Database/` | `AddOrvanoDatabase` (the owner and app logins from `ConnectionStrings:orvano`), `AddOrvanoDbContext`, the readiness check behind `/readyz`, project schema and role names, the project wall |
| `src/Orvano.Infrastructure/Database/DatabaseBootstrapService.cs` | Startup under an advisory lock: ensure the app login, harden, migrate `core` then each module, grants, then each module's repair task (spec 0005) |
| `src/Orvano.Infrastructure/Database/TenantDatabase.cs` | `ITenantDatabase.BeginAsync`: a transaction under one project's role, with its project, claims, `search_path` and timeouts |
| `src/Orvano.Infrastructure/Core/` | The `core` schema: its DbContext and migrations, and the insert only outbox and audit writers |
| `src/Modules/Orvano.Modules.Projects/` | The `projects` schema and `ProjectProvisioner` (each project's schema, roles, outbox event and audit row in one transaction) |
| `tests/Orvano.ArchitectureTests/OwnerDataSourceAllowListTests.cs` | The short list of files allowed to use the owner login |
| `src/Orvano.AppHost/AppHost.cs` | Contributor orchestration: Postgres 17, `orvano`, `orvano-executor`, and the console dev server as the `console` resource |
| `src/Orvano.Host/ConsoleFiles/` | Serves the console export at `/console` (redirects, 404 page, 503 `console_not_built`, headers, caching); folder from `Console:RootPath` |
| `tests/Orvano.ArchitectureTests/ReferenceRules.cs` | The project reference rules from spec 0001, as code |
| `tests/Orvano.IntegrationTests/` | Starts `Orvano.Host` in memory (`WebApplicationFactory`) against Testcontainers Postgres |

## Commands

```bash
dotnet run --project server/src/Orvano.AppHost   # or: aspire start --apphost server/src/Orvano.AppHost/Orvano.AppHost.csproj
dotnet test --solution Orvano.slnx               # run from the repo root
dotnet tool restore                              # dotnet-ef, pinned in .config/dotnet-tools.json
dotnet ef migrations add <Name> --project server/src/Modules/Orvano.Modules.<Module> --output-dir Persistence/Migrations
```

## Conventions

- Reference rules (spec 0001) are enforced by `Orvano.ArchitectureTests`: Wire references no repo project and no ASP.NET Core, EF Core or Npgsql; Contracts only Wire; Infrastructure only Wire and Contracts; a module only Wire, Contracts and Infrastructure; the Executor only Wire and ServiceDefaults; only the Host wires modules. A new kind of project needs a spec row and a matching case in `ReferenceRules.cs`.
- A module is `src/Modules/Orvano.Modules.<Name>/` and exposes exactly two public entry points: one that registers services, one that maps endpoints. Everything else is `internal`.
- One schema, one `DbContext` and its own migrations per module. The Host migrates under a Postgres advisory lock: Infrastructure first, then modules in registration order, then hosted services start.
- One transaction never spans two modules. Cross module side effects travel as outbox events; the outbox writer takes the caller's open connection and transaction (EF Core or raw Npgsql alike).
- A module registers its context with `AddOrvanoDbContext<T>(schema, ...)`; `public` and `prj_*` schemas are refused. Migrations never name a role, so they survive a renamed login and a restore.
- `orvano` runs as a second login, `<owner>_app`, derived from the owner password. Only the files in `OwnerDataSourceAllowListTests` may use `OwnerDataSource`; everything else runs as the app login, which is what makes row level security a real wall.
- Tenant SQL goes through `ITenantDatabase.BeginAsync(project, access, claims)`: the project's `_api` role for rules access, its `_owner` role for bypass access, with timeouts from `Database:Tenant`. Never set the role or `orvano.project_id` by hand.
- A platform table with a `project_id` gets `migrationBuilder.EnableProjectWall(schema, table)` and an index on `project_id`; a catalog test in `ProjectWallTests` fails otherwise.
- The outbox and audit writers insert only, inside the caller's transaction, take the actor from `ITenantContext`, and take `occurredAt` from the caller: read the clock once per change and pass that time to every row.
- Background work (worker, scheduler, realtime) runs as `BackgroundService` classes in the Host.
- Package versions live only in the root `Directory.Packages.props`; a `.csproj` lists `PackageReference` without a version. Add every new project to `Orvano.slnx`.
- Tests use xUnit v3 and real Postgres through Testcontainers, never a fake database. Test projects reference library projects only, never an executable (one exception: `Orvano.IntegrationTests` may reference `Orvano.Host`, spec 0002).

## Gotchas

- `Orvano.AppHost.csproj` carries the Aspire version in its `Sdk` attribute; keep it equal to `AspireVersion` in `Directory.Packages.props`. Aspire stays on major 13 (17.0 exists; it makes the Aspire CLI mandatory).
- The AppHost has the Aspire CLI bundle on: `dotnet run` uses an `aspire` on PATH, or fetches the matching CLI through `dnx`.
- xunit.v3 4.x runs only on Microsoft.Testing.Platform (`global.json` sets the runner), so `dotnet test` needs `--solution`, not a positional `.slnx`.
- The architecture tests read each project's `obj/project.assets.json`; restore before running them on their own.
- MSBuild XML comments cannot contain `--`, so do not paste command flags into `.csproj` comments.
- Each `Program.cs` checks `HealthProbe.IsRequested(args)` before `WebApplication.CreateBuilder`: the chiseled images have no shell, so the container health check runs the binary with `healthcheck`.
- Health bodies carry `status` only. `/healthz` checks nothing; `/readyz` runs the checks tagged `ready`. Required settings are validated with `ValidateOnStart` and the error names the setting.
- `DatabaseLogins` turns Npgsql GSS encryption off for both logins unless the connection string sets it: the chiseled image has no Kerberos library, and the failed load prints a plain text line that breaks the all JSON logs rule. Build every connection string from `DatabaseLogins` so it keeps that setting.
- `**/Migrations/*.cs` is marked generated code in `.editorconfig`, so the style rules skip what `dotnet ef` writes; do not hand edit migrations to satisfy the analyzers.
- A host that fails options validation can be disposed before `WebApplicationFactory` reads it (an `ObjectDisposedException`). In tests, use `OrvanoAppFactory.StartupValidationFailure()`, which also searches the recorded logs.
- `dotnet run --project server/src/Orvano.Host` applies `Properties/launchSettings.json` (Development, its own port), which overrides `ASPNETCORE_URLS`; add `--no-launch-profile` when you set the address or environment yourself.
- To see a console build through the host, set `Console__RootPath` to `console/out` (an absolute path, or relative to `server/src/Orvano.Host`). The folder is the namespace `ConsoleFiles`, not `Console`, which would shadow `System.Console`.
- The integration tests need Docker running. The test platform has no TRX reporter here; use `dotnet test --solution Orvano.slnx --output Detailed` for per test results.

## Agent skills

- [aspire](../.claude/skills/aspire/): `microsoft/aspire-skills`, AppHost wiring and lifecycle (`aspire start`, `aspire describe`, `aspire wait`); this repo keeps `dotnet run` as the documented command
- [dotnet-webapi](../.claude/skills/dotnet-webapi/): `dotnet/skills`, minimal API endpoints, OpenAPI metadata, error handling
- [postgresql-best-practices](../.claude/skills/postgresql-best-practices/): `microsoft/postgres-skills`, schema, indexes, RLS, JSONB, pooling
- [testcontainers-dotnet](../.claude/skills/testcontainers-dotnet/): `testcontainers/claude-skills`, integration tests against a real Postgres container
- [dotnet-aot-compat](../.claude/skills/dotnet-aot-compat/): `dotnet/skills`, keep `Orvano.Wire` trim and AOT safe (the CLI compiles it)
- [optimizing-ef-core-queries](../.claude/skills/optimizing-ef-core-queries/): `dotnet/skills`, EF Core query performance and correctness (round trips, tracking, bulk writes, DbContext lifetime)

Declined: Npgsql skill (no credible one exists yet; `postgresql-best-practices` covers Postgres itself)

MCP servers: Aspire (recommended, `aspire agent init --mcp`)

## Related specs

- [0001 Stack and architecture](../docs/specs/0001-stack-architecture/index.md)
- [0002 Compose stack skeleton](../docs/specs/0002-compose-stack-skeleton/index.md)
- [0003 Console shell and design foundation](../docs/specs/0003-console-shell-design-foundation/index.md)
- [0005 Platform data model and tenancy](../docs/specs/0005-platform-data-model-tenancy/index.md)

_Drafted by /audit from the repo, worth a quick human pass. Edit freely: once a line stops matching this draft, later runs treat it as curated and will flag rather than overwrite it._
