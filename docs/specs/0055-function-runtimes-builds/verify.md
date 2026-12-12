# Verify: Function runtimes and builds · spec 0055 · updated 2026-12-11

_Steps derived from spec 0055 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): run `deploy/smoke-test.sh` first, which builds the `orvano` and `orvano-executor` images from this checkout. Then start your own Compose stack from them under another project name, with `ORVANO_RUNTIME_REGISTRY` set to a registry you built the runtime images under (`deploy/build-runtimes.sh orvano-test`). Claim the instance, sign in, create a project, and make an agent token with `functions.read` and `functions.write`. Build the native CLI (`dotnet publish cli/Orvano.Cli -c Release -r <rid>`).

## Runtimes and functions

- [x] `GET /v1/function_runtimes` → `200`, `node22`, `dart3` and `dotnet10` in that order, each `image` under `ORVANO_RUNTIME_REGISTRY` with the release version → AC-1, AC-17
- [x] `POST /v1/functions` `{"name":"hello","runtime":"node22"}` → `201` `fnc_` ID; again → `409` `function.name_taken`; `"runtime":"cobol85"` → `400` `request.validation_failed`; `GET /v1/functions`, `GET /v1/functions/hello`, `PATCH` `{"runtime":"dart3"}` → `200` → AC-5

## Builds through the CLI

- [x] `orvano functions create hi --runtime node22` writes `./hi/package.json` and `./hi/index.js`; `orvano functions build hi` streams `orvano: ` steps live and ends `succeeded` with exit 0 → AC-4, AC-6, AC-7, AC-8, AC-15
- [x] The same for `dart3` and `dotnet10` → AC-2, AC-3, AC-4
- [x] `GET /v1/functions/hi/builds/{id}` shows `status: succeeded`, `image` and the exact `base_image_id` (equal to `docker image inspect` of the runtime image) → AC-7, AC-12
- [x] A handler that throws on import → the build fails `exit_code`, the CLI exits 1 with `cli.build_failed`, the log's last lines name `check the handler` → AC-3, AC-7, AC-15
- [x] `orvano functions builds list hi` and `orvano functions builds logs hi <id>` print the builds and the stored log → AC-8, AC-15

## Uploads, cancel, delete

- [x] A zip holding `../evil.js` → `422` `function_build.source_invalid`, nothing under the functions volume's `tmp/` → AC-6
- [x] A build with a slow `npm run build`, then `orvano functions builds cancel` → `canceled`, its last log line `build canceled`, the executor's container gone → AC-9
- [x] `DELETE /v1/functions/hi` → `204`; its build images leave the host within a minute → AC-9, AC-13

## Agents, MCP, audit and logs

- [x] With the agent token, the CLI creates and builds a function; `orvano functions delete` → `403` → AC-15
- [x] `POST /mcp` `tools/list` with the agent token lists `create_function`, `list_functions`, `list_function_runtimes`, `list_function_builds` and `get_function_build_logs`; `list_functions` answers the project's functions → AC-15
- [x] `GET /v1/audit_events` shows `function.created`, `function_build.created`, `function_build.succeeded` and `function.deleted` with the right actors → AC-14
- [x] `docker compose logs orvano orvano-executor` holds no build log line and no source file name → AC-18

## Commands

- [x] `deploy/smoke-test.sh` → passes, including "upload the Node template -> 201, its log ends succeeded with a base image ID" → AC-17
- [x] `dotnet test` on `FunctionApiTests`, `FunctionBuildTests` and `SourcePackageTests` → all pass → AC-5 to AC-9, AC-13, AC-14
- [x] `dotnet test` on `FunctionRuntimeTests` and `FunctionBuildSecurityTests` (Docker) → all pass → AC-2, AC-3, AC-10, AC-11, AC-12, AC-16
- [x] `pnpm --filter @orvano/website build` and `test:e2e` → the Functions group and its page render, starters show → AC-19

## Acceptance criteria coverage

- AC-1 runtime list · AC-2 images (security and runtime suites) · AC-3 shims (runtime suite, CLI builds) · AC-4 templates · AC-5 functions · AC-6 uploads · AC-7 build job · AC-8 logs · AC-9 cancel and delete · AC-10 limits (security suite) · AC-11 isolation and secrets (security suite) · AC-12 pinning · AC-13 cleanup (integration tests, delete) · AC-14 events and audit · AC-15 surfaces · AC-16 executor (runtime suite) · AC-17 deploy (smoke test) · AC-18 logs · AC-19 docs
