# 0060. Function deployments and secrets: rationale

## Context

Feature 55 (spec 0055) turns uploaded source into an image and records it as a build; nothing runs a build yet. The executor (spec 0053) can already run an image with limits (`timeout_ms`, `memory_mb`, `cpus`, `concurrency`) and an `env`, reusing warm containers whose warm key covers the image, a caller key, the limits and the environment. The design spec fixes what comes next: "Every deployment is kept; switching the active one is an instant rollback", "project secrets as env vars", and "timeout 15s by default, configurable up to 5 min; memory and concurrency caps per function". The design spec's security section says function secrets use envelope encryption under the project's data key (spec 0009), which `ISecretProtector` provides and the webhooks and email modules already use.

The forces. Features 57 (HTTP triggers and direct calls), 58 (event and cron triggers), 60 (GitHub deploys) and 61 (the console) all start from this one: each needs to know which image a function runs and with what. A deploy must not hold an HTTP request open through a build that can take minutes, and the CLI, the console and a GitHub push all need "build, then go live if it worked" without staying connected. Secrets are the most sensitive values a tenant gives Orvano: a leaked key must be rotatable at once, a rollback must never bring a rotated key back, and no value may reach a build (tenant build scripts and third party packages run there with registry egress), a log, an event (events fan out to webhooks and realtime), an audit diff or an idempotency record. The executor caps a call's environment at 100 variables and 64 KiB, and feature 57 still has to add its own context (the project, the API URL, a short lived server key). AI agents deploy too, and MCP cannot carry a zip, so an agent needs a JSON way in.

The feature is Beta (security critical): the brief names secret handling and executor enforced limits as the walls to prove.

## Interview answers (settled from the design spec, earlier specs and AGENTS.md)

The session ran without a human in the loop; each question below was answered from the sources named, and none needed a product decision the design spec leaves open.

| Question | Answer | Source |
|---|---|---|
| What is a deployment? | A record pointing at one succeeded build of the function; at most one active per function | Design spec ("every deployment is kept; switching the active one is an instant rollback"); spec 0055 keeps builds apart from deployments |
| Are deployments trimmed? | No. Kept until deleted by hand or with the function; a per function cap (1,000) only stops abuse | Design spec ("every deployment is kept") |
| How does a deploy avoid waiting on a build? | The build carries `deploy`; the build job makes the deployment in the success transaction | Spec 0055's queued build job; CLI, console (61) and GitHub (60) all need it |
| Which deployment wins when two deploy builds finish out of order? | The one from the newer build; the older one is kept inactive | "Deploy" means "ship this version", and the newer upload is the newer intent |
| Are secrets per project or per function? | Per project, every function gets all of them | Design spec ("project secrets as env vars", "Project ... secrets"), CLI `orvano secrets set|list|unset` |
| Are secrets snapshotted into a deployment? | No, read at every call | Rotation must take effect at once and a rollback must not restore a rotated key (security) |
| Can a secret value be read back? | Never through the API | Standard for secret stores; deploy power already gives read power through code |
| Who may set secrets and deploy? | Developer and up; agents with `functions.write`; deletes not for agents | Spec 0011 (changes developer), spec 0055's agent rules (no deletes) |
| Where do limits live? | On the function, applied at the next call | Design spec ("memory and concurrency caps per function") |
| Default and maximum timeout? | 15 seconds, up to 5 minutes | Design spec and scope row |
| Memory and concurrency defaults? | 256 MiB and 5, maxima 1,024 MiB and 10, each within the executor's defaults | Executor defaults (spec 0053: `MaxMemoryMb` 2048, `MaxContainersPerProject` 10, total budget 4096) |
| CPU per run? | One instance setting (`Runs:Cpus`, default 1), not per function | The design spec names only timeout, memory and concurrency per function |
| Who calls a function in this feature? | Nobody from outside; an internal invoker that 57 routes to | Scope rows 56 and 57 (57 owns HTTP and SDK calls, with the caller and a server key) |
| How does an agent deploy without a zip? | A JSON inline files endpoint, the MCP `deploy_function` | Design spec MCP tool list; spec 0055 Follow-up |
| HTTP verb for setting a secret? | `POST /v1/secrets` as an upsert | No endpoint in the contract uses `PUT`, and the SDK generator, CLI and MCP paths are proven only on the others |
| New outbox exceptions? | None | Every change here writes an event |
| References section? | None (the earlier function specs carry none) | Spec 0053, 0055 |

## Options considered

### Option A: An active build pointer on the function, no deployment records

The function gains `active_build_id`; "deploying" sets it, a rollback sets it back. Limits and secrets as in Option B.

**Pros**:
- The fewest rows and endpoints: no new ID, no new table.
- Nothing to keep in step between builds and deployments.

