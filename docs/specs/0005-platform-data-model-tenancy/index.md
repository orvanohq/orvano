# 0005. Platform data model and tenancy: typed IDs, two logins and two roles per project

**Date**: 2026-11-29
**Status**: Accepted

> Amended 2026-12-01 by [spec 0010](../0010-instance-admin-console-sign-in/index.md): the prefix registry adds `ses` (`AccountSessionId`, owner Auth); `auth.accounts` gains `email_normalized` (the unique column that carries "ignoring case"), `name`, `password_changed_at`, `created_at` and `updated_at`, and the `auth` schema adds `instance`, `account_sessions` and `sign_in_failures`; `projects.members` is built by feature 12, with `created_at` and `updated_at`; `ck_audit_events_actor` becomes `actor_type IN ('system', 'anonymous') OR actor_id IS NOT NULL`, and `AuditEntry` gains `Anonymous` (the writer then records the literal actor type `anonymous` with no actor ID or name, and never reads the tenant actor; `ActorType` is unchanged); feature 12 adds no Data Protection keys table. Until v1.0 each schema keeps exactly one baseline migration, `Initial<Schema>`: a change deletes and regenerates it, carrying its hand written SQL, and dev and test databases are recreated.

> Amended 2026-11-30 by [spec 0006](../0006-api-conventions/index.md): `OrvanoExceptionHandler` moved to `Infrastructure/Api/Errors/` and now maps every exception through the shared error pipeline; `ITenantDatabase` is scoped and its commit rolls back during a dry run; `TenantContextHolder.SetRequest` sets the request ID and client IP first; the outbox writer also marks the request's idempotency key and records dry run events. The ID errors keep their texts and gain `docs_url` and `request_id`.

> Amended 2026-11-30 by [spec 0007](../0007-contract-pipeline/index.md): `IOutboxWriter.WriteAsync<T>` takes a registered `EventDefinition<T>` in place of the type name and the `JsonTypeInfo<T>`, and refuses one that is not registered. Event types and audit actions have 2 or 3 lowercase `snake_case` parts, and digits are allowed after the first letter of a part.

> Amended 2026-12-01 by [spec 0008](../0008-event-pipeline/index.md): `core.outbox_events` gains `seq bigint` (an identity column, unique) and `resource text?`; `IOutboxWriter.WriteAsync<T>` gains `string? resource` after `projectId`; a schema also registers read only tables and the functions the app login may run; the wall convention test exempts `core.events`, `core.dead_events`, `core.jobs` and `core.schedules`; the prefix registry adds `job` and `sch`. The app login still only inserts into the outbox, so AC-14 holds unchanged.

