# 0060. Function deployments and secrets: deployments made from succeeded builds with one active per function, run limits on the function, and project secrets sealed in Postgres and read at every call

**Date**: 2026-12-12
**Status**: Accepted

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): the follow up for feature 76 is decided: deployment, build and secret deletes stay with people (no approval kind), and `set_secret` runs directly for an agent with `functions.write`.

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): `orvano functions delete` with an agent token asks for a person's approval through `function.request_delete` (spec 0067) and exits `10`, instead of refusing; it gains `--reason <text>`.

## Summary

This spec turns a finished build into something a function runs. A deployment is a record that says "this succeeded build is code this function may run"; each function has at most one active deployment, every deployment is kept with its image, and switching the active one (a rollback) is a single row change that the next call follows at once. Project secrets (named values such as `STRIPE_KEY`) are stored sealed with the project's data key (spec 0009) and given to the function as environment variables at every call, so a changed secret reaches the next call and a rollback never brings an old secret back. Each function carries its own timeout (15 seconds by default, up to 5 minutes), memory and concurrency, which the executor from spec 0053 enforces. Calling a function from outside stays with feature 57: this feature builds the internal invoker that 57 will route to, and proves it against the real executor.

## Requirements

**User stories**:
- As an app developer, I want `orvano functions deploy` to upload my folder, build it and make it live when the build succeeds, so that one command ships my function.
- As an app developer, I want every deployment kept and one command to switch back to an earlier one, so that a bad release is undone in a second without a rebuild.
- As an app developer, I want to set project secrets once and read them as environment variables in my functions, so that keys never live in my code or my builds.
- As an app developer, I want to set a function's timeout, memory and concurrency, so that a slow or greedy function cannot run away with my project.
- As a self hoster, I want a secret to reach only the function's own container and never a log, an event, an audit row or a build, so that my users' keys stay theirs.
- As an AI agent with an agent token, I want to deploy a function from inline files, list and switch its deployments and set secrets, so that I can ship a backend without a human in the console.
- As a contributor building HTTP triggers (57), event triggers (58), GitHub deploys (60) and the console (61), I want one active deployment per function and one invoker that turns a call into an executor request, so that each feature calls functions the same way.

