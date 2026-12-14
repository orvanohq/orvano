# Verify: Config as code · spec 0075

These steps run the `orvano` binary against a real Orvano. Start the SDK test server first (`dotnet run --project tools/Orvano.SdkTestServer`, needs Docker), build the CLI (`dotnet build cli/Orvano.Cli`), and use the `url`, `project`, `cli_token_config` (or `cli_token_mcp`) and agent tokens from `.sdk-test-server.json`. Set `CI=1` so nothing prompts. Each step names the acceptance criteria it checks.

## Plan and apply

- [x] A hand written file with every section an empty project can take (sign in methods, security, a platform, two buckets with rules, a room rule, a topic, a template, a function with a cron trigger, a secret name, a webhook URL from the environment) and one migration file, against a new empty project: `orvano plan` without `HOOK_URL` → exit `2`, `cli.env_missing` naming the variable, nothing sent → AC-17
- [x] With the variable set, `orvano apply` → every change made in the order of *Order*, the migration applied, `STRIPE_KEY` listed as missing, exit `0`; `orvano plan --check` → exit `7` `cli.drift_detected` until `orvano secrets set STRIPE_KEY` → then `0` → AC-7, AC-9, AC-11, AC-13
- [x] A richer file on another project (Google and Apple providers with `{"env": ...}` secrets, an event and a cron trigger, a webhook with a token in its URL): every section applied, the plan shows `env:<NAME>` and `set`, and no secret value appears in stdout, stderr or `--json` → AC-3, AC-17, AC-18
- [x] A value the server refuses (an event type `row.created`, a migration column without `column_type`) → the plan prints with the server's code and hint on that change, exit `6` `cli.plan_invalid`, nothing applied → AC-10
- [x] Remove a bucket from the file → plan shows `- storage.buckets old`; `apply --yes` without `--confirm` → exit `8`, `cli.confirmation_required`, the hint is the exact command with `--confirm bucket:old`; with it → deleted after every create and update → AC-14
- [x] `orvano plan --out p.json`, then change the project by hand (a room rule), then `orvano apply --plan p.json --yes` → exit `7` `cli.plan_stale`, nothing changed; plan again and apply the fresh file → applied, then `plan --check` → `0`; `p.json` holds no `ora_`, `orl_`, `ork_` or secret value → AC-12, AC-21
- [x] `orvano apply --dry-run` → the plan with `"dry_run": true`, every change checked, nothing changed → AC-22
- [x] A migration made through `POST /v1/db/migrations` and its apply, with no file → `orvano apply` exits `7` `cli.migrations_not_in_files` before any change; `orvano db pull` writes `<applied_at>_<slug>.json` with the description, and then `plan --check` → `0`; a second `db pull` writes nothing → AC-16, AC-23, AC-24

## Agent tokens

- [x] An agent token with `storage.read`, `storage.write`, `realtime.read`, against a file that creates a bucket with `public` and rules, creates a room rule, manages `platforms` and drops a bucket the project has: the plan marks the bucket create `you`, its rules update and the room rule `person`, the drop `approval`, and lists `platforms` as skipped (`auth.forbidden`); `apply --yes --confirm bucket:old --reason ...` creates the buckets without rules, requests the delete (`apr_` ID printed), leaves two changes for a person and exits `10` `cli.approval_pending` → AC-5, AC-19
- [x] The person then runs `orvano apply --yes --confirm bucket:old` → the rules update, the room rule and the delete are made; `plan --check` → `0` → AC-19
- [x] An agent token with `database` scopes only: `plan` skips every section it cannot read and says so → AC-5

## Pull and the same setup

- [x] `orvano pull` against project A → `orvano.json` plus its migration files, `GOOGLE_CLIENT_SECRET` and `WEBHOOK_URL_1` printed as variables to set, no secret value or URL token in the file; a second `pull` without `--force` → exit `7` `cli.file_exists`; `--force` rewrites the same bytes → AC-6, AC-25
- [x] Link the pulled folder to a new empty project B, set the variables, `orvano apply --yes` (14 changes and the migrations), `orvano secrets set`, then `orvano plan --check` → `0`; `orvano pull` against B → `orvano.json` byte for byte equal to A's and migration files with the same operations; a second apply against B changes nothing → AC-26
- [x] `dotnet test --project cli/Orvano.Cli.Tests -- --filter-class Orvano.Cli.Tests.Integration.ConfigIntegrationTests` with the server file → passes: the A to B round trip, the drift stop and `db pull`, and no secret, webhook token or CLI token in any output or written file → AC-26, AC-28

## MCP, contract and docs

- [x] `orvano://project/config` read by a full scope agent → `format` `orvano.config/1`, `config` in `orvano.json`'s format, `omitted` exactly `auth.security`, `auth.oauth_providers`, `platforms`; a narrow token omits each section it cannot read with its scope (`McpResourcePromptTests`) → AC-27
- [x] `contract export --check` → current, with `contract/orvano.schema.json` among the files; `/schema/orvano.json` on the built docs site serves the same bytes (Playwright) → AC-4
- [x] `/docs/cli/config-as-code/` renders after "CLI quickstart" in the sidebar with the sample file; `/docs/cli/reference/` lists `plan`, `apply`, `pull`, `db pull` and the nine new codes; axe finds nothing in either theme → AC-29

## Acceptance criteria coverage

- AC-1, AC-2, AC-3, AC-4 the reader, the schema and the fixtures (unit: `ConfigFileTests`)
- AC-2, AC-7 the diff rules (unit: `ConfigExportDiffTests`), AC-6 the export fixture (unit: `ConfigExportDiffTests`)
- AC-7 to AC-22, AC-24, AC-25 the commands over a fake API (unit: `ConfigCommandTests`, and the edges of AC-13, AC-15, AC-18, AC-20, AC-23, AC-24, AC-25 in `ConfigEdgeTests`) and live above
- AC-26, AC-28 live and `ConfigIntegrationTests`; AC-27 `McpResourcePromptTests` and `McpResourcePromptUnitTests`; AC-29 the docs Playwright suite

## Notes

- The four command paths (`plan`, `apply`, `pull`, `db pull`) have no operation, and `cli/commands.yaml` lists hand written commands only by operation, so `ConfigCommandTests` pins them (help and existence) instead of the tree test (AC-28 names `GeneratedTreeTests`).
- A person's plan header names the project by ID when `--project` or `ORVANO_PROJECT` gives an ID, as every project command of spec 0031 does; with a link file it shows the name too.
