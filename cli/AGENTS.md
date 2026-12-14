# CLI

## Overview

The `orvano` command line tool: one native binary compiled ahead of time (Native AOT), MIT licensed, built on System.CommandLine. It shares wire types with the server through `Orvano.Wire` and nothing else.

## Key files

| File | Owns |
|---|---|
| `Orvano.Cli/Orvano.Cli.csproj` | `AssemblyName` `orvano`, `PublishAot`, no `RuntimeIdentifier` (passed at publish) |
| `Orvano.Cli/Program.cs` | The entry point: runs `Cli.RunAsync` with the real `CliHost`; `orvano --version` prints the `<Version>` from `Directory.Build.props` |
| `Orvano.Cli/Cli.cs` | The command tree and the one place every failure becomes its error output and exit code (spec 0031) |
| `Orvano.Cli/Core/` | Shared parts: `CliHost` (stdio, environment, clock, HTTP handler, browser; the seam tests replace), `CliContext`, `ApiClient` (User-Agent, retries, idempotency keys, timeouts), `CliErrors` and `ExitCodes`, `Output` (`--json` on stdout, errors and prompts on stderr), `ConfigStore` (`credentials.json`), `ProjectRoot` (`.orvano/link.json`), `InstanceUrl`, `CliJsonContext` |
| `commands.yaml` | The hand written command map (spec 0070): where each management operation lives (`groups`, `paths`, `operations`), each one generated, `handwritten` or `none` with a reason, plus `confirm`, `agent_operation`, `columns` and `flags`. `Orvano.SdkGen` reads it |
| `Orvano.Cli/Generated/` | Written by `Orvano.SdkGen` (target `cli`): `Operations.g.cs`, the table of generated operations, and the group help. Never edit; run `dotnet run --project tools/Orvano.SdkGen -- generate` |
| `Orvano.Cli/Core/Operations/` | The runtime that turns the generated table into commands (spec 0070): `OperationSpec`, `OperationCommand` (flags per field, `--data` inline, `@file` or `-`, secret `--<field>-file`, `--yes`, `--reason` and the agent's `request_delete`, paging with `--limit`, `--cursor`, `--all`), `InputReader`, `OperationOutput` (tables, key lines, the server's JSON as it is) and `CommandTree` (adds them beside the hand written commands) |
| `Orvano.Cli/Commands/<Area>/` | One class per command, folder by feature: `Auth/` (`login`, `logout`, `whoami`), `Link/`, `Db/` (`db migrate new\|up\|status`, `MigrationFiles`; `db rows list\|get\|count\|insert\|update\|delete` over the management twins, spec 0032), `AgentTokens/` (`agent-tokens create\|list\|revoke`, spec 0033), `Types/` (`types --lang ts\|dart\|cs [--out <file>]` over `schema.types`, writing through a temporary file and a rename, spec 0036), `Realtime/` (`realtime rules list\|create\|update\|delete`, spec 0044), `Functions/` (`functions create\|list\|delete\|build` and `functions builds list\|logs\|cancel`, spec 0055: `SourceZip`, the deterministic zip with the per runtime exclusions, and `Templates`, the starters embedded from `runtimes/<id>/template/`; spec 0060 adds `functions update`, `deploy`, `deployments list\|activate\|delete` and `rollback`; spec 0062 adds `functions invoke` (`FunctionCallCommands`: a CLI login calls `function.test_invoke`, an agent token `function.invoke`, sent once and never retried) and `functions runs list\|get`; spec 0064 adds `functions triggers list\|add\|remove` (`TriggerCommands`: `--event` repeatable or `--cron` with `--time-zone`); spec 0066 adds `functions github show\|link\|unlink\|deploy` (`GitHubCommands`; an agent token may not unlink); spec 0070 makes `functions delete` with an agent token ask for an approval through `function.request_delete`), `Storage/` (`storage ls\|cp\|rm\|sign`, spec 0070: `RemotePath` for `<bucket>:<path>`, `TusUpload` above 10 MiB in 8 MiB chunks, `MimeTypes`), `Logs/` (`logs`, oldest first, and `LogFollower` for `--follow`, spec 0070), `Context/` (`context`, a Markdown project summary; a section the credential cannot read says so, spec 0070), `Mcp/` (`mcp`, spec 0072: `McpRelay` sends each stdio JSON-RPC line unchanged to `/mcp` and writes the answers back, `SessionToken` issues, renews and revokes the session agent token from a CLI login and holds it only in memory, `McpLine` the line rules and the JSON-RPC errors, `SseReader` event stream answers), `Sites/` (`sites deploy [<dir>] --site --prod --fallback\|--spa`, spec 0076: `SiteCommands` zips the folder through `SourceZip` without `.git/`, `.orvano/`, `node_modules/` and `.DS_Store`, sends it as the `archive` part and prints the preview and production URLs; the rest of `orvano sites` is generated), `Secrets/` (`secrets set\|list\|unset`, a value from an argument, standard input or `--env-file`, never printed, spec 0060), `Webhooks/` (`webhooks list`, read only, spec 0057; `webhooks messages <id> [--status]`, `replay <id> <message_id>` and `test <id>`, spec 0058), `Dev/` (`dev up\|stop\|status\|logs\|reset`, a local Orvano in Docker, spec 0059: `DevStack` the state folder and secrets, `DevDocker` every `docker` argument list, `DevSeed` the claim and CLI login through the public API), `Config/` (`plan`, `apply`, `pull`, spec 0075: `ConfigFile` reads `orvano.json` through Wire's `ConfigSchema`, `ProjectState` the reads, `ConfigDiff` the pure diff, `ConfigPlanner` the dry run checks and the plan document with its digest, `ApplyCommand` the order, agents and approvals; `ConfigPull` the read and write `pull` and `init` share), `Init/` (`init`, spec 0079: `InitCommand` the order, project pick or create, link and report, `ProjectTemplates` the embedded `templates/` and their placeholders, `AgentFiles` the `AGENTS.md` block, `CLAUDE.md` and the MCP settings of five editors, `FilePlan` every planned write with its path checks and atomic move, `InitSkills` the one seam to feature 70's skills installer) and, in `Db/`, `db pull` (`DbPullCommand`), `MigrationRunner` (shared by `db migrate up` and `apply`) and the migration file `description` and pairing in `MigrationFiles` (spec 0075) |
| `npm/` | The `@orvano/cli` launcher (spec 0077): `package.json` stays `0.0.0` and private, `bin/orvano.js` spawns the platform package's binary, `lib/platform.js` the platform table, `test/` its `node --test` tests (Unix only). Out of the pnpm workspace; the release scripts `release-cli-npm.sh`, `release-cli-channels.sh`, `release-cli-check.sh` and `release-cli-push.sh` stamp, pack and publish it with the Homebrew, Scoop and winget files |
| `Orvano.Cli.Tests/` | Unit tests through `Cli.RunAsync` with a test `CliHost`, `Support/FakeApi` (safe for concurrent requests) and `Support/FakeDocker` (a stateful `docker` for the dev commands); `Integration/CliIntegrationTests` runs the native flow against `tools/Orvano.SdkTestServer`; `Integration/LocalMcpIntegrationTests` starts the built `orvano mcp` under the C# MCP SDK's stdio client against the same server, with its own `cli_token_mcp` (spec 0072); `Integration/ConfigIntegrationTests` applies files to a fresh project, pulls it and sets up a second one the same, with its own `cli_token_config` (spec 0075); `Integration/InitIntegrationTests` runs `init` with every editor and template, builds `next` and runs the `dart` app's sign up on the local SDKs, with its own `cli_token_init` (spec 0079) |

