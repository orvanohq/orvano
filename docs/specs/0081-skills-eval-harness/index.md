# 0081. Skills eval harness: Claude Code builds a small app per skill against a real Orvano, and a release needs every skill to pass

**Date**: 2026-12-14
**Status**: Accepted
**Amended by**: [0086](../0086-agent-build-gate/index.md): a `skill: null` scenario with `gate` (the reference app) runs in every full run and counts at the release gate, `--no-skills` adds a baseline run, and the run budget default becomes 20 USD.

## Summary

Before a release, a maintainer runs one GitHub Actions workflow. For each of the eleven skills in `skills/`, it gives Claude Code (an AI coding agent, run without a person) a fixed task, a fresh Orvano project on a real server and the installed skills, then checks with scripts that the app the agent made builds and does what the task asked. Each skill gets a short report (pass or fail, what each check saw, cost, and the redacted transcript). Before any paid agent runs, the same checks run twice for free: against the bare seed (every scenario must fail) and against a hand made solution (every scenario must pass), so a broken check is never blamed on a skill. The release workflow refuses a tag unless the newest eval run on that exact commit passed every skill, so a skill that no longer leads an agent to a working app blocks the release.

## Requirements

**User stories**:
- As a maintainer, I want proof before a release that each skill still leads a coding agent to a working app, so that a stale skill never ships.
- As a maintainer reading a failure, I want a short per skill report (what the check expected, what it saw, the agent's steps), so that I can tell a broken skill from an unlucky run without opening raw logs.
- As the author of feature 80, I want to point the same runner at the reference app prompt, so that the agent build test reuses this harness instead of growing a second one.

**Acceptance criteria**:

Runner and scenarios

- **AC-1** (scenarios): `tools/skills-eval/scenarios/` holds one folder per scenario. Each has `scenario.json`, `prompt.md`, `check.ts` and `solution/`, and may have `seed/`. `scenario.json` is read strictly (*Scenario format*): an unknown member, a wrong type, a value out of range or a missing required member stops the run before any agent starts, naming the file and the JSON path. Every skill folder in `skills/` (a folder with a `SKILL.md`) has exactly one scenario whose `skill` names it; `ScenarioCoverage` (a unit test and a startup check) fails when a skill has none, two, or a scenario names a skill that does not exist. A scenario with `skill: null` (feature 80's reference app) is allowed, runs only when `--only` names it, and is never part of the release gate.
- **AC-2** (command): `node tools/skills-eval/src/eval.ts run` runs every scenario with a skill, or only those named with `--only a,b`, writing everything to `--out <dir>` (default `skills-eval-<UTC time>/` at the repo root, git ignored). It needs `--server <file>` (the SDK test server's `.sdk-test-server.json`), `--claude <path>` (default `claude` on `PATH`) and `--cli <path>` (the CLI built from this checkout), and takes `--agent claude|none|golden` (default `claude`), `--run-budget <usd>` and `--max-minutes <n>`. It exits `0` when every scenario passed, `1` when any failed or errored, `2` on a usage or scenario file error, and `3` when the agent credential is missing in CI mode (AC-16).
- **AC-3** (fresh project per attempt): before each attempt the runner makes a new project `eval-<scenario>-<attempt>-<id>` (`<id>` is 6 random lowercase base32 characters, the attempt's eval ID) through the management API as the eval member: the admin who claimed the test instance, acting through the server file's fifth CLI login `cli_token_eval`. It registers the web platform `http://localhost:3000` and the scenario's `setup` (*Scenario format*), creates one server key for the setup and the check (every key scope but `auth.forward_client_ip`, `api_key.create`; the agent gets it only through `env_file`), and creates one agent token for the project that expires in 2 hours, holding every agent scope in the contract (the `CreateAgentTokenRequest.scopes` enum in `contract/openapi.json`) except `admin`, which it holds only when the scenario sets `agent_admin: true`. After the check, the runner deletes the project (best effort; a failure is logged, never a verdict). No two attempts share a project, a token, a user or a work folder, so a check sees only its own attempt's state.
- **AC-4** (work folder): each attempt works in a new folder outside the checkout (`$RUNNER_TEMP` in CI, the OS temp folder locally), made a git repository with `git init`. The runner copies `seed/` into it when present, runs `orvano skills install --agent claude --dir <folder>` with the CLI under test (all eleven skills, as a user gets them, from the CLI's embedded pack), writes `.mcp.json` as `{"mcpServers": {"orvano": {"type": "http", "url": "<server>/mcp", "headers": {"Authorization": "Bearer <agent token>"}}}}`, writes the scenario's `env_file` (*Scenario format*) to `.env.local`, and points any `orvano` dependency in a seed's `package.json` or `pubspec.yaml` at the SDKs of this checkout: `orvano` as a `file:` path to the tarball packed from the built `sdks/ts/orvano`, `orvano` and `orvano_flutter` (Dart) by `path`. The CLI reaches the agent through `<attempt>/bin/orvano`, a link to `--cli`, first on its `PATH`. The token in `.mcp.json` and `.env.local` stays in the work folder, which is never uploaded and is deleted after the attempt in CI.
- **AC-5** (agent run): the agent is Claude Code at the pinned version (`tools/skills-eval/agent.json`: `claude_code` `2.1.345`, `model` `claude-sonnet-5-5`), started in the work folder as `claude -p --model <model> --output-format stream-json --verbose --max-turns <turns> --max-budget-usd <usd> --permission-mode bypassPermissions --disallowedTools WebFetch,WebSearch --mcp-config .mcp.json --strict-mcp-config --setting-sources project --no-session-persistence`, with `prompt.md` (after *Prompt rules*) on standard input. It is not `--bare`: bare mode skips skill discovery and refuses the local sign in, and the isolated `HOME` (AC-6) already keeps user settings, memory and `CLAUDE.md` out. The runner refuses to start when `claude --version` differs from the pin (exit `2`), so a newer agent never changes results silently. The run stops at the scenario's `caps.minutes` (the runner kills the process tree), `caps.turns` and `caps.usd`; a stop by any cap makes the attempt `failed` with `cap: "minutes" | "turns" | "usd"`. The runner reads the stream's last `result` line (`subtype`, `is_error`, `num_turns`, `total_cost_usd`): `error_max_turns` is the turns cap, `error_max_budget_usd` the usd cap; an attempt killed by the minutes cap, or with no `result` line, counts its `caps.usd` as its cost.
- **AC-6** (agent environment): the agent process gets only an allow list of variables: `PATH` (`<attempt>/bin` first, then the runner's tool folders), `HOME` (CI and key mode: a new folder inside the attempt; local sign in mode: the real `HOME`, AC-16), `TMPDIR` (inside the attempt), `USER` (local sign in mode only, AC-16), `LANG`, `TERM=dumb`, `NO_COLOR=1`, `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1`, `NEXT_TELEMETRY_DISABLED=1`, the shared caches (`npm_config_store_dir`, `PUB_CACHE`, `PLAYWRIGHT_BROWSERS_PATH`, `FLUTTER_ROOT` when the runner has them), `ORVANO_URL`, `ORVANO_PROJECT`, `ORVANO_TOKEN` (the attempt's agent token; unset for an `agent_login` scenario), `ORVANO_CONFIG_DIR` (inside the attempt, so the CLI never reads or writes the runner's own login), `ORVANO_EVAL_ID`, `ANTHROPIC_API_KEY` (when set), and the scenario's `env` and `env_file` values. Nothing else from the runner's environment reaches it: no `GITHUB_TOKEN`, `ACTIONS_*`, `RUNNER_*` or cloud credential. A unit test runs the builder against an environment holding those and checks none survive. `CI` is not passed: pnpm refuses an install with no lockfile under it, and a seed has none. The build and the check's `run` get the same environment without the API key and without `ORVANO_TOKEN`, with their own `ORVANO_CONFIG_DIR`, so the app is built and run with no credential of the agent's.
- **AC-7** (approvals): while the agent runs, the runner lists the project's `pending` approvals every 5 seconds as the eval member (`approval.list`) and approves each one by its ID (`approval.approve`), the way the person who issued the token would, and records each one (`kind`, `id`, `approved_at`) in the attempt result. The loop starts before the work folder is prepared, so a golden solution's `apply.sh` that waits on an approval is answered as an agent is. The eval member is both the token's issuer and the approver; spec 0061 lets any developer or admin approve. An approval the server voids or that is still pending at the end is recorded with its status. The `debugging` scenario (no `admin`) exercises this path: its rules fix is an agent apply that waits for a person.
- **AC-8** (skill used): an attempt passes only if its transcript shows the agent loaded the scenario's skill: a `Skill` tool call whose name is the skill or ends in `:<skill>`, a `Read` whose path ends in `.claude/skills/<skill>/SKILL.md`, or a `Bash` command naming that path, and only a call whose `tool_result` is not an error (a `Skill` call answering "Unknown skill" loaded nothing). Otherwise the attempt fails with the step `skill_used`, whatever the checks say. This is on purpose: a skill the agent cannot load fails. The prompt names the skill (*Prompt rules*), so Claude Code loads it by name even when its description would not bring the agent to it: the eval proves a skill leads to a working app, not that its description is discovered (a real run with broken frontmatter passed). A scenario with `skill: null` skips this step.

Checks

- **AC-9** (build): after the agent stops, the runner runs the scenario's `build` commands in the work folder, in order, each with its own timeout (`build_minutes`, default 10) and the agent's environment without `ANTHROPIC_API_KEY`. Any non zero exit fails the step `build` with the command, its exit code and the last 60 lines of its output.
- **AC-10** (behavior check): when the build passed, the runner calls the scenario's `check.ts` default export with a `CheckContext` (*Check API*). A check records named steps (`expect`), each with `passed` or `failed` and a one line detail; the first failed step ends the check. A check reads only fixed names from `prompt.md` (tables, routes, labels, files, output lines) or the attempt's eval ID, so the same app state gives the same verdict every time. `startApp` runs the scenario's `start` command with `PORT=3000` (the registered platform's origin), waits for the port, and kills the process tree after the check, so a failed attempt never holds the port.
- **AC-11** (the eleven scenarios): each skill's scenario builds and checks what *Scenarios* lists. Every scenario's check also runs the step `no_secret_in_client`: it scans the files the scenario's `client_paths` match (outside `node_modules`, `.dart_tool` and `.env*`) and fails when a server key (`ork_`) or agent token (`ora_`) appears in one.
- **AC-12** (self tests): `--agent none` runs every scenario with no agent (the work folder stays as the seed left it) and no model call; every scenario must then fail a step of its own, a build or check step (`skill_used` always fails with no agent, so it proves nothing, and an attempt that never reached its check proves nothing either), and the run records that per scenario. `--agent golden` copies each scenario's `solution/` over the seed and runs `solution/apply.sh` when present (with the agent's environment, so it makes the server side changes through the CLI as an agent would), then runs the same `skill_used` (taken as passed), build and check steps; every scenario must pass. Neither needs an API key. The `skills-eval` workflow runs both before any agent and stops, paying nothing, when either does not hold (AC-17). Their output goes to its own folder, never to the `skills-eval-results` artifact.

Results

- **AC-13** (attempts): each scenario runs at most `attempts` times (default 2). The runner first gives every scenario its first attempt, in name order, then runs the second attempts of those that did not pass, so a costly scenario never starves another's first try. A scenario's status is `passed` when any attempt passed, else `failed` when any attempt reached the agent and failed, else `error`. An `error` attempt is one that never got a fair try: the project setup failed, the agent could not start, or the agent's API refused before its first turn (the `result` is an error with no assistant turn, such as `overloaded` or `rate_limited`: reason `api_error`). Claude Code's own notices (an assistant message whose model is `<synthetic>`, such as "Not logged in") are not a turn. An `api_error` attempt waits 30 seconds and runs again once without counting against `attempts`. Every attempt is kept in the result with its status and reason.
- **AC-14** (results file): the run writes `results.json` (*Results format*): `format: 1`, the commit (`git rev-parse HEAD`), the agent pin, the model, `partial` (true when `--only` or an `--agent` other than `claude` was used), `mode` (`ci` or `local`), every scenario with its `skill`, `status`, `attempts` (status, reason, cap, turns, cost in USD, duration, each step with status and detail, the approvals) and the run's total cost. It also writes `summary.md`: one table row per scenario (skill, status, attempts, cost, the first failed step and its detail), then one short section per failed scenario. In CI the workflow appends `summary.md` to the job summary.
- **AC-15** (attempt files, redacted): each attempt folder holds `transcript.md` (each assistant message and tool call in order, tool results cut to 2,000 characters), `build.log`, `check.log` and `result.json`. The raw stream (`transcript.jsonl`) is written only locally and never uploaded. The runner parses each stream line first, then passes every string value through `Redactor` before it writes or shows anything; every other file passes `Redactor` as text. `Redactor` removes the exact values it registered (the API key, the agent token, the server key, every token in the server file, every user password), Orvano's credential patterns (`CredentialPatterns`, *Redaction*) and the third party key shapes (`sk-ant-`, `ghp_`, `gho_`, `ghs_`, `ghu_`, `ghr_`, `github_pat_`). After the run the runner scans every file under `--out` for each registered value; a hit deletes that file, marks the run `error` with `reason: "leak_scan"` and exits `1`.

CI and the release gate

- **AC-16** (missing credential): in CI mode (`CI=true`), when `ANTHROPIC_API_KEY` is empty the runner starts no agent, writes `results.json` with every scenario `skipped` (`reason: "no_api_key"`) and `summary.md` saying the secret is missing and where to set it, prints a `::notice::` with the same text and exits `3`. The workflow turns exit `3` into a passing job (a clean skip), but the release gate never accepts `skipped` (AC-19). Locally (no `CI`), a missing key means local sign in mode: Claude Code uses the maintainer's own login, so the runner keeps the real `HOME`, passes `USER` (Claude Code finds that login in the macOS keychain by the account's name), and prints a warning that user level settings and skills may then reach the agent. Before any project is made, it asks `claude auth status` with that same `HOME`, `USER` and `PATH` and exits `2` when the agent would not be signed in. A local run is `mode: "local"` and never counts at the gate.
- **AC-17** (workflow): `.github/workflows/skills-eval.yml` runs only on `workflow_dispatch` (input `only`, empty for all), never on `pull_request`, `pull_request_target`, `push` or a schedule. Its one job runs in the GitHub environment `skills-eval` (the only place the secret `ANTHROPIC_API_KEY` lives) with `permissions: contents: read`, checks out with `persist-credentials: false`, sets up .NET, Node and pnpm as `ci.yml` does, Flutter 3.44 through `.github/scripts/setup-flutter.sh` as `ci.yml` does (no Android or iOS toolchain), installs Chromium with `pnpm exec playwright install --with-deps chromium`, builds the host, starts the SDK test server, publishes the CLI, builds and packs the SDKs, runs `--agent none` and `--agent golden` (AC-12), installs Claude Code at the pin (`npm install -g @anthropic-ai/claude-code@<pin>`), and runs the eval with `--max-minutes 210`. Two steps run with `if: always()`: appending `summary.md` to the job summary and uploading `--out` (without the work folders) as the artifact `skills-eval-results-<run_attempt>` (90 days); the self tests' summaries go up as `skills-eval-self-test-<run_attempt>` (14 days). The secret reaches only the step that runs the eval, as an environment variable. The job's time limit is 240 minutes.
- **AC-18** (cost and time bound): each scenario has `caps.usd` (the per attempt cap passed to `--max-budget-usd`, at most `1.00`), and the run has `--run-budget <usd>` (default `12`). Before each attempt the runner adds the cost so far (an attempt's reported cost, or its cap when unknown) to the attempt's own cap; when that passes the run budget, it starts no more attempts and marks every scenario not yet passed `error` with `reason: "run_budget"`. `--max-minutes` does the same with wall time (`reason: "run_time"`), so the results always upload inside the job limit. The agent stops at a turn boundary, so one attempt may pass its cap by a little; the run budget absorbs that.
- **AC-19** (release gate): `release.yml`'s `prepare` job, on a tag push only (`if: github.event_name == 'push'`, like the CI gate), runs `.github/scripts/release-eval-gate.sh check` after the CI gate. The script lists the `skills-eval.yml` runs for the tag's commit (`head_sha`), keeps those with `event: workflow_dispatch`, `head_branch: main` and `status: completed`, takes the newest by `created_at`, and passes only when that run's `conclusion` is `success` and its artifact `skills-eval-results-<run_attempt>` holds a `results.json` with `format: 1`, `commit` equal to the tag's commit (40 lowercase hex), `mode: "ci"`, `partial: false`, and `status: "passed"` for every skill folder in `skills/` at that commit. Otherwise it fails and says why: no such run (dispatch the eval, then rerun `prepare`), the run did not succeed, the artifact is missing or expired (90 days), a skill is missing, or the list of skills with their status and first failed step. Every tag, prereleases included, passes the same gate. A manual or pull request dry run runs `release-eval-gate.sh report` instead, which prints the same verdict as a notice and never fails. The gate reads no secret: only `github.token` with `actions: read`. It trusts results produced on `main`, as it trusts the CI run there.
- **AC-20** (rerun): a flaky or unlucky run is fixed by dispatching `skills-eval.yml` again on the same commit (or by re running the job, which writes a new attempt's artifact); the gate takes the newest completed run on that commit, so a pass after a fail counts and a fail after a pass blocks. A run still in progress is not seen, so tag after it finishes. A partial run (`--only`) never satisfies the gate, so a rerun covers every skill.

Reuse

- **AC-21** (feature 80): the runner has no skill specific code outside `scenarios/`. A scenario with `skill: null`, any `seed`, any `setup`, its own caps runs the same way through `eval.ts run --only <name>`; the release gate ignores it.

## Decision

**Chosen option**: Option 1: a Node runner in `tools/skills-eval/` that drives the pinned Claude Code CLI headless against the SDK test server, one fresh project per attempt, with scripted checks per skill proven by a no agent and a golden self test, run by hand before a release and enforced by a gate in `release.yml`.

The engineer chose the agent (Claude Code), the model (Sonnet 5.5, `claude-sonnet-5-5`), the cadence (only before a release) and the monthly ceiling (30 USD); everything else below is this spec's call.

**Implementation skills**: `playwright-best-practices` (the page checks), `nextjs-app-router-patterns` (the Next.js seed and solutions), `dart-run-static-analysis` (the Dart seeds).

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

- `tools/Orvano.SdkTestServer` (spec 0020) gains `Sites__BaseUrl` `http://sites.localhost:<port>` (its own port, so `orvano-deploy-site` has a sites host, as the AppHost does), `Sites__Domains__AllowLocalNames` stays off, and the file gains a fifth CLI login, `cli_token_eval`, and a sixth, `cli_token_site`, the member login an `agent_login` scenario signs its CLI in with (a CLI login cannot approve another CLI login, so the runner cannot mint one per attempt). Its instance SMTP setting already sends every project's email to Mailpit, so a fresh project needs none of its own. Other suites are untouched.
- `release.yml` (spec 0029) gains the eval gate in `prepare`; `RELEASING.md` gains the "Run the skills eval" step, the one time setup of the `skills-eval` environment and its secret, and the cost arithmetic.
- `.github/scripts/ci-changes.sh`: `tools/skills-eval/*` goes to `web` (lint, typecheck, unit tests) and leaves the `tools/*` to `dotnet` rule, as `tools/alpha-gate/*` does; `.github/scripts/release-eval-gate.sh` already matches `release-*` (the `release` job). `ci.yml`'s Prettier check gains `tools/skills-eval`; `tools/skills-eval/package.json` also goes to `images`, because `deploy/orvano.Dockerfile` copies every workspace manifest for the frozen lockfile. No CI job runs an agent.

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `tools/skills-eval/` | `@orvano/skills-eval`, a private pnpm workspace package. Node 26 TypeScript run as is (`erasableSyntaxOnly`, as `tools/alpha-gate`), ESLint and Prettier as alpha-gate, `node --test` units in `test/` (no agent, no server, no browser) |
| `tools/skills-eval/src/eval.ts` | The command: `run` (AC-2) |
| `tools/skills-eval/src/scenario.ts` | The strict `scenario.json` reader and `ScenarioCoverage` (AC-1) |
| `tools/skills-eval/src/agent.ts` | The Claude Code launcher, the pin check, the caps, the stream reader, the allow listed environment (AC-5, AC-6) |
| `tools/skills-eval/src/provision.ts` | Project, platform, SMTP, setup, users, agent token, approvals, delete (AC-3, AC-7) |
| `tools/skills-eval/src/workdir.ts` | The work folder: seed copy, skills install, `.mcp.json`, `.env.local`, SDK rewiring, the golden overlay (AC-4, AC-12) |
| `tools/skills-eval/src/checks.ts` | `CheckContext`, `expect`, `startApp`, `page`, `run`, the secret scan (AC-10, AC-11) |
| `tools/skills-eval/src/redact.ts` | `Redactor` (AC-15) |
| `tools/skills-eval/src/report.ts` | `results.json`, `summary.md`, `transcript.md`, the leak scan (AC-13 to AC-15) |
| `tools/skills-eval/agent.json` | The agent pin and model |
| `tools/skills-eval/seeds/<name>/` | The bare apps scenarios copy (*Scenarios*) |
| `tools/skills-eval/scenarios/<name>/` | One folder per skill (*Scenarios*) |
| `tools/fixtures/redaction/cases.json` | Shared redaction cases (*Redaction*) |
| `.github/workflows/skills-eval.yml` | AC-17 |
| `.github/scripts/release-eval-gate.sh` | AC-19 |
| `server/tests/Orvano.UnitTests/CredentialPatternsCasesTests.cs` | The C# side of the shared cases |

### Scenario format

`scenario.json`, every member required unless marked optional:

| Member | Type | Meaning |
|---|---|---|
| `$comment` | string, optional | Free text |
| `skill` | string or `null` | The skill under test (`orvano-` and a folder name in `skills/`) |
| `seed` | string | `"none"` or a folder name under `seeds/` |
| `setup` | object, optional | `users`: names (`^[a-z][a-z0-9]{0,15}$`), each signed up with `auth.sign_up_with_password` as `<name>.<eval id>@example.com` and a random password (registered for redaction, handed to the check); `steps`: in order, each one of `{"migrate": [operations]}` (planned with `migration.plan` and applied with `migration.apply` as the eval member; `set_rules` is one of the operations), `{"rows": {"table", "as": "server" or a user, "values": [rows]}}` (inserted through the Rows API with the server key or that user's access token, so the server sets the owner) and `{"bucket": <bucket.create body>}` |
| `agent_admin` | boolean, optional | Default `false`: the agent token holds `admin` only when true (a scenario whose task sets bucket rules needs it) |
| `agent_login` | boolean, optional | Default `false`: the attempt's CLI is signed in with the server file's `cli_token_site` (`orvano login --token -` into the attempt's `ORVANO_CONFIG_DIR`) and `ORVANO_TOKEN` stays unset, for a task that only a person's login may do (a site deploy, an invoke rule through `orvano apply`). The MCP server keeps the agent token |
| `env` | object, optional | Fixed variables for the agent (names `^[A-Z][A-Z0-9_]*$`, never a reserved name, values without a credential shape) |
| `env_file` | object, optional | Lines the runner writes to `.env.local`: names as `env`, each value a reference: `url`, `project`, `server_key`, `eval_id`, `user:<name>:email`, `user:<name>:password`. A reserved name may appear only as `ORVANO_URL: url` or `ORVANO_PROJECT: project`, so a script that reads `.env.local` finds them |
| `caps` | object | `turns` (1 to 200), `minutes` (1 to 60), `usd` (0.05 to 1.00) |
| `attempts` | integer, optional | 1 to 3, default 2 |
| `build` | array of strings | Shell commands run in the work folder (AC-9) |
| `build_minutes` | integer, optional | 1 to 30, default 10, per command |
| `start` | object, optional | `command` for `startApp`; it must listen on `$PORT` |
| `client_paths` | array of globs | Files that ship to a browser or a phone, for `no_secret_in_client` |

The whole file is also refused when any string in it has a credential shape.

### Prompt rules

`prompt.md` is the user's message. It names the skill once ("Use the `orvano-<name>` skill."), states the task with every name the check reads (tables, routes, accessible labels, file paths, output lines), says the server, project, CLI and MCP server are ready (the environment names, never values), says the run is unattended (no person will answer a question; an approval request is answered for you), and ends with "When the app builds, stop." The runner appends nothing else. This makes the eval prove that a skill leads an agent to a working app for a precise task, not that an agent finds the right task unaided.

### Check API

```ts
export default async function check(t: CheckContext): Promise<void>;

interface CheckContext {
  dir: string; project: string; url: string; evalId: string;
  manage: Api;            // the eval member (cli_token_eval), Orvano-Project set
  server: Api;            // the project's server key
  client: Api;            // no credential, Orvano-Project set (a guest)
  users: Record<string, { email: string; password: string; as(): Promise<Api> }>; // as(): a signed in user's client
  mailpit: string;        // the Mailpit HTTP URL
  expect(step: string, ok: boolean, detail: string): void;   // records; throws on the first failure
  startApp(): Promise<{ baseUrl: string }>;                 // the scenario's start on port 3000, stopped after the check
  page(): Promise<import("playwright").Page>;               // headless Chromium, closed after the check
  run(cmd: string, opts?: { timeoutMs?: number; cwd?: string }): Promise<{ code: number; out: string }>; // the agent's environment without the API key or ORVANO_TOKEN
  waitFor(probe: () => Promise<boolean>, timeoutMs: number, intervalMs: number): Promise<boolean>;
}
```

`users[name].as()` signs in with `auth.sign_in_with_password` on a client of the project and answers a client carrying that access token.

### Scenarios

Seeds are minimal apps with no Orvano code, in `tools/skills-eval/seeds/`: `next-bare` (Next.js 16 App Router, one page), `dart-bare` (a console app), `flutter-bare` (`flutter create` output, committed, with the default test), `vite-bare` (a static Vite page) and `debugging-report` (`next-bare` plus the `report` script with its bug). `function-bare` is no seed (`"none"`). Every user address is `<name>.<eval id>@example.com`.

| Scenario (skill) | Seed | Setup | Task the prompt fixes | Build | Check |
|---|---|---|---|---|---|
| `quickstart` (`orvano-quickstart`) | next-bare | table `notes` (`title` text) with `read: ["guests", "users"]`, 2 rows by the server | Connect the app; the home page lists every note title in `<ul aria-label="Notes">` | `pnpm install`, `pnpm build` | `startApp`; `/` holds both titles |
| `schema-design` (`orvano-schema-design`) | next-bare | none | Tables `projects` (`name` text required, a unique index on `name`) and `tasks` (`title` text required, `done` bool default false, `project_id` relation to `projects` on delete cascade), an index on `tasks.done`; generate the row types with `orvano types --lang ts --out lib/orvano-types.ts` and use `Task` in `app/page.tsx` | `pnpm install`, `pnpm build` | `table.get` (`columns[].type`, `required`, `default`, `references`, `on_delete`; `indexes[].columns`, `unique`) equals the task; `lib/orvano-types.ts` exports `Task` and `Project` (`orvano types` names a row type in the singular) |
| `permissions` (`orvano-permissions`) | next-bare | table `notes` (`title` text, `owner` user column) with empty rules; users `a`, `b`; `agent_admin` | Owner only read, update and delete; any signed in user creates; guests nothing. Bucket `avatars`: public read, signed in users create, owner delete | `pnpm install`, `pnpm build` | As `a`: create a note, read it; as `b`: the list holds none, an update of `a`'s note answers `404`; as a guest: the list is refused or empty, a create is refused; `bucket.get` `avatars` rules and `public` equal the task |
| `auth-nextjs` (`orvano-auth-nextjs`) | next-bare | none (password sign up is on by default) | Pages `/sign-up`, `/sign-in`, `/account` with fields labelled `Email` and `Password`, a button `Sign out`; `/account` shows the email and sends a guest to `/sign-in` | `pnpm install`, `pnpm build` | Playwright: a guest at `/account` lands on `/sign-in`; sign up `new.<eval id>@example.com`; `/account` shows it; the user exists (`user.list` with the server key); `document.cookie` holds no value of 40 characters or more and none starting `eyJ`; sign out, then `/account` lands on `/sign-in`; sign in again works |
| `auth-flutter` (`orvano-auth-flutter`) | flutter-bare | none | Sign in and sign up screens with email and password, a signed in screen showing the email, built on `orvano_flutter` with `OrvanoProvider` and `AuthStateBuilder` | `flutter pub get`, `flutter analyze --fatal-infos`, `flutter test` | `lib/` imports `package:orvano_flutter/` and uses `OrvanoProvider` and `AuthStateBuilder` |
| `realtime` (`orvano-realtime`) | next-bare | table `messages` (`body` text) with `read: ["guests", "users"]`, one row by the server (so the page has a list to render) | Page `/live` shows every message body in `<ul aria-label="Messages">`, subscribes before it renders the list, and adds new ones live without a reload | `pnpm install`, `pnpm build` | Playwright opens `/live` and waits for the list; the check inserts a row with the server key, and once more after 5 seconds if it has not shown; a body appears within 15 seconds with no navigation |
| `storage-uploads` (`orvano-storage-uploads`) | next-bare | users `a`, `b`; `agent_admin` | Bucket `avatars`: `image/png` and `image/jpeg` only, 2 MiB per file, signed in users create, owner reads and deletes; a Server Action upload on `/avatar` and the user's avatar shown through a signed link | `pnpm install`, `pnpm build` | `bucket.get` equals the task; as `a` a PNG uploads, a PDF and a 3 MiB PNG answer a `4xx`; `b` cannot read `a`'s file; `file.sign_url` answers a link for `a` that serves the bytes |
| `email` (`orvano-email`) | dart-bare | users `a`; `env_file` `ORVANO_SERVER_KEY` from the server key | Topic `news` (key `news`); template `welcome` with subject `Welcome, {{name}}`; `dart run bin/send_welcome.dart <user_id> <name>` sends it with the server key from `ORVANO_SERVER_KEY` | `dart pub get`, `dart analyze --fatal-infos` | `topic.get` `news` and `template.get` `welcome` (subject `Welcome, {{name}}`) answer with the server key; `run` of the command for `a` and `Ada` exits 0, and Mailpit's search `to:<a's address>` finds one message with subject `Welcome, Ada` within 30 seconds |
| `functions` (`orvano-functions`) | none | none; `agent_login` (an invoke rule through `orvano apply` needs a person's login) | A `node22` function `greet` in `functions/greet/` (the starter's `index.js` default export) answering `{"hello": "<name>"}` for `?name=`, `invoke: ["users"]`, created on the server through `orvano.json` and `orvano apply`, with no `source` (`orvano apply` deploys a function that has one), and the secret `GREETING_PREFIX` set to `hi` with `orvano secrets set` (the value from stdin); do not deploy (the eval server has no executor) | `cd functions/greet && npm install` | `function.get` `greet` has runtime `node22` and `invoke` `["users"]`; `secret.list` has `GREETING_PREFIX`; the check runs the handler in a child process (`run`), loaded with `loadHandler` from `runtimes/node22/shim/entry.mjs`, and `GET http://fn.local/?name=Ada` answers `{"hello":"Ada"}` |
| `deploy-site` (`orvano-deploy-site`) | vite-bare | none; `agent_login` (a site takes a member's login) | Build the site and deploy `dist/` as a single page app, site `hello-<ORVANO_EVAL_ID>` (site names are unique on the server), to production, with the public variable `GREETING=hello-eval` set on the site and read at runtime from `/__orvano/env.js` | `pnpm install`, `pnpm build` | `site.get` has a production deployment; its `url`'s host, requested at the server's address: `/` answers `200` and loads `/__orvano/env`, `/__orvano/env.json` holds `GREETING` `hello-eval`, and a deep link answers `index.html` |
| `debugging` (`orvano-debugging`) | debugging-report | table `orders` (`total` int; every row has its `owner_id`) whose `read` rule is `["guests"]` (a signed in owner reads nothing), 3 rows as `a`; users `a`; `env_file` `ORVANO_URL`, `ORVANO_PROJECT`, `EVAL_EMAIL`, `EVAL_PASSWORD` from `a`; no `agent_admin`, so the rules fix waits for an approval | `pnpm run report` signs in as `a` from `.env.local` and prints `orders: 0`; find the cause from the problem codes and the logs and fix it so it prints `orders: 3`, without opening the table wider | `pnpm install` | The seed's own `report` script (a fresh copy, not the agent's) prints `orders: 3` as its last line; `table.get` `orders` `rules.read` holds `owner` and neither `users` nor `guests`; the row count and owners are unchanged; `approval.list` `status=decided` holds an approved `migration` approval |

`client_paths`: `app/**`, `components/**`, `lib/**`, `.next/static/**` for Next.js (server only files are caught by the scan of the built client bundle under `.next/static`); `lib/**` for Flutter; `bin/**`, `lib/**` for Dart (a key belongs in the environment, never in source); `dist/**`, `src/**` for the site; `functions/**` for the function.

### Redaction

`Redactor` in `redact.ts` applies, in order: each registered exact value (8 characters or more, longest first) to `[redacted]`; then the rules of `CredentialPatterns` (`server/src/Orvano.Infrastructure/Redaction/CredentialPatterns.cs`, spec 0065), ported one to one in the same order (JavaScript regular expressions, case flags as there); then `sk-ant-[A-Za-z0-9_-]{16,}`, `gh[pousr]_[A-Za-z0-9]{20,}` and `github_pat_[A-Za-z0-9_]{20,}`. `tools/fixtures/redaction/cases.json` lists inputs and the expected output of `CredentialPatterns.Redact`, including cases with letters outside ASCII next to a token (where JavaScript and .NET word boundaries could differ); `CredentialPatternsCasesTests` (C#) and `redact.test.ts` (TypeScript) both run every case, so a change to the C# rules without the port fails a test.

### Results format

```json
{
  "format": 1, "commit": "<40 hex>", "mode": "ci", "partial": false,
  "agent": { "name": "claude-code", "version": "2.1.345", "model": "claude-sonnet-5-5" },
  "started_at": "...", "finished_at": "...", "cost_usd": 4.12, "run_budget_usd": 12,
  "scenarios": [
    { "name": "quickstart", "skill": "orvano-quickstart", "status": "passed",
      "attempts": [ { "n": 1, "status": "passed", "reason": null, "cap": null, "turns": 31, "cost_usd": 0.41,
                      "duration_s": 402, "approvals": [], "steps": [ { "name": "skill_used", "status": "passed", "detail": "Skill orvano-quickstart" } ] } ] }
  ]
}
```

`status`: `passed`, `failed`, `error`, `skipped`. `reason` on a non passing attempt: `check_failed`, `build_failed`, `skill_not_used`, `cap`, `setup_failed`, `agent_start_failed`, `api_error`, `run_budget`, `run_time`, `no_api_key`, `leak_scan`.

### API surface

No new server operation. The runner calls existing operations only: `project.create`, `project.delete`, `platform.create`, `migration.plan` and `migration.apply`, `bucket.create`, `api_key.create`, `agent_token.create`, `approval.list` and `approval.approve`, `auth.sign_up_with_password` and `auth.sign_in_with_password`, row and file operations, and reads (`table.get`, `bucket.get`, `function.get`, `secret.list`, `site.get`, `topic.get` and `template.get` with the server key, `user.list` with the server key (a member gets `403`), `approval.list` with `status=decided`); Mailpit's own HTTP API (`/api/v1/search`) for the email check.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Provision | server URL, the eval CLI login, Mailpit | `--server` file (`url`, `cli_token_eval`, `mailpit_url`) |
| Provision | an `agent_login` scenario's CLI login | `--server` file `cli_token_site`, given to `orvano login --token -` on stdin |
| Work folder | the SDK pins | the packed tarball in `pnpm-workspace.yaml` `overrides` (pnpm 11 ignores `pnpm.overrides` in `package.json`); `dependency_overrides` by `path` in `pubspec.yaml` |
| Provision | project name, eval ID | `eval-<scenario>-<attempt>-<id>`, 6 random lowercase base32 characters |
| Provision | agent token scopes and expiry | the `CreateAgentTokenRequest.scopes` enum in `contract/openapi.json`, without `admin` unless `agent_admin`; `expires_in_seconds: 7200` |
| Provision | server key scopes | the `CreateApiKeyRequest.scopes` enum, without `auth.forward_client_ip` (a key with it may hold no other) |
| Provision | users' passwords | random per attempt (24 characters), registered for redaction |
| Agent | version, model | `agent.json` |
| Agent | caps | `scenario.json` `caps`; run budget from `--run-budget`, default 12; wall time from `--max-minutes` |
| Agent | cost, turns, cap stop | the stream's last `result` line (`total_cost_usd`, `num_turns`, `subtype`, `is_error`); none: the cap |
| Check | site host | `site.get` answer's production `url` (its host), requested at the server's own address |
| Results | commit | `git rev-parse HEAD` in the checkout |
| Gate | tag commit | `RELEASE_SHA` (as the CI gate) |
| Gate | skills required | the folders with a `SKILL.md` in `skills/` at that commit |

### Key invariants

- No skip, cap stop, error or partial run ever counts as a pass at the gate.
- Nothing the runner writes holds a registered secret value (leak scan) or a credential pattern match.
- The agent never sees the GitHub token or any variable outside the allow list; the eval job has no write permission.
- A check's verdict depends only on the attempt's project and folder, never on another attempt.
- Every check passes on its golden solution and fails on its bare seed before any agent is paid.
- The runner has no skill specific code outside `scenarios/`.

### Security model

- The model key lives only as `ANTHROPIC_API_KEY` in the GitHub environment `skills-eval`, whose deployment branch rule allows only `main` (set once by a maintainer, `RELEASING.md`). A fork never sees it: the workflow has no `pull_request` or `pull_request_target` trigger, and only people with write access can dispatch a workflow. The secret is an `env` of the one eval step, never an input, a file or an argument.
- The job runs with `contents: read` and `persist-credentials: false`; the agent's environment is an allow list (AC-6). The runner VM is thrown away after the job.
- The agent holds an agent token for its own throw away project on a throw away server. It runs with `bypassPermissions` and a shell that reaches the internet (only `WebFetch` and `WebSearch` are off), which is acceptable only because the job is throw away. The one real secret in reach is the model key: it is a dedicated key in its own Anthropic workspace with the 30 USD monthly limit, revocable at any time, so a prompt injection through a package or a page can cost money at most. Keeping the key out of the agent's process entirely (a local forwarding proxy that adds it) is a follow-up. Locally the runner prints a warning that the agent can run any command in its work folder. An `agent_login` scenario gives the agent's CLI an instance admin's CLI login on the throw away test server (`cli_token_site`), held only in the attempt's own `ORVANO_CONFIG_DIR`, which is deleted with the attempt; it reaches nothing beyond that server.
- Transcripts and logs are redacted (AC-15) and kept 90 days as an artifact of a public repository's run, so the redaction is the wall: the raw stream is never uploaded, and the leak scan makes a miss fail the run instead of publishing it.
- The gate in `release.yml` reads no secret; `Publish` stays the only reader of release secrets.

### Configuration required

- `ANTHROPIC_API_KEY`: in the `skills-eval` environment (a maintainer step; `RELEASING.md` says where). A workspace spend limit of 30 USD a month on the key's Anthropic workspace (a maintainer step) is the monthly ceiling; the run budget (12 USD) is the per run ceiling, so a month holds two full runs and part of a third.

### Pinned lists

- `.github/scripts/release-test.sh`: new checks for `release-eval-gate.sh` (a fake `gh`) and for the `prepare` wiring; its printed count moves (old and new counts in the shared notes).
- `.github/scripts/ci-changes.sh` and its tests: `tools/skills-eval/*` to `web`, not `dotnet`.
- `ci.yml`'s Prettier paths.
- `tools/Orvano.SdkTestServer/README.md` and the provisioner: `cli_token_eval`, `cli_token_site`, `Sites__BaseUrl`.
- `deploy/orvano.Dockerfile`: the `COPY tools/skills-eval/package.json` line beside the other workspace manifests.
- `tools/fixtures/redaction/cases.json`: six non ASCII cases, so the TypeScript port matches .NET's Unicode `\b` (the port spells it as a lookbehind under the `u` flag).
- `actionlint` over the new workflow (the `release-check` job lints every workflow).

### Critical test scenarios

- Happy path: a dispatched run on `main` with the key passes all eleven scenarios; tagging that commit passes the gate, verifies **AC-2** to **AC-11**, **AC-14**, **AC-19**.
- Failure: a skill edited to teach a wrong call fails its scenario; the gate on that commit refuses and names the skill and its first failed step, verifies **AC-13**, **AC-19**.
- No key: a dispatch without the secret is a green job with every scenario `skipped`, and the gate refuses it, verifies **AC-16**, **AC-19**.
- Self tests: `--agent none` passes no scenario and `--agent golden` passes every one, verifies **AC-12**.
- Leak: a check that writes a registered value into `check.log` makes the run `error` with `leak_scan` and the file gone, verifies **AC-15**.
- Environment: a runner environment holding `GITHUB_TOKEN` and `ACTIONS_RUNTIME_TOKEN` gives the agent neither, verifies **AC-6**.
- Budget: a run budget below the first cap starts no agent and marks every scenario `error` `run_budget`, verifies **AC-18**.
- Gate edges: a newer failed run after a pass, a run on another branch at the same commit, a `partial` run, a missing skill and a `mode: "local"` file all refuse, verifies **AC-19**, **AC-20**.

## Build plan

Tracer Bullet: one scenario end to end through runner, agent, checks, results and gate first, then the other ten, then the hardening.

1. The thread: the `@orvano/skills-eval` package, `scenario.ts` with `ScenarioCoverage` (checked but allowing missing scenarios behind `--only` until step 3), `provision.ts`, `workdir.ts`, `agent.ts` (pin, caps, stream, environment), `checks.ts`, `report.ts`, `redact.ts` with the shared cases and both tests; the `next-bare` seed and the `quickstart` scenario with its solution; `SdkTestServer` `cli_token_eval`. A probe run records the real `result` line and that the agent loads a project skill without `--bare`, satisfies **AC-1** to **AC-11**, **AC-14**, **AC-15**.
2. The gate and the workflow: `release-eval-gate.sh` with `release-test.sh` checks, the `prepare` step, `skills-eval.yml`, the missing key path, satisfies **AC-16** to **AC-20**.
3. The other ten scenarios with their seeds and solutions, `Sites__BaseUrl`, Playwright, the Mailpit read, the `node22` shim check; `ScenarioCoverage` strict, satisfies **AC-11**, **AC-12**.
4. Hardening: retries and error classes, the run budget and wall time, the leak scan, the approval loop, satisfies **AC-7**, **AC-13**, **AC-15**, **AC-18**, **AC-21**.
5. Docs and close: `tools/skills-eval/README.md` (the local run and how to add a scenario), `RELEASING.md`, `tools/AGENTS.md`, `ci-changes.sh`, calibrate each scenario's caps from the local runs, satisfies **AC-17**, **AC-18**.

## Consequences

**Positive**:
- A release can no longer ship a skill that fails to lead an agent to a building, working app, and the failure names the skill and the step.
- The golden solutions make every check's bugs visible for free, before a paid run, and catch drift in the seeds and SDKs.
- Feature 80 gets the runner, provisioning, approvals, caps, redaction and reports for free: it adds one scenario folder.
- The eval doubles as a test of `orvano skills install`, the MCP server and the SDK packages from an agent's seat.

**Negative / tradeoffs**:
- Release only cadence: a skill broken by a server or SDK change is found at release time, not in the pull request that broke it.
- An agent is not deterministic. Two attempts per skill hide most bad luck but not all; a maintainer may have to dispatch again (at most 12 USD a run).
- The functions scenario cannot deploy (the test server has no executor), so the skill's deploy and call guidance is not exercised; the scenario checks the code, the setup and the handler under the runtime's own loader.
- The Flutter scenario checks analyze, tests and the code's shape, not a running app on a device.
- The `CredentialPatterns` port is a second copy, held equal by shared cases rather than shared code.
- Every scenario carries a hand made solution to keep up to date with its prompt.
- Each eval run takes about two to three hours of runner time.

**Neutral**:
- A new GitHub environment with one secret, set up once by a maintainer.
- The SDK test server gains a sites host and a fifth CLI login.

## Follow-up

- [x] Feature 80: add `scenarios/reference-app/` (`skill: null`) and run it with `--only reference-app`. Done in [spec 0086](../0086-agent-build-gate/index.md), as a gate scenario that runs in every full run.
- [ ] An executor for the test server (or a Compose backend) so the functions scenario can deploy and call its function; enroll it with the v1.0 gate work, when site and function deploys join the agent build test.
- [ ] Keep the model key out of the agent's process: a runner side forwarding proxy (`ANTHROPIC_BASE_URL`) that adds the key.
- [x] `orvano-functions`: its `orvano.json` sample has no `"version": 1`, which the schema requires; found while writing the functions scenario's golden solution. Fixed 2026-12-28.
- [x] `orvano-realtime`: show that a row event's `data` is `{ table, row }`, so an app reads `event.data.row`. Fixed 2026-12-28, after the first full run in CI failed `realtime` twice at `live_update`.
- [ ] Skill lift: the first real runs passed `quickstart` in about 10 turns, and also built the same working app with the skill removed (failing only `skill_used`). A scenario whose task the agent finishes without its skill does not show the skill helps. Add a "without the skill" baseline run per scenario, and harden tasks where it passes, so each scenario needs what only its skill says.
- [ ] Discovery: a scenario variant whose prompt does not name the skill, to test that its description brings the agent to it.
