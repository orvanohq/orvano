# 0086. Agent build gate: rationale

## Context

Phase 2 of the scope ends with a gate (`docs/scope/ai.md`, feature 80): a coding agent, given only the skills and the MCP server, builds a reference app with auth, a table with permissions, uploads and live updates, with no human edits, and the run can be repeated. Site deploy is not part of it until v1.0 (`docs/scope/index.md`; `docs/design/spec.md`, the key gate).

Feature 72 (spec 0081) built the skills eval: a runner that gives the pinned Claude Code one fixed task per skill against the SDK test server, on a fresh project and work folder per attempt, with caps, an approval loop, redaction, a leak scan, scripted checks proven by a free no agent and golden self test, and a release gate. It reserved a `skill: null` scenario for this feature.

Its first real runs found that the `quickstart` scenario passes with its skill removed: a capable agent with the MCP server and a precise task does not always need the skill. So a pass alone does not show the skills were the source of the agent's knowledge, and a proof of "given only the skills and the MCP server" needs to say what the agent could and could not reach.

Constraints: the agent is not deterministic; each paid run costs money against a 30 USD monthly workspace limit; the agent runs with `bypassPermissions` on a machine that also holds the checkout, including every golden solution and check; the CI key does not exist yet (a maintainer step), so the first gate run is local.

## Options considered

### Option 1: a gate scenario in the skills eval (chosen)

One more scenario folder, plus runner additions that only a gate scenario uses: a number of runs and a pass count, an isolation tripwire, a record of skills and MCP tools used, and a copy of the app's source. The release gate reads gate scenarios beside skills.

- Pro: reuses provisioning, approvals, caps, redaction, the leak scan, the self tests, the workflow and the gate; 0081 was designed for it (AC-21).
- Pro: one dispatch and one key for both proofs; the release gate stays one script.
- Con: the runner grows rules that only one scenario uses today.
- Con: the gate's cost and time land on every skills eval run.

### Option 2: a separate harness and workflow

A runner of its own for the reference app, with its own dispatch and its own release check.

- Pro: the skills eval stays as it is; the gate can evolve freely (deploys at v1.0).
- Con: a second copy of provisioning, the agent launcher, redaction and the leak scan, which 0081 exists to avoid; two workflows to dispatch before a release; two places to fix when the agent's pin moves.

### Option 3: extend the private alpha gate's MCP agent

`tools/alpha-gate/` already drives an MCP client against a real release.

- Pro: runs against a real install (Compose, Caddy), closer to a user.
- Con: it is a scripted MCP client, not a coding agent; making it run Claude Code means rebuilding what 0081 has, on a server that costs time to bring up.

## Rationale

Option 1, because 0081 already solved every hard part of running an agent safely and repeatably, and its gate is where a release decision already lives; a second harness would duplicate the riskiest code (the environment allow list, redaction).

**The app.** A shared board covers each strand where it is hardest: permissions differ between reading (every signed in person) and changing (the author only), so the check can tell an owner rule from an open one; live updates cross users, so a subscription that only works for the author fails; uploads carry their own rules and limits. A private notes app would have passed with owner only rules everywhere and a live list only the author sees.

**The start point.** The bare Next.js seed keeps failures about Orvano, not about scaffolding Next.js; an `orvano init` template would hand the agent working sign in and prove less. The project starts empty, so the agent designs the schema, rules and bucket itself.

**No skill named.** The skill scenarios name their skill because they test that a skill leads to a working app. The gate tests the whole kit, so the agent must find the skills from their descriptions, which also covers 0081's discovery follow up for the skills this app needs.

**Two of three.** Three runs give a rate rather than a single sample, and two of three keeps an unlucky run from blocking a release while still failing a path that works only sometimes. Three of three would make every flaky run a paid rerun; five runs would cost about two thirds more for a slightly better rate.

**Isolation and the inputs record.** A pass must not rest on the agent reading the golden solution or the check, which sit in the same checkout. Copying the CLI and the SDK tarball means the agent has no legitimate reason to name the checkout or the output folder, so any mention is a breach. Web tools are already off; the `Bash` web client rule closes the obvious way around it while letting package installs work. Requiring one skill load and one MCP call shows the two named inputs were used, without forcing a particular route (requiring four named skills would fail working apps built another way). The baseline flag answers the skill lift question by measurement, not by gating, because a strong model may build the app without skills and that would say nothing bad about the gate.

**Evidence.** A digest and a redacted copy of what the agent built make a pass checkable by a person, which matters for a gate whose claim is "no human edits". The copy is taken before the build, so nothing the runner does can leak into it.

**Cost.** Real skill scenarios cost 0.08 to 0.15 USD; the board is about ten to twenty times the work, so 3 USD per run leaves headroom, and the run budget rises to 20 USD so a full run (three gate runs plus eleven skills at their caps) never stops early on planned cost alone.

**A `gate` object, not two flags.** Keeping 0081's `attempts` and adding `min_passes` and `always_run_all` would reuse more of the loop, but the release script needs a marker that a scenario is a gate anyway, and one object with its own reader rules (only with `skill: null`, never with `attempts`, wider caps) is harder to misuse.

**The cross check.** A read only review on another model found that a plain substring match of the output folder would fail every CI run (the work folders sit beside it), that the runner's `PATH` and a dev server the agent leaves running would each break a fair run, and that the loop's retry and budget order would starve the third gate run; the spec now settles each (AC-7a, AC-7b, AC-8).

**Phase 2 locally first.** The CI key is a maintainer step that has not happened. The gate's rule is the same for a local run with the pinned agent, so closing Phase 2 on a local run recorded in the verify report is honest about where it ran, and the release gate takes over from the first tag.
