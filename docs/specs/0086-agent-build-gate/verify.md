# Verify: agent build gate · spec 0086

Run against the SDK test server from this checkout (`dotnet run --project tools/Orvano.SdkTestServer`), the CLI published from this checkout (`dotnet publish cli/Orvano.Cli -c Release -r osx-arm64 -o <dir>`), and Claude Code at the pin in `tools/skills-eval/agent.json`. Until the `skills-eval` environment has its key, the real runs use a maintainer's own sign in (local mode). Each step names the criteria it proves.

## Free self tests

- [x] `node tools/skills-eval/src/eval.ts run --cli <orvano> --agent golden --only reference-app` → every step from `isolation` to `no_secret_in_client` passes, and the row reads `passed: 1 of 1 runs passed (1 needed)` → AC-1, AC-3, AC-4, AC-5
- [x] The same with `--agent none` → fails at `guest_redirected` (the seed's `/` answers a guest), and the run prints that every scenario failed its own check or build → AC-5
- [x] A full `--agent golden` and `--agent none` with no `--only` → the reader takes every scenario, `reference-app` runs beside the eleven skill scenarios, and every row behaves as above → AC-1, AC-6
- [x] `pnpm --filter @orvano/skills-eval lint`, `typecheck` and `test` are clean → AC-1, AC-2, AC-7, AC-7a, AC-8, AC-9, AC-10, AC-12

## Real agent runs (local sign in)

- [x] One calibration run (`--only reference-app --max-minutes 50 --run-budget 3`) → run 1 passes every step, and runs 2 and 3 are held with `run_budget` → AC-7, AC-14
- [x] The gate on the code commit (`--only reference-app --run-budget 5`) → at least 2 of 3 runs pass, each run's section lists the skills it loaded, its MCP tool count and its app digest, and `isolation` and `inputs_used` pass → AC-7, AC-8, AC-9, AC-12, AC-15
- [x] Each run's `setup.log` has the line `after the agent: N leftover processes killed; port 3000 free` → AC-7b
- [x] Each run's `source/MANIFEST.txt` lists the app with no `.env*`, `.mcp.json` or `node_modules` entry, and no file in the output folder matches a credential pattern → AC-10
- [x] A `--no-skills` run → `orvano skills install: skipped`, `inputs_used` is `skipped` with the MCP count in its detail, `results.json` has `baseline: true` and `partial: true`, and the summary opens with the baseline line → AC-11

## Release gate

- [x] Feed the gate run's real `results.json` to `release-eval-gate.sh check` through a stand in `gh` → unchanged, it is refused as a local run. Relabeled as a full CI run of its commit, it is refused only for the skills it did not run, never for `reference-app`. With runs 2 and 3 marked failed, it is refused naming `reference-app: passed, 1 of 3 runs passed (2 needed), run 3 isolation_breach` → AC-13
- [x] `bash .github/scripts/release-test.sh` → 408 passed, covering a missing gate scenario, a lying `gate.passed`, a retried run counted twice, another rule, an unreadable `scenario.json`, and the workflow's `--run-budget 20 --max-minutes 270` and 345 minute limit → AC-13, AC-14

## Acceptance criteria coverage

- AC-1 reader and full runs · AC-2 the prompt names no skill (reader rule, unit tested) · AC-3 the app · AC-4 the check · AC-5 self tests · AC-6 full runs include the gate · AC-7 runs and verdict · AC-7a budget reserve (`holdReason`, unit tested) · AC-7b leftover sweep · AC-8 isolation · AC-9 inputs used · AC-10 evidence · AC-11 baseline · AC-12 results · AC-13 release gate · AC-14 workflow and budget · AC-15 Phase 2 closes on a local 2 of 3 run
- Not exercised for real: an actual `isolation_breach` by an agent (no run breached; the tripwire's breach cases are unit tested), and a CI run with an isolated `HOME` (it needs the `skills-eval` key, one time setup step 13 in `RELEASING.md`).
