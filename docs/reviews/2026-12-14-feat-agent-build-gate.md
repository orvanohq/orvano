# Review, feat/agent-build-gate, 2026-12-14

**Reviewed by**: Sonnet 5.5 (author on another model)
**Scope**: 39 files, branch vs main
**Verdict**: Changes requested

## Summary
Adds the reference board app as a gate scenario of the skills eval: three runs with a two pass rule, an isolation tripwire over the agent stream, a record of skills and MCP tools used, a redacted source copy, a leftover process sweep, and a release gate recount. The pure logic (gate.ts, evidence.ts) is clean and well unit tested, the check proves its steps through names the prompt fixes, and the release script recounts from attempts as specified. One likely false failure of the isolation step in the local Phase 2 run is the headline issue; the rest are edge cases and tripwire gaps.

## Major
### 🟠 Local mode SKILL.md rule compares against an unresolved work path, `tools/skills-eval/src/gate.ts:150,191`
**Problem**: `skillsDir` is built from `dirs.work`, which comes from `tmpdir()` (`workBase` in eval.ts) and is not passed through `realpathSync`. On macOS `tmpdir()` is `/var/folders/...`, a symlink to `/private/var/...`. Claude Code reports the real cwd to the model, so a `Read` of `<work>/.claude/skills/<x>/SKILL.md` will usually carry the `/private/var/...` form and fail the `startsWith(skillsDir)` test. The guarded roots do get both forms (`guardRoots`), this rule does not. I did not run it against a real agent, so this is inferred from the code.
**Why it matters**: AC-15 closes Phase 2 on a local run on the maintainer's Mac (`localSignIn` true). Any run where the agent reads an installed skill file by absolute path gets `isolation_breach`, a false failure on exactly the run that must pass. It would be silent in the self tests, which use `--agent none` or `golden`.
**Suggested fix**: Compare against both `work` and `realpathSync(work)` (and normalize the `file_path` the same way). Add a unit test with a `/private` style path.

## Minor
### 🟡 Fixed 3 s sleep after sign out makes `signed_out` flaky, `tools/skills-eval/scenarios/reference-app/check.ts:324-327`
**Problem**: The step clicks `Sign out`, sleeps 3 s, then opens `/`. A server action sign out on a cold Next server can take longer, in which case the `goto` races the cookie clearing and the step fails for a correct app. **Why it matters**: A flaky step lowers the pass rate the release gate depends on. **Suggested fix**: Wait for the sign out to settle (navigation or the cookie gone, with a timeout) instead of a fixed sleep.

### 🟡 Role name matching is substring based, `check.ts:87,121,143,324`
**Problem**: `getByRole("button", { name: "Sign up" | "Sign in" | "Post" | "Sign out" })` without `exact: true` matches by substring. A correct app with a second button such as "Post as guest" or per post "Delete post" (visible at step 14 on other pages) throws a strict mode violation. **Why it matters**: The check should not depend on how the agent labels extra controls. **Suggested fix**: Use `exact: true`.

### 🟡 api_error retry skips the budget and wall time guard, `tools/skills-eval/src/eval.ts` (loop around the retry)
**Problem**: The retry of an `api_error` attempt runs without rechecking `runBudget` or the deadline. With 45 minute runs plus build and check, a first attempt started at the 225 minute guard plus a retry can end past the 345 minute job limit, and the retry can pass the 20 USD budget. **Why it matters**: The spec states the 270 minute start guard bounds the job; the retry breaks that bound (rare, since `api_error` is usually fast). **Suggested fix**: Run the same hold check before the retry, or document the margin.

### 🟡 Sweep and port wait result is only logged, `eval.ts:463-467`
**Problem**: If port 3000 is still busy after 10 s (a process whose cwd is outside the attempt folder, a daemon that did `chdir("/")`), the run goes on and the check's `startApp` fails with an unrelated error that is charged to the agent. The sweep also runs only when `outcome !== null`, so an `agent_start_failed` path skips it. **Suggested fix**: Fail the attempt with a clear infrastructure reason or at least put the busy port in the failed step detail; sweep in the failure path too.

### 🟡 `killTree` now signals a group after its leader exited, `tools/skills-eval/src/exec.ts:32-47`
**Problem**: `process.kill(-pid)` after `close` relies on the PID not being reused. The window is tiny, but a recycled PID that leads its own group would receive SIGKILL. **Suggested fix**: Acceptable as is for a CI runner; if kept, note the assumption, or scope the kill to the sweep by cwd only.

### 🟡 Isolation tripwire gaps (documented as a tripwire, listing the cheap ones), `gate.ts:78-80,150,191`
**Problem**: (a) `webClient` needs the client in command position, so `bash -c "curl https://x"`, `env X=1 curl ...`, `timeout 5 curl ...`, `then curl`, backtick substitution, and a `;` or `&` inside a quoted argument before the URL are not caught. (b) `https://localhost@evil.com` captures `localhost` and passes. (c) `~/Desktop/...` or `$HOME/...` forms of the checkout, and `../` traversal after `skillsDir`, never match a guarded root or the `startsWith` test (matters in local mode, where HOME is real). (d) `Write` content and scripts the agent writes then runs are not inspected (the spec accepts this). **Why it matters**: The gate is a published claim ("never read our solution"); the common evasions are cheap to close. **Suggested fix**: Add the common prefixes (`env`, `timeout`, `time`, `nohup`, `then`, `do`, `exec`, `bash -c`) and take the host after userinfo; resolve `~` and `$HOME` before matching; test each.

