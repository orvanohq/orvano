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
| `src/Orvano.Infrastructure/` | Shared building blocks: outbox writer, jobs, secrets (no ASP.NET Core Data Protection in v1, spec 0010) |
| `src/Orvano.ServiceDefaults/Extensions.cs` | OpenTelemetry (every meter in `OrvanoMeters` is exported), JSON console logs outside Development, the health check service |
| `src/Orvano.ServiceDefaults/HealthEndpoints.cs`, `HealthProbe.cs` | `/healthz` mapping, the shared health response writer, the container `healthcheck` probe |
| `src/Orvano.Infrastructure/Database/` | `AddOrvanoDatabase` (the owner and app logins from `ConnectionStrings:orvano`), `AddOrvanoDbContext`, the readiness check behind `/readyz`, project schema and role names, the project wall |
| `src/Orvano.Infrastructure/Database/DatabaseBootstrapService.cs` | Startup under an advisory lock: ensure the app login, harden, migrate `core` then each module, grants, then each module's repair task (spec 0005) |
| `src/Orvano.Infrastructure/Database/TenantDatabase.cs` | `ITenantDatabase.BeginAsync`: a transaction under one project's role, with its project, claims, `search_path` and timeouts |
| `src/Orvano.Infrastructure/Core/` | The `core` schema: its DbContext and migrations, the insert only outbox and audit writers, and `idempotency_keys` (spec 0006) |
| `src/Orvano.Infrastructure/Api/` | The shared `/v1` pipeline (spec 0006): `AddOrvanoApi`, `UseOrvanoApi` (the stages in a fixed order, with stage 5a `ApiStage.Cors` between Routing and `Identify`, spec 0012), `MapV1`, `AddApiStage`, `AddErrors`, `AddV1Endpoints`; problems, JSON rules, validation, paging, rate limits, idempotency and dry runs |
| `src/Orvano.Wire/Errors/PlatformErrors.cs` | The platform error codes; a module declares its own `ErrorDefinition`s and registers them with `AddErrors` |
| `src/Orvano.Infrastructure/Api/Access/` | The access marks of spec 0011: `ApiRole`, `.RequiresRole()`, `.RequiresSession()`, `CallerRole` (set by `Identify`), `AccessErrors` (`auth.role_required`, `auth.csrf_failed`) and `AccessCoverage`, the exactly one mark check `RoleCoverageTests` runs; `ProjectMarks.cs` holds `.RequiresProject()` (spec 0012); spec 0013 adds `ScopeMarks.cs` (`.RequiresScope()`, `.RequiresNoScope()`, `CallerScopes`, `ScopeCoverage`), `RejectedCredential.cs` (the refusal an `Identify` stage leaves for `Authorize`, and `CredentialErrors`) and `RejectionLimiter.cs` (refused lookups per address, keyed singletons `"cookies"` and `"api_keys"`) |
| `src/Orvano.Contracts/IProjectDirectory.cs` | How other modules read projects (spec 0012): `FindAsync`, `ListAsync`, and `HoldAsync`, a shared lock on the project row in the caller's transaction so the project cannot be deleted under a job |
| `src/Orvano.Infrastructure/Api/Contract/` | The contract pipeline (spec 0007): `AddOrvanoContract`, the OpenAPI transformers and the post pass on the JSON tree, the event and error catalogs, `ContractLint`, the `/v1/contract` endpoints, the exporter |
| `src/Orvano.Host/Contract/ContractCommand.cs` | `contract export [--check] [--output <dir>]`: contract mode (cleared configuration, a placeholder database, no hosted services or startup validators) |
| `src/Orvano.Wire/Events/EventDefinition.cs`, `src/Orvano.Infrastructure/Core/EventCatalog.cs` | `EventDefinition<T>` and the registry a module adds its events to with `AddEvents` |
| `src/Orvano.Infrastructure/Events/`, `Jobs/`, `Scheduling/`, `Pipeline/` | The event pipeline (spec 0008): the outbox relay into the ordered log `core.events`, consumers with their own bookmarks, the leased job queue and runner, the Cronos scheduler and the two cleanup jobs. `AddOrvanoPipeline` registers it all and runs the loops in one hosted service, `PipelineHost`; settings under `Events:`, `Jobs:` and `Scheduler:` |
| `src/Orvano.Wire/Events/EventEnvelope.cs`, `EventActor.cs`, `EventTopic.cs` | The delivered event: `resource`, an `actor` of a type and a prefixed ID, and the topic rule |
| `tests/Orvano.IntegrationTests/Support/PipelineTestSupport.cs` | `PipelineTestHost` (a host with the pipeline on), the probe events, consumers and job kinds, the step accessors |
| `tests/Orvano.ArchitectureTests/PipelineTableAllowListTests.cs` | The folders allowed to name the pipeline tables |
| `src/Orvano.Infrastructure/Secrets/` | Envelope encryption (spec 0009): `ISecretProtector` (protect and unprotect a value), `ISecretKeys` (delete a project's key, key status), `SecretValue`, the `core.data_keys` store and leased cache, the `secrets.rewrap` rotation job, the startup key check; settings under `Secrets:` |
| `tests/Orvano.ArchitectureTests/WebOriginsAllowListTests.cs` | Only the Projects `Cors/` and `Persistence/` folders may name the web origins function, `list_web_origins()` |
| `tests/Orvano.ArchitectureTests/FindApiKeyAllowListTests.cs` | Only the Projects `ApiKeys/Identify/` and `Persistence/` folders may name the key lookup function, `find_api_key` (spec 0013) |
| `tests/Orvano.ArchitectureTests/MeterNameScanTests.cs`, `tests/Orvano.IntegrationTests/TelemetryMeterTests.cs` | Every meter is made with `meterFactory.Create(MeterName)`, and the `MeterName`s equal `OrvanoMeters` in `ServiceDefaults` |
| `tests/Orvano.ArchitectureTests/SecretsAllowListTests.cs` | Only `Secrets/`, the core migrations and `CoreDbContext.cs` may name `core.data_keys`; only `Secrets/` may use `AesGcm` |
| `tests/Orvano.IntegrationTests/Support/Contract/` | The response check every `OrvanoAppFactory` client runs against the contract, our own small JSON Schema validator, and `ContractCases` (one real call per operation) |
| `src/Modules/Orvano.Modules.Projects/` | The `projects` schema and `ProjectProvisioner` (each project's schema, roles, outbox event and audit row in one transaction; `DeleteAsync` drops it all in one owner transaction, spec 0012), `ProjectsOptions`, `ProjectsErrors`, `ProjectsMetrics` |
| `src/Modules/Orvano.Modules.Projects/Projects/`, `Platforms/`, `Resolution/`, `Cors/` | Spec 0012: the project endpoints and `ProjectDirectory` (behind `IProjectDirectory`); the `Platform` aggregate (`web`, `ios`, `android`), `PlatformIdentifier`, `WebOrigin` and the platform endpoints; the `Identify` and `Authorize` stages that resolve and refuse `Orvano-Project`; `WebOriginSnapshot` (the in memory copy of every web origin), `WebOriginRefreshService`, `PlatformCorsPolicyProvider` and the Cors stage |
| `src/Modules/Orvano.Modules.Projects/ApiKeys/` | Spec 0013: the `ApiKey` aggregate, `ApiKeySecret` (`ork_` and 48 Crockford base32 characters; only its SHA-256 and last four characters are stored), the six `/v1/api_keys` endpoints and `GET /v1/api_key`; `Identify/` holds `ApiKeyIdentifyStage` (order 150), `ApiKeyLookup` (the only caller of `projects.find_api_key`) and `ApiKeyTouch` (`last_used_at`) |
| `src/Modules/Orvano.Modules.Projects/Members/`, `Setup/` | `projects.members` and `MembershipDirectory` (behind `IMembershipDirectory`); the `instance.claimed` consumer and the `projects.setup_organization` job that make the one organization, the slug rule and the startup repair (spec 0010); the member endpoints (list, change role, remove under the organization row lock and the last admin rule), `OrganizationDirectory` (behind `IOrganizationDirectory`), the `projects_members` consumer, the `projects.add_member` job and the `account.deleted` backstop (spec 0011) |
| `src/Modules/Orvano.Modules.Auth/` | The `auth` schema (spec 0010), by feature folder: `Setup/` (status, claim, `SetupToken`, `SetupAnnouncer`, `IInstanceClaim`), `Sessions/` (sign in, read, sign out, sign out everywhere, `SessionTokens`, the `Identify` and `Authorize` stages in `AuthStages.cs`, the trim job), `Accounts/` (update, `AccountDirectory` behind `IAccountDirectory`, the `auth_members` consumer, the `auth.delete_account` job), `Invitations/` (create, list, read, revoke, preview, accept, `InvitationTokens`, `InvitationRevoker`; spec 0011), `Passwords/` (`PasswordHasher`, `PasswordRules`, `PasswordHashGate`), `SignIn/` (`SignInThrottle`), `SigningKeys/` (each project's ES256 key in `auth.signing_keys`, the `auth_projects` consumer and its jobs on `project.created` and `project.deleted`, the startup repair; spec 0012), `Commands/` (the host commands), `Persistence/`, `AuthOptions`, `AuthErrors`, `AuthMetrics` |
| `tests/Orvano.ArchitectureTests/OwnerDataSourceAllowListTests.cs` | The short list of files allowed to use the owner login |
| `src/Orvano.AppHost/AppHost.cs` | Contributor orchestration: Postgres 17, `orvano`, `orvano-executor`, and the console dev server as the `console` resource |
| `src/Orvano.Host/ConsoleFiles/` | Serves the console export at `/console` (redirects, 404 page, 503 `console.not_built`, headers, caching); folder from `Console:RootPath` |
| `tests/Orvano.ArchitectureTests/ReferenceRules.cs` | The project reference rules from spec 0001, as code |
| `tests/Orvano.IntegrationTests/` | Starts `Orvano.Host` in memory (`WebApplicationFactory`) against Testcontainers Postgres |
| `tests/Orvano.IntegrationTests/Support/ApiTestHost.cs`, `ProbeEndpoints.cs` | The host with test only endpoints under `/v1/test/`, a caller set from `X-Test-Actor` with the role in `X-Test-Role` (`viewer`, `developer`, `admin` by default, or `none` for no membership), a peer address from `X-Test-Peer`, and high rate limits by default |
| `tests/Orvano.IntegrationTests/Support/KeyTestSupport.cs` | `CreateKeyAsync`, `WithKey` (a request signed with a key only) and `StartWithProbesAsync`, with `KeyProbes` under `/v1/test/keys/` (`server` and `client` probes with and without a scope, and one with no surface tag) |

## Commands

```bash
dotnet run --project server/src/Orvano.AppHost   # or: aspire start --apphost server/src/Orvano.AppHost/Orvano.AppHost.csproj
dotnet test --solution Orvano.slnx               # run from the repo root
dotnet tool restore                              # dotnet-ef, pinned in .config/dotnet-tools.json
dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export   # from the repo root: regenerate contract/ (add --check to compare only)
# Until v1.0 a schema change regenerates that schema's one baseline: delete Initial<Schema> and its snapshot first
dotnet ef migrations add Initial<Module> --project server/src/Modules/Orvano.Modules.<Module> --output-dir Persistence/Migrations
dotnet ef migrations add InitialCore --project server/src/Orvano.Infrastructure --context CoreDbContext --output-dir Core/Migrations --namespace Orvano.Infrastructure.Core.Migrations   # core; then make the class internal like the others
dotnet run --project server/src/Orvano.Host --no-launch-profile -- account list   # or: account reset-password --email <email> [--password-stdin]
```

## Conventions

- Reference rules (spec 0001) are enforced by `Orvano.ArchitectureTests`: Wire references no repo project and no ASP.NET Core, EF Core or Npgsql; Contracts only Wire; Infrastructure only Wire and Contracts; a module only Wire, Contracts and Infrastructure; the Executor only Wire and ServiceDefaults; only the Host wires modules. A new kind of project needs a spec row and a matching case in `ReferenceRules.cs`.
- A module is `src/Modules/Orvano.Modules.<Name>/` and exposes exactly two public entry points: one that registers services, one that maps endpoints. Everything else is `internal`.
- One schema, one `DbContext` and its own migrations per module. The Host migrates under a Postgres advisory lock: Infrastructure first, then modules in registration order, then hosted services start.
- Until the first public release (v1.0, feature 101) each schema keeps exactly one baseline migration, `Initial<Schema>`. A schema change deletes the baseline and its snapshot and generates them again, carries the hand written SQL (RLS walls, expression indexes, functions, revokes) into the new file, and recreates dev and test databases instead of upgrading them. Never add a second migration to a schema before v1.0 (spec 0010).
- One transaction never spans two modules. Cross module side effects travel as outbox events; the outbox writer takes the caller's open connection and transaction (EF Core or raw Npgsql alike).
- A module registers its context with `AddOrvanoDbContext<T>(schema, ...)`; `public` and `prj_*` schemas are refused. Migrations never name a role, so they survive a renamed login and a restore.
- A table the app login may only read, and a `SECURITY DEFINER` function it may run, are passed to `AddOrvanoDbContext` (`readOnlyTables`, `functions`), which grants them at startup; the migration revokes each function from `PUBLIC`.
- `orvano` runs as a second login, `<owner>_app`, derived from the owner password. Only the files in `OwnerDataSourceAllowListTests` may use `OwnerDataSource`; everything else runs as the app login, which is what makes row level security a real wall.
- Tenant SQL goes through `ITenantDatabase.BeginAsync(project, access, claims)`: the project's `_api` role for rules access, its `_owner` role for bypass access, with timeouts from `Database:Tenant`. Never set the role or `orvano.project_id` by hand.
- A platform table with a `project_id` gets `migrationBuilder.EnableProjectWall(schema, table)` and an index on `project_id`; a catalog test in `ProjectWallTests` fails otherwise.
- The pipeline tables (`core.events`, `event_log_state`, `event_cursors`, `dead_events`, `jobs`, `schedules`) are exempt from the wall, because the worker reads every project. In return only the pipeline folders may name them (`PipelineTableAllowListTests`); a feature that shows their rows to a caller filters by project in its own code, adds its own test, and joins that list.
- The outbox and audit writers insert only, inside the caller's transaction, take the actor from `ITenantContext`, and take `occurredAt` from the caller: read the clock once per change and pass that time to every row.
- In a request the outbox writer also marks the request's `Idempotency-Key` committed in the same transaction, and in a dry run sets `orvano.dry_run` and records the event (spec 0006). A change with no outbox event calls `IdempotencyClaim.MarkCommittedAsync` itself.
- Endpoints map into the group from `app.MapV1()` with paths relative to `/v1`, `snake_case` names (`[FromRoute(Name = "project_id")]`), `GET`, `POST`, `PATCH` or `DELETE`, and exactly one `.WithSurface(ApiSurface.Client | Server | Management)`; `EndpointConventionChecker` fails anything else. Creates return `ApiResults.Created`, deletes `ApiResults.NoContent`, updates are `PATCH` with `Optional<T>` init properties (in `PATCH` request types only).
- Every `/v1` endpoint also needs `.WithName("<group>.<method>")` (lowercase `snake_case`, unique), `.WithSummary(...)`, a typed result (or `Produces`) that describes its success response, named request and response types, `.WithErrors(...)` for the module codes it can answer with (return errors as an `ErrorDefinition`'s problem, never a bare `TypedResults.NotFound()`), and `Page<T>` exactly when it takes `PageRequest`. Never `ExcludeFromDescription()` in the product. The convention test and the contract export both fail otherwise (spec 0007).
- An event is an `EventDefinition<T>` (type of 2 or 3 lowercase `snake_case` parts, such as `project.created`, plus a summary and a description) registered with `services.AddEvents(...)`; the outbox writer takes the definition and refuses one that is not registered. An `ErrorDefinition` needs a description too; startup stops without one.
- A 3 part event type that is about one thing names its noun (`resource: "table"` on the `EventDefinition`); the outbox writer then requires a `resource` matching `^[a-z0-9_-]{1,63}$`, and refuses one for a definition without a noun. Write each event after the change it describes, in the same transaction, so two changes to one record keep their order.
- A module reacts to events with an `IEventConsumer` (a stable `Name` matching `^[a-z][a-z0-9_]{0,62}$`, and `Types` or `null` for all) registered with `services.AddEventConsumer<T>()`. Events arrive in log order, at least once, so the handler must be safe to repeat. It uses only the `EventConsumerContext` connection and transaction with plain Npgsql (`UseProjectAsync` for walled tables), does database work only (usually `IJobQueue.EnqueueAsync`), and never calls outside the process; throwing rolls its work back and the same events come again.
- Slow or outside work is a job: a `JobDefinition<T>` (a kind with the event type grammar, its JSON type info, `JobOptions`) and an `IJobHandler<T>`, registered with `services.AddJob<T, THandler>(definition)` and enqueued with `IJobQueue.EnqueueAsync` inside the caller's open transaction. Jobs run at least once; throw `PermanentJobException` to stop retrying, or `JobRetryException` to set the next wait.
- A recurring job declared in code is `services.AddSchedule(name, cron, definition, payload, timeZone)`, synced into `core.schedules` at startup; cron lines parse with Cronos in IANA time zones. Schedules made at runtime go through `IScheduler`, which never changes a code schedule.
- After changing an endpoint, an event or an error code, run the export command and commit `contract/` with the change; CI and a drift test fail otherwise. A new operation also needs its case in `ContractCases`.
- Errors: return `definition.Problem(detail, hint)`, or throw `ApiException` where you cannot return; never `TypedResults.Problem` or `ValidationProblem`. Every code is an `ErrorDefinition` registered with `services.AddErrors(...)`; an unregistered one answers `internal.error`. Rules on request types are data annotation attributes, checked by the group's validation filter.
- Dry runs: build the response from what the handler already holds, before the commit point. Commit a raw Npgsql transaction that wrote an outbox event through `ChangeCommitter`, never `CommitAsync` directly. Before an effect Postgres cannot roll back (a file, an outside call, a container), check `IDryRunContext.Active`, skip it, and record it with `RecordFile` or `RecordSql`.
- Every commit point wakes the pipeline after a real commit: `TenantTransaction.CommitAsync`, `ChangeCommitter`, and the EF Core `CommitSignalInterceptor` that `UseOrvano` adds (it takes `CommitSignals`). A dry run or a rollback sends no signal; a commit that skips these still delivers, just up to one poll later.
- Mark every endpoint whose response holds a secret shown once with `.WithSecretResponse()`, or the secret is stored for 24 hours with its idempotency key.
- Every `/v1` endpoint needs a caller by default (spec 0010). The Auth module adds the `Identify` (stage 6) and `Authorize` (stage 8) stages with `AddApiStage(..., order: 100)`, after any test stage; both act only on a request matched to a real `/v1` endpoint. Mark an open endpoint with `.AllowAnonymous()`; the claim and sign in carry `.SignsIn()` (their handlers look up the cookie and set the caller themselves); every `/v1/account` endpoint except sign in carries `.RequiresSession()`.
- A key caller (`Authorization: Bearer ork_…`, spec 0013) is set by the Projects key stage at `Identify` order 150, between Auth's (100) and the project stage (200). It carries its organization, its project and `CallerScopes`, may call only `client` and `server` endpoints, and is checked against the database on every request (nothing caches a key). A stage in `Identify` never answers a refused credential itself: it leaves a `RejectedCredential` on `HttpContext.Features`, and Auth's `Authorize` answers it after the rate limit has counted the request. Bound its database reads with the shared `RejectionLimiter` (inject it with `[FromKeyedServices(...)]`).
- A session caller (cookie `__Host-orvano_session`) may only call `management` surface endpoints; anything else answers `403` `auth.forbidden`. Its unsafe requests (`POST`, `PATCH`, `DELETE`) must send the `Orvano-Csrf` header and pass the `Origin` and `Sec-Fetch-Site` check (the request's own origin or `Auth:AllowedOrigins`), or get `403` `auth.csrf_failed`. Callers set by the test `Identify` stage are not session callers, so these rules skip them. Roles are checked by `Authorize` on every request (spec 0011): below the endpoint's mark, or a viewer on any change, answers `403` `auth.role_required`; no membership, or a management endpoint with no mark, answers `403` `auth.forbidden`. The role is read from the membership on each request, never cached.
- An endpoint that acts in a project carries `.RequiresProject()` and reads the project from `ITenantContext`, never from the header itself. The Projects module's `Identify` and `Authorize` stages run at order 200, after Auth's: `Identify` sets the project (`TenantContextHolder.SetProject`) and refuses nothing, `Authorize` answers `project.required`, `id.invalid`, `id.wrong_type` or `project.not_found`, so a caller with no session never learns whether a project exists. The contract adds the required `Orvano-Project` header to every such operation (spec 0012). A caller that already names a project (a key, or the test stage with `X-Test-Project`) runs in it with no header, and a header naming another project answers `403` `project.mismatch`; on `server` operations the contract lists the header as optional (spec 0013).
- `.WithSurface(ApiSurface.Client)` also adds the CORS mark (`EnableCorsAttribute(ApiCors.PolicyName)`); only `client` endpoints answer a preflight, from the registered `web` platforms through stage 5a. An origin that is not registered gets no CORS headers and the request still runs (spec 0012).
- A module with project rows removes them when `project.deleted` arrives (a consumer that queues a job), and a job that works for one project calls `IProjectDirectory.HoldAsync` in its own transaction first and stops if it answers `false` (spec 0012).
- Projects settings live under `Projects:` (`ProjectsOptions`, `ValidateOnStart`): `MaxPlatformsPerProject` (default 100), `DeleteLockTimeout` (default 5 seconds), `OriginsRefreshInterval` (default 30 seconds), and for API keys `MaxApiKeysPerProject` (default 100 live keys), `ApiKeys:LastUsedInterval` (default 5 minutes) and `ApiKeys:DefaultRollGrace` (default 24 hours) (spec 0013).
- Every change that can take someone off `admin` takes the organization row lock (`SELECT ... FOR UPDATE` on `projects.organizations`) first. Invite and accept for one email share the `orvano.invite:<email>` advisory lock; invite creation and every revoke of an inviter's invitations share the `orvano.inviter:<account id>` lock, taken before any account row lock (spec 0011).
- Auth settings live under `Auth:` (`AuthOptions`, `ValidateOnStart`): `SetupToken` (`ORVANO_SETUP_TOKEN` in Compose), `Sessions:IdleTimeout`, `Sessions:Lifetime`, `Sessions:MaxPerAccount`, `SignIn:MaxFailures`, `SignIn:FailureWindow`, `Password:MaxConcurrentHashes`, `Invitations:Lifetime` (1 hour to 30 days, default 7 days), and `AllowedOrigins` (the AppHost sets it to the console dev server; meant for nothing else).
- The Host dispatches `account list` and `account reset-password --email <email> [--password-stdin]` before the web host, like `contract export`. They run as `system` on the app login with no hosted services; exit codes `0` done, `1` unknown email, `2` bad input or no `auth` schema. In Compose: `docker compose exec orvano dotnet Orvano.Host.dll account ...`.
- Passwords hash only through `PasswordHasher` (NSec Argon2id, PHC string, upgraded on the next good sign in) behind `PasswordHashGate`; console accounts need 12 characters (`PasswordRules`).
- Store a credential or secret only through `ISecretProtector.ProtectAsync(scope, purpose, value, context)` and read it back with `UnprotectAsync` using the same scope, purpose and context; never bring your own cipher. Type secret fields as `SecretValue` (it prints and serializes as `[redacted]`) and call `Reveal()` only at the point of use. A module that deletes a project calls `ISecretKeys.DeleteProjectKeyAsync` inside its own transaction.
- `core.data_keys` is exempt from the project wall like the pipeline tables, and only the files in `SecretsAllowListTests` may name it.
- Lists take a `PageRequest` parameter, fetch `Limit + 1` rows with a keyset condition on `After` ordered by a total order ending in `id`, and return `pageRequest.ToPage(rows, keys)`.
- Background work (worker, scheduler, realtime) runs as `BackgroundService` classes in the Host.
- The pipeline's loops (relay, consumers, job runner, scheduler) are registered from Infrastructure by `AddOrvanoPipeline` and run inside one hosted service, `PipelineHost` (spec 0008). The Host sets `HostOptions.ShutdownTimeout` to `Jobs:ShutdownGrace` plus 10 seconds so running jobs can finish.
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
- When a schema has no snapshot yet (right after you delete the baseline), `dotnet ef` writes the new snapshot into a folder named after its namespace instead of `--output-dir`; move it back beside the migration.
- A host that fails options validation can be disposed before `WebApplicationFactory` reads it (an `ObjectDisposedException`). In tests, use `OrvanoAppFactory.StartupValidationFailure()`, which also searches the recorded logs. A fatal database startup failure can do the same, so call `WaitForStopAsync()` (it starts the host) and then read `Readiness`, never `Services`.
- `dotnet run --project server/src/Orvano.Host` applies `Properties/launchSettings.json` (Development, its own port), which overrides `ASPNETCORE_URLS`; add `--no-launch-profile` when you set the address or environment yourself.
- To see a console build through the host, set `Console__RootPath` to `console/out` (an absolute path, or relative to `server/src/Orvano.Host`). The folder is the namespace `ConsoleFiles`, not `Console`, which would shadow `System.Console`.
- `ITenantDatabase` is scoped (spec 0006), so resolving it from the root provider fails in tests; use `TenancyTestHelpers.TenantDatabaseOf(services)`.
- Stage 4 turns an error status with no body into a problem; any status it does not map (401, 403, 404, 405, 415) is logged and answered as `internal.error`, loud on purpose. Return a `ProblemResult` instead of a bare status.
- `/healthz` and `/readyz` accept every method, so the host has no route that answers `405` until a product `/v1` endpoint exists; the integration tests cover it through test endpoints.
- Every exchange through an `OrvanoAppFactory` client is checked against the contract, so a test that sends something off contract on purpose wraps its request in `ContractCheck.Skip(...)` and says why. Test only endpoints that are not contract grade sit in the hidden probe group; only test hosts may hide endpoints (`allowHidden`).
- `Orvano.Infrastructure.csproj` removes the OpenAPI XML comment source generator on purpose, so XML docs never become contract descriptions. `Orvano.Host.csproj` sets `RunWorkingDirectory`, so `dotnet run` writes `contract/` under the folder you run it from: run the export from the repo root.
- The same setting makes the folder you run from the content root, so a local `dotnet run` from the repo root never loads `appsettings.json` and Npgsql logs every SQL command, several a second once the pipeline polls. Set `Logging__LogLevel__Npgsql=Warning` for quiet logs; the container runs from `/app` and is not affected.
- A metrics class names its meter in a `const string MeterName` and makes it with `meterFactory.Create(MeterName)`; add a new name to `OrvanoMeters` in `ServiceDefaults/Extensions.cs` or the build fails (`TelemetryMeterTests`). A `MeterListener` in a test hears every host in the process, so assert that a measurement was made, never an exact count.
- Database roles are cluster wide in the shared test Postgres, so read a host's app login from `DatabaseLogins.AppUser` in its services, never from `pg_roles` by name pattern.
- Test hosts run no pipeline: `OrvanoAppFactory` leaves `PipelineHost` out unless `withPipeline: true`. Pipeline tests use `PipelineTestHost` with a `ManualClock` and drive each loop one step at a time with the `...OnceAsync` methods (`RelayOnceAsync`, `RunConsumerOnceAsync`, `RunJobsOnceAsync`, `ReapOnceAsync`, `HeartbeatOnceAsync`, `TickSchedulesOnceAsync`).
- A new event consumer's bookmark starts at the log's end on its first round (spec 0008), so a pipeline test runs the consumer once before it writes the events it wants that consumer to see; otherwise they land behind the bookmark and never arrive.
- `orvano` will not start without exactly one of `Secrets:MasterKey` or `Secrets:MasterKeyFile` (base64 of 32 random bytes), nor when a stored data key needs a master key it lacks. The AppHost makes a dev key once and keeps it in your user secrets, each test factory uses a fresh random key, and `contract export` needs none.
- The integration tests need Docker running. The test platform has no TRX reporter here; use `dotnet test --solution Orvano.slnx --output Detailed` for per test results.

## Agent skills

- [aspire](../.claude/skills/aspire/): `microsoft/aspire-skills`, AppHost wiring and lifecycle (`aspire start`, `aspire describe`, `aspire wait`); this repo keeps `dotnet run` as the documented command
- [dotnet-webapi](../.claude/skills/dotnet-webapi/): `dotnet/skills`, minimal API endpoints, OpenAPI metadata, error handling
- [postgresql-best-practices](../.claude/skills/postgresql-best-practices/): `microsoft/postgres-skills`, schema, indexes, RLS, JSONB, pooling
- [testcontainers-dotnet](../.claude/skills/testcontainers-dotnet/): `testcontainers/claude-skills`, integration tests against a real Postgres container
- [dotnet-aot-compat](../.claude/skills/dotnet-aot-compat/): `dotnet/skills`, keep `Orvano.Wire` trim and AOT safe (the CLI compiles it)
- [optimizing-ef-core-queries](../.claude/skills/optimizing-ef-core-queries/): `dotnet/skills`, EF Core query performance and correctness (round trips, tracking, bulk writes, DbContext lifetime)

Declined: Npgsql skill (no credible one exists yet; `postgresql-best-practices` covers Postgres itself)

Declined: Cronos skill (a small parser; nothing to gain)

Declined: NSec / Argon2id skill (none credible exists yet)

MCP servers: Aspire (recommended, `aspire agent init --mcp`)

## Related specs

- [0001 Stack and architecture](../docs/specs/0001-stack-architecture/index.md)
- [0002 Compose stack skeleton](../docs/specs/0002-compose-stack-skeleton/index.md)
- [0003 Console shell and design foundation](../docs/specs/0003-console-shell-design-foundation/index.md)
- [0005 Platform data model and tenancy](../docs/specs/0005-platform-data-model-tenancy/index.md)
- [0006 API conventions](../docs/specs/0006-api-conventions/index.md)
- [0007 Contract pipeline](../docs/specs/0007-contract-pipeline/index.md)
- [0008 Event pipeline](../docs/specs/0008-event-pipeline/index.md)
- [0009 Secrets encryption](../docs/specs/0009-secrets-encryption/index.md)
- [0010 Instance admin and console sign in](../docs/specs/0010-instance-admin-console-sign-in/index.md)
- [0011 Members and roles](../docs/specs/0011-members-roles/index.md)
- [0012 Projects and platforms](../docs/specs/0012-projects-platforms/index.md)
- [0013 API keys](../docs/specs/0013-api-keys/index.md)

_Drafted by /audit from the repo, worth a quick human pass. Edit freely: once a line stops matching this draft, later runs treat it as curated and will flag rather than overwrite it._
