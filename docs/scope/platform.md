# Scope: Platform core

The shared model and plumbing every service module leans on: tenancy, API rules, the contract, events, secrets, projects, keys, roles, audit, permissions and logs. Part of the [Orvano scope](index.md).

## M1 (Phase 1: Foundation)

### 7. Platform data model & tenancy · done · Beta
The core entities (organization, member, project, platform, API key, agent token, audit event, outbox event), the prefixed sortable IDs, and the isolation shape: one schema per module, one tenant schema and one database role per project. The most expensive thing to redo, so it is decided first.
**Done when:** the entities and ID scheme carry every v1 service without a breaking migration; each project gets its own schema and role; platform tables carry `project_id` with RLS as a second wall; an ID of the wrong type is rejected with a clear error.
Spec [0005](../specs/0005-platform-data-model-tenancy/index.md) · code in `server/src/Orvano.Wire/Ids/`, `server/src/Orvano.Infrastructure/`, `server/src/Modules/Orvano.Modules.Projects/`, `server/tests/`, `website/src/content/docs/docs/concepts/`
- [x] Design it (spec): `/architect platform data model & tenancy`
- [x] Build it: `/develop platform data model & tenancy`
  - [x] The thread: `ProjectId` and `OrganizationId`, the app login and the startup migrator, the Projects module and its provisioner, the tenant transaction, and a test that two projects cannot reach each other (AC-1, AC-5, AC-6, AC-8, AC-10, AC-11, AC-12, AC-16)
  - [x] The ID types: all eleven, JSON and EF Core converters, `core.typeid`, the AOT check, and the `id.invalid` and `id.wrong_type` errors (AC-2, AC-3, AC-4)
  - [x] Events, audit and the second wall: tenant context, the outbox and audit writers, the project wall policy, the EF Core interceptor and the catalog convention test (AC-10, AC-13, AC-14)
  - [x] Hardening: grants, startup repair and restore, the ready signal, retry and the fatal path, a plain owner login in the test fixture, the `OwnerDataSource` allow list (AC-6, AC-7, AC-8, AC-9, AC-15, AC-16)
  - [x] Docs: the IDs and project isolation pages, the `parse-id.ts` sample, the deploy README note (AC-17)
- [x] Verify it: `/check verify platform data model & tenancy`
- [x] Test it: `/test platform data model & tenancy`

### 8. API conventions · done
The rules every endpoint follows, built once so agents and people get the same behavior everywhere.
**Done when:** every `/v1` endpoint returns `problem+json` errors with a stable `code`, a `hint`, `docs_url` and `request_id`; cursor pagination, `Idempotency-Key` (24 hours), `Orvano-Dry-Run`, rate limit headers, `snake_case` fields and security headers behave the same on all of them; each endpoint is tagged `client` or `server`.
Spec [0006](../specs/0006-api-conventions/index.md) · code in `server/src/Orvano.Wire/`, `server/src/Orvano.Infrastructure/Api/`, `server/src/Orvano.Infrastructure/Core/`, `server/tests/`, `deploy/`, `website/src/content/docs/docs/api/`
- [x] Design it (spec): `/architect api conventions`
- [x] Build it: `/develop api conventions`
  - [x] The thread: the error types, the pipeline and `/v1` group, the request ID, client IP and security headers, the `/v1` smoke check (AC-1, AC-2, AC-3, AC-4, AC-19, AC-20, AC-21)
  - [x] Requests and responses: JSON rules, body failures, validation, endpoint conventions and their test, pagination (AC-5 to AC-10)
  - [x] Rate limits and safe retries: the test harness, the limiter, the idempotency table and stage, the mark in the change's transaction, the sweep (AC-11 to AC-15, AC-18)
  - [x] Dry runs: the context and envelope, the three commit points, the Postgres backstop (AC-16, AC-17)
  - [x] Docs and metrics: the six API pages, three samples, the errors anchor test, the `Orvano.Api` meter (AC-22)
- [x] Verify it: `/check verify api conventions`

