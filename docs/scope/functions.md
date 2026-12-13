# Scope: Functions

User code in Node.js, Dart and .NET, built and run in sandboxed containers by the executor. Part of the [Orvano scope](index.md).

## M5 (Phase 2: Core services)

### 54. Function sandbox & executor · done · Beta
The boundary around untrusted code, for both builds and runs. Sites reuse it in M8. A gap here hands over the server, so it gets the stricter tier.
**Done when:** the executor builds and runs each function in its own container through the restricted socket proxy, never the raw socket; containers have CPU and memory limits, a read only root filesystem, no route to the platform network and an egress allowlist; warm containers are reused; gVisor can be turned on as extra hardening; tests prove a function cannot reach Postgres or the host.
Spec [0053](../specs/0053-function-sandbox-executor/index.md)
- [x] Design it (spec): `/architect function sandbox & executor`
- [x] Build it: `/develop function sandbox & executor`
  - [x] Tracer bullet: wire types, Functions module and `executor status`, control API, Docker client, Compose and AppHost, one build, run and egress call end to end (AC-1 to AC-7, AC-10, AC-12, AC-13)
  - [x] Thicken runs, builds and egress: input rules, admission and eviction, failure outcomes, image delete, every egress rule, cleanup and purge (AC-3, AC-5 to AC-7, AC-11)
  - [x] Prove the wall: socket proxy allowlist, isolation and escape suites with positive controls, the gVisor CI job (AC-1, AC-4, AC-8 to AC-10)
  - [x] Close: metrics and the log scan, docs page, deploy README (AC-14, AC-15)
- [x] Verify it: `/check verify function sandbox & executor`
- [x] Test it: `/test function sandbox & executor` (Beta: escapes, limits, network isolation, timeouts, other projects unreachable)

### 55. Function runtimes & builds · done · Beta
The three runtimes and the build path that turns source into a runnable image.
**Done when:** Node.js 22, Dart 3 and .NET 10 each have a base image, a small HTTP shim and a starter template; the worker queues a build, the executor builds and stores the image, and build logs stream live.
Spec [0055](../specs/0055-function-runtimes-builds/index.md)
- [x] Design it (spec): `/architect function runtimes & builds`
- [x] Build it: `/develop function runtimes & builds`
  - [x] Tracer bullet: the runtime catalog and wire types, the Node image and template, the executor's `started` line and `base_image_id`, the `functions` schema, function and build create, the build job, logs and the build read with a fake executor (AC-1 to AC-8, AC-14, AC-16)
  - [x] Thicken the API: lists, update, delete, cancel, caps, the long poll, failure mapping, interrupted builds, cleanup, retention and project purge (AC-5, AC-7 to AC-10, AC-13)
  - [x] The Dart and .NET runtimes, and the security suites: hostile archives and builds, secrets, cache isolation, pinning, log scans (AC-2 to AC-4, AC-6, AC-10 to AC-12, AC-18)
  - [x] Surfaces and close: marks, MCP tools, contract and SDKs, CLI, Compose, AppHost, release, smoke test, metrics, docs (AC-15, AC-17 to AC-19)
- [x] Verify it: `/check verify function runtimes & builds`
- [x] Test it: `/test function runtimes & builds` (Beta: hostile build scripts, resource and time limits, build cache isolation, secrets not leaking into logs or images, runtime version pinning)

### 56. Function deployments & secrets · done · Beta
Deploy a function, keep every version, and give it its secrets and limits.
**Done when:** a function deploys from `orvano functions deploy` or a zip upload; every deployment is kept and switching the active one is an instant rollback; project secrets reach the function as environment variables; the timeout (15 seconds by default, up to 5 minutes), memory and concurrency caps are enforced.
Spec [0060](../specs/0060-function-deployments-secrets/index.md)
- [x] Design it (spec): `/architect function deployments & secrets`
- [x] Build it: `/develop function deployments & secrets`
  - [x] Tracer bullet: wire types and the schema, function limits, deploy on success, secret set, the invoker with a fake executor, events and audit (AC-1, AC-2, AC-7 to AC-10, AC-12)
  - [x] Deployments, activation and delete with their races; the secrets API, caps and sealing; inline deploy (AC-3 to AC-8)
  - [x] Invoker failures, metrics, the leak scan, the real executor limits suite and project purge (AC-10, AC-11, AC-15, AC-16)
  - [x] Surfaces and close: marks, MCP tools, contract and SDKs, the CLI, docs (AC-13, AC-14, AC-17)
