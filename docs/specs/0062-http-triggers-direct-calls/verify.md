# Verify: HTTP triggers and direct calls · spec 0062 · updated 2026-12-12

_Steps derived from spec 0062 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): run `deploy/smoke-test.sh`, which builds the `orvano`, `orvano-executor` and Node runtime images from this checkout (tag `0.3.0-dev`) and now calls functions through Caddy at `/fn`, including a probe function for the end to end limits. Then build the native CLI (`dotnet publish cli/Orvano.Cli -c Release -r <rid>`) and start a local stack from the same images with a config folder of its own, so your real CLI login stays as it is:

```bash
export ORVANO_CONFIG_DIR="$(mktemp -d)"
orvano dev --name v62 --port 7462 --image-tag 0.3.0-dev --runtime-registry ghcr.io/orvanohq
```

Remove it afterwards with `orvano dev reset --name v62 --yes`.

## The HTTP trigger and the limits, end to end (smoke test, through Caddy, the real executor and Node)

- [x] `GET /fn/<project>/smoke/orders?x=1` on a closed function → `404` `function.not_found`; after `PATCH` `invoke: ["any"]`, `POST /fn/<project>/smoke/orders?x=1` with a forged `Orvano-User-Id` → the function's `200` with path `/orders`, an `Orvano-Run` header and the sandbox CSP; `GET .../runs/<run>` → `ok`, `http`, `guest`, `200` → AC-1, AC-2, AC-6, AC-11
- [x] The probe function echoes its headers: a guest's forged `Orvano-User-Id` never arrives (`user: null`, caller `guest`); with a real user token `Orvano-User-Id` is that user; `Orvano-Key` and `Orvano-User-Token` come back as `[redacted]` → AC-3, AC-5, AC-6, AC-17
- [x] The probe reads a row of its project's `notes` table with `fetch(ORVANO_API_URL + "/v1/db/notes/<id>")` and `Orvano-Key` → `200` with the row; the same key with another project's `Orvano-Project` → `403` `project.mismatch` → AC-7, AC-16, AC-17
- [x] A body one byte over 6 MiB → `413` `function_call.body_too_large` and the run count does not change; with `concurrency` 1 a second call during a slow one → `503` `function_call.busy` with `Retry-After: 1`; a call past `timeout_ms` (4 s) → `504` `function_call.timeout`, its run is `timeout` and keeps the line printed before it → AC-2, AC-10, AC-11, AC-12, AC-17
- [x] The probe prints its secret's value, its key and the user token: the run's log line reads `secret [redacted] key [redacted] token [redacted]`, and neither the value nor the token is in the run; 15 seconds after the call the handed back key is refused with `401` `auth.function_key_expired` → AC-7, AC-13, AC-17
- [x] The smoke test's later step finds no `orvano` or `orvano-executor` log line holding the secret's value → AC-19

## The CLI and MCP against a real stack (`orvano dev`)

- [x] `orvano functions deploy hi --dir hi`, then `orvano functions invoke hi -X PUT --path /a --query x=1 -H 'X-One: 1' -d hello` → the function sees `PUT`, `/a`, `?x=1`, `hello`, caller `account`, trigger `call`, `X-One: 1`; the summary `hi answered 200 in … ms (cold start). Run run_…` → AC-5, AC-9, AC-20
- [x] `orvano functions invoke hi --data-file in.json 2>/dev/null` → stdout holds the function's body alone, the UTF-8 file arrived as text; a binary file arrives as its bytes; the summary goes to stderr → AC-20
- [x] `orvano functions runs list hi` → a table of runs with `ok 200 … call account acc_…`; `orvano functions runs get hi <run>` → the line `info  handled {"path":"/a"}`, the function's JSON log line shaped into level, message and fields → AC-13, AC-14, AC-20
- [x] With an agent token holding `functions.write` (`ORVANO_TOKEN`), `orvano functions invoke hi` on the closed function → `404` `function.not_found`, exit `5`: an agent calls `function.invoke` under the rules → AC-1, AC-9, AC-20
- [x] `tools/list` on `/mcp` with an agent token holding `functions.read` and `functions.write` → `invoke_function` (destructive), `list_function_runs` and `get_function_logs` → AC-20

## Commands

- [x] `dotnet test` on `FunctionCallTests` and `FunctionCallLeakTests` (integration, real Postgres) → 35 pass: guests, users, keys and function keys, invoke rules and the one `404`, caps, CORS on `/fn`, every failure code, the member twin `function.test_invoke` as `account`, dry runs, runs list and get, the trim by age and count, and the leak scan over logs, events, audit rows, jobs, idempotency answers and runs → AC-1 to AC-4, AC-6 to AC-11, AC-14, AC-15, AC-19, AC-21
- [x] `The_secret_read_cost_with_50_secrets_is_measured` → `prepare median 7.10 ms over 40 calls with 50 secrets` (see the note below) → AC-18
- [x] `dotnet test` on `Orvano.Executor.Tests` (Docker) → 500 pass, including `FunctionCallTests` (each call gets only its own lines, cold and warm; the nonce never reaches the handler; a forged marker stays in its own call; the line cap with `logs_dropped`; a timeout keeps its output; the API route plain and through a `CONNECT` tunnel, with every refusal) and `FunctionRuntimeTests` (complete logs in node22, dart3 and dotnet10) → AC-12, AC-13, AC-16
- [x] `dotnet test` on `FunctionCallUnitTests`, `McpUnitTests`, `OrvanoIdTests` and the CLI's `InvokeTests` → all pass → AC-5, AC-7, AC-13, AC-20
- [x] The pinned lists (`ContractCatalogTests`, `ContractDocumentTests`, `ApiStartupTests`, `RoleCoverageTests`, `DatabaseStartupTests`, `AgentTokenScenarioTests`, `McpConventionTests`, `SchedulerTests`, `ProjectWallTests`, `SessionTests`, `EventConsumerTests`, `DevAssetTests`, `ContractCaseTests`) → 375 pass → AC-20
- [x] `contract export --check` and `Orvano.SdkGen generate --check` → current → AC-20
- [x] `pnpm --filter @orvano/website build` and `test:e2e` → 82 pass; `/docs/functions/calling-functions/` renders with the title "Calling functions" after Deployments and secrets → AC-22

## The secret read cost (AC-18)

The median preparation time with 50 secrets was 7.10 ms over 40 calls on a laptop against Testcontainers Postgres. That is above the 5 ms line in AC-18, so spec 0060's follow up (a short lived cache of opened secrets) stays open and is now worth doing; this feature adds no cache.

## Acceptance criteria coverage

- AC-1 invoke rules (integration, CLI agent) · AC-2 the HTTP trigger (smoke) · AC-3 callers (integration, smoke) · AC-4 rate limits (integration) · AC-5 context (smoke, CLI) · AC-6 answers (smoke, integration) · AC-7 the function key (smoke, integration) · AC-8 depth (integration) · AC-9 direct calls (CLI, integration) · AC-10 failures (smoke, integration) · AC-11 run record (smoke, integration) · AC-12 log capture (executor suite, smoke) · AC-13 shaped and redacted logs (smoke, CLI, executor) · AC-14 reading runs (CLI, integration) · AC-15 retention (integration) · AC-16 the API route (smoke with `fetch`, executor suite) · AC-17 limits end to end (smoke) · AC-18 secret cost (measured, 7.10 ms) · AC-19 observability and the leak scan (integration, smoke) · AC-20 surfaces (CLI, MCP, pinned lists, contract) · AC-21 CORS (integration) · AC-22 docs (site build and e2e)