### 9. Contract pipeline · done
One machine readable contract as the source of truth, generated from the code and checked into Git.
**Done when:** `contract/openapi.json` is generated from the endpoints and committed; `events.yaml` and `errors.yaml` name every event and error code; CI fails when the contract changes without regenerated outputs; contract tests run from the OpenAPI document.
Spec [0007](../specs/0007-contract-pipeline/index.md) · code in `server/src/Orvano.Infrastructure/Api/Contract/`, `server/src/Orvano.Host/Contract/`, `server/src/Orvano.Wire/`, `server/tests/`, `contract/`, `deploy/`, `website/`
- [x] Design it (spec): `/architect contract pipeline`
- [x] Build it: `/develop contract pipeline`
  - [x] The thread: the OpenAPI builder, `GET /v1/contract/openapi`, the host's `contract export` command and contract mode, the CI drift check, the response check with the first contract case, the smoke test step (AC-1, AC-2, AC-3, AC-12, AC-13, AC-14, AC-15, AC-16)
  - [x] Operations and schemas: operation IDs, `x-orvano-sdk`, the endpoint rules and lint, typed `ApiResults` and contract grade probes, the schema rules, declared errors and shared headers, the full response check (AC-4, AC-5, AC-6, AC-7, AC-8, AC-13)
  - [x] The catalogs: error descriptions and `errors.yaml`, the event registry and `events.yaml`, their two endpoints and cases (AC-9, AC-10, AC-11, AC-12, AC-14)
  - [x] Docs and close: the generated errors list, the contract page and sample, `contract/README.md`, the AOT publish and every suite (AC-17, AC-18)
- [x] Verify it: `/check verify contract pipeline`

### 10. Event pipeline · done
The outbox, the worker that fans events out, the durable job queue and the scheduler. One pipeline that realtime, webhooks, function triggers and email all plug into later.
**Done when:** a state change and its outbox event commit or roll back together; the worker delivers each event to registered consumers at least once, with retries; scheduled jobs run on time; a restart loses no events.
Spec [0008](../specs/0008-event-pipeline/index.md) · code in `server/src/Orvano.Infrastructure/Events/`, `Jobs/`, `Scheduling/`, `Pipeline/`, `Core/`, `Database/`, `server/src/Orvano.Wire/Events/`, `server/tests/`, `contract/`, `website/src/content/docs/docs/concepts/`
- [x] Design it (spec): `/architect event pipeline`
- [x] Build it: `/develop event pipeline`
  - [x] The thread: the first migration and grants, the broadcast wake signals at the three commit points, the relay, one consumer, the job queue and runner, end to end from a commit to a finished job (AC-1, AC-2, AC-4, AC-8, AC-16)
  - [x] Order, envelope and consumers: the late commit tests, `resource` and `actor` in the envelope, `IEventLog`, batch and single mode, parking and replay, wakeups (AC-2, AC-3, AC-4, AC-5, AC-6, AC-7)
  - [x] Jobs: retries and the two exceptions, leases with a token heartbeat, caps, the clean stop, the crash and restart tests (AC-8, AC-9, AC-10, AC-11, AC-12)
  - [x] Scheduler and cleanup: Cronos, schedules with time zones and missed runs, the two trim jobs, retry of a dead job (AC-13, AC-14)
  - [x] Hardening and close: settings checks, the `Orvano.Pipeline` meter, the access and allow list tests, the events docs page, the amendments to specs 0001, 0005, 0006 and 0007 (AC-15, AC-16, AC-17, AC-18)
- [x] Verify it: `/check verify event pipeline`

### 11. Secrets encryption · done · Beta
Envelope encryption for provider credentials and project secrets. It lands here because sign in providers and SMTP need it in M2.
**Done when:** provider credentials and project secrets are stored encrypted with a per project data key wrapped by a local master key; the master key can be rotated; no secret appears in logs, errors or API responses.
Spec [0009](../specs/0009-secrets-encryption/index.md) · code in `server/src/Orvano.Infrastructure/Secrets/`, `Core/`, `Api/`, `server/src/Orvano.AppHost/`, `server/tests/`, `deploy/`, `website/src/content/docs/docs/concepts/`
- [x] Design it (spec): `/architect secrets encryption`
- [x] Build it: `/develop secrets encryption`
  - [x] The thread: the keyring, the `core.data_keys` migration, `SecretScope`, `SecretValue`, the format and the protector with key creation on first use, the AppHost and test keys, the probe and a round trip through HTTP (AC-1, AC-3)
  - [x] Binding, failures and startup: purpose and context, the four failure reasons, tamper and race tests, the audit actor, the dry run key, the settings and key files, the wrong key check and readiness (AC-2, AC-3, AC-4, AC-5, AC-6)
  - [x] Rotation, delete and cache: the `secrets.rewrap` job with damaged rows, `DeleteProjectKeyAsync`, the leased cache with tombstones (AC-7, AC-8, AC-12)
  - [x] Redaction and hardening: the rest of `SecretValue`, the contract schema, the request hash HMAC, the leak tests, access and allow list tests, the `Orvano.Secrets` meter (AC-9, AC-10, AC-11, AC-13)
  - [x] Deploy, docs and close: Compose, `.env.example`, the smoke test, the docs page and sample, the amendments to specs 0002, 0005, 0006 and the design spec (AC-14, AC-15)
