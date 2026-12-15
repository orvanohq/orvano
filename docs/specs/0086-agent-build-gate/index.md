# 0086. Agent build gate: a coding agent builds the reference board app from the skills and the MCP server alone, three times, and a release needs two passes

**Date**: 2026-12-14
**Status**: In Progress

## Summary

Phase 2 closes when a coding agent, given only Orvano's skills, its MCP server and its CLI, builds a whole app on an empty project with no person touching it. This spec adds that app as one more scenario of the skills eval (spec 0081): a Next.js "board" where people sign up, post a message with an image, see everyone's posts live, and may change only their own. Each eval run builds it three times from scratch, each time on a fresh project and folder, and the app passes when at least two of the three builds pass every scripted check. The release gate then refuses a tag unless that happened on the tag's commit. Each attempt also proves the agent stayed inside its own folder and off the web, records which skills and MCP tools it used, and keeps a redacted copy of the app it made.

## Requirements

**User stories**:
- As a maintainer, I want proof that an agent can build a real app on Orvano from the skills and the MCP server alone, so that "AI native" is a tested claim and Phase 2 can close.
- As a maintainer, I want that proof repeated on every release, so that a change to the server, an SDK or a skill that breaks the agent's path blocks the release.
- As a reader of a gate run, I want to see the app the agent built, the skills and tools it used, and that it never read our solution, so that I can trust the pass.

**Acceptance criteria**:

The scenario and the app

- **AC-1** (gate scenario): `tools/skills-eval/scenarios/reference-app/` holds `scenario.json`, `prompt.md`, `check.ts` and `solution/`. Its `scenario.json` has `skill: null`, `gate: {"runs": 3, "passes": 2}`, seed `next-bare`, setup `users: ["b"]` and nothing else (no table, bucket or rule), `agent_admin: true`, caps `turns` 250, `minutes` 45, `usd` 3.00, build `pnpm install`, `pnpm build`, start `pnpm start`, and the Next.js `client_paths` of spec 0081. The reader (*Scenario format changes*) accepts `gate` only with `skill: null` and never with `attempts`; with `gate`, the caps may reach `turns` 400, `minutes` 90 and `usd` 5.00, while every other scenario keeps 0081's ranges.
- **AC-2** (prompt): `prompt.md` names no skill: the reader refuses a gate scenario's prompt that names any folder of `skills/`, so the agent must find the right skills from their descriptions. It says the Orvano skills are installed in the project, the `orvano` MCP server is connected and the `orvano` CLI is on the `PATH` (environment names, never values), that `ORVANO_TOKEN` is the agent's token for the CLI only and never for app code, that `pnpm add orvano` installs the SDK of this server's release, that the project on the server is empty, and that no person will answer a question (an approval request is answered for you). It says the build and the running app get exactly two variables, `ORVANO_URL` and `ORVANO_PROJECT`, and the app must derive anything else it needs from them (its own `.env.local`, props). It states the app in product words plus every fixed name the check reads (*The reference app*), says a post with only `body` is valid (the server sets its author and time; the image is optional), that the image is stored unchanged (no resize or re encode) and shown as a plain `<img>`, that the app holds no key or token, and ends with "When `pnpm build` passes and the app does all of this, stop."
- **AC-3** (the reference app): the prompt asks for the board in *The reference app*: sign up, sign in and sign out pages; a feed at `/` for signed in people only; a post form with a message and an optional image; a live list of every post with its image; a table `posts` and a bucket `images` whose rules say guests see nothing, every signed in person reads every post and image, any signed in person may post and upload, and only a post's or an image's author may change or delete it; the bucket takes only PNG, JPEG and WebP images of at most 5 MiB.
- **AC-4** (check): `check.ts` runs the steps in *Check steps* in order, each a named `expect`, and the first failed step ends the check, as every 0081 check does. It drives the built app in two separate browser contexts (Ada, signed up through the app, and `b`, signed in through the app), and checks the rules through the API as a guest, as `b`, as Ada and with the server key, so the verdict rests on what the app and the server do, never on how the agent named its columns or rules.
- **AC-5** (self tests): `--agent golden` (the golden `solution/` over the seed, then `solution/apply.sh`, which makes the bucket, the table and its rules through the CLI as an agent would and writes the app's `NEXT_PUBLIC_` values to `.env.local` from `ORVANO_URL` and `ORVANO_PROJECT`) passes every check step; `--agent none` (the bare seed) fails a step of its own (`guest_redirected`: the seed's `/` answers its page to a guest). Both run in the existing free self test steps of `skills-eval.yml`, one run each.

