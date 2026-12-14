# Tools

## Overview

Repo tools that are not part of any shipped program. Today that is `Orvano.SdkGen`, the SDK generator (feature 17, [spec 0015](../docs/specs/0015-sdk-generator/index.md)): it reads the committed contract in `contract/` and writes the generated folders of every SDK package in `sdks/`. Its [README](Orvano.SdkGen/README.md) is the full guide (flags, targets, naming and type rules, how to change a template). `Orvano.SdkTestServer` (feature 22, [spec 0020](../docs/specs/0020-dart-sdk-core/index.md)) starts a real, provisioned Orvano for every SDK's integration tests; its [README](Orvano.SdkTestServer/README.md) lists its options and the file it writes. `Orvano.OidcStub` (feature 24, [spec 0022](../docs/specs/0022-google-apple-sign-in/index.md)) is a loopback OpenID provider standing in for Google and Apple in the integration tests, the SDK test server and `/check verify`. `alpha-gate/` (feature 41, [spec 0040](../docs/specs/0040-private-alpha-gate/index.md)) is the private alpha gate: a Node 26 TypeScript runner plus two shell scripts that bring a release up on a fresh server and drive a todo app and an MCP agent against it; its [README](alpha-gate/README.md) is the runbook. `skills-eval/` (feature 72, [spec 0081](../docs/specs/0081-skills-eval-harness/index.md)) is the skills eval: a Node 26 TypeScript runner that gives the pinned Claude Code one scenario per skill against the SDK test server and checks what it built; its [README](skills-eval/README.md) covers the local run and how to add a scenario.

## Key files