- [x] Verify it: `/check verify function deployments & secrets`
- [x] Test it: `/test function deployments & secrets` (Beta: secrets never in a log, event, audit row, idempotency record or build; executor enforced limits; activation and delete races)

### 57. HTTP triggers & direct calls · done · Beta
Call a function over HTTP or from an SDK, with the context it needs.
**Done when:** a function answers at `/fn/<project>/<function>` and from SDK calls; it receives the request, the calling user if there is one, and a short lived server key scoped to the project; its structured logs are captured.
Spec [0062](../specs/0062-http-triggers-direct-calls/index.md)
- [x] Design it (spec): `/architect http triggers & direct calls`
- [x] Build it: `/develop http triggers & direct calls`
  - [x] Tracer bullet: wire types and the schema, `/fn` for a guest under `any` through `FunctionCalls`, the context headers and env, the run record, the executor's nonce and log follow, the Node shim markers (AC-1, AC-2, AC-5, AC-11, AC-12)
  - [x] Callers, rules and the function key: invoke rules and the agent rules, `ICredentialCheck` reading with the `kid` rule, the one `404`, rate limits, the `orf_` key, the `function` actor, depth (AC-1 to AC-4, AC-7, AC-8)
  - [x] Answers and direct calls: header allowlist and echo redaction, CORS, failures, cancel, caps and the in flight budget, `function.invoke` with dry run (AC-2, AC-6, AC-9, AC-10, AC-21)
  - [x] Logs and the API route: Dart and .NET markers, caps and settle, redaction and structure, the egress API route (AC-12, AC-13, AC-16)
  - [x] Runs, close and surfaces: runs API, trim, purge, metrics, the secret cost, the leak scan, the end to end limits suite, marks, MCP tools, contract, SDKs, CLI, docs, smoke test (AC-14, AC-15, AC-17 to AC-20, AC-22)
- [x] Verify it: `/check verify http triggers & direct calls`
- [x] Test it: `/test http triggers & direct calls` (Beta: the function key scoped to its project and expiring, the caller identity only from a verified credential, request size, time and concurrency caps, no secret or key in a log, event, audit diff, run or answer)

### 58. Event & cron triggers · done · Beta
Run a function when something happens or on a schedule.
**Done when:** a function runs on events from the catalog (such as `db.orders.created`) and on cron schedules; each run is recorded with its outcome.
**From spec 0062:** run through `FunctionCalls` with triggers `event` and `cron` (the `functions.runs.trigger` check gains them), each with its own function key and depth 1, and record runs the same way.
Spec [0064](../specs/0064-event-cron-triggers/index.md)
- [x] Design it (spec): `/architect event & cron triggers`
- [x] Build it: `/develop event & cron triggers`
  - [x] Tracer bullet: wire and schema, the shared webhook pattern types, an event trigger, the consumer, firings and `functions.fire_event` through `FunctionCalls` as `system` (AC-1, AC-5, AC-7, AC-8, AC-10, AC-14)
  - [x] Triggers API in full and cron: CRUD, validation, limits, the agent rule, events and audit, data schedules, `functions.fire_cron`, cleanup on every delete path (AC-2 to AC-6, AC-9, AC-17, AC-18)
  - [x] Fire rules and chains: fire time checks, refusal runs, retries, job limits, backlogs, the core chain stamp, self events, depth in the consumer (AC-11 to AC-16)
  - [x] Close: metrics, the leak scan, marks, MCP tools, contract and SDKs, CLI, docs (AC-19 to AC-22)