> Amended 2026-12-01 by [spec 0009](../0009-secrets-encryption/index.md): the `core` schema gains `core.data_keys` (no project wall, the fifth table on the wall test's exempt list, guarded by a source scan); the core registration in `AddOrvanoDatabase` runs `SecretsStartup` as its step 6 startup task, on the app login.

> Amended 2026-12-01 by [spec 0011](../0011-members-roles/index.md): the prefix registry adds `inv` (`InvitationId`, kind "invitation", owner Auth); the `auth` schema adds `invitations`; `auth.accounts` gains `pending_role` (null, checked against the three roles, with a partial index); `auth.instance.account_id` becomes nullable with its foreign key on delete set null.

> Amended 2026-12-02 by [spec 0012](../0012-projects-platforms/index.md): the prefix registry adds `sgk` (`SigningKeyId`, kind "signing key", "a signing key", owner Auth). Deletion is at once and adds no column to `projects.projects`. `projects.platforms` is built (behind the project wall, with a unique index on `(project_id, type, lower(identifier))` and the function `projects.list_web_origins()`), and the `auth` schema adds `signing_keys`. The provisioner adds `DeleteAsync`, and `CreateProjectResult.Created` carries the `Project`, so a dry run answers without reading the rolled back row. `TenantContextHolder` adds `SetProject(ProjectId)`, which needs a caller already set, sets the project once and never changes the organization.

> Amended 2026-12-02 by [spec 0013](../0013-api-keys/index.md): `projects.api_keys.secret_hash` is `bytea` (the SHA-256 of the secret's text, checked to 32 bytes, unique), and the table adds `secret_hint` (the last four characters), `rolled_to_id` (the successor key, checked at the end of the statement), `created_at` and `updated_at`. It sits behind the project wall, and the function `projects.find_api_key(bytea)` is the one read of keys across projects.

> Amended 2026-12-02 by [spec 0014](../0014-audit-log/index.md): the app login holds `SELECT` and `INSERT` on `core.audit_events` (a new append only grant set, `appendOnlyTables`), so AC-14 and startup step 5 change with it. The table adds the check `ck_audit_events_diff` (a `diff` is `null` or exactly `before` and `after`, each an object or `null`), three guard triggers that refuse every update, truncate and delete for every role (a delete passes only through the trim gate, on a row older than 90 days), seven indexes, and the function `core.trim_audit_events`. `AuditDiff` moved to `Orvano.Infrastructure/Audit/` and is the one diff builder; the "Audit" item of the security model (reading and the proof against edits) is done there.

> Amended 2026-12-05 by [spec 0016](../0016-sessions-tokens/index.md): `auth.users` has a nullable `email` and adds `email_normalized` (null exactly when `email` is), `created_at` and `updated_at`, with a unique index per project on the normalized email where it is not null. The table `auth.user_sessions` and the function `auth.find_user_session(bytea)` (the one read of user sessions across projects) join it behind the project wall.

> Amended 2026-12-06 by [spec 0017](../0017-smtp-auth-emails/index.md): the prefix registry adds `eml` (`EmailId`, kind "email", "an email", owner Email). The `email` schema holds `smtp_settings` (instance data, no project wall), and `auth_templates` and `messages` behind the project wall.

> Amended 2026-12-08 by [spec 0027](../0027-user-management-labels/index.md): `auth.users` adds `blocked_at` and `last_sign_in_at` (both nullable) and the check `ck_users_labels` (at most 20 labels, no `NULL` entry, each matching `^[a-z0-9][a-z0-9_-]{0,35}$`).

> Amended 2026-12-08 by [spec 0028](../0028-tables-migrations/index.md): the prefix registry adds `mig` (`MigrationId`, kind "migration", "a migration", owner Database). Feature 30 runs only SQL Orvano writes from validated input, under the project's `owner` role through `TenantAccess.Bypass` and only from `MigrationApplier`, so the raw SQL rule holds with no new login; the raw SQL wall moves to feature 35, which must design it before any caller SQL runs. Per table grants to `prj_<s>_api` with row level security on (enabled, not forced, no policies yet), and the UUIDv7 default (`orvano_uuid_v7()` in each project schema), are done.

> Amended 2026-12-08 by [spec 0030](../0030-permission-engine-rls/index.md): `prj_<s>_owner` also serves project members' row requests, and agent tokens with the `admin` scope; `prj_<s>_api` reads and writes through the four fixed policies of spec 0030 (`orvano_read`, `orvano_create`, `orvano_update`, `orvano_delete`). Handed row 29 is done: `orvano.claims` is `{"type":"user","uid":"<uuid>","labels":[…]}` for a user and `{"type":"guest"|"agent"|"api_key"|"account"}` otherwise, set transaction local, and the functions tenant roles call live in the `orvano_rls` schema (`uid()`, `labels()`, `claims()`), owned by the owner login and ensured at every start. Every statement under a tenant role is still generated by Orvano, so the rules may trust the claims.

> Amended 2026-12-08 by [spec 0031](../0031-cli-core/index.md): the reserved secret prefixes add `orl` (the CLI login token), and now also list `orr` (spec 0016), `ore` (spec 0018) and `orc` (spec 0024).

> Amended 2026-12-08 by [spec 0033](../0033-agent-tokens/index.md): the `agt` prefix is owned by the new Ai module, and the agent token table is `ai.agent_tokens` (not `auth.agent_tokens`), with `issued_by` (the issuing account), `organization_id`, `secret_hint`, `revoked_at`, `revoked_reason`, `last_used_at`, `created_at` and `updated_at` beside `id`, `project_id`, `name`, `secret_hash`, `scopes`, `dry_run_only` and `expires_at`; it carries the project wall.

> Amended 2026-12-09 by [spec 0039](../0039-read-only-sql-console/index.md): each project gets a third role, `prj_<s>_sql`, the only project login (`LOGIN`, member of nothing, `SELECT` only, a permissive `USING (true)` read policy on each table, read only by default); `ProjectSchema`'s name check accepts `_sql`, the startup repair ensures it, and the `OwnerDataSource` allow list gains `Database/ProjectSqlLogin.cs`. The raw SQL rule gains its mechanism: SQL text Orvano did not write runs only on the project's own SQL login, which can become no role. The Follow-up "Feature 35 must design the raw SQL wall" is done.

> Amended 2026-12-12 by [spec 0061](../0061-approval-queue/index.md): the `apr` prefix (`ApprovalId`, an approval) is owned by the Ai module; its table is `ai.approvals`, behind the project wall.

> Amended 2026-12-30 by [spec 0104](../0104-first-app-fixes/index.md): step 4 has EF Core make a schema's missing history table before it migrates, so a first start logs no error here or in Postgres. The table, the order and the refusals are unchanged.

## Summary

This spec fixes the shape every later feature stores data in. Every record gets a prefixed, time ordered ID (`prj_01jf...`), each module keeps its tables in its own schema, and each project gets its own schema plus two database roles, so one project can never read another's data. The app stops using the all powerful database login for requests: it logs in as a plain second login, which is what makes row level security (the database itself filters rows per caller) a real second wall. For building, this means the ID types in `Orvano.Wire`, the first EF Core setup and startup migrator, the first module (`Projects`) with a project provisioner, a tenant transaction helper, and the outbox and audit writers.

## Requirements

**User stories**:
- As a self hoster, I want every project walled off inside Postgres itself, so that a bug in one query cannot leak another project's data.
- As a developer or a coding agent calling the API, I want IDs that say what they are, so that a mixed up ID fails with an error I can fix from the hint alone.
- As a contributor building features 8 to 37, I want one settled model, one way to open a database transaction for a project and one way to write events and audit records, so that I only add my own tables.
- As a self hoster restoring a backup onto a new server, I want Orvano to rebuild its database roles by itself, so that a restore is not a manual repair job.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: Every ID type renders as `<prefix>_<26 characters>`, where the 26 characters are the lowercase Crockford base32 form of a UUIDv7. Parsing the text gives back the same value. Two IDs created at least one millisecond apart sort in creation order, both as text and as Postgres `uuid`.
- **AC-2**: `Orvano.Wire` holds exactly the thirteen ID types in the prefix table below (eleven at first; spec 0008 added `job` and `sch`). A test fails when two types share a prefix or when a prefix equals a reserved secret prefix (`ork`, `ora`).
- **AC-3**: On an endpoint that expects a project ID, a well formed ID of another kind returns `400` problem+json with `code` `id.wrong_type`, a `detail` that names the expected kind and the kind received, and a `hint`. A value that is not a valid ID returns `400` with `code` `id.invalid`. The response never repeats more of the sent value than its prefix, and a value that starts with a secret prefix is never repeated at all. Any other binding failure (a bad number, a missing value) returns problem+json with its own `4xx` status, never `500`.
- **AC-4**: IDs travel in JSON as the prefixed string, through the source generated JSON context in `Orvano.Wire`, and are stored in Postgres as `uuid`. `dotnet publish cli/Orvano.Cli -c Release -r <rid>` still succeeds with no trim or AOT warning.
- **AC-5**: After startup on an empty database, the schemas `core` and `projects` exist with the tables `core.outbox_events`, `core.audit_events`, `projects.organizations` and `projects.projects`. Every table and column name is snake_case, every ID column is `uuid`, and each schema holds its own `__ef_migrations_history` table.
- **AC-6**: After startup, a second login named `<owner login>_app` exists. It is not a superuser, cannot create roles or databases and has no `BYPASSRLS`. The owner login is used only by the startup steps and the project provisioner; every other query uses the app login. A test fails when a source file outside the allow list (under *Database logins and startup*) mentions `OwnerDataSource`. No new required setting exists: `deploy/compose.yaml`, `deploy/.env.example` and the AppHost are unchanged.
- **AC-7**: Startup and the whole integration suite pass when the owner login is not a superuser (a role with `CREATEROLE` that owns the database).
- **AC-8**: Startup runs these steps in order while holding one Postgres advisory lock: ensure the app login, harden the database, migrate `core`, migrate each module in registration order, apply grants, repair every project's roles. Only then do other hosted services start. Running startup twice changes nothing, and two hosts starting at the same moment do not collide.
- **AC-9**: When Postgres is unreachable at start, the process stays up, `/healthz` returns `200` and `/readyz` returns `503`. Once Postgres answers, the startup steps finish with no restart and `/readyz` returns `200`. A startup failure that is not a connection problem (a failed migration, a missing privilege, a wrong owner password, a missing database) logs the cause at `Critical` and stops the process with exit code `1`. Until startup finishes, the provisioner and the tenant transaction refuse to run with `DatabaseNotReady`.
- **AC-10**: Creating a project commits in one transaction: the `projects.projects` row, the roles `prj_<id>_owner` and `prj_<id>_api` (no login, no inherit), the schema `prj_<id>`, one `project.created` row in `core.outbox_events` and one `project.created` row in `core.audit_events`. When any step fails, none of them exist afterwards. A second project with the same name in the same organization, ignoring case, is refused and creates nothing.
- **AC-11**: Inside a tenant transaction for project A, under either of A's roles: any read or write in project B's schema fails with a permission error; any read of a table in `core`, `projects` or another module schema fails with a permission error; nothing can be created in `public`. A's `api` role cannot create a table in A's schema; A's `owner` role can.
- **AC-12**: A tenant transaction sets the role, `orvano.project_id`, `orvano.claims`, a `search_path` of the project's schema only, a statement timeout (15 seconds under rules, 60 seconds under bypass) and a lock timeout (5 seconds). All of them are gone from the pooled connection after commit or rollback. A statement that runs past its timeout is cancelled. (Amended 2026-12-31: by Postgres. Tenant SQL is made by `TenantTransaction.Command`, whose client timeout is 5 seconds longer, since Npgsql's own default of 30 seconds would come first.)
- **AC-13**: A table with a `project_id` column that the app login may read, update or delete has row level security on, with the `project_wall` policy. With project A set for the transaction, only A's rows are visible and changeable, and inserting a row for B fails. With no project set, every write and every read of a table that holds rows fails with an error that says so (an empty table may answer with zero rows, because Postgres need not check the policy when there is nothing to scan). A single row `SaveChanges` through EF Core is walled like any other write. A convention test reads the Postgres catalog and fails for any such table without the policy or without an index that leads with `project_id`.
- **AC-14**: The outbox writer and the audit writer refuse to write without the caller's open transaction, and their rows commit or roll back with it. The app login can insert into `core.outbox_events` and `core.audit_events` but cannot select, update, delete or truncate them. A tenant role cannot touch them directly, yet inside a tenant transaction both writers still work, and the transaction is back under the tenant role afterwards.
- **AC-15**: After the app login and every project role are dropped (as after a restore onto a fresh Postgres), the next startup creates them again with the same attributes, memberships and grants, tables inside each project schema belong to that project's `owner` role again, and tenant transactions work.
- **AC-16**: The derived password of the app login and its verifier never appear in a log line or an error, at any log level including `Debug`. The SQL that sets the password carries a `SCRAM-SHA-256` verifier, never the plain password, and is sent only when the app login is missing or cannot log in with the derived password. An owner connection string with no password stops startup with an error that names `ConnectionStrings:orvano`.
- **AC-17**: The docs site gains `/docs/concepts/ids/` and `/docs/concepts/project-isolation/`. The IDs page shows the prefix table, both error codes and one compiled sample through `<Sample>`. `deploy/README.md` says the second login exists and needs no setting.

## Decision

**Chosen option**: Option 1: walls inside Postgres (typed IDs, two logins, two roles and one schema per project)

Orvano keeps projects apart in the database itself: the app runs as a plain login, each project owns a schema reached only through its own two roles, platform tables with a `project_id` carry a row level security policy, and every ID carries its type in a prefix.

**Implementation skills**: `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) · `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`)

Where this spec and the `postgresql-best-practices` skill differ, this spec wins: no `FORCE ROW LEVEL SECURITY` on platform tables (the owner login must pass the wall to migrate and repair), and the project setting is read without `missing_ok`, so a missing project is a loud error.

Calls made while writing, each with its runner up:

- **Where the project setting is applied for EF Core**: an EF Core transaction interceptor, with `AutoTransactionBehavior.Always` so every `SaveChanges` opens a transaction. Runner up: a base repository that every module must remember to use.
- **Repairing roles on a plain owner**: `CREATE ROLE` lists every attribute; a repair only sets `LOGIN` or `NOLOGIN`, `NOINHERIT` and the password, and checks the rest in `pg_roles`. Runner up: a full `ALTER ROLE`, which Postgres 16 and later refuse to a non superuser.
- **Provisioner data access**: raw Npgsql on an owner connection, like the writers. Runner up: `ProjectsDbContext` on the owner connection, which mixes two logins in one context.
- **Policy without `FORCE`**: the owner login passes the wall; the app login never owns a table. Runner up: `FORCE` plus a bypass setting, which is one more thing that could be set by mistake.
- **Grants are derived state**: startup applies them after migrations every time; migrations never name a role. Runner up: grants inside each migration, which break on a restore and on a renamed login.
- **App login password**: HKDF over the owner password, sent to Postgres as a SCRAM verifier. Runner up: a random password stored in the database, which the app could not read before logging in.
- **Tenant schema owner**: the owner login owns the schema; the project `owner` role gets `USAGE` and `CREATE`. Runner up: the project role owns its schema, which lets it rename or drop the schema.
- **No default table rights for the `api` role**: feature 30 grants per table together with turning row level security on. Runner up: default privileges now, which would expose any table created before its policy.
- **Provisioning**: one transaction on the owner connection, no intermediate state. Runner up: a `provisioning` status and a background job, which adds states for no gain while DDL (schema changing statements) is transactional in Postgres.
- **Unset context**: reading the actor from an unset `ITenantContext` throws. Runner up: default to `system`, which would hide a missing sign in check.
- **Project name**: unique inside an organization ignoring case; no slug. Runner up: a slug, which the design spec does not list.
- **Audit `diff` shape**: `{"before": ..., "after": ...}` with changed fields only. Runner up: free form JSON per feature, which the audit page could not render in one way.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Projects and files this feature creates or changes

| Path | What it is |
|---|---|
| `server/src/Orvano.Wire/Ids/` | The TypeID codec, `IOrvanoId<TSelf>`, the thirteen ID types, the parse failure type, the JSON converter |
| `server/src/Orvano.Wire/Actor.cs`, `Events/ProjectCreated.cs`, `OrvanoJsonContext.cs` | Actor and actor type, the first event payload, the source generated JSON context (snake_case, lowercase) |
| `server/src/Orvano.Contracts/ITenantContext.cs` | Who is calling and for which organization and project |
| `server/src/Orvano.Infrastructure/Orvano.Infrastructure.csproj` | Gains `<FrameworkReference Include="Microsoft.AspNetCore.App" />` for the exception handler (spec 0001 allows it) and the EF Core packages |
| `server/src/Orvano.Infrastructure/Database/` | `OwnerDataSource`, the app login derivation, the bootstrap service, its readiness check and ready signal, `AddOrvanoDbContext`, the ID value converters, the project wall interceptor and migration helper, `ITenantDatabase` |
| `server/src/Orvano.Infrastructure/Core/` | `CoreDbContext` (schema `core`), its migrations and design time factory, the outbox writer and the audit writer |
| `server/src/Orvano.Infrastructure/Api/Errors/` | `OrvanoExceptionHandler` (moved here by spec 0006): turns ID binding failures, and since spec 0006 every other exception, into problem+json |
| `server/src/Modules/Orvano.Modules.Projects/` | The first module: `ProjectsDbContext` (schema `projects`) and its design time factory, `Organization` and `Project` aggregates, the project provisioner, the startup repair task. Two public entry points; it maps no endpoint yet |
| `server/src/Orvano.Host/Program.cs` | Registers the module, the bootstrap, `AddProblemDetails` and `UseExceptionHandler`; the unkeyed `NpgsqlDataSource` becomes the app login; returns `Environment.ExitCode` |
| `server/tests/Orvano.UnitTests/` | New. ID codec, registry, name rules, derivation |
| `server/tests/Orvano.IntegrationTests/` | The fixture gains an owner that is not a superuser; isolation, wall, writer, startup and restore tests |
| `server/tests/Orvano.ArchitectureTests/` | The `OwnerDataSource` allow list test |
| `Directory.Packages.props`, `.config/dotnet-tools.json`, `Orvano.slnx` | EF Core 10 packages, `dotnet-ef`, the new projects |
| `website/src/content/docs/docs/concepts/`, `website/samples/typescript/parse-id.ts` | Two docs pages and one sample |
| `deploy/README.md` | A short note on the second login |

### IDs

**Format.** `<prefix>_<suffix>`. The prefix is three lowercase letters. The suffix is 26 characters from the alphabet `0123456789abcdefghjkmnpqrstvwxyz` (Crockford base32), holding the 128 bits of the UUID in big endian order with two zero bits in front, so the first character is `0` to `7`. This is the TypeID format. Parsing is strict: exact length, lowercase only, no trimming.

**Creation.** The app creates every ID with `Guid.CreateVersion7()`. No table has a database default for `id`.

**Prefix registry** (the only place a prefix is decided):

| Prefix | Type in `Orvano.Wire` | `Kind` | `KindWithArticle` | Owner |
|---|---|---|---|---|
| `org` | `OrganizationId` | organization | an organization | Projects |
| `acc` | `AccountId` | account | an account | Auth |
| `mem` | `MemberId` | member | a member | Projects |
| `ses` | `AccountSessionId` | account session | an account session | Auth (spec 0010) |
| `prj` | `ProjectId` | project | a project | Projects |
| `plt` | `PlatformId` | platform | a platform | Projects |
| `key` | `ApiKeyId` | API key | an API key | Projects |
| `agt` | `AgentTokenId` | agent token | an agent token | Auth |
| `usr` | `UserId` | user | a user | Auth |
| `aud` | `AuditEventId` | audit event | an audit event | Infrastructure |
| `eml` | `EmailId` | email | an email | Email (spec 0017) |
| `evt` | `EventId` | event | an event | Infrastructure |
| `req` | `RequestId` | request | a request | feature 8 |
| `job` | `JobId` | job | a job | Infrastructure (spec 0008) |
| `sch` | `ScheduleId` | schedule | a schedule | Infrastructure (spec 0008) |
| `mig` | `MigrationId` | migration | a migration | Database (spec 0028) |

Reserved secret prefixes, never used for an ID: `ork` (API key secret), `ora` (agent token secret), `orr` (refresh token, spec 0016), `ore` (email token, spec 0018), `orc` (console password reset token, spec 0024) and `orl` (CLI login token, spec 0031). A key or token has both a row ID you can show and revoke by, and a secret that is shown once.

**Shape in code.** Each type is a `readonly record struct` over a `Guid` that implements `IOrvanoId<TSelf>` (static `Prefix`, static `Kind`, static `KindWithArticle`, `Value`, `New()`, `From(Guid)`) and `ISpanParsable<TSelf>`. One static `OrvanoId` class holds the codec and `TryParse<T>(text, out T id, out IdParseError error)`. The all zero value is never valid: `From`, parsing, the JSON converter and the EF Core converter all reject it. `Orvano.Wire` stays free of packages, so the codec is hand written.

**Parse failures.** `IdParseError` carries `Failure` (`Invalid` or `WrongType`), the expected prefix and kind, and the prefix and kind found (when known). The rule: a well formed ID whose prefix is another prefix in the registry is `WrongType`; everything else is `Invalid`.

**The two errors** (`400`, `application/problem+json`; spec 0006 added `docs_url` and `request_id` to every problem, shown below):

```json
{
  "type": "https://orvano.dev/errors/id.wrong_type",
  "title": "Wrong kind of ID",
  "status": 400,
  "code": "id.wrong_type",
  "detail": "Expected a project ID (prj_...) in 'project_id', got an API key ID (key_...).",
  "hint": "Send the ID that starts with prj_.",
  "docs_url": "https://orvano.dev/docs/api/errors/#id.wrong_type",
  "request_id": "req_01jf3m9x8y7w6v5t4s3r2q1p0n"
}
```

- `id.invalid`: `title` "Invalid ID", `detail` "The value in '<parameter>' is not a valid <kind> ID.", `hint` "A <kind> ID is <prefix>_ followed by 26 lowercase letters and digits."
- A value that starts with `ork_` or `ora_` gets `id.invalid` with the `hint` "This looks like a secret, not an ID. Never send a key or token where an ID belongs."

- `<parameter>` is the wire name: the name in the route template or the query string (snake_case, as feature 8 requires), not the C# parameter name.
- The `detail` of `id.wrong_type` uses `KindWithArticle` for both kinds. `id.invalid` uses `Kind`.

**Binding.** Route and query parameters are typed as the ID struct and bind through `TryParse`. The error path:
- `Program.cs` calls `AddProblemDetails()`, registers `OrvanoExceptionHandler` with `AddExceptionHandler`, calls `UseExceptionHandler()` first in the pipeline, and sets `RouteHandlerOptions.ThrowOnBadRequest = true` in every environment. Since spec 0006, `AddOrvanoApi` and `UseOrvanoApi` do all four, and the exception handler is stage 3 of its pipeline.
- `OrvanoExceptionHandler` (an `IExceptionHandler`) handles `BadHttpRequestException`. The exception middleware clears the endpoint and route values before handlers run, so it reads them from `IExceptionHandlerFeature.Endpoint` and `RouteValues`. It finds the parameters whose type implements `IOrvanoId` through the endpoint's `IParameterBindingMetadata`, reads each raw value from the route values or the query string, and parses it again with `OrvanoId.TryParse`. The first one that fails gets the body above.
- Any other `BadHttpRequestException` became a plain problem+json with the exception's `StatusCode` and the `code` `request.invalid`. Spec 0006 replaced this: each status has its own code (`request.timeout`, `request.too_large`, `request.unsupported_media_type`, else `request.invalid`), and a JSON body failure is explained field by field.
- The exception's message holds the raw value, so nothing logs it. Keep the .NET default that skips the middleware's error log when a handler handles the exception.
- Feature 7 has no public endpoint, so the integration test maps a test only endpoint. A bad ID inside a JSON body makes the converter throw `JsonException`; spec 0006 maps it as `request.validation_failed` with an `invalid_type` entry for that field.

**SQL helper.** `core.typeid(prefix text, id uuid) returns text` prints the prefixed form for debugging in `psql`. It is tested against the C# codec with fixed vectors.

### Schemas and naming

| Module or library | Schema |
|---|---|
| `Orvano.Infrastructure` | `core` |
| Projects | `projects` |
| Auth | `auth` |
| Database | `db_meta` |
| Storage, Realtime, Functions, Webhooks, Sites, Email, Ai | `storage`, `realtime`, `functions`, `webhooks`, `sites`, `email`, `ai` |
| One project | `prj_<suffix>` (the project ID's own text) |

- Orvano needs a database of its own. `public` is not used, and no module may create a schema whose name starts with `prj_`.
- Tables are plural snake_case (`api_keys`). Columns are snake_case. The key is `id`. A link is `<entity>_id`. Times end in `_at` and are `timestamptz` in UTC, set by the app from `TimeProvider`.
- Names come from `EFCore.NamingConventions` (`UseSnakeCaseNamingConvention`). The migrations history table is `__ef_migrations_history` in each schema.
- A link inside one module is a real foreign key. A link across modules is an ID column with no foreign key.

### Data model

**Built in feature 7** (`?` marks a column that may be null):

| Table | Columns | Rules |
|---|---|---|
| `projects.organizations` | `id uuid` PK, `name text`, `slug text`, `created_at`, `updated_at` | `name` is 1 to 63 characters after trimming. `slug` is unique, 3 to 40 characters, lowercase letters, digits and `-`, starting and ending with a letter or digit |
| `projects.projects` | `id uuid` PK, `organization_id uuid` FK to `organizations` (many projects to one organization, delete restricted), `name text`, `created_at`, `updated_at` | `name` is 1 to 63 characters after trimming, with no control characters. Unique index `ix_projects_organization_id_lower_name` on `(organization_id, lower(name))`, written with `migrationBuilder.Sql` because EF Core cannot model an expression index (EF Core does not track it) |
| `core.outbox_events` | `id uuid` PK, `type text`, `organization_id uuid?`, `project_id uuid?`, `actor_type text`, `actor_id uuid?`, `payload jsonb`, `occurred_at timestamptz`, `resource text?`, `seq bigint` (spec 0008) | The envelope is fixed here. `actor_id` is null only when `actor_type` is `system` (check constraint). `seq` is an identity column with a unique index, the relay's write order; `resource` matches `^[a-z0-9_-]{1,63}$` when set (check constraint) (spec 0008) |
| `core.data_keys` | `id uuid` PK, `project_id uuid?` (null is the instance key), `wrapped_key bytea` (61 bytes), `master_key_id text`, `created_at timestamptz`, `rewrapped_at timestamptz?` (spec 0009) | Unique on `project_id` with `NULLS NOT DISTINCT`. No project wall and no foreign key; only the `Secrets` folder names it |
| `core.audit_events` | `id uuid` PK, `organization_id uuid?`, `project_id uuid?`, `actor_type text`, `actor_id uuid?`, `actor_name text?`, `action text`, `target_type text`, `target_id text?`, `diff jsonb?`, `ip inet?`, `request_id uuid?`, `occurred_at timestamptz` | Same actor check. `target_id` is text because a target may be a prefixed ID or a name such as a table |

- `actor_type` is one of `system`, `account`, `user`, `api_key`, `agent`. The C# `ActorType` enum maps to these strings, in JSON and in the database, through a snake_case lowercase converter.
- Tests seed an organization with a raw insert on an owner connection, through a test helper. In the product, feature 12 creates it.
- Event `type` and audit `action` are lowercase `<noun>.<past tense verb>`, with an optional middle part: `project.created`, `db.row.created`. Each part is `snake_case` and starts with a letter (`^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,2}$`, spec 0007). The same fact uses the same string in both tables.
- Audit `diff` is `{"before": <object or null>, "after": <object or null>}` with changed fields only. A secret never goes into `diff` or `payload`.
- Projects have no `status` column. Feature 14 designs deletion and adds what it needs.

**The target model, built by later features against this spec.** A later feature may add columns and indexes. It may not change an ID prefix, a key, or the schema a table lives in without a new spec.

| Table | Feature | Columns fixed here |
|---|---|---|
| `projects.members` | 13 | `id` (`mem`), `organization_id` FK, `account_id` (ID only, no foreign key), `role` (`admin`, `developer`, `viewer`). One row per organization and account |
| `projects.platforms` | 14 | `id` (`plt`), `project_id` FK, `type`, `name`, `identifier` (origin or bundle id). Project wall |
| `projects.api_keys` | 15 | `id` (`key`), `project_id` FK, `name`, `secret_hash`, `scopes text[]`, `expires_at?`, `revoked_at?`, `last_used_at?`. Project wall |
| `auth.accounts` | 12 | `id` (`acc`), `email` (unique, ignoring case), `password_hash`. Instance level, the people who use the console |
| `auth.agent_tokens` | later | `id` (`agt`), `project_id`, `account_id` (the issuing person), `name`, `secret_hash`, `scopes text[]`, `dry_run_only`, `expires_at`. Project wall |
| `auth.users` | 18 | `id` (`usr`), `project_id`, `email`, `labels text[]`. The end users of one project. Project wall |

First run (feature 12) creates exactly one organization. Version 1 has no API to create another. An `admin` member of that organization is the instance admin.

**State transitions**: none in this feature. A project exists or it does not.

### Database logins and startup

**Two logins.**

| Login | Name | Used for | Attributes |
|---|---|---|---|
| Owner | The user in `ConnectionStrings:orvano` | Startup steps, the project provisioner | Whatever the self hoster gave it. Needs to own the database and hold `CREATEROLE` (or be a superuser, as in the bundled Postgres) |
| App | `<owner user>_app`, or `Database:RuntimeRole` when set | Every request, the worker, tenant transactions | `LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT` |

- **Password of the app login**: the lowercase hex of `HKDF.DeriveKey(SHA256, ikm: UTF8(owner password), outputLength: 32, salt: UTF8("orvano/db/runtime-login/v1"), info: UTF8(app login name))`.
- **Ensuring it** (step 2 below):
  1. Read the role from `pg_roles`.
  2. Missing: `CREATE ROLE "<app>" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT PASSWORD '<verifier>'`.
  3. Present: if it is a superuser or has `BYPASSRLS`, `REPLICATION`, `CREATEROLE` or `CREATEDB`, stop startup naming the attribute (Postgres 16 and later refuse a non superuser that tries to change these, even to turn them off). Otherwise send `ALTER ROLE "<app>" LOGIN NOINHERIT` only when one of those two differs.
  4. Try to open a connection as the app login with the derived password. Only when that fails with `28P01` send `ALTER ROLE "<app>" PASSWORD '<verifier>'`, then try once more. A second failure is fatal.
- **The verifier**: `SCRAM-SHA-256$4096:<salt>$<StoredKey>:<ServerKey>`, computed in the app from a random 16 byte salt, each part in standard base64. The plain password never appears in SQL. Statements that carry a verifier go through a separate `NpgsqlDataSource` on the owner login built with `NullLoggerFactory`, so Npgsql's `Debug` command log never sees them.
- **Checks that stop startup**: the owner connection string has no password; the app login name does not match `^[a-z_][a-z0-9_]{0,62}$`; the app login equals the owner login; the app login holds an attribute named in the ensure step; the connection string sets `No Reset On Close`.
- **Data sources**: `OwnerDataSource` wraps a small pool (`Database:OwnerMaxPoolSize`, default 3). (Amended 2026-12-31: a project delete and a database delete use a second pool of the same size, whose connections set `lock_timeout` when they open and have no command timeout, so the lock timeout settings hold above Npgsql's 30 seconds.) The plain `NpgsqlDataSource` in DI is the app login, built from the same connection string with the user and password replaced. `/readyz` therefore proves the app login works.
- **Allow list for `OwnerDataSource`** (the architecture test checks it): `Database/OwnerDataSource.cs`, `Database/DatabaseServiceCollectionExtensions.cs`, `Database/DatabaseBootstrapService.cs`, `Database/AppLoginEnsurer.cs`, `Database/MigrationRunner.cs` (all under `Orvano.Infrastructure`), `ProjectProvisioner.cs` in the Projects module, the integration test helpers, and the architecture test itself.

**Startup steps** (`DatabaseBootstrapService`, a `BackgroundService` registered first; this extends module rule 3 of spec 0001):

1. Open an owner connection and take `pg_advisory_lock(87215053033039)` (the bytes of `ORVANO`).
2. Ensure the app login, as above.
3. Harden: `REVOKE ALL ON DATABASE <db> FROM PUBLIC`, `GRANT CONNECT ON DATABASE <db> TO <app>`, `REVOKE ALL ON SCHEMA public FROM PUBLIC`.
4. Migrate `core`, then each module in registration order, with EF Core on the owner connection.
5. Apply grants. For every registered schema: `GRANT USAGE` to the app login; for each table except the migrations history table, revoke everything from the app login and grant the wanted set in one transaction. The default set is `SELECT, INSERT, UPDATE, DELETE`. A table declared insert only gets `INSERT`. Feature 7 declares `core.outbox_events` and `core.audit_events` insert only. A table declared read only gets `SELECT`, and each declared function gets `GRANT EXECUTE` (spec 0008: `core.events` and `core.event_log_state` read only, the functions `core.relay_outbox` and `core.trim_events`, which their migrations revoke from `PUBLIC`).
6. Run each module's startup database task. The core schema runs `SecretsStartup` (spec 0009), which refuses to start when a data key is wrapped by a master key the process does not have. The Projects module runs the provisioner's ensure step for every row in `projects.projects`.
7. Release the lock, mark the database ready, and let other hosted services start.

- **Registering a context**: `AddOrvanoDbContext<TContext>(string schema, IReadOnlyList<string>? insertOnlyTables = null, Func<IServiceProvider, CancellationToken, Task>? startupTask = null, IReadOnlyList<string>? readOnlyTables = null, IReadOnlyList<string>? functions = null)` (the last two from spec 0008). It registers the context against the app login (`UseNpgsql` with the schema's own migrations history table, `UseSnakeCaseNamingConvention`, the ID converters, the project wall interceptor, `AutoTransactionBehavior.Always`), and records the schema for steps 4 to 6 in registration order. DbContext pooling is not allowed, because the interceptor reads the scoped `ITenantContext`. A startup task opens its own owner connection from `OwnerDataSource`.
- **Order**: `CoreDbContext` is registered by `AddOrvanoDatabase`, which `Program.cs` calls before any module, so `core` always migrates first.
- **Migrating**: `MigrationRunner` builds each context with the owner connection for step 4 only. Migrations never name a role, so they survive a renamed login and a restore. EF Core refusing to migrate because the model has changes with no migration is fatal, as intended.
- **Design time**: each DbContext has an `IDesignTimeDbContextFactory` with a placeholder connection string, so `dotnet ef` never starts the host.
- **Retry or stop**: a connection problem in any step is retried with backoff (1 second, doubling, capped at 30 seconds) from step 1. A connection problem is an `NpgsqlException` with `IsTransient`, a `SocketException`, or a `PostgresException` with SQLSTATE class `08`, `57P01` or `57P03` (the server is starting up, normal on the first boot of the Postgres image). Everything else is fatal, including `28P01` (wrong owner password) and `3D000` (no such database): the service logs at `Critical`, sets `Environment.ExitCode = 1` and calls `StopApplication`. `Program.cs` returns `Environment.ExitCode` after `RunAsync`.
- **Ready signal**: one `DatabaseReadiness` singleton completes after step 7. The readiness check `database-bootstrap`, tagged `ready`, is unhealthy until then. Other hosted services await it. `ProjectProvisioner` and `ITenantDatabase` check it and throw `DatabaseNotReady` at once when it is not complete (a later feature turns that into a `503`).

### One project: schema and roles

For project `prj_<s>`, with every name built only from the ID's text and checked against `^prj_[0-9a-hjkmnp-tv-z]{26}(_owner|_api)?$` before use:

```sql
CREATE ROLE "prj_<s>_owner" NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
CREATE ROLE "prj_<s>_api"   NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
GRANT "prj_<s>_owner", "prj_<s>_api" TO "<app login>" WITH INHERIT FALSE, SET TRUE;
GRANT "prj_<s>_owner" TO CURRENT_USER WITH INHERIT FALSE, SET TRUE;  -- lets a plain owner login repair ownership
CREATE SCHEMA "prj_<s>";                                             -- owned by the owner login
GRANT USAGE, CREATE ON SCHEMA "prj_<s>" TO "prj_<s>_owner";
GRANT USAGE ON SCHEMA "prj_<s>" TO "prj_<s>_api";
```

| Role | Serves | Can do |
|---|---|---|
| `prj_<s>_owner` | Migrations, and callers that bypass permission rules (server keys, the `admin` scope) | Create tables in its schema and own them, so row level security does not apply to it there |
| `prj_<s>_api` | Callers that obey rules (end users, guests, agent tokens) | Nothing yet. Feature 30 grants row access per table together with turning row level security on |

**The provisioner** (internal to the Projects module, raw Npgsql on an `OwnerDataSource` connection, all SQL schema qualified):
- `CreateAsync(organizationId, name)`: validates the name, makes the ID, then in one transaction inserts the row, runs the statements above, writes the outbox event and the audit event, and commits. It returns the new `ProjectId`, or `ProjectNameTaken` (SQLSTATE `23505` on `ix_projects_organization_id_lower_name`) or `OrganizationNotFound` (SQLSTATE `23503`).
- `EnsureAsync(projectId)`: the same statements, each safe to repeat. A missing role is created with the full attribute list. A present role is checked in `pg_roles`: `ALTER ROLE` sets only `NOLOGIN` and `NOINHERIT` when they differ, and any of `SUPERUSER`, `BYPASSRLS`, `REPLICATION`, `CREATEROLE`, `CREATEDB` stops startup naming the role. Grants are repeated as they are; the schema uses `IF NOT EXISTS`. It also gives every table and sequence in the schema that is not owned by `prj_<s>_owner` back to that role. It writes no event.

### Tenant transaction

`ITenantDatabase.BeginAsync(ProjectId project, TenantAccess access, string? claimsJson, CancellationToken)` in `Orvano.Infrastructure` opens a connection from the app login's pool, begins a transaction and sends one statement:

```sql
SELECT set_config('orvano.project_id', $1, true),
       set_config('orvano.claims',     $2, true),
       set_config('search_path',       $3, true),
       set_config('statement_timeout', $4, true),
       set_config('lock_timeout',      $5, true),
       set_config('role',              $6, true);
