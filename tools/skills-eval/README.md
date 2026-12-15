# Skills eval

The skills eval ([spec 0081](../../docs/specs/0081-skills-eval-harness/index.md)) checks that each skill in `skills/` still leads a coding agent to a working app. For each scenario it makes a fresh project on a real Orvano, a work folder with the installed skills, runs the pinned Claude Code (`agent.json`) with the scenario's prompt, builds what the agent made, and runs the scenario's scripted check. The release workflow refuses a tag unless the newest eval run on that commit passed every skill (`.github/scripts/release-eval-gate.sh`).

It also runs the agent build gate ([spec 0086](../../docs/specs/0086-agent-build-gate/index.md)): `scenarios/reference-app/` asks the agent for a whole board app (sign up and in, posts with images, live updates, author only rules) from a prompt that names no skill, runs it three times and needs two passes. A gate scenario's attempts copy the CLI and the SDK tarball into their own folder, see a `PATH` without the checkout, and fail with `isolation_breach` when the agent reads the checkout, the scenarios or the web. A self test (`--agent none` or `golden`) runs a gate scenario once and reports it as `1 of 1 runs`, never against the commit's rule. Each run records the skills it loaded and the MCP tools it called, and keeps a redacted copy of the app in `source/` with a `MANIFEST.txt` of every file's digest.

In CI it runs only by hand, before a release (`RELEASING.md`, _Cut a release_). This page is for running it on your own machine and for adding a scenario.

## Run it locally

You need Docker, .NET 10, Node 26, pnpm, Dart, Flutter 3.44 or newer, and Claude Code at the version in `agent.json` (the runner refuses another version).

1. Build the CLI and the TypeScript SDK, and start the SDK test server in its own terminal:

   ```bash
   dotnet publish cli/Orvano.Cli -c Release -r osx-arm64 -o /tmp/orvano-cli
   ```

   ```bash
   pnpm --filter orvano build
   ```

   ```bash
   dotnet run --project tools/Orvano.SdkTestServer
   ```

   The server writes `.sdk-test-server.json` at the repository root once it is ready.

2. Check the checks first, for free. With no agent every scenario must fail, and with the golden solution every scenario must pass:

   ```bash
   node tools/skills-eval/src/eval.ts run --cli /tmp/orvano-cli/orvano --agent none
   ```

   ```bash
   node tools/skills-eval/src/eval.ts run --cli /tmp/orvano-cli/orvano --agent golden
   ```

3. Run the agent on one or two scenarios:

   ```bash
   node tools/skills-eval/src/eval.ts run --cli /tmp/orvano-cli/orvano --only quickstart,email
   ```

   With `ANTHROPIC_API_KEY` set, the agent uses that key and an isolated `HOME`. Without it, Claude Code uses your own sign in and your real `HOME`, so your user settings and skills may reach the agent; the runner warns you. Either way the agent runs with `bypassPermissions` and may run any command in its work folder.

The results land in `skills-eval-<time>/` at the repository root (git ignored): `results.json`, `summary.md`, and per attempt a redacted `transcript.md`, `build.log`, `check.log` and `setup.log`. Locally the work folders stay in your temp folder (`skills-eval-work-<number>/`, one per attempt) so you can open what the agent made; delete them when you are done. In CI they are deleted and never uploaded. A local run is always `partial` or `local`, so it never satisfies the release gate.

Flags: `--only a,b` runs just those scenarios; `--agent claude|none|golden`; `--run-budget <usd>` (default 20) and `--max-minutes <n>` stop starting attempts past that spend or wall time, holding room for the gate's runs not yet started; `--no-skills` installs no skills, to measure what they add (a baseline, never counted for a release); `--ts-sdk <tarball>` reuses a packed SDK; `--server <file>` names another server file; `--claude <path>` another Claude Code binary; `--keep-work` keeps the work folders in CI too. Exit codes: 0 every scenario passed, 1 one failed or errored, 2 a usage or scenario error, 3 no key in CI.

## Add a scenario

A scenario is a folder in `scenarios/` named after its skill without the `orvano-` prefix. Every skill in `skills/` needs exactly one, or the runner refuses a full run.

- `scenario.json`: the skill, the seed (`none` or a folder in `seeds/`), the setup (users, migrations, rows, buckets), `env_file`, the caps, the build commands and `client_paths`. The reader in `src/scenario.ts` is strict and names every problem with its JSON path; the spec's _Scenario format_ lists each member.
- `prompt.md`: the task, written as a user would ask it, naming the skill once (a gate scenario, with `skill: null` and `gate: {runs, passes}`, must name no skill at all). Say what is ready (the token, the CLI, the MCP server), that nobody will answer questions, and when to stop. Never put a credential in it.
- `check.ts`: a default export `check(t)` that records each step with `t.expect(name, ok, detail)`. It reads the server with `t.manage` (the eval member), `t.server` (the project's server key), `t.client` (a guest) or `t.users.<name>.as()`, and runs commands in the work folder with `t.run`, without the agent's credentials. `t.secret(value)` registers a value the check made (a password) so nothing written holds it. Check the outcome the task asked for, not how the agent got there.
- `solution/`: the golden solution, copied over the seed, with an optional `apply.sh` for the server side (run with the agent's environment). The approval loop already runs while it does.

Then run the scenario with `--agent none` (it must fail) and `--agent golden` (it must pass) before you spend anything on the agent, and keep `pnpm --filter @orvano/skills-eval lint`, `typecheck` and `test` clean.

A seed is a small committed app with no backend yet (`seeds/next-bare`, `vite-bare`, `dart-bare`, `flutter-bare`, `debugging-report`). An `orvano` dependency in a seed or a solution is pinned to this checkout's SDKs when the work folder is made.