- [x] Verify it: `/check verify event & cron triggers` (the live stack steps run in the smoke test on the pull request; see verify.md)
- [x] Test it: `/test event & cron triggers` (Beta: only the project's own events, the scoped key, loops bounded, cron validated and capped, every run recorded, no secret in a log, event or audit diff)

### 60. GitHub App & push deploys · done · Beta
Deploy on push, through a GitHub App that belongs to this instance. Sites reuse it in M8.
**Done when:** the console wizard creates a GitHub App for this instance through the app manifest flow; a repo, branch and folder can be linked to a function; a push builds and deploys it; an instance GitHub cannot reach is pointed at CLI deploys from CI instead.
**From spec 0060:** a push uploads its build with `deploy=true`, so it deploys on success like `orvano functions deploy`.
Spec [0066](../specs/0066-github-app-push-deploys/index.md)
- [x] Design it (spec): `/architect github app & push deploys`
- [x] Build it: `/develop github app & push deploys`
  - [x] Tracer bullet: the GitHub module and schema, the Contracts interfaces, the Functions schema change, the GitHub stub, `GitHubClient` on the guard, manifest start and callback, link set, the signed webhook, `FunctionPushTarget` and `functions.deploy_push` with `SourcePackage`'s GitHub mode, one test from manifest to a deployed build (AC-1 to AC-3, AC-6 to AC-9, AC-11)
  - [x] Webhook and deploy job in full: every refusal, rate limits, stale and duplicate, path filters, order and races, failed builds by reason, retries, hostile archives, token revocation, metrics and tenant log entries (AC-6, AC-7, AC-9, AC-11, AC-18)
  - [x] App and links APIs in full: get, delete, installations, repositories, deliveries, the public URL check, link get and delete, deploy now, events and audit, cleanup and the trim (AC-4, AC-5, AC-8, AC-10, AC-12, AC-13, AC-17)
  - [x] Surfaces and close: marks, MCP tools, contract and SDKs, the CLI, the leak scan, the console section, docs and the smoke test (AC-14 to AC-16, AC-18 to AC-20)
- [x] Verify it: `/check verify github app & push deploys`
- [x] Test it: `/test github app & push deploys` (Beta: the App's private key, webhook secret and client secret sealed; the webhook signature and replay checks; installation tokens narrowed to one repository; every GitHub call through the outbound guard; no secret in a log, event, audit row, URL or build)

### 61. Functions console · in-progress
The console pages for running and watching functions.
**Done when:** the console covers the function list, deployments, run history, logs, an invoke panel, triggers, secrets and the GitHub link.
**From spec 0060:** the deployments list with activate and delete, the deploy upload with `deploy=true`, the limits form (timeout, memory, concurrency) and the secrets page (names only, set and unset).
**From spec 0062:** run history and logs from `function_run.list` and `function_run.get`, the `invoke` rule editor, and an invoke panel (a member's call needs a `management` invoke, which 0062 left out).
**From spec 0066:** the per function GitHub link page: pick an installation, repository, branch and folder from `github_installation.list` and `github_repository.list`, set and remove the link, deploy now, and show `last_build`.
**From spec 0065:** a function's live log view reads the tenant stream with `log.list?function=<fnc_ id>` (service `functions`: its lines and run end entries); a run's own lines stay on `function_run.get`.
Spec [0068](../specs/0068-functions-console/index.md)
- [x] Design it (spec): `/architect functions console`
- [ ] Build it: `/develop functions console`
  - [ ] Tracer bullet: the area, list, New function, function tabs, long calls, Deploy zip, builds, build log sheet and deployments (AC-1 to AC-7, AC-16, AC-17)
  - [ ] Settings and secrets: runtime, limits, the invoke rule, delete, the Secrets page (AC-11, AC-15)
  - [ ] Runs, invoke and live logs: the run list and sheet, the invoke panel, the follow loop (AC-8 to AC-10, AC-12, AC-18)
  - [ ] Triggers and GitHub link (AC-13, AC-14)
  - [ ] Close: roles, accessibility, docs page and sample (AC-19 to AC-22)
- [ ] Verify it: `/check verify functions console`
- [ ] Test it: `/test functions console` (Alpha)

## Deferred
- **Python and more runtimes**: beyond Node.js, Dart and .NET
- **GitLab and Bitbucket deploys**: beyond GitHub
- **GitHub Enterprise Server**: a configurable GitHub host for push deploys (from spec 0066)
- **GitHub commit statuses**: report build results back to GitHub (from spec 0066)
- **Rotate the GitHub webhook secret**: from the console (from spec 0066)
- **One archive per push**: download a commit once for every link of a repository (from spec 0066)
- **A public GitHub App**: for repositories spread across GitHub accounts (from spec 0066)
- **Long running jobs**: work past the 5 minute cap
- **GPUs**: functions with graphics cards
- **Workflows**: several steps chained with state
- **Take a function offline**: deactivate without deleting, removing the deployment's warm containers at once (from spec 0060)
- **Per deployment limits**: a rollback that brings back the limits its release ran with (from spec 0060)
