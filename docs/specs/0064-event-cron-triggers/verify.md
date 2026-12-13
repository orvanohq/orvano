# Verify: event and cron triggers · spec 0064 · updated 2026-12-12

_Steps derived from spec 0064 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): run `deploy/smoke-test.sh`, which builds the `orvano`, `orvano-executor` and Node runtime images from this checkout and now puts an event trigger and a cron trigger on its probe function, with the whole pipeline running as it does in production. For the CLI and MCP steps, start a local stack from the same images with a config folder of its own, so your real CLI login stays as it is:

```bash
export ORVANO_CONFIG_DIR="$(mktemp -d)"
orvano dev --name v64 --port 7464 --image-tag 0.3.0-dev --runtime-registry ghcr.io/orvanohq
```

Remove it afterwards with `orvano dev reset --name v64 --yes`.

On 2026-12-12 the local image build was blocked: Docker Desktop's pull proxy (`http.docker.internal:3128`) hung on every registry lookup while containers in its VM still reached the registries, and restarting Docker Desktop would have stopped other sessions' containers. So the stack steps run in CI's smoke test on the pull request, and the CLI and MCP steps rely on the integration and CLI tests until a stack can be started.

## Triggers through the running pipeline (smoke test, through Caddy, the real executor and Node)

- [ ] `POST /v1/functions/probe/triggers` with `{"kind":"event","events":["db.notes.created"]}` → `201`; with `{"kind":"cron","cron":"* * * * *"}` → `201` with `next_run_at` → AC-1, AC-4, AC-9
- [ ] A key inserts a note → within 30 seconds, with no manual step, a run `ok`, `trigger` `event`, `caller_type` `system`, no `caller_id`, depth 1, `trigger_id` the event trigger; the trigger's `last_run.outcome` is `ok` → AC-7, AC-8, AC-10, AC-14
- [ ] Within 90 seconds a run `ok`, `trigger` `cron`, `caller_type` `system` of the cron trigger, fired by the scheduler loop → AC-9, AC-14
- [ ] Both triggers delete with `204`, and the probe's delete afterwards leaves nothing behind → AC-2, AC-17
- [ ] The smoke test's later step finds no `orvano` or `orvano-executor` log line holding the secret's value → AC-19

## The CLI and MCP against a real stack (`orvano dev`)

- [ ] `orvano functions triggers add hook --event user.created`, `--cron "*/5 * * * *" --time-zone Europe/Berlin`, `list hook`, `remove hook <id>` → the trigger table, then `removed` → AC-1, AC-2, AC-21
- [ ] `tools/list` on `/mcp` with an agent token holding `functions.read` and `functions.write` → `list_function_triggers`, `create_function_trigger`, `update_function_trigger`, `delete_function_trigger`; `create_function_trigger` without `admin` → `agent.approval_required` → AC-6, AC-21

## Commands

- [x] `dotnet test` on `FunctionTriggerFiringTests`, `FunctionTriggerApiTests`, `FunctionTriggerScenarioTests`, `FunctionTriggerEdgeTests`, `FunctionTriggerLifecycleTests` and `FunctionTriggerLeakTests` (integration, real Postgres) → 24 pass: the tracer, CRUD, validation and codes, limits, the agent rule, dry run, idempotency, cascade, arming and re-arming, other projects, chains and depth, the backlog cap, busy retries and no retry on a `500`, `not_deployed`, `secrets_unavailable`, a function deleted under a queued call, cron through the scheduler, the orphan schedule and no overlap, a limit under a race, the firing trim, a project delete, the chain stamp kept off bodies and webhooks, the metric and the leak scan → AC-1 to AC-20
- [x] `dotnet test` on `TriggerRulesTests`, `WebhookUnitTests`, `McpUnitTests`, `OrvanoIdTests` and the CLI's `TriggerTests` and `DevAssetTests` → 214 unit and 11 CLI pass → AC-5, AC-9, AC-15, AC-21
- [x] The pinned lists (`ContractCatalogTests`, `ContractDocumentTests`, `ContractCaseTests`, `ApiStartupTests`, `RoleCoverageTests`, `DatabaseStartupTests`, `AgentTokenScenarioTests`, `McpConventionTests`, `SchedulerTests`, `ProjectWallTests`, `SessionTests`, `EventConsumerTests`, `CredentialCheckParityTests`, `ReaderTests`) with every `Function*`, `Webhook*`, `Run*`, `Pipeline*`, `Outbox*`, `EventLog*`, `Mcp*` and `Audit*` class → 651 integration and 55 SdkGen pass → AC-21
- [x] `contract export --check` and `Orvano.SdkGen generate --check` → current → AC-21
- [x] `pnpm --filter @orvano/website lint`, `typecheck`, `build` and `test:e2e` → 82 pass; `/docs/functions/triggers/` renders with the title "Event and cron triggers" after Calling functions → AC-22

## Acceptance criteria coverage

- AC-1 create (CLI, integration) · AC-2 list, get, update, delete (CLI, integration) · AC-3 limits (integration) · AC-4 the trigger body (CLI, integration, contract cases) · AC-5 patterns and cron lines (unit, integration) · AC-6 who may change triggers (MCP, integration) · AC-7 event matching and arming (stack, integration) · AC-8 the event call (stack, integration) · AC-9 cron (stack, integration) · AC-10 the key and bypass (stack, integration) · AC-11 chains stop (stack, integration) · AC-12 backlog (integration) · AC-13 fire time checks (integration) · AC-14 every firing recorded (stack, integration) · AC-15 retries (integration, unit) · AC-16 job limits (unit, registration) · AC-17 cascade and trim (stack, integration) · AC-18 outbox exceptions (integration, AGENTS.md) · AC-19 no leak (stack logs, integration) · AC-20 metrics and logs (integration) · AC-21 surfaces (CLI, MCP, pinned lists, contract) · AC-22 docs (site build and e2e)