## Commands

```bash
dotnet run --project cli/Orvano.Cli -- --version
dotnet publish cli/Orvano.Cli -c Release -r <rid>   # needs clang (Linux), Xcode tools (macOS) or MSVC (Windows)
node --test cli/npm/test/   # the npm launcher (spec 0077)
dotnet test --project cli/Orvano.Cli.Tests   # unit tests; the integration classes run only when ORVANO_TEST_SERVER or .sdk-test-server.json exists
```

## Conventions

- Reference `Orvano.Wire` only. Nothing else under `server/` may reach this MIT binary; the architecture tests enforce it.
- Everything must be trim and AOT safe: no reflection based JSON (use the `System.Text.Json` source generator context from `Orvano.Wire`), no runtime code generation. A publish with IL trim or AOT warnings is a failure.
- Command output follows the design system's voice: plain, second person, sentence case, no emoji.
- Every command follows spec 0031's rules: `--json` puts one JSON document on stdout and errors as one JSON object on stderr; `--dry-run` changes nothing locally or on the server; no prompt and no browser when stdin is not a terminal, `CI` is set or `--no-input` is passed (missing input is `cli.input_required`); exit codes are classes (`1` other failures, `2` usage, `3` not signed in, `4` forbidden, `5` not found, `6` invalid, `7` conflict, `8` confirmation, `9` unavailable, `10` waiting for a person's approval (spec 0061), `130` interrupted). The CLI's own error codes start with `cli.`; a new one goes on `/docs/cli/reference/`.
- A saved token or `ORVANO_TOKEN` is either a CLI login (`orl_`) or an agent token (`ora_`, spec 0033), checked by shape before any call. An agent token acts only in its own project (another one is `cli.project_mismatch`), signs out by revoking itself, and a command that needs a person (`agent-tokens`, the `/v1/account` calls) refuses it with `cli.agent_token_not_allowed` (exit `4`); branch on `Credential.IsAgent`.
- A new management operation needs a home in `commands.yaml` (generated, `handwritten` or `none` with a reason) and a shape the runtime can drive; otherwise `Orvano.SdkGen` stops, so the CLI never falls behind the API (spec 0070). A secret field gets only a `--<field>-file` flag and is refused in inline `--data`.
- System.CommandLine's response files are off (`ResponseFileTokenReplacer = null`), so `@file` is a value; keep it that way.
- Throw `CliException` (built in `CliErrors`) and let `Cli.cs` print it; never write an error or exit from a command. Read stdio, environment, time and HTTP only through `CliHost`, so tests drive the real command code.
- Run another program only through `CliHost.RunProcess` (`Core/ProcessRunner.cs`: an argument list, never a shell). The dev commands pass `DevDocker.KeepVariable`, which drops every `ORVANO_*`, `COMPOSE_*`, `POSTGRES_*` and `__` variable, so a production setting in your shell never reaches a local stack (spec 0059, AC-2a).
- `orvano init` (spec 0079) writes only through `FilePlan.Write` (a path check, a temporary file and a move, never through a link) and plans every file before the first create or write, so a conflict stops the run with nothing changed. It writes no token, key or project ID into an editor's settings, and its templates come only from the embedded `templates/` folder (`ProjectTemplatesTests` checks they equal the repo files), never a download. The command has no operation, so `InitCommandTests` pins it instead of `commands.yaml`.
- The binary embeds `deploy/compose.yaml`, `deploy/dev/compose.dev.yaml` and `deploy/dev/Caddyfile` (`Orvano.Cli.csproj`); `DevAssetTests` fails when they differ from the repo files or when a dev setting reaches the production files, so change the dev layer only in `deploy/dev/`.
- `Orvano.Cli.Tests` is the one project allowed to reference the `Orvano.Cli` executable (`ReferenceRules`); the CLI integration test runs last in CI's `sdk-integration` job, since its logout revokes the server's `cli_token`. The local MCP integration step runs just before it, the config as code step (spec 0075) before that, and the init step (spec 0079) before that.
- `orvano plan`, `apply` and `pull` (spec 0075) change a project only through the ordinary `/v1` endpoints, each change checked first by a dry run; no secret value reaches `orvano.json`, a plan document, a `--out` file, output or an error (env references only, `ConfigSecrets` scrubs refusals). Their command paths have no operation, so `ConfigCommandTests` pins them instead of `commands.yaml`.
- `orvano mcp` (spec 0072) writes only JSON-RPC lines to stdout; every status line goes to `CliHost.Error`, and no token value reaches stdout, stderr, a file or an exception message. It reads stdin as bytes through `CliHost.OpenStandardInput`, never `CliHost.In`. Its tools, resources and prompts are whatever `/mcp` serves: never add a catalog to the CLI.