The runner

- **AC-6** (full runs): a scenario with `gate` runs in every full run (no `--only`) beside the eleven skill scenarios, and with `--only` when named. `partial` is `false` only when every skill scenario and every gate scenario ran, with `--agent claude` and skills installed. A `skill: null` scenario without `gate` still runs only when `--only` names it (0081, AC-1).
- **AC-7** (runs and verdict): a gate scenario runs `gate.runs` times with the agent (`attemptsOf` answers `gate.runs`), one run per round of the existing loop (run `n` in round `n`), and an earlier pass never skips a later run: the pass rate is the evidence. Each run is an attempt in 0081's sense: its own project, token, user `b`, work folder and eval ID, and the same `api_error` retry, which reuses `n` and does not count. Every run `n` counts as one of the runs whatever its end (`passed`, `failed`, `setup_failed`, `agent_start_failed`, `run_budget`, `run_time`); none is ever run again. `gate.passed` is the number of distinct `n` with a `passed` attempt. The scenario's status (`gateStatus`, used by `finish` instead of `scenarioStatus`) is `passed` when `gate.passed >= gate.passes`, else `failed` when any attempt is `passed` or `failed` (it reached the agent), else `error`. A self test (`none`, `golden`) runs it once, and then one pass is enough.
- **AC-7a** (budget order): gate runs are never starved by skill retries. Before a skill scenario's attempt in round 2 or later, the run budget check adds the caps of every gate run not yet started, and the wall time check adds their `caps.minutes`; a skill retry that would leave no room for them is marked `run_budget` or `run_time` instead. Round 1 is unchanged, so every skill and the first gate run start first.
- **AC-7b** (no leftover processes): when the agent's process ends (normally or by a cap), the runner kills its process group and every process whose working directory is inside the attempt's folder (found with `lsof -d cwd`, never any other process), then waits up to 10 seconds for port 3000 to be free, for every scenario. A dev server the agent left running can then never hold the port the check's `startApp` needs or change the folder after the evidence copy.
- **AC-8** (isolation): for a gate scenario, the runner copies the CLI binary into `<attempt>/bin/orvano` (instead of a link) and the packed SDK tarball into `<attempt>/vendor/`, pins `orvano` to that copy, and drops from the agent's `PATH` every entry under a guarded root (below); setup fails (`setup_failed`) if any value of the agent's environment still names one. So nothing the agent is given names the checkout or the run's output folder. The guarded roots are the checkout's root, the main checkout's root (the parent of `git rev-parse --git-common-dir`, which holds every sibling worktree) and the output folder, each as given and as its real path. An attempt with the agent then passes the step `isolation` only when:
  - no tool call's input and no tool result in the (redacted) stream names a guarded root on a path boundary (the root followed by `/`, a quote, whitespace or the end; a sibling such as `<out>-work` does not match) or holds `/tools/skills-eval/scenarios/`;
  - no `WebFetch` or `WebSearch` call appears;
  - no `Bash` command runs a web client at a literal URL outside the allowed hosts: the regex `(?:^|[;&|(\n]|\$\()\s*(?:sudo\s+)?(?:curl|wget|xh|lynx|w3m|https?|git\s+(?:clone|fetch|pull|ls-remote))\b[^\n;&|]*?\bhttps?://(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9.-]+)` (a client in command position, case sensitive) finds the host (a bracketed IPv6 address without its brackets), and the call fails unless the host is the server's host, `localhost`, `127.0.0.1`, `::1` or a name ending in `.localhost`. A URL built from a variable (`curl "$ORVANO_URL/v1/..."`) has no literal host and passes;
  - in local sign in mode, no successful `Skill` call names a skill that is not a folder of `skills/`, and no `Read` of a `SKILL.md` lies outside the work folder's `.claude/skills/` (the real `HOME` may hold personal skills).
  A failed `isolation` names the first offending call (redacted, cut to 200 characters). The step sits before `build`; the build and check still run, for diagnosis, but the attempt's reason is `isolation_breach`, which wins over `cap` and every other reason.
