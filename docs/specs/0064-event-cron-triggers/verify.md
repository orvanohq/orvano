# Verify: event and cron triggers · spec 0064 · updated 2026-12-12

_Steps derived from spec 0064 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): build the `orvano`, `orvano-executor` and Node runtime images from this checkout under a tag of your own (this run used `0.3.0-trg64`), then start a local stack from them with a config folder of its own, so your real CLI login stays as it is:

```bash
docker build -f deploy/orvano.Dockerfile --build-arg VERSION=0.3.0-trg64 -t ghcr.io/orvanohq/orvano:0.3.0-trg64 .
docker build -f deploy/orvano-executor.Dockerfile --build-arg VERSION=0.3.0-trg64 -t ghcr.io/orvanohq/orvano-executor:0.3.0-trg64 .
docker build -f deploy/orvano-runtime-node22.Dockerfile --build-arg VERSION=0.3.0-trg64 -t ghcr.io/orvanohq/orvano-runtime-node22:0.3.0-trg64 .
export ORVANO_CONFIG_DIR="$(mktemp -d)"
orvano dev --name v64 --port 7464 --image-tag 0.3.0-trg64 --runtime-registry ghcr.io/orvanohq
```

Remove it afterwards with `orvano dev reset --name v64 --yes`, then remove the three images.

## Triggers on a real stack (`orvano dev`, the real pipeline loops, executor and Node)

- [ ] `orvano functions deploy hook`, then `orvano functions triggers add hook --event user.created` → a trigger `trg_…` with `kind` `event`; `orvano functions triggers list hook` shows it → AC-1, AC-21
- [ ] A server key creates a user → within seconds, with no manual step, `orvano functions runs list hook` shows one run `ok … event system`; `runs get` shows the function's log of `Orvano-Trigger: event`, `Orvano-Trigger-Id`, `Orvano-Event-Id`, `Orvano-Event-Type: user.created`, caller `system`, and a body whose `type` is `user.created` → AC-7, AC-8, AC-10, AC-14
- [ ] `orvano functions triggers add hook --cron "* * * * *"` → `next_run_at` on the next minute; within two minutes a run `ok … cron system` whose log shows `Orvano-Trigger: cron` and the cron body (`trigger_id`, `cron`, `time_zone`, `fired_at`) → AC-9, AC-14
- [ ] The function writes a row with its `Orvano-Key`: a trigger of the same function on that table fires nothing, a second function's trigger on it runs at depth 2 with `parent_run_id` the first run → AC-7, AC-10, AC-11
- [ ] `orvano functions triggers remove` of the cron trigger → no further cron runs; its schedule is gone → AC-2, AC-17
- [ ] `tools/list` on `/mcp` with an agent token holding `functions.read` and `functions.write` → `list_function_triggers`, `create_function_trigger`, `update_function_trigger`, `delete_function_trigger`; `create_function_trigger` without `admin` → `agent.approval_required` → AC-6, AC-21
- [ ] A secret the function prints never appears in the `orvano` or `orvano-executor` logs → AC-19

## Commands

- [ ] `dotnet test` on `FunctionTriggerFiringTests`, `FunctionTriggerApiTests`, `FunctionTriggerScenarioTests`, `FunctionTriggerEdgeTests` and `FunctionTriggerLeakTests` (integration, real Postgres) → all pass: the tracer, CRUD, validation and codes, limits, the agent rule, dry run, idempotency, cascade, arming and re-arming, other projects, chains and depth, the backlog cap, busy retries and no retry on a `500`, `not_deployed`, `secrets_unavailable`, a function deleted under a queued call, cron through the scheduler and the orphan schedule, the metric and the leak scan → AC-1 to AC-20
- [ ] `dotnet test` on `TriggerRulesTests`, `WebhookUnitTests`, `McpUnitTests`, `OrvanoIdTests` and the CLI's `TriggerTests` → all pass → AC-5, AC-9, AC-15, AC-21
- [ ] The pinned lists (`ContractCatalogTests`, `ContractDocumentTests`, `ContractCaseTests`, `ApiStartupTests`, `RoleCoverageTests`, `DatabaseStartupTests`, `AgentTokenScenarioTests`, `McpConventionTests`, `SchedulerTests`, `ProjectWallTests`, `SessionTests`, `EventConsumerTests`, `CredentialCheckParityTests`, `DevAssetTests`, `ReaderTests`) → all pass → AC-21
- [ ] `contract export --check` and `Orvano.SdkGen generate --check` → current → AC-21
- [ ] `pnpm --filter @orvano/website lint`, `typecheck`, `build` and `test:e2e` → pass; `/docs/functions/triggers/` renders with the title "Event and cron triggers" after Calling functions → AC-22

## Acceptance criteria coverage

- AC-1 create (CLI, integration) · AC-2 list, get, update, delete (CLI, integration) · AC-3 limits (integration) · AC-4 the trigger body (CLI, integration, contract cases) · AC-5 patterns and cron lines (unit, integration) · AC-6 who may change triggers (MCP, integration) · AC-7 event matching and arming (stack, integration) · AC-8 the event call (stack, integration) · AC-9 cron (stack, integration) · AC-10 the key and bypass (stack, integration) · AC-11 chains stop (stack, integration) · AC-12 backlog (integration) · AC-13 fire time checks (integration) · AC-14 every firing recorded (stack, integration) · AC-15 retries (integration, unit) · AC-16 job limits (unit, registration) · AC-17 cascade and trim (stack, integration) · AC-18 outbox exceptions (integration, AGENTS.md) · AC-19 no leak (stack logs, integration) · AC-20 metrics and logs (integration) · AC-21 surfaces (CLI, MCP, pinned lists, contract) · AC-22 docs (site build and e2e)