```

- `ITenantDatabase` is scoped (spec 0006), so its transactions know whether the request is a dry run; `CommitAsync` rolls back instead of committing during one.
- `TenantAccess.Rules` picks `prj_<s>_api` and the rules timeout. `TenantAccess.Bypass` picks `prj_<s>_owner` and the bypass timeout.
- It returns a `TenantTransaction` with the `NpgsqlConnection`, the `NpgsqlTransaction`, `CommitAsync` and `RunAsPlatformAsync(callback)`. The last one sets the role to `none` (the app login) and `search_path` to `pg_catalog`, runs the callback, then sets the tenant role and the project's `search_path` again. This is how the outbox and audit writers work inside a tenant transaction, so no tenant role ever gets insert rights on `core`. Resetting `search_path` stops a function or operator that the project's `owner` role created in its schema from running as the app login. When the callback throws, the transaction can only be rolled back.
- A project whose roles do not exist fails with `ProjectNotProvisioned`: the statement above raises SQLSTATE `22023` when the role is missing, and `BeginAsync` maps it.
- Feature 7 has no caller besides tests. Features 29 to 31 are the first real users and define the shape of `orvano.claims`.

### The second wall on platform tables

A project scoped platform table is one with a `project_id` column that the app login may read, update or delete.

```sql
CREATE FUNCTION core.current_project_id() RETURNS uuid LANGUAGE plpgsql STABLE
  SET search_path = pg_catalog AS $$