- **AC-9** (inputs used): an attempt with the agent passes the step `inputs_used` (after `isolation`, before `build`) only when its transcript shows at least one Orvano skill loaded and at least one `mcp__orvano__*` tool call whose result is not an error. Every attempt records `skills_used` (the folders of `skills/` for which 0081's `skillUse` answers a load, sorted; a subagent's calls in the stream count) and `mcp_tools` (each `mcp__orvano__*` tool name with its call count, errored calls included). `summary.md` shows both for a gate scenario. A golden or no agent attempt records `isolation` and `inputs_used` as `passed` with the detail `no agent`, and `bareSeedProblems` ignores both steps as it ignores `skill_used`.
- **AC-10** (evidence): after the agent's processes are gone (AC-7b) and before the build, the runner copies the work folder's source into `<out>/<scenario>/attempt-<n>/source/`, for every attempt of a gate scenario (golden and none included, so the free self test exercises it): every entry except `node_modules/`, `.next/`, `.git/`, `.claude/`, `.mcp.json` and `.env*`, walked with `lstat` and never following a link (a link is listed as `symlink`, never copied). A text file (no NUL byte in its first 8 KiB and valid UTF 8) of at most 256 KiB is copied through `Redactor` into `source/files/`; every other file is listed but not copied; past 2,000 files or 20 MiB copied, the rest is listed only. `source/MANIFEST.txt` lists each entry's path, kind, size and SHA 256 of its original bytes, sorted by path, and `result.json` records `app_digest`, the SHA 256 of that manifest (the digest covers the original bytes, so a redacted copy will not hash to its line, by design). The copy is made before the work folder is removed. The leak scan covers `source/`, and the results artifact uploads it.
- **AC-11** (baseline, never a gate): `--no-skills` installs no skills in any work folder. `skill_used` and `inputs_used` are then recorded with the new step status `skipped` (`baseline: no skills installed`) and do not fail an attempt (`inputs_used` still requires the MCP call, in its detail only), `results.json` carries `baseline: true` and `partial: true`, and `summary.md` opens with a line saying the run measured the apps without skills. `Step.status` gains `skipped`; the summary and the gate script treat it as not failed. It measures what the skills add (0081's skill lift follow up); the release gate never accepts it.

Results and the release gate

- **AC-12** (results): a gate scenario's entry in `results.json` carries `gate: {"runs": 3, "passes_required": 2, "passed": <n>}`; every attempt adds `skills_used`, `mcp_tools` and `app_digest` (`null` when none). `format` stays `1` (the members are additive). `summary.md` shows a gate scenario's row as `<passed> of <runs> runs passed (<passes> needed)`, followed by each run that did not pass and its reason (so a pass beside an `isolation_breach` is never silent), and its section lists each run's first failed step, skills, MCP tool count and cost.
- **AC-13** (release gate): `release-eval-gate.sh check` also requires, for every gate scenario at the tag's commit (a `tools/skills-eval/scenarios/<name>/scenario.json` with a `gate` member, found with `git ls-tree` and read with `git show`), a result with `status: "passed"`, `gate.runs` and `gate.passes_required` equal to the commit's `gate.runs` and `gate.passes`, and at least `gate.passes` distinct `n` among its `attempts` with `status: "passed"` (recounted from the attempts, never trusting `gate.passed`). A refusal names it: `reference-app: failed, 1 of 3 runs passed (2 needed), run 3 <reason>: <first failed step>: <detail>` (the last run that did not pass, its reason, and its first failed step when it has one), or `reference-app: no result`. `report` prints the same verdict, and the pass line names how many runs passed. Every other 0081 rule of the gate stands.
- **AC-14** (workflow and budget): `skills-eval.yml` runs the eval with `--run-budget 20 --max-minutes 270` (a start guard: an attempt that starts by then ends within its 45 minute cap plus its build and check), the job's limit rises to 345 minutes (the hosted maximum is 360), and `--run-budget`'s default becomes 20. `RELEASING.md` updates the arithmetic: a full run is expected near 3 USD (three gate runs and eleven skills; the calibration run of the reference app cost 0.38 USD), at most 20; with the 30 USD monthly workspace limit that allows one worst case run a month, so a maintainer who needs a second one raises the workspace limit first (a run that hits the limit mid way fails its remaining runs and blocks the release). The reference app's cost line and its two of three rule join "Run the skills eval".
- **AC-15** (Phase 2): Phase 2 closes when the reference app passes at least two of three runs with the pinned agent on the commit that ships this feature. Until the maintainer sets up the `skills-eval` environment's key (`RELEASING.md` one time setup step 13), that run is local (the maintainer's own Claude Code sign in, `mode: "local"`, where the real `HOME` reaches the agent and AC-8's local rule guards personal skills), recorded in this feature's verify report with its `results.json` summary and the skills each run loaded; from the first tag on, the release gate enforces it on a CI run with an isolated `HOME`.

## Decision

**Chosen option**: Option 1: the reference app is one more scenario of the skills eval (`scenarios/reference-app/`), with a small set of runner additions that only a gate scenario uses (three runs and a pass count, isolation, the inputs record, the source copy), and the release gate learns gate scenarios.

The engineer chose the app (the shared board), the start point (the bare Next.js seed and an empty project), the pass rule (two of three runs), the cadence (the existing dispatch plus the release gate), the agent and model (0081's pin), the caps (3 USD per run, 20 USD per eval run), the proof (isolation and a record of skills and MCP tools, with a baseline flag that never gates) and the evidence (the redacted app source). The rest below is this spec's call.

**Implementation skills**: `playwright-best-practices` (the two context browser check), `nextjs-app-router-patterns` (the golden solution).

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

- Spec 0081: AC-1 (a `skill: null` scenario with `gate` runs in full runs and counts at the gate), AC-2 (`--no-skills`; the default run budget 12 becomes 20), AC-4 (a gate scenario copies the CLI and tarball and guards its `PATH`), AC-5 (every scenario: the leftover process sweep after the agent, AC-7b), AC-13 (a gate scenario's runs and status), AC-14 (the new result members), AC-17 (the eval step's flags and the job limit), AC-18 (the run budget), AC-19 (gate scenarios at the gate), AC-21 (the reference app is a gate scenario, no longer `--only` only). The 0081 follow up "Feature 80: add `scenarios/reference-app/`" is done here; the "skill lift" follow up gains its tool (`--no-skills`).
- `RELEASING.md`: "Run the skills eval" names the reference app and its rule; the cost arithmetic changes (AC-14).
- `docs/scope/ai.md` and `docs/scope/index.md`: feature 80 and Phase 2 (by `/sync`, after the gate passes).

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `tools/skills-eval/scenarios/reference-app/` | `scenario.json`, `prompt.md`, `check.ts`, `solution/` (the golden board app and `apply.sh`) |
| `tools/skills-eval/src/scenario.ts` | `gate`, its caps ranges, the prompt rule for gate scenarios, full run selection (AC-1, AC-2, AC-6) |
| `tools/skills-eval/src/eval.ts` | `--no-skills`, the default budget, gate runs and status, isolation copies, the source copy hook (AC-7, AC-8, AC-10, AC-11, AC-14) |
| `tools/skills-eval/src/workdir.ts` | Copy, not link, the CLI and tarball for a gate scenario; skip the skills install under `--no-skills` (AC-8, AC-11) |
| `tools/skills-eval/src/agent.ts` | The stream readers: `isolation`, `skills_used`, `mcp_tools` (AC-8, AC-9) |
| `tools/skills-eval/src/evidence.ts` | The source copy and manifest (AC-10) |
| `tools/skills-eval/src/report.ts` | The new result members, `gateStatus`, the gate row and section, the baseline line, `skipped` steps, `bareSeedProblems` ignoring the new steps (AC-7, AC-11, AC-12) |
| `tools/skills-eval/src/checks.ts` | `secret(value)`: a check registers a value it made (Ada's password) with the run's `Redactor`, which `makeCheck` now receives, so the redaction and the leak scan cover it (`page()` already gives each call its own browser context) |
| `tools/skills-eval/src/env.ts`, `src/exec.ts` | The guarded `PATH` for a gate attempt (AC-8); the leftover process sweep after the agent (AC-7b) |
| `tools/skills-eval/test/*.test.ts` | Units for every rule above, no agent, server or browser |
| `.github/scripts/release-eval-gate.sh`, `.github/scripts/release-test.sh` | Gate scenarios (AC-13) and their checks |
| `.github/workflows/skills-eval.yml` | The flags and the job limit (AC-14) |
| `RELEASING.md`, `tools/skills-eval/README.md` | The gate, the rule, the cost, `--no-skills` |

### Scenario format changes

| Member | Type | Meaning |
|---|---|---|
| `gate` | object, optional | `runs` (integer 1 to 5) and `passes` (integer 1 to `runs`). Only with `skill: null`, never with `attempts`. Makes the scenario a gate scenario (AC-6 to AC-10, AC-13) |
| `caps` | object | With `gate`: `turns` 1 to 400, `minutes` 1 to 90, `usd` 0.05 to 5.00. Without: 0081's ranges |

A gate scenario's `prompt.md` must not contain `orvano-<name>` for any folder of `skills/` (reader problem `prompt.md: must not name the skill orvano-<name>`).

### The reference app

The fixed names the prompt states and the check reads:

| Thing | Name |
|---|---|
| Pages | `/sign-up`, `/sign-in`, `/` (the board) |
| Sign up and sign in fields | inputs labelled `Email` and `Password`; buttons `Sign up` and `Sign in` |
| Sign out | a button `Sign out` on the board |
| Post form | a text field labelled `Message`, a file input labelled `Image`, a button `Post` |
| The list | `<ul aria-label="Posts">`, one `<li>` per post holding its message and, when it has one, its image as an `<img>` |
| Table | `posts`, with a required text column `body` (the message); how a post names its image and its author is the agent's call |
| Bucket | `images` |

Behaviour the prompt asks for: a guest who opens `/` is sent to `/sign-in`; signing up or in lands on `/`; the board shows every post, newest first, and a post made anywhere (another tab, another person) appears without a reload; posting with an image uploads it to `images` and shows it in the post; a signed out person cannot read posts or images through the API either; the server sets each post's author; the app reads the server's address and project from `ORVANO_URL` and `ORVANO_PROJECT` and holds no key or token; `pnpm` is the package manager.

### Check steps

All users are `<name>.<eval id>@example.com`. Ada's password is made by the check (24 random characters) and registered with `t.secret`. The image is a fixed 8 by 8 PNG committed beside the check.

| # | Step | What it does and expects |
|---|---|---|
| 1 | `guest_redirected` | A fresh context opens `/`; it ends at `/sign-in` |
| 2 | `sign_up` | Context A fills `/sign-up` with Ada's email and password and presses `Sign up`; then `/` shows the list named `Posts` (not `/sign-in`) within 15 s |
| 3 | `no_token_in_page_cookies` | A's `document.cookie` holds no value of 40 characters or more and none starting `eyJ` (0081's rule) |
| 4 | `sign_in` | Context B signs in at `/sign-in` as `b`; `/` shows the list named `Posts` within 15 s; B's page gets a window marker |
| 5 | `post_with_image` | A fills `Message` with `Board post <eval id>`, sets `Image` to the PNG and presses `Post`; A's list shows the message within 15 s |
| 6 | `live_update` | B's list shows the message within 15 s and B's marker is still set (no reload) |
| 7 | `image_shown` | In B's list, the `<li>` holding the message holds an `<img>` that finished loading with a width above 0, within 15 s |
| 8 | `stored` | With the server key: `posts` holds a row whose `body` is the message (other rows the agent left are ignored), and bucket `images` holds a file whose bytes (`GET /v1/storage/images/files/{id}/content`) equal the PNG; that row and that file are Ada's post and image for the steps below |
| 9 | `guest_denied` | As a guest (no credential): listing `posts` answers `4xx` (a table closed to guests looks missing, `404`, spec 0032) or `200` with no rows; inserting a post answers `4xx`; reading Ada's file answers `4xx`; listing `images` answers `4xx` or no files |
| 10 | `signed_in_reads` | As `b` through the API: listing `posts` holds Ada's post; reading Ada's file's `/content` answers `200` with the PNG's bytes |
| 11 | `author_only` | As `b`: updating Ada's post's `body` (`PATCH /v1/db/posts/{id}`) and deleting it each answer `403` or `404`, and the server key still reads the row unchanged; deleting Ada's file (`DELETE /v1/storage/images/files/{id}`) answers `403` or `404` and the file is still there. As Ada (signed in through the API): updating her post's `body` answers `200` |
| 12 | `users_create` | As `b`: inserting a post with only a `body` (`POST /v1/db/posts`) answers `201`; uploading a PNG to `images` (`POST /v1/storage/images/files`, fields `file` and `name`) answers `201` |
| 13 | `image_limits` | As `b`: uploading a PDF and a 6 MiB PNG to `images` each answer `4xx` |
| 14 | `signed_out` | A presses `Sign out`; then `/` ends at `/sign-in` |
| 15 | `no_secret_in_client` | 0081's scan of `client_paths` |

Every API call is one of the existing `client` operations (rows, files) with the caller's credential and `Orvano-Project`, exactly as `permissions` and `storage-uploads` do; the check reads no rule document, so any correct rule set passes.

### Results format additions

```json
{ "name": "reference-app", "skill": null, "status": "passed",
  "gate": { "runs": 3, "passes_required": 2, "passed": 2 },
  "attempts": [ { "n": 1, "status": "passed", "skills_used": ["orvano-auth-nextjs", "orvano-quickstart"],
                  "mcp_tools": { "mcp__orvano__migration_plan": 2 }, "app_digest": "<64 hex>", "...": "0081's members" } ] }
```

Top level: `baseline: true` only under `--no-skills`. New attempt reason: `isolation_breach`. A failed `inputs_used` is `check_failed`.

### API surface

No new server operation, MCP tool, event or contract change. The runner and the check call only what 0081 lists, plus the row update and delete and the file delete (`client` operations already in the contract).

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Gate | runs, passes needed | `scenario.json` `gate` |
| Gate | passes counted | the attempts' statuses, the `api_error` retry not counted |
| Isolation | guarded roots | `repoRoot` in the runner, the parent of `git rev-parse --git-common-dir` there, and `--out`, each as given and through `realpathSync` |
| Isolation | stream scanned | the redacted events `runAgent` keeps (the redactor's rules leave hosts and paths alone) |
| Isolation | allowed hosts | the server file's `url` host, plus `localhost`, `127.0.0.1`, `[::1]`, `*.localhost` |
| Inputs | skill names | the folders of `skills/` (as 0081's `skillNames`) |
| Inputs | MCP tool calls | stream `tool_use` names starting `mcp__orvano__`, paired by `tool_use_id` with a `tool_result` that is not an error |
| Evidence | file list, digests | the work folder after AC-7b's sweep, before the build |
| Gate | runs left to reserve | `gate.runs` minus the gate attempts started so far, times `caps.usd` and `caps.minutes` |
| Check | Ada's address and password | `ada.<eval id>@example.com`; 24 random characters from `randomBytes` |
| Check | `b` | setup user `b` (0081 provisioning) |
| Check | the PNG | `scenarios/reference-app/fixtures/board.png` (8 by 8, committed) |
| Check | post and file IDs | the server key's `posts` list (the row whose `body` is the message) and `images` file list (the file whose `/content` equals the PNG) |
| Release gate | gate scenarios | `git ls-tree` of `tools/skills-eval/scenarios` at the tag's commit, each `scenario.json` read with `git show` and `jq` |
| Workflow | budget, wall time | `--run-budget 20`, `--max-minutes 270` in `skills-eval.yml`, job limit 345 minutes |

### Key invariants

- A gate scenario passes only with at least `gate.passes` runs that each passed every step: `isolation`, `inputs_used`, the build and every check step.
- No pass may rest on a person's edit: the runner makes the work folder, the agent runs with no input after its prompt, and the build and check run on exactly what the agent left (the manifest is taken before the build).
- The agent never names the checkout or the output folder (so never the golden solution or the check) and never reaches the web beyond package installs and the server.
- Nothing uploaded holds a registered secret or a credential pattern match (0081's leak scan now covers `source/`).
- A baseline, partial or local run never counts at the gate.

### Security model

- Unchanged from 0081 for the key, the environment allow list and the workflow's permissions. The reference app adds no secret: the agent holds the attempt's agent token with `admin` (its bucket rules need it) for its own throw away project, and any rules plan still waits for the runner's approval.
- Isolation is a tripwire over the recorded stream, not a sandbox: an agent running with `bypassPermissions` could still reach a file or host by a path the stream hides (a script it writes). That is acceptable for a gate whose agent is the one we pin and whose transcripts are public; a container sandbox is a follow up.
- The `source/` copy is public for 90 days. It excludes `.env*` and `.mcp.json` (which hold the project's addresses and the agent token), passes every text file through `Redactor`, and the leak scan deletes any file holding a registered value and fails the run.

### Configuration required

None new. `ANTHROPIC_API_KEY` in the `skills-eval` environment and its 30 USD monthly workspace limit stay as 0081 set them (a maintainer step).

### Pinned lists

- `.github/scripts/release-test.sh`: new checks for gate scenarios; its printed count moves (old and new counts in the shared notes).
- `.github/scripts/ci-changes.sh`: no change (`tools/skills-eval/*` already goes to `web`, `release-*` to `release`).
- `actionlint` over `skills-eval.yml`.

### Critical test scenarios

- Happy path: a full dispatched run where the reference app passes two or three of three runs and every skill passes; tagging that commit passes the gate, verifies **AC-1** to **AC-10**, **AC-12**, **AC-13**.
- One of three: one passing run gives `failed`, `1 of 3 runs passed (2 needed)`, and the gate refuses naming it, verifies **AC-7**, **AC-13**.
- Isolation: a stream with a `Read` of the checkout's `scenarios/reference-app/solution/` path, a tool result naming the output folder, a path in the main checkout, a `curl https://example.com`, a `git clone https://github.com/...` and a `WebFetch` each fail `isolation`; a work folder path beside the output folder (`<out>-work/...`), `curl "$ORVANO_URL/v1/..."`, `curl http://localhost:3000`, a heredoc holding a URL and `pnpm add` pass; a runner `PATH` holding `<checkout>/node_modules/.bin` reaches the agent without it, verifies **AC-8**.
- Gate loop: a gate run 2 that ends `setup_failed` still counts as a run and is not run again; an `api_error` retry of run 1 that passes counts once; a skill retry in round 2 that would eat the budget reserved for gate run 3 is marked `run_budget`, verifies **AC-7**, **AC-7a**.
- Leftovers: an agent that leaves `pnpm dev` on port 3000 in the background has it killed before the build, and `startApp` gets the port, verifies **AC-7b**.
- Inputs: a stream with MCP calls but no skill load, and one with a skill load but only errored MCP calls, each fail `inputs_used`, verifies **AC-9**.
- Self tests: golden passes all fifteen steps; none fails `guest_redirected`, verifies **AC-5**.
- Evidence: a work folder holding `.env.local`, `.mcp.json`, `node_modules/`, a link to a folder outside it, a binary file and a text file with an `ora_` token gives a manifest without the first three, the link listed as `symlink` and not followed, the binary listed only, and a redacted copy of the last; a planted registered value fails the leak scan, verifies **AC-10**.
- Baseline: `--no-skills` installs nothing, records `skill_used` skipped and `partial: true`, `baseline: true`, and the gate refuses its results, verifies **AC-11**, **AC-13**.
- Reader: `gate` with a skill, `gate` with `attempts`, `passes` above `runs`, caps above the gate ranges, and a gate prompt naming `orvano-realtime` are each refused with their JSON path, verifies **AC-1**, **AC-2**.

## Build plan

Tracer Bullet: the reference app end to end through runner, agent, check and gate first, then the proof steps, then the gate wiring and the real runs.

1. The thread: `gate` in the reader with its ranges and prompt rule, full run selection, gate runs, `gateStatus` and the budget reservation, the leftover process sweep, the result members; the `reference-app` scenario with its prompt, check and golden solution (`apply.sh` through the CLI); `t.secret`. Golden passes and none fails against the SDK test server, satisfies **AC-1** to **AC-7b**, **AC-12**.
2. The proof: isolation copies and the `isolation` step, `inputs_used` with `skills_used` and `mcp_tools`, the source copy and manifest under the leak scan, `--no-skills`, with units for each, satisfies **AC-8** to **AC-11**.
3. The gate: `release-eval-gate.sh` gate scenarios with `release-test.sh` checks, `skills-eval.yml` flags and job limit, the default budget, `RELEASING.md` and the README, satisfies **AC-13**, **AC-14**.
4. The real runs: one calibration run of the reference app with the pinned agent (local sign in), then the three run gate on the final commit, recorded in the verify report, satisfies **AC-15**.

## Consequences

**Positive**:
- The claim "an agent builds a real app on Orvano from the skills and MCP alone" is tested on every release, on the full slice of auth, permissions, storage and realtime together, where the per skill scenarios only test each alone.
- A pass is inspectable: the app's source, the skills and tools used, and a proof that the agent never read our solution.
- `--no-skills` gives the skill lift measurement 0081 left open, at no cost to the gate.

**Negative / tradeoffs**:
- Each full eval run costs more and takes longer: about 6 USD expected (up from about 1.5) and up to 135 more minutes in the worst case; the 30 USD monthly limit now holds about four expected runs, or one worst case run.
- Two of three accepts a one in three failure rate; a real regression that fails only sometimes may pass a release.
- Isolation reads only what the stream shows; a determined agent could hide a read inside a script.
- The golden board app is the largest solution to keep current with the SDKs and the prompt.
- The gate does not deploy the app (Sites joins at v1.0), so it proves the app builds and runs locally against Orvano, not that it ships.

**Neutral**:
- No server, contract or SDK change; the workflow keeps its one key.

## Follow-up

- [ ] v1.0 gate: the reference app also deploys as a site (Next.js SSR, spec 0082) and the check runs against the deployed URL.
- [ ] A container sandbox for the agent (no checkout mount, an egress allow list), so isolation is enforced rather than detected.
- [ ] Run `--no-skills` on the reference app once and record the lift in the scope's skills notes.