## Gotchas

- With the .NET SDK 10.0.100 the AOT compiler package carries a known high severity advisory (NU1903). Install SDK 10.0.404 or later and raise `global.json` to clear it.
- The release workflow (spec 0029) builds the binary for `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64` and `win-arm64` on native runners and fails unless `orvano --version` prints exactly the tag's version; the archives (binary plus `LICENSE`) go on the GitHub Release, unsigned until feature 98. npm, Homebrew, Scoop and winget carry those same archives' bytes (spec 0077); a new RID needs a row in `cli/npm/lib/platform.js`, `CLI_RIDS` in `.github/scripts/release-cli-lib.sh` and the channel files.
- The npm launcher must stay dependency free and without an install script, and Linux packages are glibc only: Alpine gets the launcher's "no build" line. The root `.gitignore` ignores every `bin/` (.NET output) except `cli/npm/bin/` and `templates/dart/bin/`; a new file under another `bin/` folder stays local unless you add it with `git add -f` or its own exception.

## Agent skills

- [dotnet-aot-compat](../.claude/skills/dotnet-aot-compat/): `dotnet/skills`, fixing trim and AOT warnings (IL2026, IL3050 and friends)

## Related specs

- [0001 Stack and architecture](../docs/specs/0001-stack-architecture/index.md)
- [0029 Release pipeline](../docs/specs/0029-release-pipeline/index.md): the six native builds and the release archives
- [0031 CLI core](../docs/specs/0031-cli-core/index.md): `login`, `logout`, `whoami`, `link`, `db migrate`, and the rules every command follows
- [0032 Rows API](../docs/specs/0032-rows-api/index.md): `db rows`
- [0033 Agent tokens](../docs/specs/0033-agent-tokens/index.md): `ora_` tokens in the CLI and `agent-tokens create|list|revoke`
- [0036 Typed models and SDK queries](../docs/specs/0036-typed-models-sdk-queries/index.md): `orvano types` and `cli.input_invalid`
- [0044 Presence and broadcast](../docs/specs/0044-presence-broadcast/index.md): `orvano realtime rules`
- [0055 Function runtimes and builds](../docs/specs/0055-function-runtimes-builds/index.md): `orvano functions` and `cli.build_failed`
- [0057 Webhook endpoints and signed delivery](../docs/specs/0057-webhook-endpoints-signed-delivery/index.md): `orvano webhooks list`
- [0058 Webhook retries, log and replay](../docs/specs/0058-webhook-retries-log-replay/index.md): `orvano webhooks messages`, `replay` and `test`
- [0059 Local dev stack](../docs/specs/0059-local-dev-stack/index.md): `orvano dev` and its state folder, the dev layer it embeds
- [0062 HTTP triggers and direct calls](../docs/specs/0062-http-triggers-direct-calls/index.md): `orvano functions invoke` and `orvano functions runs`
- [0064 Event and cron triggers](../docs/specs/0064-event-cron-triggers/index.md): `orvano functions triggers`
- [0066 GitHub App and push deploys](../docs/specs/0066-github-app-push-deploys/index.md): `orvano functions github`
- [0060 Function deployments and secrets](../docs/specs/0060-function-deployments-secrets/index.md): `orvano functions deploy`, `deployments`, `rollback`, `update`, `orvano secrets`, `cli.deploy_not_active` and `cli.nothing_to_roll_back`
- [0061 Approval queue](../docs/specs/0061-approval-queue/index.md): `db migrate up` stops at an agent apply that waits (`cli.approval_pending`, exit `10`) and `--reason`
- [0070 Full CLI command set](../docs/specs/0070-full-cli-command-set/index.md): the generated commands, `commands.yaml`, `storage`, `logs`, `context`, `cli.file_not_found` and `cli.file_ambiguous`
- [0077 CLI distribution](../docs/specs/0077-cli-distribution/index.md): `@orvano/cli` on npm, the Homebrew tap, the Scoop bucket and winget
- [0072 Local MCP](../docs/specs/0072-local-mcp/index.md): `orvano mcp`, the stdio relay to `/mcp` with a session agent token
- [0075 Config as code](../docs/specs/0075-config-as-code/index.md): `orvano.json`, `plan`, `apply`, `pull`, `db pull`, migration file `description` and the new `cli.` codes
- [0079 Project init and templates](../docs/specs/0079-project-init-templates/index.md): `orvano init`, the embedded `templates/`, `--agent` and `cli.unsafe_path`, `cli.write_failed`
- [0063 OAuth sign in for agents](../docs/specs/0063-oauth-sign-in-for-agents/index.md): `agent-tokens list` shows `SOURCE` (`person` or `oauth:<client>`)

_Drafted by /audit from the repo, worth a quick human pass. Edit freely: once a line stops matching this draft, later runs treat it as curated and will flag rather than overwrite it._