| Path | What it is |
|---|---|
| `Orvano.SdkGen/Contract/` | The strict reader of `openapi.json`, `events.yaml` and `errors.yaml`; it collects every problem in one run, each with its JSON pointer |
| `Orvano.SdkGen/Model/` | One model per target: the surface filter, what each target reaches, the name checks |
| `Orvano.SdkGen/Targets/` | The eight targets (`ts-client`, `ts-server`, `ts-management`, `dart-client`, `dart-server`, from spec 0070 `cli` and `cli-docs`, and from spec 0073 `cs-server`, `CSharpSdkTarget`, language `CSharpSdk`, which writes `sdks/csharp/Orvano.Sdk/Generated/` and the fixture into `sdks/csharp/Orvano.Sdk.Tests/Fixture/Generated/`) and the view objects the templates read |
| `Orvano.SdkGen/Cli/` | The CLI targets (spec 0070): `CommandMap` reads `cli/commands.yaml` strictly, `CliModelBuilder` places every management operation and refuses a shape the CLI runtime cannot drive, `CSharpCliTarget` writes `cli/Orvano.Cli/Generated/`, `MarkdownCliTarget` writes the command list page |
| `Orvano.SdkGen/Templates/ts/`, `Templates/dart/`, `Templates/cli/`, `Templates/cs/` | The Scriban (`.sbn`) templates, embedded in the tool |
| `Orvano.SdkGen/Output/` | Writes, removes or compares the owned folders |
| `Orvano.SdkGen.Tests/` | Reader, catalog, naming, output, command and surface wall tests |
| `fixtures/config/` | The `orvano.json` reader fixtures (spec 0075): `valid/`, `invalid/` (each with the paths it must be refused at in `.expect`) and `export/` (read answers and the expected document, pinning `ConfigExport`; the console export port will read it too) |
| `fixtures/redaction/cases.json` | The shared credential redaction cases (spec 0081): `CredentialPatternsCasesTests` and the skills eval's TypeScript port (`skills-eval/src/redact.ts`) both run them, so a change to `CredentialPatterns` updates this file and the port together |
| `fixtures/sdk-contract/` | A small fixture contract that reaches every construct the generator accepts, with its own `commands.yaml`; `--fixture` writes from it (the CLI targets into `fixtures/sdk-output/cli/` and `cli-docs/`) |
| `Orvano.SdkTestServer/` | Starts Postgres 17, Mailpit (Testcontainers) and the OIDC stub, runs `Orvano.Host` on a free `127.0.0.1` port pointed at the stub, provisions it through the public API (both OAuth providers saved with their native client IDs, and the `ios` and `android` platforms `com.orvano.example`, spec 0025; and from spec 0026 a forwarding key holding only `auth.forward_client_ip`; from spec 0031 a CLI token minted through the device code flow, and from spec 0072 a second one, `cli_token_mcp`, for the `orvano mcp` suite, and from spec 0075 a third, `cli_token_config`, for the config as code suite, and from spec 0079 a fourth, `cli_token_init`, for the `orvano init` suite, and from spec 0081 a fifth, `cli_token_eval`, for the skills eval, and a sixth, `cli_token_site`, the member login its `agent_login` scenarios (deploy-site, functions) sign the CLI in with, with `Sites__BaseUrl` `http://sites.localhost:<port>`; from spec 0032 a `notes` table with owner rules for the rows tests) and writes `.sdk-test-server.json`, `forwarding_key` and `cli_token` included |
| `alpha-gate/src/` | `gate.ts` (`run`, `mcp`, `token`), the steps in `run.ts`, the console calls in `api.ts`, the CLI download in `cli.ts`, the sample copy in `app.ts`, the MCP client in `mcp.ts`, the redacting report in `report.ts`; `node --test` units in `alpha-gate/test/` |
| `alpha-gate/server-up.sh`, `alpha-gate/local.sh` | `server-up.sh` runs on the server and does only what Install a release says (`--reset` removes it all); `local.sh up` builds this checkout as `0.3.0-gate.local` and runs it on `http://localhost`, `local.sh down` removes it |
| `skills-eval/src/` | `eval.ts` (options, the attempt loop, the run budget), `scenario.ts` (the strict `scenario.json` reader and the one scenario per skill coverage), `provision.ts` (project, keys, setup, the approval watcher), `workdir.ts` (seed, skills install, `.mcp.json`, `.env.local`, SDK pins), `env.ts` (the agent's allow listed environment), `agent.ts` (the pinned Claude Code run and its stream), `checks.ts` (the `CheckContext`), `redact.ts` (the TypeScript port of `CredentialPatterns`, tested on `fixtures/redaction/cases.json`) and `report.ts` |
| `skills-eval/scenarios/<name>/`, `skills-eval/seeds/` | One folder per skill: `scenario.json`, `prompt.md`, `check.ts` and the golden `solution/`; the seeds are small committed apps with no backend |
| `Orvano.OidcStub/` | A class library: a Kestrel OpenID provider on `127.0.0.1` serving `/google` and `/apple` (discovery, JWKS, `/authorize` that approves at once as the set `Account`, `/token` that checks the client secret or the Apple JWT, PKCE and `redirect_uri`), with `StubFault`s for each failure the callback handles; `/{google|apple}/native_token` mints the ID token a native sheet would give (spec 0025) |

## Commands

```bash
dotnet run --project tools/Orvano.SdkGen -- generate                     # from the repo root, after contract export; commit what it writes
dotnet run --project tools/Orvano.SdkGen -- generate --check             # CI: writes nothing, exits 1 on drift
dotnet run --project tools/Orvano.SdkGen -- generate --fixture           # regenerate the fixture output after a template change (add --check in CI)
dotnet run --project tools/Orvano.SdkTestServer                          # a real Orvano for the SDK integration tests (needs Docker); runs until Ctrl+C
tools/alpha-gate/local.sh up                                             # the private alpha gate against this checkout; prints the gate.ts run line (ports 80, 443, 3100 free)
pnpm --filter @orvano/alpha-gate lint && pnpm --filter @orvano/alpha-gate typecheck && pnpm --filter @orvano/alpha-gate test
node tools/skills-eval/src/eval.ts run --cli <orvano> --agent none     # then --agent golden; both are free, the default --agent claude is paid
pnpm --filter @orvano/skills-eval lint && pnpm --filter @orvano/skills-eval typecheck && pnpm --filter @orvano/skills-eval test
```

## Conventions

- Strict, never guessing: a construct the reader does not know stops the run with its JSON pointer and writes nothing. A new endpoint that needs a new schema shape (a union, `allOf`) extends the generator in the same pull request. A named schema that is a free form object (`additionalProperties: true`, no properties) is a map type: `Record<string, unknown>` in TypeScript, `Map<String, Object?>` in Dart (spec 0032).
- An operation marked `x-orvano-websocket` (today `realtime.connect`, spec 0042) is skipped: a WebSocket upgrade has no method to generate, and the realtime protocol lives in `contract/realtime.yaml`, which the generator does not read.
- An operation marked `x-orvano-url` (today `file.serve`, spec 0043) is skipped too: it is a link a browser or `fetch` opens with no credential, so the SDKs build it (`publicFileUrl`) or get it from `file.signUrl` instead of calling it. A mark that is not `true` is a reader problem.
- An operation marked `x-orvano-tus` (the tus create, head, append and cancel, spec 0045) is skipped too: the SDKs' hand written tus senders call those, and only a tus operation may use `HEAD`. `upload.get` and `bucket_upload.get` are plain operations and are generated.
- An operation has exactly one success answer: `200` or `201` with `application/json`, `202` or `204` with no content (both read as `void`; spec 0018 added `202`), or, from spec 0041, a `200` `application/octet-stream` whose schema is exactly `{type: string, format: binary}` on a `GET` with no dry run or pagination: `Blob` in TypeScript, `Uint8List` in Dart.
- A request body is `application/json` (a `$ref` to an object or map schema) or, from spec 0041, the lone `multipart/form-data` content: a `$ref` to an object schema with exactly one required `{type: string, format: binary}` property (`Blob` in TypeScript, `OrvanoUpload` in Dart), its other properties strings, string or enum `$ref`s, or object or map `$ref`s, and an `encoding` naming exactly those object or map properties with `contentType: application/json`. A form schema is never JSON or a property elsewhere, and a binary property lives only in one; the call carries `form` instead of `body`.
- The surface wall is the security rule: a `management` operation never reaches a published package, and a `server` operation never reaches a client folder. `SurfaceWallTests` checks the model and the written files.
- A target owns its folder: a run removes any file there it did not write and refuses a file without the `// Generated by Orvano.SdkGen. Do not edit.` header.
- Escaping and naming live in the C# targets, never in a template. Statement only lines in a template use `{{~ ... ~}}` so they leave no blank line.
- The output is the same bytes on every machine (`\n` line ends, one final newline, no time or path); `.gitattributes` keeps the templates, the fixture contract and every owned folder LF.
- Reference rule (`ReferenceRules.cs`): `Orvano.SdkGen` references no repo project, and only `Orvano.SdkGen.Tests` may reference it. It needs the .NET SDK only: no network, database, Node or Dart.
- Reference rule: `Orvano.OidcStub` references no repo project, and only test projects and `Orvano.SdkTestServer` reference it (spec 0022). `Orvano.SdkTestServer` references only `Orvano.OidcStub` and none references it; it drives the host only through `dotnet run` and the public API, so it needs .NET and Docker only. Its host runs with rate limits and the breached password check off and a refresh reuse grace of zero; those paths are unit tested instead. Ports, secrets and the admin are random per run and never printed; the file (a full scope key) and its `.log` are git ignored.
- The alpha gate (spec 0040) runs only TypeScript Node 26 runs as is (`erasableSyntaxOnly`: no parameter properties, no enums), writes generated credentials only to `secrets.json` (mode 600) in its run folder (`token issue` alone prints the new agent token once, for the maintainer to hand over), and redacts every `orl_`, `ora_`, `ork_`, `ors_` token and the session cookie from its report. Its run folders (`alpha-gate-*/`) are git ignored. `shellcheck` lints both scripts in the `release-check` job; `ci-changes.sh` sends `tools/alpha-gate/*` to `web`, its `package.json` to `images` and its scripts to `release`.
- The skills eval (spec 0081) has no skill specific code outside `scenarios/`. Every check must fail with `--agent none` and pass with `--agent golden` before any agent is paid, and every skill in `skills/` needs exactly one scenario. Nothing it writes may hold a registered secret or a credential pattern match (the leak scan fails the run otherwise); the agent's environment is the allow list in `env.ts`, and only the eval step of `skills-eval.yml` reads `ANTHROPIC_API_KEY`. `ci-changes.sh` sends `tools/skills-eval/*` to `web` and its `package.json` to `images`.
- On a Mac where `docker pull` hangs, Docker Desktop's credential helper is the likely cause: point `DOCKER_CONFIG` at a folder whose `config.json` has no `credsStore` (add `cliPluginsExtraDirs` with `~/.docker/cli-plugins` so `buildx` and `compose` still load).
- After a template change, regenerate both layouts, then typecheck and test the TypeScript packages and analyze and test the Dart package (see `sdks/AGENTS.md`).

## Agent skills

No credible Scriban skill exists (searched 2026-12-05; the two found are tied to other projects).

## Related specs

- [0015 SDK generator](../docs/specs/0015-sdk-generator/index.md)
- [0007 Contract pipeline](../docs/specs/0007-contract-pipeline/index.md)
- [0020 Dart SDK core](../docs/specs/0020-dart-sdk-core/index.md) (the SDK test server)
- [0022 Google and Apple sign in](../docs/specs/0022-google-apple-sign-in/index.md) (the OIDC stub)
- [0026 Auth abuse protection](../docs/specs/0026-auth-abuse-protection/index.md) (the test server's forwarding key)
- [0040 Private alpha gate](../docs/specs/0040-private-alpha-gate/index.md) (`alpha-gate/`)
- [0081 Skills eval harness](../docs/specs/0081-skills-eval-harness/index.md) (`skills-eval/`)

_Drafted by /sync from the introducing change, worth a quick human pass._