**Acceptance criteria**:
- **AC-1** (run limits): a function carries `timeout_ms`, `memory_mb` and `concurrency`. `POST /v1/functions` takes each as optional (defaults `15000`, `Functions:Runs:DefaultMemoryMb` (256) and `Functions:Runs:DefaultConcurrency` (5)) and stores the values; `PATCH /v1/functions/{function}` changes any of them (with or without `runtime`). `timeout_ms` lies from 1,000 to `Functions:Runs:MaxTimeout` (default and highest 5 minutes), `memory_mb` from 128 to `Functions:Runs:MaxMemoryMb` (1024), `concurrency` from 1 to `Functions:Runs:MaxConcurrency` (10); a value outside answers `400` `request.validation_failed` naming the field and the bound. A `PATCH` whose values all equal the stored ones changes nothing, writes no event and answers the function. Every `FunctionInfo` answer carries the three values and `active_deployment` (`id`, `build_id`, `activated_at`, or null).
- **AC-2** (deploy on success): `POST /v1/functions/{function}/builds` takes the query `deploy` (`true` or `false`, default `false`); the build records it (`Build.deploy`) and the `Idempotency-Key` hash covers it (the query is part of the hash already). When a build with `deploy` true succeeds, the build job, in the transaction that writes `succeeded` and only after that conditional write changed its row, takes the function's row lock (`FOR UPDATE`) and creates the build's deployment; it makes it active unless the function's active deployment comes from a build created later than this one (by `created_at`, then `id`); then the deployment is created inactive and the job writes the `system` log line `deployment created, not activated: a newer deployment is active` in that same transaction, before the status, so no line follows `done`. A function deleted while the build ran takes the build with it, so the conditional write changes nothing and no deployment is made. A rollback is not sticky: after a rollback to an older deployment, the next `deploy` build newer than the active deployment's build activates. The deployment count is read under the same function row lock. At `Functions:Deployments:MaxPerFunction` (1,000) deployments the build still succeeds, no deployment is made and the job adds the `system` line `deployment not created: the function has the most deployments allowed`. A build without `deploy` never makes a deployment.
- **AC-3** (deploy from inline files): `POST /v1/functions/{function}/deploy` takes JSON `files` (1 to 1,000 items of `path`, `content`, `encoding` `utf8` (default) or `base64`, and `executable` (default false)), a body of at most `Functions:Builds:MaxInlineMb` (5) MiB as sent (the route's request size limit, so a larger body answers `413` `function_build.source_too_large` before any parsing). Each path passes the shared `SourcePaths` rules (no absolute path, `..`, `.` or empty segment, `\`, NUL or control character, nothing over 1,024 bytes, no path twice, no path that is both a file and a folder), `base64` content must decode, and the decoded files written as a tar count against `Functions:Builds:MaxSourceMb`; a refusal answers `422` `function_build.source_invalid` naming the rule, or `413` `function_build.source_too_large`. Each file becomes a regular file of mode `0644` (`0755` when `executable`) in a fresh tar, with folders made for its parents, stored and queued exactly as an uploaded build with `deploy` true (spec 0055, AC-6: same active build cap, same events, `source_format` `inline`). It answers `201` `Build`, which never echoes file content; no error detail quotes file content. A dry run checks everything and keeps nothing.
- **AC-4** (deployments): `POST /v1/functions/{function}/deployments` (`build`, `activate` default true) makes a deployment from a `succeeded` build of this function: a build of another function or none answers `404` `function_build.not_found`, any other status `409` `function_deployment.build_not_succeeded`, a build that already has a deployment `409` `function_deployment.exists` (its `hint` names the deployment), and a function at `MaxPerFunction` `409` `function_deployment.limit_reached` (counted under the function's row lock, `FOR UPDATE`, like the job's count). It answers `201` `FunctionDeployment`. `GET .../deployments` lists them newest first (paged by `created_at` then `id`); `GET .../deployments/{deployment}` reads one (`404` `function_deployment.not_found`, also for another function's). A `FunctionDeployment` carries `id` (`dpl_`), `function` (the name), `build_id`, `runtime`, `base_image` (both the build's), `active`, `created_at` and `activated_at` (the last time it became active, or null). Every deployment is kept until it is deleted by hand or its function or project goes; nothing trims it.
- **AC-5** (activate, the instant rollback): `POST .../deployments/{deployment}/activate` makes that deployment the function's only active one and sets its `activated_at`, in one transaction that first takes the function's row lock (`FOR UPDATE`) and then reads the deployment again (a deployment deleted meanwhile answers `404`), then turns the old active one off and only then the new one on (two statements, in that order, so the unique partial index never sees two), and answers it; activating the active one changes nothing, writes no event and answers it. The next invocation after the commit uses the new deployment's image: no build runs, and warm containers of the old deployment receive no further invocation (the executor's idle reaper removes them after `Executor:Sandbox:IdleTimeout`).
- **AC-6** (delete a deployment): `DELETE .../deployments/{deployment}` takes the function's row lock, reads the deployment again, and removes it if inactive, then its build and that build's log (deployment first, then build, in one transaction), and queues the build's image removal (`functions.delete_images`, which waits its usual 30 seconds, so a call already resolved to that image still finds it); the active one answers `409` `function_deployment.active`. `DELETE .../builds/{build}` (spec 0055) now refuses a build with a deployment with `409` `function_build.deployed`, and the `KeepSucceeded` trim (spec 0055, AC-13) counts and deletes only succeeded builds that have no deployment; every build delete in SQL (the trims included) carries `NOT EXISTS (deployment of the build)`, so no trim can hit the foreign key. Deleting a function removes its deployments with its builds.
- **AC-7** (secrets): `POST /v1/secrets` (`name`, `value`) sets a project secret, creating it or replacing its value, and answers `200` `Secret` (`name`, `created_at`, `updated_at`; never the value or anything derived from it). `GET /v1/secrets` lists the project's secrets by name (paged); `DELETE /v1/secrets/{name}` removes one (`204`; `404` `secret.not_found`). `name` matches `^[A-Za-z_][A-Za-z0-9_]{0,127}$` (else `400` `request.validation_failed`) and is not reserved: the sandbox's own names (`SandboxEnv.IsReserved`: `PORT`, `HOME`, `PATH`, `HTTP_PROXY`, `HTTPS_PROXY`, `NO_PROXY` in any case, `ORVANO_SANDBOX` and `ORVANO_SANDBOX_*`) and every name starting `ORVANO_` in any case, kept for the context feature 57 adds (else `422` `secret.name_reserved`). Names are case sensitive (`Key` and `KEY` are two secrets). `value` is text of 1 to 32,768 UTF-8 bytes with no NUL (else `400`; an empty variable cannot be set, since `ISecretProtector` seals at least one byte). A problem about `value` names only the field and the bound and never quotes the input. A project holds at most `Functions:Secrets:MaxPerProject` (50) secrets whose names and values together take at most 49,152 UTF-8 bytes, counted under the transaction advisory lock `orvano.secrets:<project>` (`pg_advisory_xact_lock(hashtextextended(...))`, taken before the count) in the writing transaction; a replace is judged on the project's total with the old value's bytes taken out (stored length minus 45), so a replace at the cap that does not grow passes; else `409` `secret.limit_reached` naming which cap. The byte cap counts UTF-8 bytes, which are never fewer than the UTF-16 characters the executor counts against its 64 KiB, so it is the tighter of the two, and it leaves 16,384 bytes and 10 variables of the executor's caps for feature 57's context. A dry run checks everything and writes nothing.
- **AC-8** (secrets sealed): a value is stored only as `ISecretProtector` output (scope the project, purpose `functions.secret`, context the secret's name), so a sealed value copied to another name or project does not open. No API answer, problem detail, idempotency record, event payload, audit diff, job payload, log line (of `orvano`, the MCP tool runner or the executor) or metric holds a value or an unkeyed hash of one. The only derived values are keyed: the idempotency request hash is an HMAC under the master keyring over the body (spec 0006), and the executor's warm key is an HMAC under a key made at executor start, kept only in its memory and never logged (spec 0053). The value is opened only by the invoker (AC-10), only for the call it serves, and never kept past it.
- **AC-9** (secrets reach runs only): every invocation of a deployed function gets each project secret as an environment variable of the same name, read when the call starts, so a set or deleted secret takes effect at the next invocation (the changed environment gives a new warm key, so that call starts a new container and no container holding the old value serves it). A build never receives a secret: the build spec has no environment (spec 0055, AC-11), and a test sets secrets on the project, builds, and finds no value in the build request, the build log or the committed image.
- **AC-10** (the invoker): `FunctionInvoker.InvokeAsync(project, function name, request)` (internal to the Functions module; feature 57 routes to it) reads, in one short transaction behind the project wall, the function's limits, its active deployment's build `image_id` and every secret of the project; opens the secrets; and sends the executor one `SandboxInvocationRequest`: `project_id`, `image_id`, `key` the deployment ID, `limits` {`timeout_ms`, `memory_mb`, `concurrency`, each the stored value lowered to the current `Functions:Runs` maximum when the operator has lowered it, and `cpus` `Functions:Runs:Cpus` (1)}, `env` the secrets, and the caller's `request`. It holds no transaction during the call. It never logs or throws the request: an exception from the executor client is caught at that boundary and logged by type and the executor's problem `code` only (never a problem body, `detail` or exception message, which could carry the request), and `SandboxInvocationRequest` prints as a redacted record. It fails with `FunctionInvokeFailure` reasons: `not_found` (no such function), `not_deployed` (no active deployment), `secrets_unavailable` (any secret fails to open; the call is refused, never sent with some secrets missing), `busy` (`sandbox.busy`), `executor_unavailable` (unreachable, `sandbox.docker_unavailable`, `docker_too_old`, `runtime_unavailable`) and `internal` (any other executor problem, `sandbox.image_not_found` included, logged with the deployment ID; a deployment deleted under a call is the one known cause, and the 30 second image removal delay makes it rare). The executor's `outcome` (`ok`, `timeout`, `out_of_memory`, `crashed`, `start_failed`, `response_too_large`) comes back unchanged.
- **AC-11** (limits enforced, proven): through the real executor, a function built from the probe and invoked with the invoker's request shows: a call past `timeout_ms` ends `timeout` and the next call is a cold start; allocating past `memory_mb` ends `out_of_memory`; with `concurrency` 1 a second call made while the first is busy answers `busy`; the container's environment holds each secret and nothing named `ORVANO_` but `ORVANO_SANDBOX`; a rollback to the earlier deployment is answered by the earlier image on the very next call; and a changed secret is seen on the very next call.
- **AC-12** (events and audit): new events, each with its audit row (same `action` and `occurred_at`, diff through `AuditDiff`): `function_deployment.created` (payload `deployment_id`, `function_id`, `function`, `build_id`, `runtime`, `active`), `function_deployment.activated` (`deployment_id`, `function_id`, `function`, `build_id`, `previous_deployment_id` or null; diff `active` before and after), `function_deployment.deleted` (`deployment_id`, `function_id`, `function`, `build_id`; written with the `function_build.deleted` of its build), `secret.created`, `secret.updated` and `secret.deleted` (resource `secret`, payload `name` only; diff `name` on create and delete; on update the audit row is still written, with the diff `AuditDiff` makes from equal before and after (`name` only)). Secret events reach what every project event reaches (webhooks and server key realtime through `EventBodies`); realtime sends end users only row and file events, so a secret's name reaches members, keys and webhook endpoints, never an end user, and its value reaches none. `function.created`, `function.updated` and `function.deleted` payloads and diffs gain `timeout_ms`, `memory_mb` and `concurrency`; `function.deleted` gains `deployments_deleted`; `function_build.created` gains `deploy`. A deployment made by the build job writes `function_deployment.created` (and `function_deployment.activated` when active) in the transaction of `function_build.succeeded`. This feature adds no exception to the outbox rule.
- **AC-13** (surfaces): every endpoint is `management` with `.RequiresProject()`: reads `.RequiresRole(Viewer)`, changes `.RequiresRole(Developer)`. Agents: `.AllowsAgents(FunctionsRead)` on the deployment list and get and the secret list; `.AllowsAgents(FunctionsWrite)` on deploy, deployment create and activate, secret set and (unchanged) function create and update; no agent mark on the deployment and secret deletes. MCP tools: `deploy_function`, `list_function_deployments`, `activate_function_deployment`, `list_secrets`, `set_secret` (destructive, since it replaces a value). Operations: `function.deploy`, `function_deployment.create`, `function_deployment.list`, `function_deployment.get`, `function_deployment.activate`, `function_deployment.delete`, `secret.set`, `secret.list`, `secret.delete`. The contract, the SDKs (management targets) and `ContractCases` are regenerated.
- **AC-14** (CLI): `orvano functions deploy <name> [--dir <path>] [--no-wait]` packs and uploads like `functions build` with `deploy=true`, follows the log, and prints the deployment and whether it is active (exit `0` when the build succeeded and its deployment is active, `1` otherwise; `--no-wait` exits `0` once queued). `orvano functions update <name> [--runtime <id>] [--timeout <seconds>] [--memory <mb>] [--concurrency <n>]`. `orvano functions deployments list|activate|delete <name> [<deployment>]` and `orvano functions rollback <name>` (activates the newest deployment created before the active one; exit `1` with a message when there is none or when no deployment is active). `orvano secrets set <NAME> [<value>]` (with no value it reads standard input to its end, dropping one trailing newline, so the value stays out of shell history and the process list; a value given as an argument works but prints a warning to stderr saying so), `orvano secrets set --env-file <path>` (each `NAME=VALUE` line; blank lines and `#` comments skipped; one call per secret; a bad line is named by its number only, never its content), `orvano secrets list`, `orvano secrets unset <NAME>`. Each follows spec 0031's rules (`--json`, `--dry-run`, exit classes); an agent token works for every command but the two deletes and `secrets unset`. The CLI never prints a secret value, in `--json`, `--dry-run` or an error.
- **AC-15** (cleanup): `functions.forget_project` (spec 0055) also deletes the project's deployments and secrets rows; the Projects module deletes the project's data key as it does today, so a sealed value left anywhere can never open again.
- **AC-16** (observability): the meter `Orvano.Functions` gains `orvano.functions.invocations` (counter, tags `outcome` and, for refusals, `reason`), `orvano.functions.invocation.duration` (histogram, ms, tag `outcome`, from the executor's `duration_ms`) and `orvano.functions.deployments.activated` (counter). Logs name project, function, deployment and build IDs, outcomes and reasons; never a secret value, a request or response body or a header value. A test plants a secret value and a request body, runs set (also through MCP), list, deploy, invoke (with an executor fake that answers a problem quoting them) and delete, and finds neither in `orvano`'s log output, `core.events`, `core.audit_events`, `core.jobs` or `core.idempotency_keys`.
- **AC-17** (docs): the docs site gains `/docs/functions/deployments-and-secrets/` (deploy, the deploy flag and inline deploy, deployments and rollback, limits and their maxima, secrets: names, reserved names, size caps, when a change takes effect, that anyone who may deploy code can read every secret through it), linked in the Functions sidebar group after `runtimes-and-builds`; the sidebar test is updated; `/docs/cli/reference/` lists the new commands.

## Decision

**Chosen option**: Option B: deployment rows made from succeeded builds with one active per function, run limits stored on the function, and project secrets sealed in Postgres and read live by an invoker at every call.

A deployment is a small row pointing at a succeeded build, the function's settings hold its limits, and the invoker joins the function, its active deployment and the project's opened secrets into one executor request at call time, so rollback and secret rotation are both a row change that the next call follows.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`, for the CLI)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0055, AC-5 | `FunctionInfo` gains `timeout_ms`, `memory_mb`, `concurrency`, `active_deployment`; create and `PATCH` take the limits |
| Spec 0055, AC-6 | The build upload takes `deploy`; `source_format` gains `inline` |
| Spec 0055, AC-9 | A build with a deployment cannot be deleted (`function_build.deployed`); `Build` gains `deploy` and `deployment_id` |
| Spec 0055, AC-13 | `KeepSucceeded` counts and trims only builds with no deployment; `functions.forget_project` also removes deployments and secrets |
| Spec 0055, Follow-up | The feature 56 item is done here, with the MCP `deploy_function` on inline files |
| Spec 0053 | Unchanged wall. `IsReservedEnv` moves to `Orvano.Wire/Sandbox/SandboxEnv` so both sides share it; no new route, field or setting |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Orvano.Wire/Ids/` | `DeploymentId` (`dpl`) |
| `server/src/Orvano.Wire/Functions/` | `FunctionDeployment`, `CreateDeploymentRequest`, `DeployRequest` and `DeployFile`, `SecretInfo`, `SetSecretRequest`; `FunctionInfo` and `FunctionBuild` fields |
| `server/src/Orvano.Wire/Sandbox/` | `SandboxEnv` (`IsReserved`, used by the executor's `SandboxPolicy` and `InvocationRules` and by `orvano`) |
| `server/src/Modules/Orvano.Modules.Functions/` | `Deployments/` (endpoints, `DeploymentStore`, `DeploymentActivation`), `Secrets/` (endpoints, `SecretName`, `SecretStore`), `Invocations/` (`FunctionInvoker`, `InvocationPlan` (pure: function, deployment, secrets to request), `FunctionInvokeFailure`), `Builds/` (`deploy` flag, `InlineSource` beside `SourcePackage`, the job's deployment step), `Cleanup/` (forget project), `FunctionsOptions` (`Runs`, `Secrets`, `Deployments`, `Builds:MaxInlineMb`), errors, events, metrics; `InitialFunctions` regenerated |
| `cli/Orvano.Cli/Commands/Functions/`, `cli/Orvano.Cli/Commands/Secrets/` | AC-14 |
| `server/tests/Orvano.UnitTests/Functions/` | `SecretName`, `InvocationPlan`, `InlineSource`, settings, limit clamping |
| `server/tests/Orvano.IntegrationTests/Functions/` | Deployments, activation races, deploy on success, inline deploy, secrets API and sealing, the invoker with `FakeExecutor`, events, audit, the leak scan |
| `server/tests/Orvano.Executor.Tests/` | `FunctionRunLimitsTests` (AC-11) on the probe through `InvocationPlan` and the real executor |
| `contract/`, SDKs, `website/` | AC-13, AC-17 |

### Data model

Schema `functions` (the baseline `InitialFunctions` is regenerated; each new table behind the project wall with its `project_id` policy and index):

| Table | Column | Type | Rules |
|---|---|---|---|
| `functions` (new columns) | `timeout_ms` | `integer` | required, default 15000, check 1000 to 300000 |
| | `memory_mb` | `integer` | required, default 256, check 128 to 2048 |
| | `concurrency` | `integer` | required, default 5, check 1 to 100 |
| `builds` (new columns) | `deploy` | `boolean` | required, default false |
| | `source_format` | `text` | check gains `inline` |
| `deployments` | `id` | `uuid` | PK (`dpl_`) |
| | `project_id` | `uuid` | required |
| | `function_id` | `uuid` | required, FK `functions.id` on delete cascade |
| | `build_id` | `uuid` | required, unique, FK `builds.id` on delete no action (checked at the end of the statement, so a function delete's cascades remove both) |
| | `active` | `boolean` | required, default false |
| | `created_at` | `timestamptz` | required |
| | `activated_at` | `timestamptz` | null until first active |
| `secrets` | `project_id` | `uuid` | PK part |
| | `name` | `text` | PK part; check `^[A-Za-z_][A-Za-z0-9_]{0,127}$` |
| | `value` | `bytea` | required, `ISecretProtector` output only |
| | `created_at`, `updated_at` | `timestamptz` | required |

Indexes: `deployments (function_id) unique where active` (at most one active per function); `deployments (function_id, created_at desc, id desc)` for the list; `deployments (project_id)`; `secrets (project_id)` comes with the key. Column checks on the limits are the database's floor and ceiling; the settings in *Configuration required* are the live bounds.

### State transitions

A deployment: `inactive` ⇄ `active`, only by activation (another deployment's activation makes the active one inactive) → `deleted` (by hand when inactive, or with its function or project). A deployment is created active (explicit create with `activate` true, or the build job when no newer build's deployment is active) or inactive. A build with a deployment stays `succeeded` and is never trimmed.

### API surface

All `management`, all `.RequiresProject()`; the function path segment is its name.

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/functions` | POST | `name`, `runtime`, `timeout_ms`?, `memory_mb`?, `concurrency`? | `201` `FunctionInfo` | developer; agent write | `400`, `409` (spec 0055) |
| `/v1/functions/{function}` | PATCH | `runtime`?, `timeout_ms`?, `memory_mb`?, `concurrency`? | `FunctionInfo` | developer; agent write | `400`, `404` |
| `/v1/functions/{function}/builds` | POST | multipart `source`, query `deploy` | `201` `Build` | developer; agent write | spec 0055 |
| `/v1/functions/{function}/deploy` | POST | `files[]` (`path`, `content`, `encoding`, `executable`) | `201` `Build` | developer; agent write | `404`, `409` `function_build.limit_reached`, `413` `function_build.source_too_large`, `422` `function_build.source_invalid` |
| `/v1/functions/{function}/deployments` | POST | `build`, `activate`? | `201` `FunctionDeployment` | developer; agent write | `404` `function_build.not_found`, `409` `function_deployment.build_not_succeeded`, `function_deployment.exists`, `function_deployment.limit_reached` |
| `/v1/functions/{function}/deployments` | GET | `PageRequest` | `Page<FunctionDeployment>` | viewer; agent read | `404` |
| `/v1/functions/{function}/deployments/{deployment}` | GET | IDs | `FunctionDeployment` | viewer; agent read | `404` `function_deployment.not_found` |
| `/v1/functions/{function}/deployments/{deployment}/activate` | POST | IDs | `FunctionDeployment` | developer; agent write | `404` |
| `/v1/functions/{function}/deployments/{deployment}` | DELETE | IDs | `204` | developer | `404`, `409` `function_deployment.active` |
| `/v1/functions/{function}/builds/{build}` | DELETE | IDs | `204` | developer | adds `409` `function_build.deployed` |
| `/v1/secrets` | POST | `name`, `value` | `Secret` | developer; agent write | `400`, `409` `secret.limit_reached`, `422` `secret.name_reserved` |
| `/v1/secrets` | GET | `PageRequest` | `Page<Secret>` | viewer; agent read | none |
| `/v1/secrets/{name}` | DELETE | name | `204` | developer | `404` `secret.not_found` |

Every change supports `Idempotency-Key` and `Orvano-Dry-Run`. A dry run of an activation or a delete answers what it would do and changes nothing. Lists use `PageRequest`: deployments by `created_at` descending then `id` descending, secrets by `name`. The secret set answers `200` both when it creates and when it replaces, so a retry looks the same. No endpoint carries `.WithSecretResponse()`: no answer holds a secret.

### Value sourcing

| Action | Value produced / displayed | Source |
|---|---|---|
| Any | Project | `ITenantContext` (the `Orvano-Project` header or the agent token) |
| Create or update function | Limit defaults and bounds | `15000` for the timeout; `Functions:Runs:DefaultMemoryMb`, `DefaultConcurrency`; `MaxTimeout`, `MaxMemoryMb`, `MaxConcurrency` |
| Read function | `active_deployment` | The function's `deployments` row with `active` true (a join in the same query), or null |
| Upload or inline deploy | `deploy` | The query parameter; `true` for `/deploy` |
| Inline deploy | File modes | `executable`: `0755`, else `0644`; folders `0755` |
| Build job success | Deployment `id`, `created_at` | A new `DeploymentId`; the clock of the success transaction |
| Build job success | Whether it activates | The active deployment's build `created_at` and `id` against this build's, read under the function's row lock |
| Create deployment | `runtime`, `base_image` | The build's columns |
| Activate | `activated_at`, `previous_deployment_id` | The clock; the deployment that was active, read under the function's row lock |
| List deployments | `active`, order | The `active` column; `created_at` desc, `id` desc |
| Set secret | Stored value | `ISecretProtector.ProtectAsync(project, "functions.secret", value, name)` |
| Set secret | Count and size caps | `count(*)` and `sum(octet_length(name) + plaintext UTF-8 bytes)`: plaintext bytes are the sealed length minus 45 (`ISecretProtector`'s fixed overhead), under `orvano.secrets:<project>` |
| Set secret | `created_at`, `updated_at` | The clock; `created_at` kept on replace |
| Invoke | `image_id` | The active deployment's build `image_id` |
| Invoke | Warm key part `key` | The deployment ID text |
| Invoke | Limits | The function's columns, each lowered to the current `Functions:Runs` maximum; `cpus` from `Functions:Runs:Cpus` |
| Invoke | `env` | Every `secrets` row of the project, opened at call time |
| Rollback (CLI) | Target deployment | The newest deployment with `created_at` (then `id`) below the active one's, from the deployment list |
| CLI deploy | Deployment and active state | `Build.deployment_id` after the build ends, then `function_deployment.get` |
| Build answer | `deployment_id` | The `deployments` row of the build, or null |

### Key invariants

- A function has at most one active deployment (unique partial index), and only an activation or a create with `activate` changes which one, under the function's row lock.
- A deployment's build is `succeeded` with an `image_id`, belongs to the same function and is never trimmed or deleted while the deployment exists.
- A secret value exists in Postgres only sealed, and in plaintext only in the invoker's memory for one call, in the executor's request and in the run container's environment. It never reaches a build, a log, an event, an audit row, a job payload, an idempotency record, a metric or an API answer.
- A secret name never overrides a sandbox variable or an `ORVANO_` name.
- An invocation is sent with every secret of the project or not at all.
- Every limit the executor receives lies within both `orvano`'s current `Functions:Runs` bounds and the executor's own defaults (a unit test pins `orvano`'s maxima against them: timeout 300,000 ms, memory 2,048 MiB, concurrency 10, CPUs 2).
- Only a build container is ever committed to an image; a run container never is, so no image holds a secret.

### Security model

- Who: members by role (viewer reads deployments and secret names; developer deploys, activates, sets and deletes); agent tokens by scope, never the deletes; no key, user or guest reaches any of it.
- Secret readers: no API reads a value back. Anyone who may deploy code to the project (developer, or an agent with `functions.write`) can read every secret through their own function once feature 57 lets them call it; deploy power is secret read power. The docs page says so, and this is why secrets are project wide and not hidden behind a role higher than deploy.
- At rest: sealed by the project's data key under the master key (spec 0009), bound to project, purpose and name. In transit: the invocation request travels from `orvano` to the executor on the internal `executor` network over HTTP with the executor token (spec 0053); the executor passes the variables to Docker, which keeps them in the container's configuration on the host until the container is removed. Host root and the Docker group can read them (accepted: they own the machine).
- Tenant separation: secrets rows behind the project wall, the project scoped data key, per project images and networks (spec 0053), the image label check on every run, a warm key that includes the environment.
- Builds: no secret, no environment (spec 0055).
- Residual: a warm container of a replaced deployment, or one started with a rotated value, keeps running idle until the reaper removes it (default 5 minutes) and receives no call; code running in the background inside it in that window still holds the old value. Concurrency is capped per warm key, so during a switch the calls still in flight on the old deployment can briefly add to the new one's.

### Configuration required

`orvano` (`Functions:`, `FunctionsOptions`, `ValidateOnStart`, exit 1 naming the setting):

| Setting | Default | Purpose |
|---|---|---|
| `Runs:MaxTimeout` | `00:05:00` | Highest function timeout, 1 second to 5 minutes |
| `Runs:DefaultMemoryMb`, `Runs:MaxMemoryMb` | `256`, `1024` | Memory per run container; default 128 to the max, max 128 to 2,048 (the executor's `Sandbox:MaxMemoryMb` default) |
| `Runs:DefaultConcurrency`, `Runs:MaxConcurrency` | `5`, `10` | Containers per deployment at once; default 1 to the max, max 1 to 10 (the executor's `Sandbox:MaxContainersPerProject` default) |
| `Runs:Cpus` | `1` | CPU share per run container, 0.1 to 2 |
| `Secrets:MaxPerProject` | `50` | Secrets per project, 1 to 90 (the executor takes 100 variables; 10 stay for feature 57's context) |
| `Deployments:MaxPerFunction` | `1000` | Deployments kept per function, 1 to 100,000 |
| `Builds:MaxInlineMb` | `5` | Largest inline deploy body, 1 to 32 |

No new Compose variable and no executor setting. An operator who lowers an executor maximum below `orvano`'s sees invocations fail `internal` with the executor's `sandbox.limit_out_of_range` logged; the docs page says to keep the two in step.

### Observability

AC-16's meter and log rules.

### Critical test scenarios

- Happy path: create a function with limits, upload with `deploy=true`, the fake executor succeeds, the deployment exists and is active, `FunctionInfo.active_deployment` names it, events and audit rows, verifies **AC-1**, **AC-2**, **AC-4**, **AC-12**.
- Inline deploy: an agent deploys three files with one `executable`, the stored tar holds them with the right modes and folders; each path rule and the size caps refuse with nothing stored, verifies **AC-3**, **AC-13**.
- Rollback: two deployments, activate the first, the invoker's next request names the first image; activating the active one writes nothing, verifies **AC-5**, **AC-10**.
- Races: two `deploy=true` builds finishing out of order leave the newer build active; two parallel activations leave exactly one active; a delete racing an activation of the same deployment ends with either a deleted inactive deployment or an active undeleted one, verifies **AC-2**, **AC-5**, **AC-6**.
- Delete rules: the active deployment `409`; an inactive one goes with its build, log and image; a deployed build `409` on build delete; `KeepSucceeded` spares deployed builds, verifies **AC-6**.
- Secrets API: set, replace (keeps `created_at`), list, delete; reserved names in every case; the count and byte caps under parallel sets; dry run writes nothing; the stored bytes are not the plaintext, and a sealed value copied to another name fails to open, verifies **AC-7**, **AC-8**.
- Secrets at call time: the invoker's request carries every secret; a changed value appears in the next request; a value that fails to open refuses the call with `secrets_unavailable`; a build request of a project with secrets holds none, verifies **AC-9**, **AC-10**.
- Invoker failures: no function, no active deployment, busy, executor away, image gone, verifies **AC-10**.
- Real executor: timeout, out of memory, concurrency `busy`, the environment, rollback and rotation on the next call, verifies **AC-11**.
- Leak scan: a planted secret value and body are absent from logs, events, audit rows, job payloads and idempotency rows, also when the executor answers a problem quoting them and when an over long or NUL value is refused, verifies **AC-8**, **AC-16**.
- Access: a viewer cannot set a secret, deploy or activate (`403`); an agent can deploy, activate and set but not delete; another project's deployment or secret is `404`; secrets of project A never reach project B's invocation, verifies **AC-13**, **AC-7**.
- Purge: `project.deleted` removes deployments and secrets rows, verifies **AC-15**.
- CLI: `functions deploy` follows to an active deployment, `rollback`, `secrets set` from stdin and `--env-file`, `--json`, `--dry-run`, verifies **AC-14**.

## Build plan

Tracer bullet: one deploy and one invocation with a secret through every layer first, then each part thickened.

1. Wire: `DeploymentId`, `SandboxEnv` (moved from the executor, which now calls it), the new wire types and fields; the schema change (limits, `deploy`, `inline`, `deployments`, `secrets`, wall policies) by regenerating `InitialFunctions`; `FunctionsOptions` sections, satisfies **AC-1**, **AC-4**, **AC-7**
2. The tracer: function limits on create and `PATCH`; `deploy=true` on the upload; the job's deployment step; secret set; `InvocationPlan` and `FunctionInvoker`; an integration test with `FakeExecutor` that deploys, sets a secret and invokes; events and audit for each, satisfies **AC-1**, **AC-2**, **AC-7**, **AC-8**, **AC-9**, **AC-10**, **AC-12**
3. Deployments API: create, list, get, activate, delete; the build delete refusal; `KeepSucceeded` sparing deployed builds; the cap; the races; tests, satisfies **AC-4**, **AC-5**, **AC-6**
4. Secrets API: list, delete, reserved names, both caps under the lock, dry runs; the sealing tests, satisfies **AC-7**, **AC-8**
5. Inline deploy: `InlineSource` on `SourcePaths`, the size caps, the endpoint; tests, satisfies **AC-3**
6. Invoker failures, limit lowering, metrics, the leak scan, satisfies **AC-10**, **AC-16**
7. `FunctionRunLimitsTests` against the real executor, satisfies **AC-11**, **AC-9**
8. Cleanup: `forget_project` removes deployments and secrets; tests, satisfies **AC-15**
9. Surfaces: marks, MCP tools, contract export, `ContractCases`, SDK regeneration; the pinned lists and counts (9 new operations, 5 new MCP tools, 6 new event types, the `dpl` prefix, 2 new walled tables in `ProjectWallTests`, the new errors); the CLI commands, satisfies **AC-13**, **AC-14**
10. Docs page, CLI reference, sidebar test, satisfies **AC-17**

## Consequences

**Positive**:
- Rollback is a row change: no rebuild, no image copy, and the next call follows it.
- Rotating a leaked secret takes effect on the next call, and no rollback can bring the old value back.
- Features 57, 58 and 60 plug into one invoker and one "make a deployment" step instead of each deciding what runs.
- Agents can deploy without a zip, through MCP, with the same checks as an upload.

**Negative / tradeoffs**:
- Every invocation reads the function, its deployment and all project secrets, and opens each secret (a cached data key and one AES operation per secret): a few hundred microseconds per call, measured later before any cache is added.
- Every deployment keeps its image, so disk grows with deploys until someone deletes old deployments; the only bound is `MaxPerFunction`.
- Limits live on the function, not the deployment, so a rollback keeps today's limits; a release that needed more memory must be rolled back with its limit changed by hand.
- Secrets are project wide: every function of the project gets every secret, and anyone who may deploy can read them all.
- No way yet to take a function offline without deleting it (Follow-up).

**Neutral**:
- `InitialFunctions` is regenerated, so contributors recreate their dev databases.
- Nothing calls the invoker from outside until feature 57; its tests drive it directly.

## Follow-up

- [ ] Feature 57: route HTTP triggers and SDK calls to `FunctionInvoker`, add the context variables under `ORVANO_` (the 10 variables and the bytes left free here), and map `FunctionInvokeFailure` to HTTP answers
- [ ] Feature 61: the console's deployments list, activate and delete, the deploy upload with `deploy=true`, the limits form and the secrets page
- [x] Feature 60: a push build with `deploy=true` (spec 0066)
- [ ] Take a function offline without deleting it (a deactivate action), with the executor removing that deployment's warm containers at once
- [ ] A per deployment limits override, if rollbacks that need their old limits turn out common
- [ ] Measure the invoker's per call read and open; cache a project's opened secrets for a few seconds keyed by a version only if it matters