**Cons**:
- "Every deployment is kept" has nothing to point at: the list of deployments is a guess (every succeeded build), and an undeployed build looks the same as a deployed one.
- Retention cannot tell a build someone deployed from one that only passed, so either every succeeded build is kept forever or rollback targets vanish under `KeepSucceeded`.
- GitHub deploys (60) and the console (61) need a per deploy record (when it went live, from which push); it would be added later anyway.

### Option B: Deployment rows from succeeded builds, limits on the function, live project secrets (chosen)

A `deployments` row per deployed build with an `active` flag (one per function), limits stored on the function, secrets sealed in their own table and opened by an invoker at every call.

**Pros**:
- Rollback and rotation are each one row change that the next call follows, with no rebuild.
- A deployed build is visibly different from a passed one, so retention can spare exactly the deployed ones.
- One invoker builds the executor request for every later trigger.

**Cons**:
- A rollback keeps today's limits, not the ones the old version ran with.
- Every call reads and opens all project secrets.
- Two tables and a dozen endpoints more.

### Option C: Immutable deployment snapshots (build, limits and secrets copied at deploy time)

A deployment freezes its build, its limits and a sealed copy of the project's secrets when it is made; a call reads only the active deployment. Changing a secret or a limit means deploying again.

**Pros**:
- What runs is exactly what was deployed: a rollback restores code, limits and configuration together.
- One read per call, no secret table join.

**Cons**:
- Rotating a leaked key needs a new deployment, and every rollback brings the leaked value back: the opposite of what a secret store should do.
- Every deployment holds a copy of every secret, multiplying the sealed values to protect and delete.
- A secret change made in the console would silently do nothing until the next deploy, a known source of confusion on platforms that work this way.

### Sub decision: secrets per function or per project

- **Per function secrets** (each function lists the names it may see): least privilege between functions, but the design spec says project secrets, the CLI has no function argument on `secrets set`, and anyone who may deploy one function may deploy another that reads them all, so the wall would be thin.
- **Per project secrets (chosen)**: matches the design spec and the CLI, one place to rotate; the docs page states that every function and every deployer sees all of them.

## Rationale

Option B wins on the forces that decide a Beta feature about secrets. Rotation must take effect at once and a rollback must never undo it; only reading secrets at call time gives both, which rules out Option C however tidy its snapshots are. Option A would make "every deployment is kept" unenforceable, because retention could not tell a rollback target from a build that merely passed; the deployment row is the smallest thing that lets spec 0055's `KeepSucceeded` keep trimming while every deployed build stays.

Limits on the function follow the design spec's words ("caps per function") and let an operator tighten a runaway function without a deploy; the cost, a rollback that keeps today's limits, is named in the consequences and left as a follow-up if it bites. Deploying through the build job's success transaction means the CLI, the console and a GitHub push need no connection that outlives the upload, and the rule "the newer build wins" keeps two racing deploys from leaving older code live.

The executor already enforces every limit and keeps containers with different environments apart through the warm key, so the wall from spec 0053 stays exactly as proven; the only executor change is moving the reserved name rule into `Orvano.Wire` so `orvano` refuses those names at set time rather than at call time. Reserving the whole `ORVANO_` prefix and ten variables now keeps room for feature 57's context without a breaking change to anyone's secrets later.

## Cross check (2026-12-12)

A read only review on another model (Sonnet) found 21 items; every recommended fix was applied before acceptance, and none changed the decision. It confirmed the claims about existing code: the 45 byte sealing overhead, the sandbox's reserved names and the executor's 100 variable and 64 KiB caps. The load bearing fixes:

- **Leak paths.** A problem about a secret value names only the field and the bound. The invoker logs an executor failure by type and problem `code` only, and the invocation request prints redacted, so no exception or problem body carries the request. The leak scan covers `core.idempotency_keys`, the MCP set and an executor problem that quotes its input. The AC now names the two keyed values that derive from a secret (the idempotency HMAC, the executor's warm key HMAC), which were already keyed.
- **Bounds.** A value is 1 to 32,768 bytes, since `ISecretProtector` cannot seal an empty one. A replace is judged on the net change. The UTF-8 byte cap is shown to be tighter than the executor's character count, and the room left for feature 57 is stated.
- **Races.** Deploy on success runs only after the conditional `succeeded` write, under the function's row lock, and writes its log line before the status. The deployment count, activation and deployment delete all take the function's row lock and read the deployment again. Activation turns the old one off before the new one on, so the unique partial index never sees two. Every build delete carries `NOT EXISTS` on deployments, so no trim hits the foreign key.
- **Surfaces.** A rollback is not sticky against a later deploy, and `functions rollback` exits 1 when nothing is active. A secret given as a CLI argument warns. An `--env-file` error names the line number only. Secret event names reach members, keys and webhooks, never end users. The pinned lists the build must update are named.

Left as it was: `sandbox.image_not_found` under a call stays `internal`, because the 30 second image removal delay makes the race rare and a retry would only hide it.
