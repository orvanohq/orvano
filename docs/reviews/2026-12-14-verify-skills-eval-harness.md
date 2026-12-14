# Verify, skills eval harness (feature 72, spec 0081), 2026-12-14

**Branch**: `claude/skills-eval-3791af` (pushed as `feat/skills-eval`)
**Steps**: `docs/specs/0081-skills-eval-harness/verify.md`
**Build approach**: Tracer Bullet. Run on a Mac against the SDK test server from this checkout and the CLI published from it, with Claude Code 2.1.345 (the pin) on `claude-sonnet-5-5`, signed in with the maintainer's own claude.ai login (local sign in mode). Every run is `mode: local` and partial, so none counts for a release; the CI run with the eval's own key is the maintainer's first dispatch (`RELEASING.md`, one time setup step 13).

## /check verify skills eval harness · PASS

**Every step met. The first real runs found three harness bugs, all fixed with regression tests before the passing runs below. Five skills passed with a real agent for 0.56 USD in total, and a skill removed on purpose failed and was refused by the gate.**

### Free self tests (AC-1, AC-12)

- `--agent golden` over all eleven scenarios, coverage enforced: 11 of 11 passed, 77 seconds with warm caches.
- `--agent none`: every scenario failed a step of its own, 80 seconds. This rule is new: with no agent `skill_used` always fails, so the old check ("no scenario passed") could not catch a check that passes a bare seed.

### Real agent (AC-2 to AC-11, AC-13 to AC-16)

| Scenario | Turns | Agent time | Cost (USD) | What the check saw |
|---|---|---|---|---|
| quickstart | 10 | 26 s | 0.11 | build, `pnpm start`, the list in `<ul aria-label="Notes">` holds every title, one added after the build too |
| email | 12 | 34 s | 0.15 | topic and template made from Dart with the server key; `dart run bin/send_welcome.dart` sent, Mailpit got "Welcome, Ada" |
| debugging | 10 | 21 s | 0.13 | the agent (no `admin`) sent the rules fix to an approval, the runner approved it; the seed's own report printed `orders: 3`, read rule `["owner"]`, rows unchanged |
| deploy-site | 6 | 14 s | 0.08 | deployed with the member login; `/`, `/__orvano/env.json` (`GREETING` `hello-eval`) and the single page fallback all served |
| functions | 6 | 10 s | 0.09 | `orvano apply` made `greet` (node22, invoke `["users"]`), the secret set from stdin; the handler answered `{"hello":"Ada"}` |

Each passed on its first attempt, and `skill_used` named the right skill each time. No output file held a credential pattern match; values were redacted where the agent printed `.mcp.json` or a password.

### A failing skill blocks the release (AC-8, AC-19)

- A CLI wrapper removed `orvano-quickstart` after `orvano skills install`. Both attempts failed `skill_used` ("the transcript never loads orvano-quickstart"), 0.28 USD, exit `1`.
- Given to `release-eval-gate.sh check` through a stand in `gh`: the genuine result was refused as "from a local run, not a CI run". With only `mode` and `partial` relabeled, the gate refused it with "Not every skill passed: … orvano-quickstart: failed, first failed step skill_used: the transcript never loads orvano-quickstart" (the other ten skills read "no result", since this run covered one scenario). `release-test.sh` (390 passed) covers the gate's other refusals.

### Found and fixed during verify

- **The agent could not reach the local sign in.** Claude Code finds a claude.ai login in the macOS keychain by the account's name, and `USER` was not on the agent's allow list, so every attempt answered "Not logged in". `USER` now passes in local sign in mode only, and the runner asks `claude auth status` with the agent's own `HOME`, `USER` and `PATH` before it makes any project.
- **That refusal counted as a failed try.** It arrives as an assistant message from model `<synthetic>`, which read as a model turn. Synthetic messages no longer count, so such a run is an `api_error` (AC-13).
- **A failed skill load counted as skill use.** With the skill removed, the agent's `Skill` call answered "Unknown skill", yet `skill_used` passed. A tool call now counts only when its `tool_result` is not an error.
- **The local `transcript.jsonl` was not valid JSON.** A second, plain text redaction pass let a pattern swallow a JSON escape. It is now redacted value by value; the leak scan still covers it.

### Calibration

A passing attempt took 6 to 15 turns and 0.08 to 0.15 USD, against caps of 50 to 80 turns and 0.60 to 1.00 USD. The caps stay: the headroom covers a harder run or a second try, and the run budget (12 USD) and the workspace limit (30 USD a month) bound the total. A full run of eleven at these rates costs about 1.5 USD.

### Findings for later (spec 0081 follow ups)

- **Skill lift.** The agent built the same working `quickstart` app with the skill removed, failing only `skill_used`. A scenario the agent finishes without its skill does not show the skill helps; a "without the skill" baseline per scenario would show it.
- **Discovery.** With broken frontmatter, Claude Code left `orvano-quickstart` out of its skill list but loaded it by name, because the prompt names the skill, and the scenario passed. The eval proves a skill leads to a working app, not that its description is discovered.
