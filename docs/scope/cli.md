# Scope: CLI

The `orvano` native binary: a thin core in M3, then config as code, the full command set, local dev and distribution in M6. Service features in other files add their own commands as they land. Part of the [Orvano scope](index.md).

## M3 (Phase 1: Foundation)

### 36. CLI core · done · Beta
The thinnest CLI thread: sign in, link a folder, run migrations. It sets the rules every later command follows.
**Done when:** the native binary supports `login` (browser device code, or `--token` for CI), `logout`, `whoami`, `link` and `db migrate new|up|status`; every command honors `--json`, `--dry-run`, non interactive mode and documented exit codes, and prints the API's `hint` on errors.
Spec [0031](../specs/0031-cli-core/index.md) · code in `cli/Orvano.Cli/` and `server/src/Modules/Orvano.Modules.Auth/CliLogins/`
- [x] Design it (spec): `/architect cli core`
- [x] Build it: `/develop cli core`
  - [x] The thread: device code sign in end to end, the CLI login caller, `login` and `whoami` (AC-1 to AC-4, AC-7, AC-11, AC-13)
  - [x] Server hardening and the console approval page (AC-1 to AC-6)
  - [x] The CLI rules: `--json`, exit codes, non interactive, `--dry-run`, retries, `login --token`, `logout` (AC-7 to AC-13, AC-18)
  - [x] `link` and `db migrate new|up|status` (AC-14 to AC-17)
  - [x] Close: SDK test server token, CLI integration suite, contract and SDKs, docs, amendments (AC-19)
- [x] Verify it: `/check verify cli core`
- [x] Test it: `/test cli core`

## M6 (Phase 2: Core services)

### 66. Config as code · done · Beta
A project fully described by `orvano.json` plus migration files, so people and agents never drift apart.
**Done when:** `orvano.json` plus migrations describe tables, buckets, functions, webhooks, email topics and auth settings; `orvano plan` shows the diff against the linked project and `orvano apply` executes it; `orvano db pull` and the console export bring a project made by clicking into files; applying the same files to a second project gives the same setup.
Inherits the CLI rules set by feature 36 (spec 0031): `--json`, `--dry-run`, non interactive mode, the fixed exit codes and the `cli.` error codes.
The `storage` commands include signing a link (`bucket_file.sign_url`, spec 0043).
Spec [0075](../specs/0075-config-as-code/index.md) · code in `server/src/Orvano.Wire/Config/` and `cli/Orvano.Cli/Commands/Config/`
- [x] Design it (spec): `/architect config as code`
- [x] Build it: `/develop config as code`
  - [x] The thread: the schema reader, buckets in plan and apply against a real server (AC-1, AC-2, AC-4, AC-7, AC-13, AC-14)
  - [x] Migrations: `description`, pairing, the shared runner, `db pull` (AC-8, AC-15, AC-16, AC-23, AC-24)
  - [x] Every section, the checks, env secrets, function deploys, then `pull` and the export (AC-3, AC-5, AC-6, AC-9, AC-10, AC-17, AC-18, AC-20, AC-25)
  - [x] Plans and agents, then the MCP resource on the export (AC-11, AC-12, AC-19, AC-21, AC-22, AC-27)
  - [x] Close: the round trip, the secret leak test, docs, schema route, amendments (AC-26, AC-28, AC-29)
- [x] Verify it: `/check verify config as code`
- [x] Test it: `/test config as code`

### 67. Full CLI command set · done · Beta
The remaining commands, generated from the contract and following the rules set by the CLI core.
**Done when:** the `functions`, `storage`, `secrets`, `webhooks`, `logs` and `context` commands work and follow the CLI rules. The `sites` commands arrive with M8.
Inherits the CLI rules set by feature 36 (spec 0031): `--json`, `--dry-run`, non interactive mode, the fixed exit codes and the `cli.` error codes.
**From spec 0065:** `orvano logs [--follow] [--service] [--level] [--request-id] [--function] [--since]` over `log.list`; `--follow` polls with `order=asc` and an overlap of a few seconds deduplicated by `id` (entries from several processes flush out of `at` order) and backs off on `429` and `logs.busy`.
Spec [0070](../specs/0070-full-cli-command-set/index.md) · code in `cli/Orvano.Cli/Core/Operations/`, `cli/Orvano.Cli/Commands/{Storage,Logs,Context}/`, `cli/commands.yaml` and `tools/Orvano.SdkGen/Cli/`
- [x] Design it (spec): `/architect full cli command set`
- [x] Build it: `/develop full cli command set`
  - [x] The thread: map reader, `cli` target, runtime for `projects` (AC-1 to AC-5, AC-7, AC-13)
  - [x] The whole runtime: `--data`, secret files, keys, dry run, paging, confirmation, approvals, secret answers, tree (AC-5 to AC-14, AC-24)
  - [x] The full map, fixture and generator tests, `functions delete` for agents (AC-1, AC-3, AC-12, AC-24)
  - [x] `storage ls|cp|rm|sign` with tus (AC-15 to AC-19, AC-23)
  - [x] `logs` and `logs --follow` (AC-20, AC-21, AC-23)
  - [x] `context` (AC-22, AC-23)
  - [x] Close: `cli-docs`, pages, reference, amendments, AGENTS.md (AC-3, AC-23, AC-25)
