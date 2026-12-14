# 0081. Skills eval harness: rationale

## Context

The skills pack (spec 0078) checks the form of each skill and compiles its code samples, but nothing proves that a coding agent reading a skill ends up with an app that builds and works. The design spec promises exactly that ("an eval harness runs a coding agent against each skill and checks that the app builds"), and scope row 72 makes it a release blocker: a failing skill blocks its release.

Four forces shape the problem. An agent is not deterministic, yet a release gate must give the same answer for the same evidence. A model call costs money on every run, and the engineer set a monthly ceiling of 30 USD and chose to run the eval only before a release. The run needs a model API key, and this is a public repository whose release workflow already limits stored secrets to its `Publish` job (spec 0029, 0077). And the transcript of an agent working against a real server holds tokens and keys, while the results must be readable by anyone triaging a failure.

Feature 80 (the agent build test that closes Phase 2) needs the same machinery for one larger task, so the shape chosen here must take a scenario that is not tied to a skill.

Not deciding leaves the skills unproven at release time, the scope row open, and feature 80 without a runner.

## Options considered

### Option 1: Node runner driving Claude Code headless against the SDK test server, gated by the newest run on the tag's commit

A TypeScript runner in `tools/skills-eval/` (the alpha gate's shape) starts the pinned Claude Code CLI in print mode for each scenario, in a fresh project on the SDK test server, then runs scripted checks. A manual workflow runs it before a release in a protected environment; `release.yml` reads the newest run's results for the tag's commit.

**Pros**:
- Reuses what exists: the SDK test server (Postgres, Mailpit, provisioning), the alpha gate's runner and redaction pattern, the pnpm workspace's Playwright, the release gate's `gh` checks.
- The secret stays out of `release.yml`; the gate reads an artifact with `github.token`.
- One scenario folder per task makes feature 80 a data change.

**Cons**:
- The test server has no executor, so the functions skill cannot deploy.
- A port of `CredentialPatterns` in TypeScript has to be held equal by shared cases.

### Option 2: Run the eval inside `release.yml`

The release workflow itself runs the agents before `Publish`.

**Pros**:
- A release always has a fresh result; no second workflow to dispatch.

**Cons**:
- `release.yml` would read a model key outside `Publish`, against spec 0029's rule, and a dry run (a pull request touching the release files) would either spend money or skip the most expensive check.
- Every tag rerun pays again, and a flaky agent run blocks a tag that a rerun of only the eval would have cleared.

### Option 3: The Compose stack as the eval server

Build both images from the checkout and run the full stack (as `deploy/smoke-test.sh` and the alpha gate's `local.sh` do), so functions deploy for real.

**Pros**:
- Every skill, deploy included, runs against exactly what users install.

**Cons**:
- Building images and provisioning through Caddy adds 15 to 20 minutes per run and a second provisioning path (claim, console session, CLI login) beside the test server's.
- Mailpit and the OIDC stub, which the email and auth checks lean on, are not part of the stack.

### Option 4: A model API call loop of our own instead of a coding agent CLI

Call the Messages API with our own tool loop (read file, write file, run command).

**Pros**:
- Full control over tools and logging; no CLI version to pin.

**Cons**:
- It tests our loop, not the agents users run; the skills are written for Claude Code, Codex, Cursor and the rest, which load skills their own way.
- It is more code to own, and feature 80 explicitly asks for "a coding agent".

## Rationale

Option 1 fits the forces. The engineer chose Claude Code on Sonnet 5.5, a release only cadence and a 30 USD monthly ceiling; with eleven skills, two attempts each and a per attempt cap of at most 1 USD, a run is capped at 12 USD by the run budget, so two release runs a month fit with room for one rerun only if the workspace limit allows it, which is the point of the limit. Running the eval in its own workflow keeps the release workflow's rule that only `Publish` reads secrets, and lets a maintainer rerun the eval alone when an attempt was unlucky. The gate reads only results, with the token the CI gate already uses.

Determinism comes from the checks, not the agent: each prompt fixes every name the check reads, each attempt gets its own project and folder, and a check reads only that project and folder. Two attempts with pass if either passes (pass at two) absorb most agent bad luck without hiding a broken skill, because a broken skill fails both. Errors that are not the skill's fault (setup, the agent's API refusing) are kept apart from failures, retried, and still never count as a pass. A skip without a key is a clean green job, so a fork or an unconfigured repository is not red, but the gate refuses it.

The SDK test server is preferred to the Compose stack (Option 3) because it already provides Mailpit, the OIDC stub and API provisioning, and it starts in minutes. The cost is the functions scenario, which checks the function's code by running it with the runtime's own shim and its setup on the server, but cannot deploy it. That gap is recorded and belongs with the v1.0 gate, where function and site deploys join the agent build test anyway. A sites host is cheap to add to the test server (the AppHost already serves sites at `sites.localhost`), so the deploy site skill does run end to end.

The runner is TypeScript because the checks are mostly web checks (Next.js, Playwright, the TypeScript SDK) and the alpha gate already set the pattern; redaction follows `CredentialPatterns` through a port held equal by shared cases that both the C# and the TypeScript tests run, the same drift guard spec 0048 uses for the realtime protocol.

### What the cross check changed

A read only cross check on another model found these, all applied to `index.md`:

- **No positive control.** A check that only ever met a real agent would blame its own bugs on the skill and cost money to find them. Each scenario now carries a hand made `solution/`, and the workflow runs `--agent golden` (every scenario must pass) and `--agent none` (none may pass) before the paid step.
- **`--bare` was wrong for this job.** Claude Code's bare mode reads only `ANTHROPIC_API_KEY` (so no local sign in) and skips the discovery the eval exists to test. An isolated `HOME` and `--setting-sources project` give the same isolation without it.
- **`admin` skips the approval.** An agent token holding `admin` applies a rules plan itself, so a token with every scope would never exercise approvals. Tokens hold `admin` only where the task needs it (bucket rules), and the `debugging` scenario, without it, goes through an approval.
- **Site names are unique on the whole server and `docs` is reserved.** The deploy site scenario names its site from the attempt's eval ID.
- **Email for fresh projects.** The cross check thought a fresh project had no SMTP; the test server's instance setting already covers every project, so the email check only needs a unique address per attempt for its Mailpit search. The operation names were wrong (`migration.plan` and `migration.apply`, not `db.plan`), and the agent scope list comes from the contract's `CreateAgentTokenRequest` enum, not `ApiScopes`.
- **Cost and time.** Retries run after every first attempt so an early expensive scenario cannot starve a later one's first try; an attempt with no reported cost counts its cap; a wall time limit keeps the upload inside the job limit.
- **Gate edges.** The gate pins `workflow_dispatch` on `main`, a `success` conclusion and the newest completed run, and the artifact name carries the run attempt so a re run job never clashes.
- **Redaction.** The raw stream is never uploaded, stream lines are parsed before their strings are redacted (a regular expression over JSON text can break it), and the shared cases cover letters outside ASCII next to a token.

Also weighed and not taken: calling the C# `CredentialPatterns` through a small .NET command instead of porting it (the job builds .NET anyway). The port with shared cases keeps the runner free of a .NET process per file and is pinned just as hard. `WebFetch` and `WebSearch` stay off so a run does not depend on what a web page says that day; the agent learns only from the installed skills and the MCP server, which is what a release ships.

## References

**Project sources**:
- `docs/design/spec.md`, the skills section: the eval harness promise.
- Spec 0078 (skills pack), spec 0079 (project init), spec 0020 (SDK test server), spec 0040 (alpha gate's runner and redaction), spec 0065 (`CredentialPatterns`), spec 0029 and 0077 (release workflow and its secret rule), spec 0048 (drift test by shared protocol).

**Practices & standards**:
- Pass at k for nondeterministic evaluations; deterministic graders over agent output.
- Least privilege CI: environment scoped secrets, no `pull_request_target` with untrusted checkout, read only tokens.