- [x] Verify it: `/check verify secrets encryption`
- [x] Test it: `/test secrets encryption`

### 12. Instance admin & console sign in · done · Beta
First run creates the instance admin, and people can sign in to the console. The same module later issues agent tokens.
**Done when:** the first visit to a fresh instance creates the instance admin and nobody else can claim it afterwards; the admin can sign in and out of the console; console sessions use host only cookies with CSRF protection.
**From spec 0007:** its spec is not accepted without a test that `/v1/contract/openapi`, `/v1/contract/events` and `/v1/contract/errors` still answer with no credentials (spec 0010, AC-11).
Spec [0010](../specs/0010-instance-admin-console-sign-in/index.md) · code in `server/src/Modules/Orvano.Modules.Auth/`, `server/src/Modules/Orvano.Modules.Projects/Members/` and `Setup/`, `server/src/Orvano.Infrastructure/Core/`, `Api/`, `server/tests/`, `console/src/auth/`, `console/src/app/(entry)/`, `deploy/`, `website/src/content/docs/docs/start/`
- [x] Design it (spec): `/architect instance admin & console sign in`
- [x] Build it: `/develop instance admin & console sign in`
  - [x] The thread: fold `core` into one baseline migration, then the Auth module, the setup token, the claim, the session cookie and read, the Projects job that makes the organization and admin member, deny by default (AC-1, AC-2, AC-3, AC-4, AC-11)
  - [x] Sessions and passwords: sign in, expiry and the cap, CSRF and `Origin`, surfaces, the HTTPS guard, Argon2id rules and upgrade, the hash limit, the throttle, failed sign in audit, the leak tests (AC-5 to AC-12)
  - [x] Console: the dev proxy, the API client, the session gate, the setup and sign in screens, the account menu (AC-16, AC-17)
  - [x] Sign out, account and host commands: sign out and sign out everywhere, `PATCH /v1/account`, `account reset-password` and `account list` (AC-13, AC-14, AC-15)
  - [x] Hardening, deploy and docs: the meter and trim job, contract cases, Compose and the smoke test, the first run docs page, the amendments (AC-17, AC-18, AC-19)
- [x] Verify it: `/check verify instance admin & console sign in`
- [x] Test it: `/test instance admin & console sign in`

### 13. Members & roles · done · Beta
Organization members with the Admin, Developer and Viewer roles.
**Done when:** an admin can add, change and remove members from the API and the console; the three roles are enforced on every endpoint, not only hidden in the UI; a Viewer cannot change anything; a Developer cannot touch instance settings or members.
Spec [0011](../specs/0011-members-roles/index.md) · code in `server/src/Orvano.Infrastructure/Api/Access/`, `server/src/Modules/Orvano.Modules.Auth/` (`Invitations/`, `Accounts/`, `Sessions/AuthStages.cs`), `server/src/Modules/Orvano.Modules.Projects/Members/`, `server/src/Orvano.Contracts/`, `server/tests/`, `console/src/members/`, `console/src/auth/`, `console/src/app/(entry)/invite/`, `deploy/smoke-test.sh`, `website/src/content/docs/docs/start/members-and-roles.mdx`
- [x] Design it (spec): `/architect members & roles`
- [x] Build it: `/develop members & roles`
  - [x] The thread: access marks and `ApiRole` in `Orvano.Infrastructure/Api/Access/`, `CallerRole` in `Identify`, the role steps in `Authorize`, marks on every endpoint and `RoleCoverageTests`, `x-orvano-role`, `IAccountDirectory`, `GET /v1/members` and a read only Members table (AC-1, AC-2, AC-8)
  - [x] Invitations: `auth.invitations`, `pending_role` and the `auth.instance` FK change, the email lock, create, read, list, revoke, preview and accept, `access` on the session, the member job and its startup repair (AC-4, AC-5, AC-6, AC-7, AC-13, AC-14)
  - [x] Role changes and removal: the last admin guard under the organization lock, account deletion, revoking a removed or demoted admin's invitations, the backstop, the claim repair change (AC-9, AC-10, AC-11, AC-12)
  - [x] Console: role aware rail, admin controls and dialogs, pending invitations, the invite page, the `pending` and `none` gate states (AC-16, AC-17)
  - [x] Hardening, docs and close: `RoleMatrixTests`, leak tests, the invitation trim, metrics, the smoke test, the docs page and sample, the amendments (AC-3, AC-14, AC-15, AC-18, AC-19)
- [x] Verify it: `/check verify members & roles`
- [x] Test it: `/test members & roles`