DECLARE v text := current_setting('orvano.project_id', true);
BEGIN
  IF v IS NULL OR v = '' THEN
    RAISE EXCEPTION 'orvano.project_id is not set for this transaction' USING ERRCODE = 'OR001';
  END IF;
  RETURN v::uuid;
END $$;

ALTER TABLE <schema>.<table> ENABLE ROW LEVEL SECURITY;
CREATE POLICY project_wall ON <schema>.<table>
  USING      (project_id = (SELECT core.current_project_id()))
  WITH CHECK (project_id = (SELECT core.current_project_id()));
```

- A migration calls `migrationBuilder.EnableProjectWall(schema, table)` from `Orvano.Infrastructure`, which emits the two statements. The `(SELECT ...)` form makes Postgres work the value out once per query.
- Every such table has an index that leads with `project_id`.
- **In EF Core**, a transaction interceptor registered by `AddOrvanoDbContext` runs `SELECT set_config('orvano.project_id', $1, true)` whenever a transaction starts or is attached and `ITenantContext.ProjectId` has a value. EF Core 7 and later open no transaction for a `SaveChanges` that sends one batch, so `AddOrvanoDbContext` sets `AutoTransactionBehavior.Always`; every `SaveChanges` then opens one and the interceptor fires. A read of a project scoped table must sit inside a transaction; outside one it fails with `OR001` once the table holds rows.
- Tables that are not project scoped (`organizations`, `projects`, `accounts`, `members`) have no policy.
- No table of this kind exists in feature 7, so the integration test builds a probe table with the same helper to prove the behaviour, and the convention test starts with an empty exempt list. Spec 0008 adds exactly four exempt tables, because the pipeline worker reads every project: `core.events`, `core.dead_events`, `core.jobs` and `core.schedules`. In return a source scan test allows only the pipeline folders to name them. Spec 0009 adds a fifth, `core.data_keys`, because the instance key has no project and the rewrap job reads every project; only the `Secrets` folder may name it.

### Outbox and audit writers

Both live in `Orvano.Infrastructure`, insert with plain Npgsql on the caller's connection, and throw `InvalidOperationException` when the transaction is missing or belongs to another connection. Each sends one schema qualified, parameterized plain `INSERT` with no `RETURNING` and no `ON CONFLICT`, because the app login cannot read these tables and both need `SELECT`.

- `IOutboxWriter.WriteAsync<T>(connection, transaction, EventDefinition<T> definition, organizationId?, projectId?, string? resource, payload, occurredAt, ct)`. The definition carries the type and the `JsonTypeInfo<T>`. A module registers its definitions with `AddEvents`, and the writer throws `InvalidOperationException` for one that is not registered (spec 0007). It requires a `resource` exactly when the definition names a resource noun, and checks it against `^[a-z0-9_-]{1,63}$` (spec 0008)
- `IAuditWriter.WriteAsync(connection, transaction, AuditEntry, ct)`, where `AuditEntry` holds `Action`, `TargetType`, `TargetId?`, `Diff?` (a `JsonElement?` already in the before and after shape), `OrganizationId?`, `ProjectId?`, `OccurredAt`
- In a request (spec 0006) the outbox writer also marks the request's `Idempotency-Key` committed in the same transaction, and in a dry run sets `orvano.dry_run` before its insert and records the event for the dry run envelope. A deferred trigger on `core.outbox_events` refuses to commit a transaction that wrote an event during a dry run. The audit writer is unchanged.
- Neither writer reads the clock. The caller reads `TimeProvider` once per change and passes that time to both, so the changed rows, the event and the audit row carry the same `occurred_at`.

Event payload types live in `Orvano.Wire/Events/`. `ProjectCreated` carries `project_id`, `organization_id` and `name`.

### Tenant context

`ITenantContext` in `Orvano.Contracts`: `OrganizationId?`, `ProjectId?`, `Actor`, `ClientIp?` (`IPAddress`), `RequestId?`. `Actor` (in `Orvano.Wire`) is `ActorType Type`, `Guid? Id`, `string? Name`.

- A scoped `TenantContextHolder` in `Orvano.Infrastructure` implements it and is set once per scope. A second set throws. Since spec 0006, `SetRequest(requestId, clientIp)` sets the request's two values once at the start of a request, and `Set` adds the caller (it throws when given a request ID or IP after `SetRequest`).
- Reading `Actor` before it is set throws. A background job sets `Actor.System` on purpose.
- Feature 7 sets it only in tests. The middleware that fills it from a session, a key or the `Orvano-Project` header arrives with features 8, 12, 14 and 15.

### API surface

Feature 7 adds no HTTP endpoint. Its surface is internal:

| Surface | Where | Key inputs | Key outputs | Key errors |
|---|---|---|---|---|
| `OrvanoId.TryParse<T>` | Wire | text | the ID | `IdParseError` (`Invalid`, `WrongType`) |
| `OrvanoExceptionHandler` | Infrastructure | a failed parameter binding (since spec 0006, any exception) | problem+json | `id.invalid`, `id.wrong_type`, and the spec 0006 platform codes |
| `ProjectProvisioner.CreateAsync` | Projects (internal) | organization ID, name | `ProjectId` | `ProjectNameTaken`, `OrganizationNotFound`, invalid name, `DatabaseNotReady` |
| `ProjectProvisioner.EnsureAsync` | Projects (internal) | project ID | nothing | a role with a forbidden attribute; other Postgres errors pass through |
| `ITenantDatabase.BeginAsync` | Infrastructure | project ID, access, claims | `TenantTransaction` | `ProjectNotProvisioned`, `DatabaseNotReady` |
| `IOutboxWriter`, `IAuditWriter` | Infrastructure | connection, transaction, message, occurred time | nothing | no open transaction, no actor |
| `ITenantContext` | Contracts | set once per scope | organization, project, actor, IP, request ID | read before set |

**Value sourcing**:

| Action | Value produced | Source |
|---|---|---|
| Create project | `id` | `ProjectId.New()`, a UUIDv7 made in the app |
| Create project | `organization_id`, `name` | Inputs. The name is trimmed before the rules run |
| Create project | `created_at`, `updated_at`, every `occurred_at` | `TimeProvider.GetUtcNow()`, read once per call |
| Create project | Schema name | The project ID's text form |
| Create project | Role names | Schema name plus `_owner` and `_api` |
| Create project | App login named in the grants | The owner user plus `_app`, or `Database:RuntimeRole` |
| Create project | Event `id`, audit `id` | `EventId.New()`, `AuditEventId.New()` |
| Create project | Event `type`, audit `action`, `target_type` | The constants `project.created`, `project.created`, `project` |
| Create project | Event `payload` | The new project's ID, organization ID and name |
| Create project | Audit `target_id` | The project ID's text form |
| Create project | Audit `diff` | `{"before": null, "after": {"name": <name>}}` |
| Any write | `actor_type`, `actor_id`, `actor_name` | `ITenantContext.Actor` |
| Any write | `ip`, `request_id` | `ITenantContext.ClientIp` and `RequestId`, set for every request by the spec 0006 pipeline; null in a job |
| Any write | Event and audit `organization_id`, `project_id` | Passed by the caller. For `project.created` they are the input organization and the new project |
| Begin tenant transaction | `orvano.project_id`, `search_path` | The `project` argument |
| Begin tenant transaction | `role` | Schema name plus the suffix chosen by the `access` argument |
| Begin tenant transaction | `orvano.claims` | The `claimsJson` argument, `{}` when null |
| Begin tenant transaction | Timeouts | `Database:Tenant:*` options |
| EF Core transaction | `orvano.project_id` | `ITenantContext.ProjectId` |
| Ensure app login | Password | HKDF over the owner password (above) |
| Ensure app login | Verifier salt | 16 random bytes, made only when the password must be set |
| Ensure app login | Whether to set the password | A test login with the derived password failing with `28P01`, or the role missing |
| ID error | Expected kind and prefix | The static `Kind`, `KindWithArticle` and `Prefix` of the parameter's type, found through `IParameterBindingMetadata` on `IExceptionHandlerFeature.Endpoint` |
| ID error | Parameter name | The wire name in the route template or query string |
| ID error | Raw value | `IExceptionHandlerFeature.RouteValues`, else the query string |
| ID error | Kind received | The registry entry for the prefix of the value sent |
| Other bad request | Status | `BadHttpRequestException.StatusCode` |
| Begin tenant transaction | `ProjectNotProvisioned` | SQLSTATE `22023` from setting the role |
| Startup | Exit code | `Environment.ExitCode`, set to `1` on a fatal failure |
| Startup | Advisory lock key | The constant `87215053033039` |

### Key invariants

- An ID's prefix is decided only in the registry above, and no two types share one.
- Role and schema names are built only from a project ID's text form, never from anything a caller typed.
- The app login never owns a table, never bypasses row level security, and is the only login that requests use.
- `OwnerDataSource` is used only by the bootstrap, the migrator and the project provisioner.
- Every state change writes its outbox event and its audit event in the same transaction as the change.
- No tenant role has any right in `core`, `public` or a module schema.
- The project setting, the claims and the role are set only for one transaction (`set_config(..., true)`), never for a session.
- **The raw SQL rule (for feature 30 and 35):** SQL text that Orvano did not generate never runs on a connection whose login can become another project's role. The app login can become every project's role, so it must never run such text.
- **The injection rule:** every value in SQL on the app login is a parameter. Identifiers (role and schema names) come only from a validated ID and are quoted. One injected statement on the app login could switch into any project's role and set any project ID.
- SQL that runs as the app login is schema qualified, and Orvano's own functions pin `search_path`, so nothing a project created can run with the app login's rights.
- Grants, role attributes and role memberships are derived state. Startup can rebuild all of them from the projects table and the registered schemas.

### Security model

- **Who can reach what in Postgres**: the owner login reaches everything and is held by the process for startup and provisioning only. The app login reaches module tables (insert only on outbox and audit) through the project wall, and can become any project role for one transaction. A project `owner` role reaches only its schema. A project `api` role reaches only what feature 30 grants it, always under row level security.
- **What this protects against**: a platform query that forgets its `project_id` filter, a statement running under one project's role that reaches for another project or a module table, and a function planted in a project schema running with the app login's rights.
- **What it does not protect against**: SQL injected into any statement on the app login. It can switch into any project's role and set any project ID (`SET ROLE` is checked against the login, not the current role), so it reaches every project. The same holds for `orvano.claims`: any SQL in the session can change it, which feature 29 must design around. The defence is the injection rule above, not the wall. Nor does it protect against someone who takes over the `orvano` process, which holds the owner password. The threat model (operations scope) should record both.
- **Authorization of people and keys** (who may create a project) is not in this feature. Features 12 to 15 add it on top of `ITenantContext`.
- **Audit**: every change writes an audit row the app login cannot alter. Feature 16 adds reading and the proof against edits by the owner.
- No personal data beyond what the audit row holds (actor name, IP). No compliance scope applies.

### Configuration required

No new required setting. Optional settings, all validated at startup (`ValidateOnStart`):

- `Database:RuntimeRole`: the app login's name when `<owner user>_app` does not fit (an owner user with a dot, for example).
- `Database:OwnerMaxPoolSize`: default `3`.
- `Database:Tenant:RulesStatementTimeout`: default `00:00:15`.
- `Database:Tenant:BypassStatementTimeout`: default `00:01:00`.
- `Database:Tenant:LockTimeout`: default `00:00:05`.

Package pins (found by the registry check on 2026-11-29; EF Core 11 is already out, so stay on the 10 line): `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.4, `EFCore.NamingConventions` 10.0.1, `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Design` at the newest 10.0 patch that the Npgsql provider accepts, `dotnet-ef` at the same version. `/develop` confirms them when it pins them.

