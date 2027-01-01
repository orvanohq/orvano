# 0012. Projects and platforms: delete at once, the project from a header, exact origins and a signing key from Auth

**Date**: 2026-12-01
**Status**: Accepted

> Amended 2026-12-02 by [spec 0013](../0013-api-keys/index.md): `ProjectIdentifyStage` finds a caller's own project when the header is left out (a key), and answers a header that names another project than the caller's with `403` `project.mismatch` (no longer `404` `project.not_found`). `SetProject` is not widened: the key stage passes the project to `TenantContextHolder.Set`. `DeleteAsync` also deletes the project's keys in step 4, and the `project.deleted` audit row's `before` gains `api_keys: <count>`. The Settings page has five sections: General, Platforms, API keys, Members, Delete project.

> Amended 2026-12-05 by [spec 0016](../0016-sessions-tokens/index.md): `auth.signing_keys` adds `retires_at`, and its unique index on `project_id` becomes partial (`WHERE retires_at IS NULL`, one current key). "Has a key" means a current key: the create job, the startup repair and the session start all go through `SigningKeyStore.EnsureCurrentAsync` and its advisory lock, which finishes the handoff to feature 18. `auth.forget_project` also removes the project's user sessions and users. On an anonymous endpoint with no caller, `ProjectIdentifyStage` reads the project by ID (any organization): found answers `Found` with no caller set, missing answers `NotFound`. The Settings page has six sections: General, Platforms, API keys, Signing keys, Members, Delete project.

> Amended 2026-12-06 by [spec 0018](../0018-email-password-sign-in/index.md): `IProjectDirectory` adds `IsRegisteredWebOrigin(ProjectId, string origin)`, answered from `WebOriginSnapshot`, so the Auth module can check that an emailed link points at one of the project's `web` platforms.

> Amended 2026-12-06 by [spec 0022](../0022-google-apple-sign-in/index.md): the OAuth redirect handoff is done: a Google or Apple sign in may end only on a registered `web` platform that is `https` or loopback (`localhost`, a name under `.localhost`, or a loopback address), else `400` with `insecure_origin`; custom scheme redirects stay with feature 26.

> Amended 2026-12-06 by [spec 0025](../0025-flutter-sdk/index.md): a second definer function, `projects.list_app_schemes()`, adds the `ios` and `android` identifiers to the in memory snapshot, and `IProjectDirectory` adds `IsRegisteredAppScheme(ProjectId, string scheme)`, so an identifier is also an app scheme the OAuth start may return to. The snapshot still never lets a mobile identifier pass as a web origin.

> Amended 2026-12-08 by [spec 0028](../0028-tables-migrations/index.md): the Database module joins the modules that forget a project: its consumer `db_projects` queues `db.forget_project`, which deletes the project's `db_meta.schemas` and `db_meta.migrations` rows (the schema itself is dropped by `DeleteAsync`). Plan, apply and discard call `HoldAsync` first.

> Amended 2026-12-08 by [spec 0031](../0031-cli-core/index.md): the handoff row 36 moves to feature 67. `orvano projects` and `orvano platforms` arrive with the full CLI command set.

> Amended 2026-12-09 by [spec 0039](../0039-read-only-sql-console/index.md): deleting a project also drops its SQL console login, `prj_<s>_sql`, in the same owner transaction (`DROP OWNED BY` first, like the other two roles).

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): the handoff row 67 is done. `orvano projects list|get|create|update|delete|overview` and `orvano platforms list|get|create|update|delete` are generated from the contract.

> Amended 2026-12-14 by [spec 0075](../0075-config-as-code/index.md): platforms are in `orvano.json` (`platforms`, by type and identifier), planned and applied by `orvano plan` and `apply`; `orvano pull` writes them. The Settings page export waits for the Vite console (spec 0074).

## Summary

