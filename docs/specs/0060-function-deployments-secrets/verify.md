# Verify: Function deployments and secrets · spec 0060 · updated 2026-12-12

_Steps derived from spec 0060 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): run `deploy/smoke-test.sh`, which builds the `orvano`, `orvano-executor` and Node runtime images from this checkout (tag `0.3.0-dev`) and now deploys, sets a secret and rolls back through Caddy. Then build the native CLI (`dotnet publish cli/Orvano.Cli -c Release -r <rid>`), and start a local stack from the same images with a config folder of its own, so your real CLI login stays as it is:

```bash
export ORVANO_CONFIG_DIR="$(mktemp -d)"
orvano dev --name v60 --port 7490 --image-tag 0.3.0-dev --runtime-registry ghcr.io/orvanohq
```

Remove it afterwards with `orvano dev reset --name v60 --yes`.

## Deploy and roll back (smoke test, through Caddy)

- [x] `POST /v1/functions/smoke/builds?deploy=true` with the Node starter → `201`; once the log ends, the build has a `dpl_` `deployment_id` and `GET /v1/functions/smoke` shows it as `active_deployment` → AC-2, AC-4
- [x] `POST /v1/functions/smoke/deploy` with the starter's two files inline → `201`, its build succeeds and its deployment becomes active → AC-3
- [x] `POST .../deployments/<first>/activate` → `200` `active: true`; the list holds exactly one active deployment, the first; `DELETE` of it → `409` `function_deployment.active` → AC-5, AC-6
- [x] `POST /v1/secrets` `SMOKE_KEY` → `200`; the list names it with no value; `DELETE /v1/secrets/SMOKE_KEY` → `204`; no `orvano` or `orvano-executor` log line holds the value → AC-7, AC-16

## The CLI against a real stack

- [x] `orvano functions create hi --runtime node22`, then `orvano functions deploy hi --dir hi` → the log streams, it prints the deployment as active, exit `0` → AC-14, AC-2
- [x] `orvano functions update hi --timeout 30 --memory 512 --concurrency 3` → `orvano functions list --json` shows `30000`, `512`, `3`; `--memory 4096` → refused with `request.validation_failed` (`memory_mb is from 128 to 1024 on this instance`) → AC-1, AC-14
- [x] A second `orvano functions deploy hi`, then `orvano functions deployments list hi` → two deployments, the newer one active; `orvano functions rollback hi` → the older one active; `rollback` again → exit `1` `cli.nothing_to_roll_back` → AC-4, AC-5, AC-14
- [x] `orvano functions deployments delete hi <active>` → refused with `function_deployment.active` (exit `7`, the CLI's conflict code); delete of the inactive one → exit `0`, and `orvano functions builds list hi` no longer shows its build → AC-6, AC-14
- [x] `printf %s s3cret | orvano secrets set STRIPE_KEY`, again (an update), `orvano secrets set --env-file env.local`, `orvano secrets list` (names only), `orvano secrets set ORVANO_X` → `secret.name_reserved`, `orvano secrets unset B_TWO` → AC-7, AC-14

## Agents, MCP, audit and data

- [x] An agent token with `functions.read` and `functions.write`: `tools/list` on `/mcp` holds `deploy_function`, `list_function_deployments`, `activate_function_deployment`, `list_secrets` and `set_secret`; `list_secrets` answers names only; `DELETE /v1/secrets/<name>` with the token → `403` → AC-13
- [x] `GET /v1/audit_events` shows `function_deployment.created`, `function_deployment.activated`, `function_deployment.deleted`, `secret.created`, `secret.updated` and `secret.deleted`; no diff holds a secret value → AC-12, AC-8
- [x] In the stack's Postgres, `functions.secrets.value` holds no planted value, a full `pg_dump` holds it in no plain text, hex or base64 form, `orvano dev logs` holds none either, and a build made after the secrets were set has none in its image `Env` → AC-8, AC-9, AC-16

## Commands

- [x] `dotnet test` on `FunctionDeploymentTests`, `FunctionDeploymentApiTests` and `FunctionSecretApiTests` → all pass → AC-1 to AC-10, AC-12, AC-15, AC-16
- [x] `dotnet test` on `FunctionRunLimitsTests` (Docker) → all pass → AC-9, AC-11
- [x] `dotnet test` on `DeploymentUnitTests` and the CLI's `DeploymentTests` → all pass → AC-3, AC-10, AC-14
- [x] The pinned contract lists (`ContractCatalogTests`, `ContractDocumentTests`, `ApiStartupTests`, `DatabaseStartupTests`, `AgentTokenScenarioTests`, `McpUnitTests`, `OrvanoIdTests`, SdkGen `ReaderTests`) → all pass → AC-13
- [x] `pnpm --filter @orvano/website build` and `test:e2e` → the Deployments and secrets page renders after Runtimes and builds → AC-17

## Acceptance criteria coverage

- AC-1 run limits · AC-2 deploy on success · AC-3 inline deploy · AC-4 deployments · AC-5 activate and rollback · AC-6 delete · AC-7 secrets · AC-8 sealed · AC-9 secrets reach runs only (executor suite) · AC-10 invoker (integration, no public trigger until feature 57) · AC-11 limits enforced (executor suite) · AC-12 events and audit · AC-13 surfaces · AC-14 CLI · AC-15 cleanup (integration) · AC-16 observability · AC-17 docs
