# Verify: Agent tokens · spec 0033 · updated 2026-12-08

_Steps derived from spec 0033 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once: start a real Orvano with `dotnet run --project tools/Orvano.SdkTestServer` (it claims the instance, makes a project, mints a CLI login and two agent tokens into `.sdk-test-server.json`). To see the console too, build it (`pnpm -r build`) and start the server with `Console__RootPath=<repo>/console/out`. Call the server with `curl`, using the CLI login (`orl_…`) as the person. Run the CLI from the repo (`dotnet cli/Orvano.Cli/bin/Debug/net10.0/orvano.dll`) in an empty folder, with `ORVANO_CONFIG_DIR` pointing at a fresh temp folder and `CI=1`. The steps that end a person's sessions or revoke the server's tokens (the password reset, the CLI integration class) go last, or on a fresh server.

## Server: issue, read, revoke

- [x] `POST /v1/agent_tokens` as the person with `name`, three scopes and `expires_in_seconds: 3600` → `201`; the token is `ora_` plus 48 characters; `scopes` come back in `AgentScopes.All` order; `expires_at` is `created_at` plus one hour; `issued_by` is the person → AC-1
- [x] `GET /v1/agent_token` with the new token → `200` with its own ID, name, project and scopes, `status: live` → AC-16
- [x] `GET /v1/agent_tokens/{id}` → the body with a four character `secret_hint` and no `token`; `GET /v1/agent_tokens` lists live tokens newest first; `?status=all` adds revoked ones with `revoked_reason` (`person`, `agent`, `issuer_password_reset`) → AC-4
- [x] An unknown scope → `400` on `scopes`; `expires_in_seconds: 60` → `400` on `expires_in_seconds` → AC-3
- [x] `DELETE /v1/agent_tokens/{id}` as the person → `204`; the token then answers `401` `agent_token.revoked`; a made up `ora_` value → `401` `agent_token.invalid`; `DELETE /v1/agent_token` with a token → `204` and `revoked_reason: agent` → AC-5, AC-8

## Server: what an agent may do

- [x] An agent reads `GET /v1/db/schema` and `GET /v1/projects/{own}` → `200`; `GET /v1/members` and `GET /v1/agent_tokens` → `403` `auth.forbidden`; `GET /v1/users` (server, `auth.read`) → `200` → AC-9, AC-10
- [x] `GET /v1/projects/{another}` → `404` `project.not_found`; `GET /v1/db/schema` with another project in `Orvano-Project` → `403` `project.mismatch` → AC-12
- [x] The agent plans and applies a `create_table` → `200` with `applied_by` an agent; it plans a `drop_table` (`destructive: true`) and its apply → `403` `agent.approval_required` with the approval hint; the person applies the same plan → `200` → AC-15
- [x] A dry run only token: a plan without the header → `403` `agent_token.dry_run_only` with the hint; with `Orvano-Dry-Run: true` → `200` envelope with the SQL and nothing applied → AC-14
- [x] `GET /v1/agent_token/audit_events` → only this token's rows (`migration.planned`, `migration.applied`), actor type `agent`, actor name the token's name; the admin audit list shows the same rows under the agent's name → AC-16, AC-17
- [x] `GET /v1/contract/openapi` → the `agentToken` scheme and `x-orvano-agent-scope` on exactly the eight operations → AC-25

## Server: ending and hygiene

- [x] Reset the issuer's password (`account reset-password`) → within seconds both of the issuer's agent tokens answer `401` `agent_token.revoked`, and the console shows "Ended when the issuer's password was reset" → AC-18
- [x] Create a second project, issue a token in it, delete the project → the token answers `401` `agent_token.invalid` → AC-19
- [x] After the SDK, CLI and curl runs, the server log holds no `ora_` or `orl_` token and neither seeded agent token → AC-2
- [x] A token used by the CLI shows a "Last used" date in the console → AC-21
- [ ] Demote and remove the issuer while an agent works (writes refused, reads pass, then `issuer_inactive`), rules with and without `admin`, the trim after 30 days, and the wall and lookup functions: covered by `AgentTokenScenarioTests`, `AgentTokenThreadTests`, `PermissionCallerTests` and `AgentTokenFunctionAllowListTests` against a real host and Postgres, not driven by hand → AC-11, AC-13, AC-20, AC-21

## CLI

- [x] `agent-tokens create --name … --scope database.read --scope database.write --expires-in 2h` → the token alone on stdout and "Shown once. Store it in your agent's MCP or environment settings." on stderr; `--dry-run` → "Nothing was issued."; no `--name` under `CI` → `2` `cli.input_required`; a mistyped `--expires 2h` → `2` `cli.usage` → AC-23
- [x] `agent-tokens list` → tab separated table with `ora_...<hint>`; `--all` adds revoked rows; `agent-tokens revoke <agt_id>` → "revoked: true" → AC-23
- [x] With `ORVANO_TOKEN=ora_…`: `whoami` → kind agent, name, project, scopes, dry run only, issuer, ends; `link` → links the token's own project; `link --project <another>` → `2` `cli.project_mismatch`; `agent-tokens list` → `4` `cli.agent_token_not_allowed`; `ork_…` → `2` `cli.token_unsupported` → AC-23
- [x] `db migrate status` and `up` with an agent token → the create applies; a drop → `4` `agent.approval_required`; the person's `up --confirm` applies it → AC-23
- [x] `login --token -` saves the agent token; `whoami --json` → `kind: agent`; `logout` → "The agent token is revoked." and the file entry removed; `whoami` after → `3` `agent_token.revoked` → AC-23
- [x] `CliIntegrationTests` against the server → both pass → AC-23

## SDKs

- [x] `pnpm --filter orvano test:integration` → 13 of 13 pass; `dart test -P integration` → 16 of 16 pass, including "an agent token reads itself and its own audit events" → AC-24

## Console

- [x] `/console/project/settings/?project=<id>` → "Agent tokens" after API keys with the empty text; "Issue agent token" → the dialog with scopes by service, Select all, `admin` apart with its warning, five lifetimes (8 hours chosen), "Dry run only"; issue with database read and write for 7 days → the token shown once with Copy and the row in the table with "View activity"; revoke → the confirm "The agent's next call fails." and the row leaves the live list; "Show revoked and expired" → each revoked row with its reason in plain words → AC-22
- [ ] Keyboard only and axe: covered by the console Playwright suite, not driven by hand → AC-22

## Docs and smoke

- [ ] `/docs/start/agent-tokens/` and its sample build with the docs site (`pnpm -r build` passed); `deploy/smoke-test.sh` runs in CI's Compose smoke job, not locally → AC-26

## Acceptance-criteria coverage

- AC-1 create · AC-2 no secret in logs · AC-3 validation · AC-4 list and get · AC-5 revoke · AC-6 marks (contract) · AC-7 caller · AC-8 refusals · AC-9 surfaces · AC-10 the eight operations · AC-11 issuer cap (tests) · AC-12 project binding · AC-13 rules (tests) · AC-14 dry run only · AC-15 approval required · AC-16 current token and audit · AC-17 own audit events · AC-18 issuer ends · AC-19 project deleted · AC-20 wall (tests) · AC-21 touch and trim · AC-22 console · AC-23 CLI · AC-24 SDKs · AC-25 contract · AC-26 docs and smoke (CI)
