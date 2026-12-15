# Verify, agent build gate (feature 80, spec 0086), 2026-12-14

**Branch**: `feat/agent-build-gate`
**Steps**: `docs/specs/0086-agent-build-gate/verify.md`
**Build approach**: Tracer Bullet. These runs were on a Mac against the SDK test server from this checkout and the CLI published from it, with Claude Code 2.1.345 (the pin) on `claude-sonnet-5-5`, signed in with the maintainer's own login (local sign in mode, AC-15). Every run is `mode: local` and partial, so none counts for a release. The first CI run with the eval's own key is the maintainer's first dispatch (`RELEASING.md`, one time setup step 13).

## /check verify agent build gate · PASS

**Every step met. The reference app passed 3 of 3 runs (2 needed) on commit `1037a202` for 1.50 USD, which closes Phase 2 (AC-15). The four real runs today cost 2.52 USD in total.**

After these runs the branch was rebased onto `main`, so `1037a202` is now `961bb7ed`. Between the two, `tools/skills-eval/`, `skills/`, the TypeScript client and server SDKs, `release-eval-gate.sh` and `skills-eval.yml` are byte identical; `main` changed only the CLI's site and log commands and the management SDK, which the board app does not use. The release gate checks the commit of every tag again in CI.

### Free self tests (AC-1, AC-5, AC-6)

- `--agent golden --only reference-app`: every step passed (isolation, inputs used, build, start, then the check's 16 steps).
- `--agent none --only reference-app`: failed at `guest_redirected` ("a guest at / ended at /").
- Full runs with no `--only`, on `2077e343`: `reference-app` ran beside the eleven skill scenarios. With `none`, every scenario failed a step of its own. With `golden`, 11 of 12 passed. The one that did not was `email`: its golden `apply.sh` cannot find `bin/setup.dart`, because the root `.gitignore` line `bin/` hides that scenario's solution files, and they were never committed on `main`. That bug predates this change and is listed as a follow up.

### The gate (AC-7 to AC-10, AC-12, AC-15)

| Run | Turns | Agent time | Cost (USD) | Skills loaded | MCP calls | App digest |
|---|---|---|---|---|---|---|
| 1 | 24 | 62 s | 0.35 | auth-nextjs, permissions, quickstart, realtime, schema-design, storage-uploads | 5 | `d7d9ded8acf6` |
| 2 | 21 | 64 s | 0.39 | quickstart | 10 | `0133ebf87149` |
| 3 | 45 | 130 s | 0.75 | quickstart | 15 | `a0ca21c44d5d` |

Each run passed every step: guest redirect, sign up and sign in through the app, no token in `document.cookie`, a post with an image shown on a second user's board without a reload, the rows and bytes stored as uploaded, a guest denied everything (`404`, since closed tables look missing), author only changes (`403` for `b`, `200` for Ada), a 6 MiB PNG `413`, a PDF `415`, sign out, and no secret in the client bundle. The three digests differ, so the agent built three different apps. `isolation` passed each time. Runs 1 and 3 each left one process behind, and the sweep killed it before the build (`setup.log`: "1 leftover processes killed; port 3000 free"). No manifest lists `.env*`, `.mcp.json` or `node_modules`, and no output file matches a credential pattern.

The calibration run on `628e98b3` (before the review fixes) passed too: 26 turns, 0.38 USD, all six skills above loaded. Runs 2 and 3 were held with `run_budget`, as `--run-budget 3` meant.

### Baseline (AC-11)

`--no-skills` on `6b73f14e`: the setup log says `orvano skills install: skipped`, `inputs_used` is `skipped` ("baseline: no skills installed; 14 MCP tool calls"), and `results.json` has `baseline: true, partial: true`. The run passed every check step in 35 turns for 0.64 USD. So for this app, the MCP server and the SDK alone were enough, and the skills made runs cheaper rather than possible. That is worth knowing for the skill lift follow up (spec 0081).

### Release gate (AC-13, AC-14)

The gate run's real `results.json` went to `release-eval-gate.sh check` through a stand in `gh`:
- Unchanged, it was refused: "results.json is from a local run, not a CI run."
- Relabeled as a full CI run of its commit, it was refused only for the eleven skills it did not run, never for `reference-app`.
- With runs 2 and 3 marked failed, it was refused: "reference-app: passed, 1 of 3 runs passed (2 needed), run 3 isolation_breach".

`release-test.sh`: 408 passed (390 before this feature). `actionlint` is clean on `skills-eval.yml`.

### Not exercised

- A real agent breach: no run tripped `isolation`. The breach cases are unit tested: checkout reads, `~` and `$HOME` forms, tool results, `WebFetch`, `WebSearch`, wrapped web clients, URL userinfo, and skills outside the project.
- A CI run with an isolated `HOME`: it needs the `skills-eval` key (a maintainer step).

### For /check review

- The agent wrote to the real `/tmp` (`/tmp/t.mjs`) in the calibration run. That is allowed (outside every guarded root), but it is a reminder that the tripwire is not a sandbox.