- [x] Verify it: `/check verify full cli command set`
- [x] Test it: `/test full cli command set`

### 68. Local dev stack · done · Beta
`orvano dev`: a full local Orvano, the safe place for people and agents to experiment. It makes an admin with a random password and publishes a port, so it gets the stricter tier.
**Done when:** `orvano dev` runs a full local Orvano in Docker with dev defaults: no HTTPS, a fake SMTP inbox at `/mail` and a seeded admin; a developer goes from nothing to a working local project with one command.
Inherits the CLI rules set by feature 36 (spec 0031): `--json`, `--dry-run`, non interactive mode, the fixed exit codes and the `cli.` error codes.
Spec [0059](../specs/0059-local-dev-stack/index.md) · code in `cli/Orvano.Cli/Commands/Dev/`, `deploy/dev/` and `console/src/shell/local-dev-badge.tsx`
- [x] Design it (spec): `/architect local dev stack`
- [x] Build it: `/develop local dev stack`
  - [x] The thread: dev assets embedded, the process seam, `dev up` to a healthy stack and a claimed admin (AC-1 to AC-5, AC-8, AC-9, AC-12, AC-13)
  - [x] Seed and pinning: CLI login, SMTP, project, `--link`, resume, image tags, executor instance (AC-6, AC-7, AC-11, AC-14)
  - [x] `stop`, `status`, `logs`, `reset` and the CLI rules (AC-15 to AC-19)
  - [x] Server label, console badge, contract and SDKs, docs (AC-10, AC-20)
- [x] Verify it: `/check verify local dev stack`
- [x] Test it: `/test local dev stack`

### 71. Project init & templates · done · Beta
`orvano init`: link a folder, start from a template, and set an agent up in one step. It writes into people's folders and their agents' settings, so it gets the stricter tier.
**Done when:** `orvano init` links a folder and writes `orvano.json`; `--template flutter|next|dart` starts from the templates built into the CLI, which each release mirrors to the public `templates` repo; `--agent` installs the skills, writes the MCP config for the detected editor and drops an `AGENTS.md` template.
Inherits the CLI rules set by feature 36 (spec 0031): `--json`, `--dry-run`, non interactive mode, the fixed exit codes and the `cli.` error codes.
Spec [0079](../specs/0079-project-init-templates/index.md) · code in `cli/Orvano.Cli/Commands/Init/` and `templates/`
The skills install runs through one seam (`InitSkills`) that reports "not installed yet" until feature 70's installer is on main; whichever of 70 and 71 merges second wires it (spec 0079 Follow-up).
- [x] Design it (spec): `/architect project init & templates`
- [x] Build it: `/develop project init & templates`
  - [x] The thread: pick or create, link, `orvano.json` through the pull path, the file plan, path checks, dry run and output (AC-1 to AC-7, AC-9, AC-20 to AC-24)
  - [x] The three templates, embedded, with placeholders, `.gitignore` merge and next steps (AC-8 to AC-12)
  - [x] Agent setup: MCP settings for five editors, `AGENTS.md`, `CLAUDE.md`, Gemini context, the skills installer (AC-13 to AC-19)
  - [x] Integration, CI, the templates mirror and docs (AC-25 to AC-27)
- [x] Verify it: `/check verify project init & templates`
- [x] Test it: `/test project init & templates`

### 73. CLI distribution · done · Beta
Get the binary onto people's machines through the channels the spec names. It holds the release's first stored credentials and its checksums, so it gets the stricter tier.
**Done when:** the CLI installs through `npx @orvano/cli`, the Homebrew tap, Scoop and winget; the release workflow builds every platform binary and updates each channel; `orvano --version` matches the release.
Inherits the CLI rules set by feature 36 (spec 0031): `--json`, `--dry-run`, non interactive mode, the fixed exit codes and the `cli.` error codes.
Spec [0077](../specs/0077-cli-distribution/index.md) · code in `cli/npm/`, `.github/scripts/release-cli-*.sh` and `.github/workflows/release.yml`
- [x] Design it (spec): `/architect cli distribution`
- [x] Build it: `/develop cli distribution`
  - [x] The channel rule and SemVer compare (AC-8)
  - [x] The npm launcher and its seven packages, packed and installed on six runners (AC-1 to AC-4, AC-6, AC-7)
  - [x] Homebrew, Scoop and winget files from `SHA256SUMS`, with the Homebrew install check (AC-5 to AC-7)
  - [x] Publish: npm, preflight, tap, bucket, winget, fresh server check (AC-9 to AC-14)
  - [x] Close: tests, CI, quickstart, `RELEASING.md`, amendments, AGENTS.md (AC-15, AC-16)
- [x] Verify it: `/check verify cli distribution`
- [x] Test it: `/test cli distribution`