### 14. Projects & platforms · done
Create and manage projects, and register the client apps (web origins, iOS and Android bundle ids) allowed to call them.
**Done when:** a member can create, list, open and delete a project from the API and the console Projects page (as in the `Projects` mockup, without the usage numbers); each project gets its schema, role and signing key; requests resolve the project from the `Orvano-Project` header or the key; registered platforms set the allowed origins for CORS and redirects.
Spec [0012](../specs/0012-projects-platforms/index.md) · code in `server/src/Modules/Orvano.Modules.Projects/` (`Projects/`, `Platforms/`, `Resolution/`, `Cors/`, `Provisioning/`), `server/src/Modules/Orvano.Modules.Auth/SigningKeys/`, `server/src/Orvano.Infrastructure/Api/` (`Access/ProjectMarks.cs`, the CORS stage), `server/src/Orvano.Contracts/IProjectDirectory.cs`, `server/tests/`, `console/src/projects/`, `console/src/project-settings/`, `console/src/shell/`, `deploy/smoke-test.sh`, `website/src/content/docs/docs/start/projects-and-platforms.mdx`
- [x] Design it (spec): `/architect projects & platforms`
- [x] Build it: `/develop projects & platforms`
  - [x] The thread: create, list and get projects, `IProjectDirectory`, `.RequiresProject()` with the two Projects stages, `projects.platforms` behind the wall with create and list for web origins, the contract header, the Projects page landing on Overview (AC-1, AC-2, AC-8, AC-15)
  - [x] Rename and delete: the locked rename, `DeleteAsync` on the plain owner with both roles cleared, `project.busy` and the dry run, the missing project guard, the top bar name, General and Delete project on Settings (AC-3, AC-4, AC-5, AC-14, AC-16)
  - [x] Platforms in full: the three types and their identifier rules, update, delete, the limit, the Platforms and Members sections of Settings (AC-9, AC-10, AC-17)
  - [x] CORS and the signing key: `list_web_origins()`, the origin copy and its refresh, the Cors stage and policy provider, `Vary`; `auth.signing_keys` with its consumer, jobs, `HoldAsync` and repair (AC-6, AC-7, AC-11, AC-12)
  - [x] Hardening, docs and close: role matrix rows, metrics, contract cases, the smoke test, the docs page and sample, the amendments to earlier documents (AC-13, AC-18, AC-19, AC-20)
- [x] Verify it: `/check verify projects & platforms`

### 15. API keys · done · Beta
Server keys for backends and functions. They bypass permission rules, so they get the stricter tier.
**Done when:** a server key (`ork_…`) with scopes and an expiry can be created and revoked from the API and the console; it is shown once and stored only as a hash; it is bound to one project; an expired, revoked or under scoped key is refused with a clear error.
Spec [0013](../specs/0013-api-keys/index.md) · code in `server/src/Modules/Orvano.Modules.Projects/ApiKeys/`, `console/src/project-settings/`
- [x] Design it (spec): `/architect api keys`
- [x] Build it: `/develop api keys`
  - [x] The thread: `ApiScopes`, `projects.api_keys` behind the wall with `find_api_key`, create and list, sign in by key, the key on management refusal, `GET /v1/api_key`, the `bearer` scheme, the Settings section with the create dialog and the secret view (AC-1, AC-8, AC-11, AC-14, AC-18)
  - [x] Refusals and binding: the four key errors through `Authorize`, the shared `/64` limiter, the outage answer, `project.mismatch`, the declared errors and the optional header in the contract (AC-9, AC-10, AC-12)
  - [x] Scopes: `.RequiresScope()` and `.RequiresNoScope()`, the fail closed scope step, `auth.scope_required`, `ScopeCoverageTests`, `x-orvano-scope` (AC-13)
  - [x] The key's life, roll and delete: validation and the limit, get, rename, revoke, `status`, the last used touch, the leak test, roll with its grace period, keys removed by the project delete, the console's rename, roll, revoke and switch (AC-2 to AC-7, AC-15, AC-17)
  - [x] Hardening, docs and close: role matrix rows, metrics, contract cases, the smoke test, the docs page and sample, the amendments to earlier documents, the axe passes (AC-16, AC-19 to AC-22)
- [x] Verify it: `/check verify api keys`
- [x] Test it: `/test api keys`

