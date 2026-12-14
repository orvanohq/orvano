# Verify, skills eval harness (spec 0081)

Run against the SDK test server from this checkout (`dotnet run --project tools/Orvano.SdkTestServer`), the CLI published from this checkout, and Claude Code at the pin in `tools/skills-eval/agent.json`, signed in with a maintainer's own login (local sign in mode, AC-16). Each step names the criteria it proves.

## Free self tests (AC-1, AC-12)

- [ ] `node tools/skills-eval/src/eval.ts run --cli <orvano> --agent golden` with no `--only`: the coverage check passes (one scenario per skill), and all eleven scenarios pass.
- [ ] The same with `--agent none`: every scenario fails a build or check step of its own (not only `skill_used`), and the run prints "Self test (no agent): every scenario failed its own check or build, as it must."

## Real agent (AC-2 to AC-11, AC-13 to AC-16)

- [ ] Run the agent on at least two scenarios (`--only quickstart,email`): each passes, `skill_used` names the scenario's skill, and `summary.md` has one row per scenario with its cost.
- [ ] Run the paths that differ: `debugging` (no `admin`: the rules fix waits for an approval, which the runner approves and records, AC-7), and `deploy-site` and `functions` (`agent_login`: the CLI is signed in as a member, `ORVANO_TOKEN` unset).
- [ ] No file in the output folder holds a credential pattern match (`ork_`, `ora_`, `orl_`, `ors_`, `orf_`, `eyJ…`), and every line of a local `transcript.jsonl` is valid JSON (AC-15).
- [ ] With Claude Code not signed in for the agent, the runner stops before making any project and says so (AC-16).

## A failing skill blocks the release (AC-8, AC-19)

- [ ] Break one skill on purpose (a CLI wrapper that removes `orvano-quickstart` after `orvano skills install`) and run its scenario: both attempts fail `skill_used`, the run exits `1`.
- [ ] Feed that `results.json` to `release-eval-gate.sh check` through a stand in `gh`: unchanged it is refused as a local run; with only `mode` and `partial` relabeled it is refused naming `orvano-quickstart: failed, first failed step skill_used`.
- [ ] `bash .github/scripts/release-test.sh` passes, covering the gate's other refusals (no run, a newer failed run, partial, expired artifact, another commit, a missing skill).