This spec turns the project provisioner of spec 0005 into a real product surface: members create, list, open, rename and delete projects from the API and the console, and register the client apps (platforms) that may call each project. Deleting a project is final and happens in one database transaction, because that is the simplest thing that is always correct and the backup is the safety net. A project scoped request names its project in the `Orvano-Project` header, web platforms are exact origins (with any port allowed on `localhost`) that drive CORS (the browser rule for which sites may read an API's answers), and the Auth module makes each project's signing key when it hears `project.created`. For building, this means five project endpoints, five platform endpoints, two new tables, one new pipeline stage, and the first two real console pages after Members.

## Requirements

**User stories**:
- As a developer on an Orvano instance, I want to create a project and open it in the console, so that my app has its own backend, separate from every other app.
- As a developer, I want to register my web app's address and my mobile apps' bundle ids on a project, so that only my apps' pages can read the API from a browser.
- As an admin, I want to delete a project and know that its data, roles and keys are gone for good, so that nothing of it lingers on my server.
- As a viewer, I want to see every project and its platforms without being able to change them.
- As a contributor building features 15 to 37, I want one way to say "this endpoint acts in a project" and one way to hear that a project is gone, so that I only add my own tables.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `POST /v1/projects` with `name`, from a developer or admin, answers `201` with `Location: /v1/projects/<id>` and the project body. It commits everything AC-10 of spec 0005 lists, in the caller's organization, with the caller as the actor of the event and the audit row. A name that breaks the name rule answers `400` `request.validation_failed` on the field `name`. A name another project of the organization already has, ignoring case, answers `409` `project.name_taken` and creates nothing.
- **AC-2**: `GET /v1/projects` answers a page of the organization's projects, newest first, to any member. `GET /v1/projects/{project_id}` answers one project. An ID no project of the caller's organization has answers `404` `project.not_found`.
- **AC-3**: `PATCH /v1/projects/{project_id}` with a new `name`, from a developer or admin, answers `200` with the project, sets `updated_at`, and writes one `project.renamed` event and one audit row with the old and the new name. The same name again answers `200` and writes nothing. A name another project has answers `409` `project.name_taken`.
- **AC-4**: `DELETE /v1/projects/{project_id}`, from an admin, answers `204`. In one transaction it removes the project row, its platforms, the schema `prj_<id>` with everything in it, the roles `prj_<id>_owner` and `prj_<id>_api`, and the project's data key, and writes one `project.deleted` event and its audit row. When any step fails, all of them still exist. Afterwards the name is free for a new project, and a second delete answers `404` `project.not_found`.
- **AC-5**: When another transaction holds a lock the delete needs for longer than `Projects:DeleteLockTimeout`, the delete answers `409` `project.busy` and nothing has changed. A delete sent with `Orvano-Dry-Run: true` answers the dry run envelope that lists `project.deleted`, and the project, its schema, roles, platforms and data key all still exist.
- **AC-6**: After a project is created, the event pipeline leaves exactly one row for it in `auth.signing_keys`: algorithm `ES256`, the public key as a JWK (a JSON form of a key) on curve P-256, and the private key encrypted under the project's data key (spec 0009). One `signing_key.created` event and one audit row exist. Delivering `project.created` twice, or running the job twice, still leaves one key. A project found with no key at startup gets the job queued again. The private key appears in no log line, event, audit row or API answer.
- **AC-7**: After a project is deleted, the Auth module removes that project's signing key and writes `signing_key.deleted`. A signing key job that runs after its project is gone makes no key, and no row for that project appears in `core.data_keys`.
- **AC-8**: On an endpoint marked `.RequiresProject()`, a request whose `Orvano-Project` header names a project of the caller's organization runs with `ITenantContext.ProjectId` set, so every walled read and write sees that project's rows only. No header answers `400` `project.required`. A value that is not a project ID answers `400` `id.invalid` or `id.wrong_type`, naming `Orvano-Project`. A project that does not exist answers `404` `project.not_found`. A caller with no session gets `401` `auth.required` before any of these. An endpoint without the mark ignores the header.
- **AC-9**: With `Orvano-Project` set, `POST /v1/platforms` (developer and up) answers `201` with `Location` and the platform body; `GET /v1/platforms` (any member) answers a page, oldest first; `GET`, `PATCH` and `DELETE` on `/v1/platforms/{platform_id}` read, change and remove one platform. Every change writes its event (`platform.created`, `platform.updated`, `platform.deleted`) and an audit row. A platform of project A asked for with project B in the header answers `404` `platform.not_found`.
- **AC-10**: A platform's `type` is `web`, `ios` or `android` and never changes. Its `identifier` follows the rule of its type (*Platform identifiers* below) and is stored in its normal form; a bad one answers `400` `request.validation_failed` on `identifier`, with a `detail` that states the rule. The same type and identifier twice in one project, ignoring case, answers `409` `platform.identifier_taken`; the same identifier on two projects is fine. One more platform than `Projects:MaxPlatformsPerProject` answers `409` `platform.limit_reached`.
  > Amended 2027-01-01 (AC-10): a change and a delete of one platform read it under its row lock, so two at once take turns and each answer, event and audit row names what was stored.
- **AC-11**: On a `client` endpoint, a request whose `Origin` matches a `web` platform of the project in `Orvano-Project` gets `Access-Control-Allow-Origin` with that exact origin and `Access-Control-Expose-Headers` with `ApiHeaders.ExposedResponseHeaders`. Any other origin gets neither header, and the handler still runs. A platform `http://localhost` matches `http://localhost:5173`, and a platform `http://localhost:3000` matches only port 3000. Every answer of a `client` endpoint carries `Vary: Origin`. No answer ever carries `Access-Control-Allow-Origin: *` or `Access-Control-Allow-Credentials`.
- **AC-12**: A preflight (the `OPTIONS` request a browser sends first) to a `client` endpoint answers `204`. When its `Origin` matches a `web` platform of any project, the answer carries `Access-Control-Allow-Origin`, `Access-Control-Allow-Methods`, `Access-Control-Allow-Headers` with `ApiHeaders.AllowedRequestHeaders`, and `Access-Control-Max-Age: 600`; otherwise it carries none of them. A preflight to a `management` or `server` endpoint never gets them. A platform added or removed changes the answers at once in the same process, and within `Projects:OriginsRefreshInterval` in another.
- **AC-13**: Every new endpoint is tagged `management` and carries one role mark: reads `viewer`, changes `developer`, deleting a project `admin`. A viewer who sends a change, or a developer who sends the project delete, gets `403` `auth.role_required` and nothing changes. `RoleCoverageTests` passes and `RoleMatrixTests` covers each new operation.
- **AC-14**: Every new `POST`, `PATCH` and `DELETE` honors `Idempotency-Key` and `Orvano-Dry-Run` (spec 0006). A dry run of `project.create` answers `200` with the body it would send and the `project.created` event, and afterwards no row, role or schema of that project exists.
- **AC-15**: `/console/` shows the organization's projects as cards, newest first, each with the name, the project ID with a copy button and the date it was created. A developer or admin sees "New project"; a viewer does not. Creating a project lands on `/console/project/overview/?project=<id>`, and a card opens the same address. The page has an empty, a loading and an error state, shows no usage numbers, health badge, update banner or AI card, and passes the axe checks.
- **AC-16**: A project page whose `project` parameter is not a well formed project ID, or names a project that does not exist, replaces the address with `/console/` and adds no history entry. On a project page the top bar shows the project's name.
- **AC-17**: `/console/project/settings/?project=<id>` shows four sections. General: the name (a developer or admin can rename it), the ID and the created date. Platforms: the list, with add, edit and remove for a developer or admin. Members: the organization's members, read only, with a link to Members. Delete project: for an admin only, behind a dialog that needs the project's name typed exactly; after the delete the console shows `/console/` without that card. Every control works by keyboard and the page passes the axe checks.
- **AC-18**: `contract/` is regenerated: the ten operations with their role, the required `Orvano-Project` header on the five platform operations, the new events and the new error codes. `contract export --check` passes, and each new endpoint has a contract test case.
- **AC-19**: `orvano.projects.created`, `orvano.projects.deleted`, `orvano.projects.delete.duration`, `orvano.cors.refused` and `orvano.auth.signing_keys.created` are recorded as *Observability* says. No log line holds a private key.
- **AC-20**: The docs site gains `/docs/start/projects-and-platforms/` with one compiled sample; `/docs/concepts/project-isolation/` says what a delete removes; `deploy/smoke-test.sh` creates a project, registers a platform and deletes the project through Caddy; and every change listed under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: delete at once in the provisioner's transaction, the project from the `Orvano-Project` header, typed platforms with exact origins, and a signing key made by Auth from `project.created`.

Projects stay the plain rows of spec 0005 with no status, a delete drops everything in one owner transaction, platforms are `web`, `ios` or `android` with an identifier the server can check, CORS reads an in memory copy of the registered web origins, and the Auth module owns each project's signing key and makes it from the event.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Chosen with the engineer in the design conversation:

- **Deletion**: at once and final, in one transaction. Runner up: a grace period with restore.
- **Signing key**: owned by Auth, made by a job that `project.created` queues. Runner up: made inside the create transaction.
- **Platform types**: `web`, `ios`, `android`. Runner up: one type per framework, as the design spec's model table hints.
- **Web origins**: exact, with any port allowed on a loopback host (the machine itself: `localhost` and friends). Runner up: one wildcard label.
- **An origin that is not registered**: gets no CORS headers, and the request still runs. Runner up: refuse it with `403`.
- **Rename**: a developer can rename a project. Runner up: names are fixed.
- **Projects page**: cards, "New project" and the states only. The health badge, the update banner and the AI card each arrive with the feature that has their data.
- **Opening a project**: lands on Overview, the final behaviour, although it is a stub until feature 86.

Calls made while writing, each with its runner up:

- **Route shape**: projects live at `/v1/projects` and take no header; platforms live at `/v1/platforms` and take the project from `Orvano-Project`. Runner up: `/v1/projects/{project_id}/platforms`, which would leave the header unproven until feature 18.
- **Who refuses a bad project header**: a Projects stage in `Identify` resolves it and a Projects stage in `Authorize` refuses, after Auth's stages. Runner up: refuse in `Identify`, which would tell a caller with no session whether a project exists.
- **No cache for project lookups**: one read by primary key per project scoped request. Runner up: an in memory cache, which could let a request through for a project deleted a moment ago.
- **CORS engine**: ASP.NET Core's own CORS middleware with a policy provider of ours. Runner up: a hand written middleware, which would repeat the preflight rules the framework already gets right.
- **Preflight without a project**: a preflight carries no custom header, so it is allowed when the origin is registered on any project; the real request is then checked against its own project. Runner up: allow every preflight, which would let any site send changing requests, even if it could not read the answers.
- **Where CORS reads origins**: an in memory copy of every `web` identifier, filled by one narrow database function. Runner up: a query per request under the project wall, which cannot answer a preflight at all.
- **`http` origins**: accepted on any host. The console marks one that is not loopback as not encrypted, and feature 21 refuses them as OAuth redirect targets. Runner up: `https` only outside loopback, which blocks testing a web app from a phone on the local network.
- **Platform limit**: 100 per project, a setting. Runner up: no limit, which lets the origin copy grow without bound.
- **Platform events**: `platform.created`, `platform.updated`, `platform.deleted`. Deleting a project writes `project.deleted` only, with the platform count in its audit row. Runner up: one `platform.deleted` per platform, which is noise nobody subscribes to.
- **Rename event**: `project.renamed`, because a name is the only thing that can change. Runner up: `project.updated`.
- **Delete confirmation**: the console asks for the typed name; the API asks for nothing, because `Orvano-Dry-Run` is the preview and the role is admin. Runner up: a `confirm_name` query parameter.
- **Signing key ID**: a new prefix `sgk`, and the ID's text is the key's `kid` (the name a JWT uses to say which key signed it). Runner up: a random `kid` column.
- **Guard against work for a deleted project**: `IProjectDirectory.HoldAsync` takes a shared lock on the project row inside the caller's transaction. Runner up: check then act, which can create a fresh data key for a project deleted in between.
- **Forgetting a project in other modules**: each module consumes `project.deleted` and removes its rows in a job. Runner up: the delete transaction reaching into every module's tables, which breaks module boundaries.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, core platform model | Platform "type (web, flutter-ios, flutter-android, …)" | Type is `web`, `ios` or `android`. The framework is not stored |
| Spec 0003, `useProjectId` | A loose pattern `^prj_[0-9A-Za-z]{1,64}$` | The real format `^prj_[0-7][0-9a-hjkmnp-tv-z]{25}$`. The guard also sends a project that does not exist to `/console/` |
| Spec 0003, top bar | The project ID on project pages | The project's name, with the ID as its title text; the ID alone while the name loads |
| Spec 0003, route table | Settings: "Platforms, API keys, members and project export" from feature 14 | Feature 14 ships General, Platforms, Members (read only) and Delete project. API keys come with feature 15, the export with its own feature |
| Spec 0005, prefix registry | No signing key prefix | `sgk`, `SigningKeyId`, kind "signing key", "a signing key", owner Auth |
| Spec 0005, data model | "Projects have no `status` column. Feature 14 designs deletion and adds what it needs" | Deletion is at once and adds no column. `projects.platforms` is built as below. The `auth` schema adds `signing_keys` |
| Spec 0005, the provisioner | `CreateAsync` and `EnsureAsync` | Adds `DeleteAsync`. `CreateAsync` and its event are unchanged |
| Spec 0005, tenant context | `TenantContextHolder.Set` and `SetRequest` | Adds `SetProject(ProjectId)`, which needs a caller already set, sets the project once and never changes the organization |
| Spec 0005, the provisioner's `CreateProjectResult.Created` | Carries the `ProjectId` | Carries the `Project` (id, organization, name, `created_at`), so a dry run can answer without reading the rolled back row |
| Spec 0006, `ApiHeaders.AllowedRequestHeaders` | `Authorization`, `Content-Type`, `Idempotency-Key`, `Orvano-Dry-Run`, `Orvano-Project` | Adds `traceparent` and `tracestate`, which browser tracing libraries send; without them every traced preflight fails |
| Spec 0006, pipeline stages | Twelve stages, nothing between them | A stage 5a `Cors` between Routing and `Identify`, added with `ApiStage.Cors`. `.WithSurface(ApiSurface.Client)` also adds the CORS mark |
| Spec 0006 and 0010, `Identify` and `Authorize` | Auth's stages at order 100 | The Projects stages run at order 200 in both |
| Spec 0007, operations | No project header in the contract | A required `Orvano-Project` header parameter on every operation marked `.RequiresProject()` |
| Spec 0009, *Delete* | "The connection must be an app login connection" | Or the provisioner's owner connection. It is still never a tenant transaction |
| Spec 0011, role matrix | Members and invitations | Adds the ten operations of this spec |
| Scope, feature 18 | Signs with "a per project key (with rotation and a JWKS endpoint)" | The key and its table exist from feature 14. Feature 18 adds rotation, the JWKS endpoint and signing |
| Root `AGENTS.md`, Rules | No project rule | "An endpoint that acts in a project carries `.RequiresProject()`; a module with project rows removes them when `project.deleted` arrives". For `/sync` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Wire/Ids/` | `SigningKeyId` (`sgk`) and its converters |
| `server/src/Orvano.Wire/Events/` | `ProjectRenamed`, `ProjectDeleted`, `PlatformCreated`, `PlatformUpdated`, `PlatformDeleted`, `SigningKeyCreated`, `SigningKeyDeleted` |
| `server/src/Orvano.Contracts/` | `IProjectDirectory` (`FindAsync`, `ListAsync`, `HoldAsync`), `ProjectSummary` |
| `server/src/Orvano.Infrastructure/Api/Access/` | `RequiresProjectMetadata`, `.RequiresProject()`, the OpenAPI transformer that adds the header parameter |
| `server/src/Orvano.Infrastructure/Api/` | `ApiStage.Cors` and its slot in `UseOrvanoApi`; `WithSurface` adds `EnableCorsAttribute(ApiCors.PolicyName)` on `client` endpoints |
| `server/src/Orvano.Infrastructure/Tenancy/TenantContextHolder.cs` | `SetProject` |
| `server/src/Modules/Orvano.Modules.Projects/Projects/` | The five project endpoints, `ProjectBody`, `ProjectDirectory` |
| `server/src/Modules/Orvano.Modules.Projects/Provisioning/ProjectProvisioner.cs` | `DeleteAsync`; `CreateAsync` is unchanged |
| `server/src/Modules/Orvano.Modules.Projects/Resolution/` | `ProjectIdentifyStage`, `ProjectAuthorizeStage`, `ProjectResolution` (the `HttpContext` feature) |
| `server/src/Modules/Orvano.Modules.Projects/Platforms/` | The five platform endpoints, the `Platform` aggregate, `PlatformType`, `PlatformIdentifier`, `WebOrigin`, `PlatformBody` |
| `server/src/Modules/Orvano.Modules.Projects/Cors/` | `WebOriginSnapshot` (the in memory copy and its refresh), `WebOriginRefreshService`, `PlatformCorsPolicyProvider`, the `Vary` and refusal callback |
| `server/src/Orvano.Wire/Api/ApiHeaders.cs` | `traceparent` and `tracestate` join `AllowedRequestHeaders` |
| `server/src/Modules/Orvano.Modules.Projects/` | `ProjectsOptions`, `ProjectsMetrics`, new errors, `Domain/Project.cs` gains `Rename`, `InitialProjects` regenerated |
| `server/src/Modules/Orvano.Modules.Auth/SigningKeys/` | `SigningKey`, the `auth_projects` consumer, the `auth.create_signing_key`, `auth.forget_project` and `auth.repair_signing_keys` jobs, `SigningKeyRepair`; `InitialAuth` regenerated |
| `server/src/Orvano.Host/Program.cs` | Nothing new to call: `MapProjectsEndpoints` maps the new groups |
| `server/tests/` | The classes in *Critical test scenarios*; a `client` probe endpoint under `/v1/test/` for CORS |
| `console/src/lib/api/` | A `project` option on `apiFetch` that sends `Orvano-Project`; the project and platform types |
| `console/src/projects/` | The Projects page, the card, the "New project" dialog, `useProject` |
| `console/src/project-settings/` | The Settings page and its four sections, the platform dialog, the delete dialog |
| `console/src/shell/` | `project-id.ts` (the real pattern), `project-guard.tsx` (the missing project case), `top-bar.tsx` (the name) |
| `console/src/app/(console)/(instance)/page.tsx`, `project/settings/page.tsx` | The real pages, replacing the stubs |
| `console/tests/` | Route mocks, Playwright and axe tests for both pages |
| `contract/` | Regenerated |
| `deploy/smoke-test.sh` | Create a project, register a platform, delete the project |
| `website/src/content/docs/docs/start/projects-and-platforms.mdx`, `website/samples/typescript/create-project.ts`, `docs/concepts/project-isolation` | The docs page, its sample, and the note on deletion |

### Data model

Schema `projects` (Projects module, `InitialProjects` regenerated per the one baseline rule, with its hand written SQL carried across):

| Table | Columns | Keys and rules |
|---|---|---|
| `projects.projects` (exists) | `id uuid` (`prj`), `organization_id uuid`, `name text`, `created_at`, `updated_at` | Unchanged. No status and no `deleted_at` |
| `projects.platforms` (new) | `id uuid` (`plt`), `project_id uuid`, `type text`, `name text`, `identifier text`, `created_at timestamptz`, `updated_at timestamptz`, all not null | PK `id`. FK `project_id` to `projects`, delete restricted (the delete removes platforms itself, first). Check `type IN ('web', 'ios', 'android')`. Unique index `ix_platforms_project_id_type_lower_identifier` on `(project_id, type, lower(identifier))`, written with `migrationBuilder.Sql`; it also serves as the index that leads with `project_id`. Project wall through `EnableProjectWall("projects", "platforms")` |

Schema `auth` (Auth module, `InitialAuth` regenerated):

| Table | Columns | Keys and rules |
|---|---|---|
| `auth.signing_keys` (new) | `id uuid` (`sgk`), `project_id uuid` (an ID only, no foreign key, it crosses modules), `algorithm text`, `public_jwk jsonb`, `private_key bytea`, `created_at timestamptz`, all not null | PK `id`. Unique index on `project_id` (one key per project until feature 18 designs rotation and replaces this index). Check `algorithm = 'ES256'`. Project wall |

One database function, in the `InitialProjects` migration:

```sql
CREATE FUNCTION projects.list_web_origins() RETURNS TABLE (project_id uuid, identifier text)
  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
  SELECT p.project_id, p.identifier FROM projects.platforms p WHERE p.type = 'web'
$$;
REVOKE ALL ON FUNCTION projects.list_web_origins() FROM PUBLIC;
```

- It runs as its owner, the owner login, which owns the table and so passes the project wall. It returns web origins only, which are public addresses, never a name or a mobile identifier.
- `AddOrvanoDbContext` for `ProjectsDbContext` declares it under `functions`, so startup grants `EXECUTE` to the app login (spec 0008's mechanism).
- A source scan test allows only the `Cors` folder of the Projects module to name `list_web_origins`.

**Relationships**: one organization has many projects. One project has 0 to 100 platforms and, once the job has run, exactly one signing key. A signing key points to its project by ID only.

**State transitions**: none. A project exists or it does not, and so does a platform. A project has no key for the moment between its creation and the job.

**Name rules**:
- A project name keeps the rule of spec 0005 (`ProjectName`): 1 to 63 characters after trimming, no control characters, unique in the organization ignoring case.
- A platform name follows the same length and character rule and need not be unique.
- Field codes: only white space gives `too_short`; over 63 characters gives `too_long`; a control character gives `invalid_format`.

### Platform identifiers

`PlatformIdentifier.TryCreate(type, raw)` returns the normal form or a reason. The stored value is always the normal form.

| Type | Rule | Normal form |
|---|---|---|
| `web` | An absolute address with scheme `http` or `https`, a host, an optional port, and nothing else: no user or password, no path beyond a lone `/`, no query, no fragment, no `*`. The host is at most 253 characters | `<scheme>://<host>` or `<scheme>://<host>:<port>`. Scheme and host in lowercase. A host with letters outside ASCII is stored in its punycode form (`IdnMapping`). An IPv6 host keeps its brackets |
| `ios` | A bundle id: 1 to 155 characters matching `^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$` | As written, trimmed |
| `android` | A package name: 1 to 255 characters matching `^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$` | As written, trimmed |

> Amended 2027-01-01 (AC-10): a `web` host whose last label is a number (digits only, or `0x` and hexadecimal digits) must be an IPv4 address in its usual dotted form, such as `192.168.1.10`; `127.1`, `2130706433` or `192.168.001.010` is refused, since a browser sends the dotted form and would never match it.

Ports on a `web` identifier:
- A loopback host is `localhost`, a name that ends in `.localhost`, `127.0.0.1` or `[::1]`.
- On a loopback host, no port means any port, and a written port is kept as written, even `80` or `443`, and means that port only.
- On any other host, the scheme's own port (`443` for `https`, `80` for `http`) is dropped, and no port means the scheme's own port.

Matching a request `Origin` (`WebOrigin.Matches`): parse the header by the same rule (an `Origin` of `null`, or one that does not parse, matches nothing). The scheme and host must be equal. Then the platform's port rule applies: any port for a loopback platform with no port, otherwise the origin's effective port (its written port, or its scheme's own) must equal the platform's.

`ios` and `android` identifiers are stored and shown only. Nothing checks a request against them in this feature; feature 21 uses them for app callbacks.

### Request pipeline

**The mark.** `.RequiresProject()` (in `Orvano.Infrastructure/Api/Access/`) adds `RequiresProjectMetadata` to an endpoint. The five platform endpoints carry it. The five project endpoints do not: they name the project in the path and act in the organization.

**Identify** (`ProjectIdentifyStage`, Projects module, `ApiStage.Identify`, order 200, after Auth's):
1. No endpoint, or no `RequiresProjectMetadata`: pass.
2. Read the first `Orvano-Project` value. Missing or empty: put `ProjectResolution.Missing` on `HttpContext.Features`, pass.
3. Parse it with `OrvanoId.TryParse<ProjectId>`. On failure: put `ProjectResolution.Malformed(error)`, pass.
4. No caller yet (`TenantContextHolder.IsSet` is false) or a caller with no organization: put `ProjectResolution.NotFound`, pass, and read nothing. Auth's `Authorize` answers `401` or `403` before ours, so the caller never sees `404`. This keeps the read below behind a session, because this stage runs before the rate limit.
5. `SELECT organization_id FROM projects.projects WHERE id = $1` on the app login. No row, or an organization other than the caller's: put `ProjectResolution.NotFound`, pass. A database failure (an `NpgsqlException` or `DatabaseNotReady`) answers `503` `service.unavailable` with `Retry-After: 5` and logs a warning, as Auth's `IdentifyStage` does.
6. Otherwise call `TenantContextHolder.SetProject(projectId)` and put `ProjectResolution.Found(projectId)`.

`SetProject(ProjectId)` requires a caller already set (`IsSet`), sets `ProjectId` once, and throws `InvalidOperationException` when it is called twice. The organization never changes. Feature 15 widens it for keys, which carry no session.

**Authorize** (`ProjectAuthorizeStage`, `ApiStage.Authorize`, order 200, after Auth's, so a missing session or a wrong role is refused first):
1. No `RequiresProjectMetadata`: pass.
2. `Missing`: `400` `project.required`. `Malformed`: `400` `id.invalid` or `id.wrong_type`, built by the same code as a route ID with the parameter name `Orvano-Project`. `NotFound`: `404` `project.not_found`.
3. `Found`: pass.

**Reading a walled table.** The platform endpoints use `ProjectsDbContext`. Its interceptor (spec 0005) sets `orvano.project_id` from `ITenantContext.ProjectId` when a transaction starts, so every platform read and write sits inside a transaction, including the reads.

**CORS** (stage 5a, `ApiStage.Cors`, registered by the Projects module with `services.AddCors()` and `app.UseCors()`):
- `WithSurface(ApiSurface.Client)` adds `EnableCorsAttribute(ApiCors.PolicyName)`, which also makes routing match a preflight to that endpoint. `management` and `server` endpoints get no CORS mark, so a preflight to them matches nothing and gets no CORS header.
- `PlatformCorsPolicyProvider` replaces the default `ICorsPolicyProvider`, registered with `services.Replace` after `AddCors` (which uses `TryAdd`). `CorsMiddleware` asks the provider for a policy on every request with an `Origin`, with a `null` policy name for endpoints that carry no CORS mark (a `management` route, or routing's `405` endpoint for a preflight to one). So the provider returns `null`, meaning no CORS at all, unless the policy name is `ApiCors.PolicyName`. For a preflight (method `OPTIONS` with `Access-Control-Request-Method`) it returns a policy whose `IsOriginAllowed` asks `WebOriginSnapshot.IsKnown(origin)`. For any other request it parses `Orvano-Project`; with a valid ID the policy asks `WebOriginSnapshot.IsAllowed(projectId, origin)`, and without one the policy allows no origin.
- Every policy: methods `GET`, `POST`, `PATCH`, `DELETE`; headers `ApiHeaders.AllowedRequestHeaders`; exposed headers `ApiHeaders.ExposedResponseHeaders`; `PreflightMaxAge` 600 seconds; credentials never allowed.
- The same stage registers a `Response.OnStarting` callback for every request to an endpoint with the CORS mark, so it also covers `401`, `404` and exception answers. The callback appends `Vary: Origin` when it is not already there (the CORS service adds it only for an allowed origin), so a shared cache never serves one origin's answer to another. When the request sent an `Origin` and the answer has no `Access-Control-Allow-Origin`, it adds one to `orvano.cors.refused`.
- A preflight ends in this stage. It never reaches `Identify`, the rate limit or a handler, and costs one in memory lookup.

**`WebOriginSnapshot`** (singleton):
- Holds every row of `projects.list_web_origins()` parsed into `WebOrigin` values, grouped by project, plus one set across all projects.
- The copy is an immutable object swapped in whole, so `IsKnown` and `IsAllowed` are synchronous reads of the current copy, as the policy's `IsOriginAllowed` needs.
- `WebOriginRefreshService`, a hosted service, waits for `DatabaseReadiness`, does the first load, then refreshes on a `PeriodicTimer` every `Projects:OriginsRefreshInterval`.
- `RefreshAsync()` runs one load at a time, with a generation counter: a call that arrives while a load runs waits for one more load that starts after it, and every caller awaits the load that covers its own change. An older read never replaces a newer copy.
- After a real commit (never in a dry run) of a platform create, update or delete, or of a project delete, the handler awaits `RefreshAsync()` before it answers. That is what makes AC-12's "at once in the same process" hold. A failed refresh is logged as a warning and never fails the change that triggered it; the copy stays as it was until the next load.
- Before the first load succeeds it allows no origin.

### Flows

Every change reads `TimeProvider` once and uses that time for the rows, the event and the audit row.

**Create a project** (`project.create`, developer): `ProjectProvisioner.CreateAsync(organizationId, name)` as spec 0005 defines it, with the organization from `ITenantContext.OrganizationId`. `InvalidName` maps to the field error, `NameTaken` to `409`, `OrganizationNotFound` to `500` (a member always has an organization). On `Created`, build the body from the `Project` the result carries and answer `201`; never read the row back, because in a dry run it was rolled back.

**List and get** (`project.list`, `project.get`, viewer): plain Npgsql on the app login, filtered by the caller's organization. The list orders by `id DESC` (IDs are time ordered) and pages on `id`.

**Rename** (`project.update`, developer): `name` is `Optional<string>`. Left out: load the project (missing: `404`) and answer `200` with it, writing nothing. Sent as `null`: `400` `request.validation_failed` with the field code `required`. Otherwise, in one `ProjectsDbContext` transaction: load the project by ID and organization with `FromSql("... FOR NO KEY UPDATE")`, so two renames take turns and each records the right `previous_name` (missing: `404`); `Project.Rename(name, now)` returns whether anything changed; unchanged: answer `200`, write nothing; else save, write `project.renamed` and the audit row, commit. A unique violation on `ix_projects_organization_id_lower_name` maps to `409` `project.name_taken`. A name that differs only by case is a change.

**A row deleted under a change**: when the project or platform a `PATCH` or `DELETE` loaded is deleted before its save, EF Core throws `DbUpdateConcurrencyException`. The handler maps it to `404` `project.not_found` or `platform.not_found`, never `500`.

**Delete a project** (`project.delete`, admin): `ProjectProvisioner.DeleteAsync(organizationId, projectId)`, raw Npgsql on an owner connection, one transaction:
1. `readiness.ThrowIfNotReady()`. `OwnerDataSource` opens the connection with `lock_timeout` set to `Projects:DeleteLockTimeout` and no command timeout (amended 2026-12-31: Npgsql's default of 30 seconds ended a longer wait first, as a `500`).
2. `SELECT name FROM projects.projects WHERE id = $1 AND organization_id = $2 FOR UPDATE`. No row: `NotFound`.
3. `SELECT count(*) FROM projects.platforms WHERE project_id = $1`. In a dry run, stop here: write `project.deleted` and its audit row, and let the committer roll back. A dry run never takes the schema's locks or touches the roles, so it cannot stall live traffic.
4. `DELETE FROM projects.platforms WHERE project_id = $1`.
5. `DROP SCHEMA IF EXISTS "prj_<s>" CASCADE`.
6. For each of `prj_<s>_owner` and `prj_<s>_api` that exists: `GRANT "<role>" TO CURRENT_USER WITH INHERIT TRUE, SET TRUE`, then `DROP OWNED BY "<role>"`, run as the owner login. `DROP OWNED` needs the role's privileges, which `INHERIT TRUE` gives the owner login for the rest of this transaction only (it ends by dropping the role). Run as the owner login, not as the role, it also revokes what the owner login granted the role outside its schema: the role itself cannot revoke a grant someone else made, and `DROP ROLE` would then fail. This removes anything either role still owns or was granted.
7. `DROP ROLE IF EXISTS "prj_<s>_owner", "prj_<s>_api"`.
8. `DELETE FROM projects.projects WHERE id = $1`.
9. `ISecretKeys.DeleteProjectKeyAsync(connection, transaction, projectId, now, ct)`.
10. Write `project.deleted` and the audit row. `committer.CommitAsync`.
11. After the commit: await `WebOriginSnapshot.RefreshAsync()`, record the metrics, log at `Information`.

- SQLSTATE `55P03` (lock not available) or `40P01` (deadlock) in any step: roll back and return `Busy`, which maps to `409` `project.busy`.
- Every identifier is built from the project ID's text and checked against the pattern of spec 0005 before use.
- `OwnerDataSource` stays inside `ProjectProvisioner.cs`, so the allow list of spec 0005 does not grow.

**Platforms** (`platform.*`), each change in one `ProjectsDbContext` transaction with the project from `ITenantContext.ProjectId`:
- Create: `SELECT 1 FROM projects.projects WHERE id = $1 FOR NO KEY UPDATE` (this makes two creates take turns and makes a create wait for, or lose to, a delete of the project; no row: `404` `project.not_found`). Count the project's platforms; at the limit: `409` `platform.limit_reached`. Build the `Platform` through `PlatformIdentifier.TryCreate`; insert; a unique violation maps to `409` `platform.identifier_taken`. Write `platform.created` and the audit row.
- Update: load by ID (the wall hides other projects, so missing is `404` `platform.not_found`). `name` and `identifier` are `Optional<string>`; `null` for either is refused with the field code `required`; `type` is not a known field. Nothing changed: `200`, write nothing. Else save, write `platform.updated` and the audit row with the changed fields only.
- Delete: load, remove, write `platform.deleted` and the audit row, answer `204`.
- After each real commit: await `WebOriginSnapshot.RefreshAsync()` before answering.

**Signing key** (Auth module):
- The consumer `auth_projects` (types `project.created`, `project.deleted`) only queues jobs in its own transaction: `auth.create_signing_key` with `dedupe_key` `signing_key:<project id>`, and `auth.forget_project` with `dedupe_key` `forget_project:<project id>`. Both payloads are `ProjectRef` (`project_id`, `organization_id`), and both jobs carry the event's organization and project.
- `auth.create_signing_key`, raw Npgsql on the app login, one transaction:
  1. `SELECT set_config('orvano.project_id', $1, true)`.
  2. `IProjectDirectory.HoldAsync(connection, transaction, projectId)`. `false`: commit nothing and finish.
  3. `SELECT 1 FROM auth.signing_keys WHERE project_id = $1`. A row: finish.
  4. `SigningKeyId.New()`. `ECDsa.Create(ECCurve.NamedCurves.nistP256)`. The public JWK is `{"kty":"EC","crv":"P-256","x":…,"y":…,"kid":"<id text>","alg":"ES256","use":"sig"}` with `x` and `y` as base64url of the 32 byte coordinates.
  5. `ISecretProtector.ProtectAsync(SecretScope.ForProject(projectId), "auth.signing_key", new SecretValue(base64 of ExportPkcs8PrivateKey()), context: <id text>, ct)`. Zero the exported bytes afterwards.
  6. Insert the row. Write `signing_key.created` and the audit row (`after` holds `algorithm` and `kid` only). Commit. A unique violation on `project_id` means another run won: finish.
  - The project's data key, made by `ProtectAsync` on first use, commits in its own transaction (spec 0009) and stays even when this job's transaction rolls back. That is intended: the project exists, and its delete removes the key. Do not "fix" it.
- `auth.forget_project`: one transaction; set `orvano.project_id`; `DELETE FROM auth.signing_keys WHERE project_id = $1 RETURNING id`; for each, write `signing_key.deleted` and an audit row; commit. Later Auth features add their own project rows to this job.
- `SigningKeyRepair`: the Auth module's startup task only queues one `auth.repair_signing_keys` job (`dedupe_key` `repair_signing_keys`), so startup, which runs under the advisory lock, does no per project work. An instance with no project has nothing to repair and queues nothing. The job, on the app login: for each project from `IProjectDirectory.ListAsync`, in a short transaction with that project's wall setting, check for a key and queue `auth.create_signing_key` (its usual dedupe key) when there is none.
- The actor of all of these is `system`.

**`IProjectDirectory`** (`Orvano.Contracts`, implemented by the Projects module on the app login):

```csharp
public interface IProjectDirectory
{
    Task<ProjectSummary?> FindAsync(ProjectId projectId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectSummary>> ListAsync(CancellationToken cancellationToken);
    Task<bool> HoldAsync(DbConnection connection, DbTransaction transaction, ProjectId projectId, CancellationToken cancellationToken);
}

public sealed record ProjectSummary(ProjectId Id, OrganizationId OrganizationId, string Name);
```

`HoldAsync` runs `SELECT 1 FROM projects.projects WHERE id = $1 FOR KEY SHARE` in the caller's transaction and returns whether the row exists. While that transaction is open, the project cannot be deleted (the delete waits, then answers `project.busy`). The types are `System.Data.Common`'s, so `Orvano.Contracts` stays free of Npgsql. It must run as the app login, before any `SET ROLE` to a project role (those roles have no rights on `projects`). Holding the project first and touching its tables second is also the delete's lock order, so the two never deadlock.

### Console

Both pages follow the Members page: TanStack Query for data, react-hook-form and zod for forms, shadcn/ui parts, tokens only.

**Projects page** (`/console/`, instance rail), as the `Projects` mockup without the health badge, the usage numbers, the update banner and the AI card:
- Header: the title "Projects" and the line "Dev and production are separate projects.", with "<n> projects on this instance." in front of it once every page is loaded. "New project" sits on the right for a developer or admin.
- Cards in the mockup's grid (four across at 1280px, fewer as the page narrows): the name as the card's one link to `/project/overview/?project=<id>`, the full ID in `mono-small` with a copy button (outside the link), and "Created <date>".
- The first 50 projects load; "Load more" shows while `next_cursor` is not `null`.
- Empty: "No projects yet." with "New project" for a developer or admin, and "Ask a developer or an admin to create one." for a viewer. Loading: skeleton cards. Error: the shared error block with "Try again".
- "New project" dialog: one `name` field with the server's rule mirrored in zod. On `201` it closes, sets `["project", id]` from the body, invalidates `["projects"]` and goes to `/project/overview/?project=<id>`. `project.name_taken` and field errors show on the field; anything else in the dialog's alert.

**Project pages**:
- `useProject(id)` reads `GET /v1/projects/{id}` (query key `["project", id]`). The guard waits for it: `404` replaces the address with `/console/`; another error shows the shared error block.
- The top bar shows the name from that query.
- `apiFetch(path, { project: id })` sends `Orvano-Project`. Every platform call passes it.

**Settings page** (`/console/project/settings/?project=<id>`):
- **General**: the name in a form with "Save" for a developer or admin (plain text for a viewer), the ID with a copy button, the created date. A saved rename sets `["project", id]` from the answer and invalidates `["projects"]`, so the top bar and the cards follow.
- **Platforms**: a table with name, type, identifier and the date added, oldest first, with "Load more". "Add platform" opens a dialog: type (three choices), name, identifier, with the hint and the placeholder following the type (`https://app.example.com`, `com.example.app`). Each row has edit (name and identifier) and remove (a confirm dialog) for a developer or admin. A `web` identifier that starts with `http://` and is not loopback shows the note "Not encrypted". Empty: "No platforms yet. Register your app's address so its pages can call this project."
- **Members**: the organization's members (name, email, role) from `GET /v1/members`, read only, 50 per page with "Load more", with the line "Members belong to the whole instance." and a link to `/members/`.
- Platform changes invalidate the project's `["platforms", id]` query.
- **Delete project**: shown to an admin only. A dialog states what is removed and that it cannot be undone, and enables "Delete project" only while the typed text equals the project's name exactly. On `204` it removes `["project", id]` and `["platforms", id]`, invalidates `["projects"]` and goes to `/console/`. `project.busy` shows "This project is in use right now. Try again in a moment."
- Dates use the formatter the Members table uses.

### API surface

All under `/v1`, tagged `management` (console, CLI and MCP only, in no SDK). Changes need `Orvano-Csrf` for a session caller (spec 0010) and accept `Idempotency-Key` and `Orvano-Dry-Run`.

| Endpoint (operation) | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/projects` (`project.create`) | POST | `name: string` (req) | `201`, `Location`, project body | developer | `400` `request.validation_failed`, `409` `project.name_taken` |
| `/projects` (`project.list`) | GET | `limit`, `cursor` | `200`, page of project bodies, newest first | viewer | `400` `page.invalid_cursor` |
| `/projects/{project_id}` (`project.get`) | GET | `project_id` | `200`, project body | viewer | `404` `project.not_found`, `400` `id.invalid`, `id.wrong_type` |
| `/projects/{project_id}` (`project.update`) | PATCH | `name: Optional<string>` | `200`, project body | developer | `404`, `409` `project.name_taken`, `400` |
| `/projects/{project_id}` (`project.delete`) | DELETE | `project_id` | `204` | admin | `404`, `409` `project.busy` |
| `/platforms` (`platform.create`) | POST | `Orvano-Project`; `type` (req), `name` (req), `identifier` (req) | `201`, `Location`, platform body | developer | `400`, `409` `platform.identifier_taken`, `409` `platform.limit_reached` |
| `/platforms` (`platform.list`) | GET | `Orvano-Project`; `limit`, `cursor` | `200`, page of platform bodies, oldest first | viewer | `400` `project.required`, `404` `project.not_found` |
| `/platforms/{platform_id}` (`platform.get`) | GET | `Orvano-Project` | `200`, platform body | viewer | `404` `platform.not_found` |
| `/platforms/{platform_id}` (`platform.update`) | PATCH | `Orvano-Project`; `name: Optional<string>`, `identifier: Optional<string>` | `200`, platform body | developer | `404`, `400`, `409` `platform.identifier_taken` |
| `/platforms/{platform_id}` (`platform.delete`) | DELETE | `Orvano-Project` | `204` | developer | `404` `platform.not_found` |

Every platform operation can also answer `400` `project.required`, `400` `id.invalid` or `id.wrong_type` for the header, and `404` `project.not_found`. Every operation can answer `401` `auth.required` and `403` `auth.role_required` or `auth.csrf_failed`.

**Project body**: `id`, `organization_id`, `name`, `created_at`, `updated_at`.

**Platform body**: `id`, `project_id`, `type`, `name`, `identifier`, `created_at`, `updated_at`.

**Errors** (new, in `ProjectsErrors`, each with a docs link to `/docs/start/projects-and-platforms/`):

| Code | Status | Title | Hint |
|---|---|---|---|
| `project.not_found` | 404 | Project not found | List the projects to find the right ID |
| `project.name_taken` | 409 | A project already has this name | Pick another name. Names are compared ignoring case |
| `project.required` | 400 | This call needs a project | Send the project's ID in the `Orvano-Project` header |
| `project.busy` | 409 | The project is in use | Something is still running in this project. Try again in a moment |
| `platform.not_found` | 404 | Platform not found | List the project's platforms to find the right ID |
| `platform.identifier_taken` | 409 | This platform is already registered | The project already has a platform of this type with this identifier |
| `platform.limit_reached` | 409 | Too many platforms | Remove a platform you no longer use. A project holds at most <n> |

### Events

Payload types in `Orvano.Wire/Events/`, registered with `AddEvents` by the owning module. Each event also writes an audit row with the same string as its action.

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `project.created` (exists) | `project.create` | `project_id`, `organization_id`, `name` | `project`; `after` `{name}` |
| `project.renamed` | `project.update` | `project_id`, `organization_id`, `name`, `previous_name` | `project`; `before` `{name}`, `after` `{name}` |
| `project.deleted` | `project.delete` | `project_id`, `organization_id`, `name` | `project`; `before` `{name, platforms: <count>}`, `after` null |
| `platform.created` | `platform.create` | `platform_id`, `project_id`, `type`, `name`, `identifier` | `platform`; `after` `{type, name, identifier}` |
| `platform.updated` | `platform.update` | `platform_id`, `project_id`, `type`, `name`, `identifier` | `platform`; changed fields only |
| `platform.deleted` | `platform.delete` | `platform_id`, `project_id`, `type`, `identifier` | `platform`; `before` `{type, name, identifier}` |
| `signing_key.created` | `auth.create_signing_key` | `signing_key_id`, `project_id`, `algorithm` | `signing_key`; `after` `{algorithm, kid}` |
| `signing_key.deleted` | `auth.forget_project` | `signing_key_id`, `project_id` | `signing_key`; `before` `{algorithm, kid}` |

Every row carries the organization and the project. `data_key.deleted` (spec 0009) is written by the key delete inside the project delete.

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| `project.create` | `id` | `ProjectId.New()` in the provisioner |
| `project.create` | `organization_id` | `ITenantContext.OrganizationId`, set from the session's membership (spec 0010) |
| `project.create`, `project.update` | `name` | The body's `name`, trimmed by `ProjectName` |
| Every change | `created_at`, `updated_at`, `occurred_at` | One `TimeProvider.GetUtcNow()` per change |
| Every change | The event's and audit row's actor | `ITenantContext.Actor`: the session's account for requests, `system` for jobs |
| `project.create`, `platform.create` | `Location` | `/v1/projects/<id>`, `/v1/platforms/<id>` from the new ID |
| `project.list`, `project.get` | Which projects are visible | `organization_id = ITenantContext.OrganizationId` |
| `project.list` | Order and cursor | `id DESC`; the cursor holds the last `id` |
| `project.renamed` | `previous_name` | The loaded row, before `Rename` |
| `project.delete` | Schema and role names | `ProjectSchema` helpers over the project ID's text (spec 0005) |
| `project.delete` | Lock wait | `Projects:DeleteLockTimeout` |
| `project.deleted` audit row | `platforms` count | The row count of the platform delete in step 3 |
| Platform endpoints | `project_id` | `ITenantContext.ProjectId`, set by `ProjectIdentifyStage` from `Orvano-Project`, only for a caller with an organization |
| `project.delete` dry run | The `platforms` count | The count in step 3, read before the dry run stops |
| CORS | `Vary: Origin` and `orvano.cors.refused` | The `Response.OnStarting` callback of the CORS stage, from the request's `Origin` and the answer's headers |
| `platform.create`, `platform.update` | `identifier` as stored | `PlatformIdentifier.TryCreate(type, body value)`; for an update the `type` is the stored row's |
| `platform.create` | The limit | `Projects:MaxPlatformsPerProject` |
| `platform.list` | Order and cursor | `id` ascending; the cursor holds the last `id` |
| CORS, real request | The project | The `Orvano-Project` header, parsed in the policy provider |
| CORS | The allowed set | `WebOriginSnapshot`, filled from `projects.list_web_origins()` |
| CORS | `Access-Control-Allow-Origin` | The request's `Origin`, echoed as sent |
| CORS | Allowed and exposed headers | `ApiHeaders.AllowedRequestHeaders`, `ApiHeaders.ExposedResponseHeaders` (spec 0006) |
| Signing key | `id` and `kid` | `SigningKeyId.New()`; `kid` is its text |
| Signing key | The key pair | `ECDsa.Create(ECCurve.NamedCurves.nistP256)` in the job |
| Signing key | `private_key` bytes | `ISecretProtector.ProtectAsync` with the project scope, purpose `auth.signing_key`, context the key's ID text |
| Signing key jobs | `project_id`, `organization_id` | The `project.created` or `project.deleted` payload |
| Console card | Name, ID, created date | `project.list`: `name`, `id`, `created_at`, the date through the Members table's formatter |
| Console header | "<n> projects" | The loaded count, shown only when `next_cursor` is `null` |
| Console, role aware controls | The caller's role | `useRole()` from the session (spec 0011) |
| Top bar | The project's name | `useProject(id)`, `GET /v1/projects/{id}` |
| Console, project calls | `Orvano-Project` | The `project` query parameter through `useProjectId()` |
| Delete dialog | The name to type | `useProject(id).name`, compared in the browser, exact |
| Settings, Members section | The rows | `GET /v1/members` (spec 0011) |

### Key invariants

- A project row, its schema, its two roles and (once made) its data key exist together or not at all. Create and delete each run in one transaction.
- After a delete commits, nothing protects a secret for that project: the Auth job holds the project row while it works, and every later module's project job does the same through `HoldAsync`.
- A platform belongs to exactly one project, never changes type, and its stored identifier is always in normal form.
- A project never has two platforms with the same type and identifier ignoring case, and never more than the limit.
- CORS never answers with `*` and never allows credentials.
- An endpoint that acts in a project carries `.RequiresProject()`; without it the header is not read.
- Whether a project exists is never told to a caller with no session.
- A project has at most one signing key, and its private half is stored only in protected form.
- Only `ProjectProvisioner.cs` uses the owner login in this feature.

### Security model

- **Who may do what**: any member reads projects and platforms. A developer or admin creates and renames projects and manages platforms. Only an admin deletes a project. Roles are organization wide (spec 0011); v1 has no role per project.
- **Tenancy**: project endpoints filter by the caller's organization. Platform rows sit behind the project wall, so a platform of another project is invisible even to a query that forgets its filter.
- **The one read across projects**: `projects.list_web_origins()` returns web origins only, is revoked from `PUBLIC`, and is named only by the CORS folder (a source scan test).
- **CORS is not a lock**: it tells browsers which pages may read answers. A request from an unknown origin still runs and is then judged by its token and by permission rules (features 18 and 29). No cookie ever travels across origins: the console session cookie is `SameSite=Strict` and host only, and CORS never allows credentials.
- **Management endpoints** have no CORS mark, so another site's page cannot preflight them, and spec 0010's `Origin` and CSRF checks still apply.
- **Delete** runs DDL (schema changing statements) on the owner login with every name built from a checked ID, never from user text.
- **The signing key**: generated in process, encrypted under the project's data key with the key's ID as context (so a row copied to another key ID or project does not open), never logged, never in an event or audit row. Deleting the project deletes the data key, which makes any copy of the private key unreadable.
- **Compliance scope**: none. A platform holds no personal data.

### Configuration required

No new environment variable and no change to `deploy/.env.example` or the AppHost. One options class, `ProjectsOptions` (section `Projects`), validated at startup:

- `Projects:MaxPlatformsPerProject`: default `100`, 1 to 1000.
- `Projects:DeleteLockTimeout`: default `00:00:05`, 1 second to 1 minute.
- `Projects:OriginsRefreshInterval`: default `00:00:30`, 1 second to 10 minutes.

### Observability

- `orvano.projects.created` and `orvano.projects.deleted` (counters), `orvano.projects.delete.duration` (histogram, seconds, tagged `outcome`: `deleted`, `busy`, `failed`), in a `ProjectsMetrics` meter.
- `orvano.cors.refused` (counter, tagged `preflight`: `true` or `false`): a request with an `Origin` on a `client` endpoint that got no allow header.
- `orvano.auth.signing_keys.created` (counter) in `AuthMetrics`.
- Logs at `Information`: project created (exists), renamed, deleted, signing key created (key ID and project ID only). A warning when the origin copy fails to refresh.

### Docs site

`/docs/start/projects-and-platforms/`: what a project is, dev and production as two projects, the three platform types with the identifier rules and the loopback port rule, what a delete removes and that it is final, and the roles. One compiled sample through `<Sample>`: `create-project.ts` (create a project, then register a web platform with `Orvano-Project`). `/docs/concepts/project-isolation/` gains a short part on deletion.

### Critical test scenarios

- Happy path (`ProjectEndpointsTests`): create, list newest first, get, rename, each with its rows, event and audit row; a name taken ignoring case; a rename to the same name writes nothing, verifies **AC-1**, **AC-2**, **AC-3**
- Delete (`ProjectDeleteTests`, with the owner that is not a superuser): after the delete the row, platforms, schema with a table in it, both roles and the data key are gone and the name is free; a failure injected after the schema drop leaves everything; a second delete is `404`, verifies **AC-4**
- Delete under load (`ProjectDeleteTests`): a transaction that holds a lock on a tenant table gives `409` `project.busy`; a dry run leaves everything, lists the event, and does not wait on that lock; a delete after the api role was granted something outside its schema still succeeds, verifies **AC-4**, **AC-5**, **AC-14**
- Races (`ProjectEndpointsTests`, `PlatformEndpointsTests`): two renames at once record the right `previous_name`; a rename or platform change whose row is deleted before its save answers `404`, verifies **AC-3**, **AC-9**
- Signing key (`SigningKeyTests`, with `PipelineTestHost`): relay, consumer, job; one key that opens with the protector and matches its public JWK; the event twice and the job twice; the repair at startup; a leak test over logs, events and audit rows, verifies **AC-6**
- Forgetting (`SigningKeyTests`): delete removes the key; a create job run after the delete makes no key and no `core.data_keys` row; a delete sent while a job holds the project waits, then is `project.busy`, verifies **AC-7**
- Resolution (`ProjectResolutionTests`): the header on a marked probe endpoint sets the project and a walled read sees only its rows; missing, malformed, wrong kind, unknown; no session gets `401` for an unknown project too, and no database read happens for it; Postgres down during the lookup answers `503`; an endpoint without the mark ignores a bad header, verifies **AC-8**
- Platforms (`PlatformEndpointsTests`): the five operations with events and audit rows; project A's platform under project B's header; duplicate ignoring case; the same origin on two projects; the limit with two creates at once, verifies **AC-9**, **AC-10**
- Identifiers (`PlatformIdentifierTests`, `WebOriginTests`, unit): a table of good and bad values per type; normal forms; default ports; loopback with and without a port; an IDN host; `Origin: null`, verifies **AC-10**, **AC-11**
- CORS (`CorsTests`, on a `client` probe endpoint): allowed and unknown origins on a real request; `Vary: Origin` on both; no `*` and no credentials header anywhere; a preflight for an origin of another project passes while its real request gets no header; a preflight to a management endpoint, and a management request with a registered origin and `Orvano-Project`, get no CORS header; `Vary: Origin` on a `401` answer; a platform change seen by the very next request, verifies **AC-11**, **AC-12**
- Auth and roles (`RoleMatrixTests`, `RoleCoverageTests`): each operation by each role, verifies **AC-13**
- Dry run and retry (`ProjectEndpointsTests`): a dry run create leaves no role or schema; the same `Idempotency-Key` twice creates one project, verifies **AC-14**
- Console (Playwright and axe, with route mocks): the Projects page in its four states and both roles; create and land on Overview; a missing project goes back to `/console/`; the top bar name; Settings with rename, platform add, edit and remove, the read only viewer, and the typed name delete, verifies **AC-15**, **AC-16**, **AC-17**
- Contract (`ContractCaseTests`, `contract export --check`): a case per endpoint and the header parameter, verifies **AC-18**
- Metrics (`MeterListener`), the docs build with its sample, the smoke test, verifies **AC-19**, **AC-20**

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 15. API keys | Its `Identify` branch sets the project from the key through `SetProject`, and decides what a key plus a different `Orvano-Project` means. Adds the API keys section to Settings. Removes its rows when `project.deleted` arrives |
| 16. Audit log | Reads the new actions and the targets `project`, `platform` and `signing_key` |
| 18. Sessions & tokens | Owns rotation, the JWKS endpoint and signing, on `auth.signing_keys` (replacing its one per project index). `kid` is the `sgk_…` ID. A project may have no key for a moment after creation, so signing runs the same creation step when it finds none. Its endpoints are the first `client` endpoints: each carries `.RequiresProject()`, and CORS then works with no further code |
| 21. Google & Apple sign in | Redirects go only to a `web` platform that is `https` or loopback; `ios` and `android` identifiers name the app callbacks |
| 29 to 31. Permissions and rows | A tenant statement that fails because its schema or role is gone answers `project.not_found`. May add a project lookup cache if profiling asks for one |
| Every module with project rows | Consumes `project.deleted` and removes its rows in a job. Any job for a project calls `IProjectDirectory.HoldAsync` first, as the app login and before any `SET ROLE` to a project role, and stops when it is `false` |
| Storage, Functions, Sites | Remove files, containers and deployments when `project.deleted` arrives |
| 67. Full CLI command set (was 36, moved by spec 0031) | `orvano projects` and `orvano platforms` over these endpoints |
| 86. Overview, and Operations | The health badge and the usage numbers on the cards; the update banner |
| MCP and the CLI agent setup | The "Connect your AI agent" card on the Projects page |
| Config as code | The `orvano.json` export on Settings; platforms in `orvano.json` |

## Build plan

Tracer Bullet: step 1 runs one thin thread from the console through the header to a walled row; each later step thickens one strand.

1. The thread: `project.create`, `project.list` and `project.get` over the provisioner; `IProjectDirectory`; `.RequiresProject()`, the two Projects stages and `SetProject`; `projects.platforms` with its wall, and `platform.create` and `platform.list` for exact `web` origins only; the contract with the header parameter; `apiFetch`'s `project` option; the Projects page with cards and "New project" landing on Overview, satisfies **AC-1**, **AC-2**, **AC-8**, **AC-15**
2. Rename and delete: `Project.Rename` and `project.update` with its row lock; `ProjectProvisioner.DeleteAsync` proven on the plain owner first, with both roles cleared, `project.busy` and the dry run that stops before the drops; `project.renamed` and `project.deleted`; the guard for a missing project, the top bar name, and the General and Delete project sections of Settings, satisfies **AC-3**, **AC-4**, **AC-5**, **AC-14**, **AC-16**
3. Platforms in full: the three types, `PlatformIdentifier` and `WebOrigin`, update and delete, the limit under the project lock, the unique index; the Platforms and Members sections of Settings, satisfies **AC-9**, **AC-10**, **AC-17**
4. CORS: `projects.list_web_origins()` and its scan test, `WebOriginSnapshot` with its refresh service, `ApiStage.Cors`, `PlatformCorsPolicyProvider` with the policy name check, the CORS mark on `client` endpoints, the `Vary` and refusal callback, `traceparent` and `tracestate`, the `client` probe endpoint, satisfies **AC-11**, **AC-12**
5. Signing key: `SigningKeyId`, `auth.signing_keys`, the `auth_projects` consumer, the three jobs, `HoldAsync`, `SigningKeyRepair`, satisfies **AC-6**, **AC-7**
6. Hardening, docs and close: `RoleMatrixTests` rows, the metrics, the contract cases, the smoke test, the docs page and sample, the amendments to earlier documents, the axe passes, satisfies **AC-13**, **AC-18**, **AC-19**, **AC-20**

## Consequences

**Positive**:
- A project is created and removed in one transaction each, so there is no half made or half deleted project to repair, and no state column to check on every request.
- The `Orvano-Project` header, the project wall on a real table and the role marks are all proven end to end by the platform endpoints, before any tenant feature depends on them.
- CORS costs one in memory lookup per request and nothing per preflight in the database.
- Later modules get two small tools, `.RequiresProject()` and `project.deleted` with `HoldAsync`, instead of inventing their own.
- The signing key exists before feature 18 needs it, inside the module that will use it.

**Negative / tradeoffs**:
- A delete cannot be undone. A mistaken delete means restoring a backup of the whole instance.
- Dropping a schema takes a lock on every table in it. A project with several thousand tables can exceed Postgres' `max_locks_per_transaction`; the delete then fails cleanly and the self hoster must raise that setting.
- A request already inside a tenant transaction for a project when its delete commits fails with a database error. Feature 29 maps it.
- No `client` endpoint exists until feature 18, so CORS is proven on a test endpoint only, and the smoke test cannot show it yet.
- A project has no signing key for a moment after it is created. Feature 18 must handle that.
- When an `auth.forget_project` job dies for good, a `signing_keys` row stays for a project that is gone. It cannot be read, because the project's data key is gone too, so it is clutter, not a leak.
- Exact origins mean every preview deployment address must be registered by hand.
- An unknown origin's request still runs. Only tokens and permission rules protect the data, which is the truth for any API, but it must be said in the docs.
- `projects.list_web_origins()` is a read across projects, a small opening in the second wall, guarded by a scan test.
- Every project scoped request costs one extra read by primary key.
- With more than one `orvano` process, a platform change reaches the others up to `Projects:OriginsRefreshInterval` later.

**Neutral**:
- `InitialProjects` and `InitialAuth` are regenerated, so dev and test databases are recreated.
- The request pipeline gains a stage 5a, and both Projects stages run at order 200.
- The console gains its first project aware data hook, which every later project page will use.

## Follow-up

- [ ] Apply the amendments under *Where this spec changes earlier documents* (build step 6), and let `/sync` add the project rule to the root `AGENTS.md`.
- [ ] Spec 0003's open box "replace the loose project id pattern in `useProjectId`" closes with build step 2.
- [ ] Decide in feature 18's spec how rotation replaces the one key per project index.
- [ ] Revisit a grace period for deletes if self hosters ask for one; it would be a new spec, because it adds a state to every project.