### 🟡 `evidence.ts` reads a file fully before the size check, `tools/skills-eval/src/evidence.ts:119-124`
**Problem**: `readFileSync` loads each file before comparing to the 256 KiB limit, and the walk is unbounded outside `node_modules`, `.next`, `.git`, `.claude`. An agent that leaves a multi GB artifact (a log, a database dump) can exhaust the runner's memory before the manifest is written. **Suggested fix**: Use `stat.size` to classify `large` first and hash large files by streaming.

### 🟡 `gates_at` can silently drop a gate scenario, `.github/scripts/release-eval-gate.sh:107-115`
**Problem**: Inside `$(...)` bash clears `errexit`, so a `jq` failure on a middle scenario's `scenario.json` only loses that line; only a failure on the last one reaches `|| { ... }`. A gate scenario with unreadable JSON is then not required at the gate (fail open). The eval itself would refuse that scenario, so this is defence in depth. **Suggested fix**: Test each `jq` status inside the loop and `return 1`, or read all with one `jq -s`.

### 🟡 Refusal names a retried run that passed, `release-eval-gate.sh` (the `$miss` selection)
**Problem**: The "last attempt that did not pass" can be the first, `api_error` attempt of a run whose retry passed, so the message can say `run 2 api_error` for a run that counted as passed. **Suggested fix**: Pick the last non passed attempt among runs with no passing attempt.

### 🟡 No test for the loop wiring, `tools/skills-eval/test/`
**Problem**: `reservedForGates` is tested, but the held logic in `main` (a held skill retry not setting `stopped`, a gate run in a round, `gateStatus` in `finish`, a `held` run still counting as a started run) has no test, and `gateLine`, `summaryMarkdown` for gate rows and `skipped` steps are only covered indirectly. **Suggested fix**: Extract the hold decision into a pure function in gate.ts and test the budget and time cases.

## Nits
- ⚪ `tools/skills-eval/src/scenario.ts:~484`, skill names go unescaped into `new RegExp`; use the `escape` helper. `skillNames(...)` is also recomputed per scenario in `loadScenarios`.
- ⚪ `tools/skills-eval/src/evidence.ts:114`, a symlink's `size` is `target.length` (UTF-16 units), not bytes.
- ⚪ `tools/skills-eval/src/evidence.ts:143`, `MANIFEST.txt` is written unredacted; a path holding a secret would be caught only by the leak scan.
- ⚪ `tools/skills-eval/src/exec.ts` `waitPortFree`, only `127.0.0.1` is probed, and a socket timeout counts as free.
- ⚪ `tools/skills-eval/src/eval.ts:~985`, a self test's `gate` result is `runs: 1`; fine for AC-7 but mention it in the README so nobody compares it to the commit's rule.

## Strengths
- `gate.ts` keeps every rule pure (status, reserve, isolation, inputs) and the unit tests cover the spec's passing and failing commands and the boundary cases (`<out>-work` sibling).
- The release gate recounts distinct passing `n` from the attempts and compares `runs` and `passes_required` with the commit's own `scenario.json`, so a lying `gate.passed` or a weakened rule cannot pass; `release-test.sh` covers each.
- `check.ts` rests on fixed names and the API (guest, `b`, Ada, server key), never on the agent's column or rule names, and its steps follow the spec table in order; `secret()` registers Ada's password with the redactor and leak scan.
- Evidence copy never follows links, excludes `.env*`, `.mcp.json`, `.claude`, redacts text, and the manifest digest is taken before the build.

## Test coverage
Configured. New pure logic (gate status, reserve, isolation, inputs, path guard, sweep selection, evidence copy, scenario reader changes) is unit tested, and release-test.sh covers the gate script and the workflow flags. Not covered: the attempt loop wiring in `main` (hold logic, retry, finish), `processCwds`/`sweepProcesses` against real processes, `waitPortFree`, `copySource` size limits, and the report's gate rows. `check.ts` is exercised only by the golden and none self tests against a live server, which the author ran.

## Fixes applied (author, same day)

- Major, local SKILL.md rule: the rule now takes the work folder as given and as its real path, and resolves `~`, `$HOME` and `..` before comparing; units cover `/private/tmp/...`, a relative path and traversal out.
- Signed out: waits until the page leaves `/` or drops a cookie (up to 15 s) instead of a fixed sleep. Role names are exact.
- The `api_error` retry passes the same budget and time guard (`holdReason` in `gate.ts`, unit tested, used by the round and the retry).
- The sweep also runs when the agent fails to start; a port 3000 still busy after it ends the attempt as `setup_failed`, with the agent's cost kept, never charged as an agent failure.
- `killTree`: the reuse assumption is documented; the sweep by working directory stays as the backstop.
- Tripwire: wrappers (`sudo`, `env`, `timeout N`, `then`, `do`, `exec`, `X=1`, `bash -c "`), backticks and userinfo (`https://localhost@evil.test`) are caught; `~` and `$HOME` forms of a guarded root are read as HOME. Writes and scripts the agent runs stay out of reach, as the spec accepts.
- Evidence: a file over 256 KiB is classed from its size and hashed in 1 MiB chunks, the walk stops at 20,000 entries, and the manifest passes the redactor.
- Release gate: an unreadable `scenario.json` refuses the release; the refusal names only a run that never passed. `release-test.sh`: 408 passed.
- Loop wiring: the hold decision is now a tested pure function; `finish` and the round order are covered by the self tests and the real runs, not by a unit.
- Nits: skill names are escaped in the prompt rule, a symlink's size is in bytes, the README says a self test reports `1 of 1 runs`. `waitPortFree` probing only `127.0.0.1` is kept: Next listens on all addresses, so a holder answers there.