### 16. Audit log · done
An immutable record of who changed what, for people, keys and agents alike.
**Done when:** every change records actor (user, key or agent), action, target, diff, IP and time; events cannot be edited or deleted; the instance audit log page lists and filters them; the API can query them.
Spec [0014](../specs/0014-audit-log/index.md) · code in `server/src/Orvano.Infrastructure/Audit/`, `console/src/audit-log/`
- [x] Design it (spec): `/architect audit log`
- [x] Build it: `/develop audit log`
  - [x] The thread: the append only grant, the list endpoint for admins with its cursor, the wire types and actor mapping, the allow list and wall exemption, the console table with its states (AC-3, AC-7, AC-8, AC-9, AC-15, AC-16)
  - [x] Immutability and the diff shape: the guard triggers, the diff check, one shared `AuditDiff` at every write site (AC-1, AC-2)
  - [x] Filters, the single read and coverage: `AuditFilters` and the six other indexes, the timeout, `audit_events.get`, the `AuditCoverage` check in `OrvanoAppFactory` (AC-4, AC-5, AC-6, AC-10, AC-14)
  - [x] Console filters and sheet: every filter in the address, the side sheet with `?event=`, Refresh, keyboard and axe (AC-17 to AC-20)
  - [x] Retention, docs and close: the trim function and job, the floor, metrics, the contract, the docs page, the smoke test, the amendments to earlier documents (AC-11 to AC-13, AC-21 to AC-23)
- [x] Verify it: `/check verify audit log`

## M3 (Phase 1: Foundation)

### 29. Permission engine & RLS · done · Beta
One permission language for database, storage, functions and realtime, compiled to Postgres row level security. Every later service reuses it.
**Done when:** rules for `any`, `guests`, `users`, `user:<id>` and `label:<label>` across read, create, update and delete, plus the owner rule, compile to RLS; every tenant request runs in a transaction under the project role with the caller's claims; server keys bypass rules; agent tokens do not unless they hold the `admin` scope; tests prove one user cannot read or change another user's rows.
Builds on spec 0028: every table already has `owner_id`, row level security on (not forced) with no policies, and per table grants to the project's `api` role; the schema document lives in `db_meta.schemas`, so table rules become a migration operation here.
Spec [0030](../specs/0030-permission-engine-rls/index.md) · code in `server/src/Orvano.Infrastructure/Permissions/`, `server/src/Modules/Orvano.Modules.Database/`
- [x] Design it (spec): `/architect permission engine & rls`
- [x] Build it: `/develop permission engine & rls`
  - [x] The thread: rule model, `orvano_rls` runtime and owner guard, `set_rules`, the caller runner and probes, two users isolated (AC-1, AC-4, AC-6, AC-7, AC-9)
  - [x] Every principal, shape rules, merge, `needs_read`, rename and drop (AC-2, AC-3, AC-5)
  - [x] Guests and the caller matrix: `.AllowsGuests()`, agents, `admin`, members, keys, the architecture test, metrics (AC-7, AC-8, AC-10, AC-16)
  - [x] Evaluator and equivalence, fresh labels, warnings, dry run and the adversarial suite (AC-11 to AC-15)
  - [x] Close: contract, SDKs, docs page and sample, amendments (AC-16)
- [x] Verify it: `/check verify permission engine & rls`
- [x] Test it: `/test permission engine & rls`

## M5 (Phase 2: Core services)

### 59. Tenant logs · in-progress · Beta
A log stream project members can read, kept apart from platform internals. Functions are its first heavy user; the console page and the agent tools build on it later.
**Done when:** API requests and function output land in a tenant facing log stream; logs can be searched by project, service and request id through the API; platform internals never leak into it.
**From spec 0062:** function output is already captured per call into `functions.runs.logs` (`{at, stream, level, message, fields}`, secrets, keys and user tokens redacted, at most 64 KiB a run), with the run's `request_id` for the join to API request logs; decide whether runs move into the stream or the stream reads them, and keep the redaction.
Spec [0065](../specs/0065-tenant-logs/index.md) · code in `server/src/Modules/Orvano.Modules.Logs/`, `server/src/Orvano.Infrastructure/Api/Requests/`, `server/src/Orvano.Infrastructure/Redaction/`
- [x] Design it (spec): `/architect tenant logs`
- [ ] Build it: `/develop tenant logs`
  - [ ] The thread: the `logs` schema and partitions, request capture, buffer, writer and a first search (AC-1, AC-5, AC-8, AC-10, AC-12)
  - [ ] Function entries and `CredentialPatterns` in both copies (AC-2, AC-4)
  - [ ] Search in full and its bounds; limits, notices and the meter (AC-6, AC-7, AC-9, AC-13)
  - [ ] Retention, forget, the leak scan and roles; contract, SDKs, docs, smoke (AC-3, AC-10, AC-11, AC-14)
- [ ] Verify it: `/check verify tenant logs`
- [ ] Test it: `/test tenant logs`