### Critical test scenarios

- Happy path: create two projects in one organization, open a tenant transaction for each, create a table as `owner` in each; each sees its own table. Verifies **AC-10**, **AC-11**.
- Isolation: as project A's `api` and `owner` roles, read B's table, read `projects.projects`, read `core.audit_events`, create a table in `public`; all four fail with a permission error. Verifies **AC-11**.
- Atomic failure: make the outbox insert fail inside `CreateAsync`; afterwards no row, no role and no schema exist. Verifies **AC-10**.
- Duplicate name: `Shop` then `shop` in the same organization is refused; the same name in another organization works. Verifies **AC-10**.
- Wall: a probe table seeded with rows for A and B; with A set only A's rows come back, an insert for B fails, and with nothing set a read and an insert both fail with `OR001`. A probe EF Core entity saved alone with `SaveChanges` is walled too. Verifies **AC-13**.
- Plain owner repair: run startup, then again, on an owner that is not a superuser; the second run sends no `ALTER ROLE` and no password. Give the app login `CREATEDB` by hand; startup stops naming it. Verifies **AC-7**, **AC-8**, **AC-16**.
- Other bad request: the test endpoint with a bad integer parameter answers `400` problem+json with `request.invalid`, not `500`. Verifies **AC-3**.
- Not ready: calling the provisioner before startup finishes throws `DatabaseNotReady`. Verifies **AC-9**.
- Leak check: after a tenant transaction commits and after one rolls back, the same pooled connection shows the app login as current role and empty project and claims settings. Verifies **AC-12**.
- Timeout: `pg_sleep(20)` under rules is cancelled near 15 seconds (use a shortened option in the test). Verifies **AC-12**.
- Writers: a writer call with no transaction throws; a rolled back transaction leaves no row; the app login's `SELECT` and `DELETE` on both tables fail; inside a tenant transaction a direct insert fails while the writer succeeds and `current_user` is the tenant role afterwards. Verifies **AC-14**.
- Wrong ID: the test endpoint with a `key_` ID answers `id.wrong_type` naming both kinds; with `PRJ_...`, a short value and an `ork_` value it answers `id.invalid`, and the `ork_` value is not in the body. Verifies **AC-3**.
- ID codec: fixed vectors, round trip, sort order, the zero value refused, the first character above `7` refused. Verifies **AC-1**, **AC-2**, **AC-4**.
- Plain owner: the fixture's owner has `CREATEROLE` and no superuser; the whole suite runs on it. Verifies **AC-7**.
- Startup twice and two hosts at once: no error, no duplicate role, no changed grant. Verifies **AC-8**.
- Postgres down at start, then up: `/readyz` goes from `503` to `200` with no restart; a broken migration and a wrong owner password each stop the process with exit code `1`. Verifies **AC-9**.
- Restore: drop the app login and all project roles, start again, run the happy path. Verifies **AC-15**.
- Secrets: with the log level at `Debug`, capture all log output during a startup that must set the password; it holds neither the derived password nor the verifier. Verifies **AC-16**.
- Catalog convention: scan for tables with `project_id` and app login rights that lack the policy or the index. Verifies **AC-13**, **AC-5**.

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 8. API conventions | Folds the two ID errors into the shared error pipeline, maps JSON body errors, sets `ClientIp` and `RequestId` on the context |
| 10. Event pipeline | Delivery, retries, ordering and cleanup in its own tables. The outbox envelope is fixed and the app login cannot read it yet, so feature 10 grants what its worker needs |
| 12. Instance admin | Creates the one organization and the first account at first run, with their events. Adds no Data Protection keys table (spec 0010) |
| 14. Projects & platforms | The endpoints over the provisioner, project deletion (drop schema and roles) and any `status` column |
| 15 and 18. Keys, sessions | A credential is looked up before the project is known, so the lookup cannot pass the project wall. A narrow `SECURITY DEFINER` function is the expected route |
| 16. Audit log | Reading, filtering, indexes, and proof that even the owner cannot edit a row |
| 29. Permission engine | The shape of `orvano.claims`, and where functions that tenant roles may call (such as the design spec's `auth.uid()`) live. Tenant roles have no `USAGE` on `auth`. Any SQL in the session can rewrite `orvano.claims`, so the rules may trust it only while every statement is generated by Orvano |
| 30. Tables & migrations | The mechanism behind the raw SQL rule (most likely a direct login as the project's own role), per table grants with row level security on, a UUIDv7 default for tenant rows on Postgres 17 |
| Backups (operations) | Dumps carry no roles; startup repair covers that. A restore must run as the owner login with `--no-owner`: a plain owner can only repair roles it created and tables it owns, so a restore run by another user (such as `postgres`) leaves objects it cannot fix |

## Build plan

Ordered as a tracer bullet: tasks 1 to 4 are one thin thread from an ID to a walled project, tasks 5 to 14 thicken it.

1. Add the TypeID codec, `IOrvanoId<TSelf>`, `ProjectId` and `OrganizationId` to `Orvano.Wire`, with unit tests in a new `Orvano.UnitTests` project, satisfies **AC-1**
2. Add the EF Core packages and `dotnet-ef`; add `OwnerDataSource`, the derived app login, `AppLoginEnsurer` (test login first, attribute checks, logging off for the verifier), `AddOrvanoDbContext`, `MigrationRunner` and the bootstrap service with the lock, plus an empty first `core` migration (schema plus `core.current_project_id()`) and its design time factory, satisfies **AC-6**, **AC-8**, **AC-16**
3. Create `Orvano.Modules.Projects` with `ProjectsDbContext` and its design time factory, the `organizations` and `projects` migration (the name index through `migrationBuilder.Sql`), the two aggregates and a raw Npgsql provisioner that creates the row, the roles and the schema in one owner transaction, satisfies **AC-5**, **AC-10**
4. Add `ITenantDatabase` and `TenantTransaction`, then the integration test that creates two projects and proves neither can reach the other or any module schema, satisfies **AC-11**, **AC-12**
5. Add the other nine ID types, the registry test, the JSON converter, `OrvanoJsonContext`, the EF Core value converters and `core.typeid`; confirm the CLI still publishes as Native AOT, satisfies **AC-2**, **AC-4**
6. Add `AddProblemDetails`, `UseExceptionHandler`, `ThrowOnBadRequest` and `OrvanoExceptionHandler` with its test endpoint, satisfies **AC-3**
7. Add `Actor`, `ITenantContext` and `TenantContextHolder`, satisfies **AC-14**
8. Add the `core.outbox_events` and `core.audit_events` migration, both writers, `RunAsPlatformAsync` and the `ProjectCreated` payload; make the provisioner write both rows, satisfies **AC-14**, **AC-10**
9. Add `EnableProjectWall`, the transaction interceptor with `AutoTransactionBehavior.Always`, the probe tests and the catalog convention test, satisfies **AC-13**
10. Add the harden, grants and module startup task steps to the bootstrap, with `EnsureAsync` (attribute checks, safe `ALTER ROLE` only) and the repair of ownership, then the restore test, satisfies **AC-7**, **AC-8**, **AC-15**
11. Add `DatabaseReadiness`, the readiness check, the wait for other hosted services, `DatabaseNotReady`, the retry rules and the fatal path with exit code `1`, satisfies **AC-9**
12. Give the integration fixture an owner that is not a superuser and make it the default; add the startup checks and the test that no log line or statement holds the password, satisfies **AC-7**, **AC-16**
13. Add the architecture test that only the allow listed files mention `OwnerDataSource`, and the startup options with `ValidateOnStart`, satisfies **AC-6**
14. Write the two docs pages, the `parse-id.ts` sample (it splits a prefixed ID, checks the prefix and the 26 character suffix, and prints the kind, using no SDK) and the `deploy/README.md` note (the second login, and restoring as the owner login), satisfies **AC-17**

## Consequences

**Positive**:
- A forgotten filter in platform code, or a statement under one project's role reaching for another project, hits a wall in Postgres, not only a code review.
- "Bypass rules" is a different database role, so a forged or mistaken claim cannot turn it on.
- A restored or half broken database repairs its own roles and grants at the next start.
- Features 12 to 15 write events and audit records from their first commit, with nothing to retrofit.
- Nothing changes for a self hoster: no new setting, no new container.
- The same code runs on a managed Postgres where the owner is not a superuser, and that is tested on every run.

**Negative / tradeoffs**:
- The process holds the owner password. Taking over the process defeats both walls.
- Every read of a project scoped platform table needs a transaction. Outside one it fails loudly, which is safe but will surprise a contributor once.
- The app login is a member of every project's roles, so it can become any of them. This is safe only while every statement on it is generated by Orvano and fully parameterized: one SQL injection anywhere on the app login reaches every project. Feature 30 runs only SQL Orvano writes from validated input (spec 0028, AC-16); feature 35 must build the raw SQL wall before any caller SQL runs.
- Every `SaveChanges` now opens a transaction, one extra round trip for single row writes.
- Two roles per project. With thousands of projects the role catalog grows and the startup repair takes longer, since it visits every project.
- A tenant role can list role names in the Postgres catalog, so project IDs are not secret from someone who can run SQL in a project.
- An ID is a bare UUID in `psql`. You need `core.typeid` to read it.
- The derived password is unusual. Changing the owner password changes the app password at the next start, and connections opened before that keep working until they close.
- The outbox envelope and the audit table are fixed before features 10 and 16 are designed. They may add columns but must live with these.
- An external Postgres must let the owner create roles. A service that forbids `CREATEROLE` cannot host Orvano.
- Plain schema names (`auth`, `storage`) mean Orvano cannot share a database with another product that uses them.

**Neutral**:
- This is the first EF Core code, the first module and the first unit test project in the repo, so the feature also sets those patterns.
- The scope said one role per project. This spec makes it two, and builds the outbox envelope and the audit writer earlier than the scope rows for features 10 and 16 say.
- The design spec writes `auth.uid()`. Tenant roles cannot see the `auth` schema, so feature 29 decides where that function lives.
- No contract file, SDK or contract test changes, because no endpoint is added.

## Follow-up

- [ ] Update `docs/design/spec.md`: two roles per project, the plain app login, the `core` schema, accounts apart from users, and row IDs (`key_`, `agt_`) apart from secrets (`ork_`, `ora_`).
- [ ] Scope rows to adjust through `/scope` or `/sync`: feature 7 (two roles, not one), feature 10 (the envelope and writer already exist), feature 16 (the table and writer already exist; it adds reading, the page and the edit proof).
- [ ] `optimizing-ef-core-queries` was installed for this feature and is not yet in an `AGENTS.md`. It belongs in the nested `server/AGENTS.md`.
- [ ] Skills found and not installed, for you to read before trusting: `aaronontheweb/dotnet-skills@efcore-patterns` (already on record), `wshaddix/dotnet-skills@dotnet-efcore-architecture`, `managedcode/dotnet-skills@entity-framework-core`, `hkarpinen/agent-skills@dotnet-efcore-postgres`. The `dotnet/efcore` repo's skills are for people changing EF Core itself and do not apply. No skill exists for `EFCore.NamingConventions`, and no credible MCP server exists for EF Core or the Npgsql provider.
- [ ] Add "a takeover of the `orvano` process reaches the owner login", "one SQL injection on the app login reaches every project" and "role names are visible to tenant SQL" to the threat model when the security review feature runs.
- [x] Feature 35 must design the raw SQL wall before any migration file or console query runs. Done by spec 0039. Do not accept that spec without it. (Moved from feature 30 by spec 0028, which runs no caller SQL.)
- [ ] Decide in the backup feature whether an Orvano behind a transaction pooler (PgBouncer in transaction mode) is supported. The tenancy design is safe there, but Npgsql itself needs extra settings.
- [ ] After this ships, `/sync` should record in `server/AGENTS.md`: reads of project scoped tables need a transaction, migrations never name a role, and `OwnerDataSource` is allow listed.
