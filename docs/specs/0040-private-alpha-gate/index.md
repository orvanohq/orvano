# 0040. Private alpha gate: a repeatable gate run that brings a tagged release up on a fresh server, runs the typed todo sample against it from the published packages, and has an agent add a column over MCP

**Date**: 2026-12-09
**Status**: Accepted

## Summary

This spec closes Phase 1. It defines exactly what "a todo app on a fresh server" means and turns it into a gate run anyone can repeat: one script brings a tagged release up on a brand new Linux server from the release bundle alone, and a second script, run from your own machine, claims that server, creates a project, builds the todo table with the released command line tool, runs the Next.js sample's typed todo page against it from the published `orvano` npm package, and has an agent add a column through MCP (the protocol coding agents use to call tools). Each run writes a report, and the run that passes is committed. What the alpha does not do yet is written on a public docs page, so testers know before they start.

## Requirements

**User stories**:
- As the maintainer, I want one repeatable run that proves a released Orvano works end to end on a server nobody has touched, so that I can invite private alpha testers with confidence.
- As a private alpha tester, I want the exact path I will follow (download the bundle, start it, claim it, use the CLI, the SDK and an agent) to be the path that was tested, so that my first hour works.
- As a coding agent, I want to change the schema through the server's MCP tools with only an agent token, so that I can build on Orvano without a person clicking for me.
- As a tester, I want the known gaps written where I will read them, so that I do not report missing features as bugs.

**Acceptance criteria**:

*The fresh server and the release*

- **AC-1**: A **fresh server** is a newly created Linux machine: Ubuntu 24.04 LTS, at least 2 vCPU, 4 GB memory and 40 GB disk, with Docker Engine and the Compose v2 plugin from Docker's own apt repository and nothing else installed or configured, ports 22, 80 and 443 open, and a DNS name (an `A` record, plus `AAAA` when the machine has IPv6) made for this run and pointing only at it. It has never run Orvano. The netcup VPS that runs the Orvano test instance and Appwrite is never the fresh server. *Amended 2026-12-28*: Appwrite is gone from that VPS, and the maintainer chose to wipe it and use it (Debian 13). A wiped server counts when no Orvano container, volume, network, image, folder or command is left on it and the report says so, because the release run's `Gate app` job passes the same steps on a new Ubuntu machine for every tag.
- **AC-2**: The gate runs a **tagged release** that contains every Phase 1 feature: `v0.3.0-alpha.3` or a later `0.3.0-alpha.N`, tagged on `main` after this feature merges and published by the release workflow (spec 0029), with both GHCR packages public so the server pulls with no login. `v0.3.0-alpha.2` is not eligible, because it predates the rows API for agents, typed models, the CLI `types` command and MCP. A gate run names its version, and the report records the image digests the server pulled.
- **AC-3**: `tools/alpha-gate/server-up.sh <version> --domain <name>` runs on the fresh server as a user in the `docker` group and does only what [Install a release](https://orvano.dev/docs/start/install-a-release/) says:
  1. checks that `docker`, `docker compose` (v2), `curl`, `openssl` and `sha256sum` (or `shasum`) exist, and for a real domain that it resolves (`getent hosts`) and that ports 80 and 443 are free (on `http://localhost` only port 80, the one port published there, spec 0102);
  2. downloads `orvano-deploy-<version>.tar.gz` and `SHA256SUMS` from the GitHub Release (`https://github.com/orvanohq/orvano/releases/download/v<version>/`), checks the archive against the sums and stops on a mismatch before writing anything;
  3. unpacks it with `--strip-components=1` into `--dir` (default `~/orvano`), refusing a folder that already holds a `.env`;
  4. copies `.env.example` to `.env` (mode `600`) and appends `POSTGRES_PASSWORD` (`openssl rand -hex 32`), `ORVANO_MASTER_KEY` (`openssl rand -base64 32`), `ORVANO_SETUP_TOKEN` (`openssl rand -hex 16 | tr a-f A-F`, the recipe `.env.example` gives) and `ORVANO_DOMAIN`; for `--domain http://localhost` it also appends `ORVANO_PUBLIC_URL=http://localhost`;
  5. runs `docker compose -p <project name> up -d --wait`;
  6. polls `<scheme>://<domain>/healthz` every 5 seconds for up to 180 seconds (Let's Encrypt may still be issuing) until it answers `200`, with a publicly trusted certificate for a real domain (no `-k`);
  7. writes `digests.txt` in `--dir` (each image's repo digest from `docker image inspect`) and prints it, then prints the setup token once, and nothing else secret.

  `--bundle <file>` takes a local archive instead of the download (local mode, AC-12). `--domain http://localhost` serves plain HTTP on port 80 and is the only plain HTTP domain accepted. `--project-name` (default `orvano`) is passed as `-p` to every compose call. `--reset` runs `docker compose -p <name> down -v` in `--dir` and removes the folder, so a failed live run can start again on the same machine with no trace of the last one (the run then counts as fresh, since no volume survives). It exits non zero with one line naming the failed step. The bundle's defaults apply in every mode: rate limits, auth limits and the breached password check stay on.

*The gate run*

- **AC-4**: `node tools/alpha-gate/src/gate.ts run --url <url> --version <version> [--cli <path>] [--sdk <version or .tgz>] [--digests <file>] [--out <dir>]`, with the setup token in the environment variable `ORVANO_GATE_SETUP_TOKEN` (never an argument), runs every step below in order from the maintainer's machine, from a clean checkout of the release tag after `pnpm install`, stops at the first failure, and writes `report.md` and `report.json` into `--out` (default `alpha-gate-<version>-<UTC timestamp>/` in the working folder, git ignored). Each step in the report has its name, `passed`, `failed` or `skipped`, its duration, and on failure the command or request that failed with its answer (secrets redacted). Generated credentials (admin password, CLI token, agent tokens) go to `secrets.json` (mode `600`) in `--out`, never to stdout or the report. The `--url` must be `https://`, or exactly `http://localhost` (AC-12); any other `http://` URL is refused before any request. It needs Node 26, npm, git, and network access to the server, GitHub and the npm registry (local mode also needs pnpm, .NET 10 and Docker). After a failure the server is reset with `server-up.sh --reset` and set up again, and the run starts over.
- **AC-5**: **Fresh and healthy**: `GET /healthz` and `GET /readyz` answer `200`; `GET /v1/setup` answers `{"claimed":false}`, which proves no admin ever existed. A claimed instance stops the run with "this server is not fresh: reset it with server-up.sh --reset".
- **AC-6**: **Claim and set up**: `POST /v1/setup/claim` with the setup token, `organization_name` "Alpha gate", name "Alpha gate", email `gate-admin@gate.example.com` and a generated 32 character password answers `201` and the `__Host-orvano_session` cookie; `GET /v1/account/session` gives the `csrf_token`. Every cookie call after it sends the cookie, `Orvano-Csrf` and `Origin` equal to the `--url` origin. The run creates the project `todo` (`POST /v1/projects`) and a `web` platform for the origin `http://app.localhost` (any port, `POST /v1/platforms` with `Orvano-Project`).
- **AC-7**: **The released CLI**: without `--cli`, the run downloads `orvano-cli-<version>-<rid>.tar.gz` (`.zip` on Windows) from the GitHub Release, with `<rid>` from `process.platform` and `process.arch` (`darwin`→`osx`, `linux`→`linux`, `win32`→`win`; `arm64`→`arm64`, `x64`→`x64`), checks it against `SHA256SUMS`, unpacks it and uses `orvano-cli-<version>-<rid>/orvano` (`orvano.exe`). `orvano --version` must print `<version>`. Every CLI call runs with `ORVANO_CONFIG_DIR=<out>/cli-config` (so the maintainer's own CLI sign in is never touched), `ORVANO_URL=<url>` and `--no-input`. The CLI token is minted over HTTP as the SDK test server does (`POST /v1/account/cli_logins`, `POST /v1/account/cli_logins/{user_code}/approve` with the admin cookie, `POST /v1/account/cli_logins/exchange`, giving `orl_…`), then `orvano login --token -` reads it from stdin; the browser approval path is covered by spec 0031's tests. `orvano link --project <id>` runs in the copied app folder (AC-9), writing `.orvano/link.json` there, and every later CLI call runs from that folder.
- **AC-8**: **One table with owner permissions, by migration file**: the Next.js sample carries `examples/next/orvano/migrations/20261209000000_notes.json`, the CLI's file shape `{"operations": [...]}` holding the four operations the SDK test server applies, in its order: `create_table` `notes`; `add_column` `title` `text` required; `add_column` `done` `boolean` default `false`; `set_rules` with read, update and delete `["owner"]` and create `["users"]`. `orvano migrate up --yes` applies it (the rules plan is applied by a person's CLI token, which may apply rules; an agent may not) and `orvano migrate status --json` lists it applied. `orvano types --lang ts --out orvano-types.ts` then writes a file equal, after its first line, to the committed `examples/next/orvano-types.ts`: typed models from the fresh server match the ones the sample is built with.
- **AC-9**: **The todo app from the published package**: the run copies `examples/next` (git tracked files only, `git ls-files`) to `<out>/todo`, outside any workspace, and edits only the copy: the `orvano` dependency becomes the published `<version>` from npm (or `--sdk`: a version, or a local `.tgz` in local mode); `transpilePackages` is removed from `next.config.ts`; the Playwright `webServer.command` becomes `npm run build && npm run start -- -H 127.0.0.1 -p 3100`. `npm install` must succeed with no workspace link, then `npx playwright install chromium`. It writes `<out>/server.json` (`url`, `project`; no `mailpit_url`), checks port 3100 is free, and runs `npx playwright test --grep @gate --workers=2` with `ORVANO_TEST_SERVER=<out>/server.json`, `CI` unset (no retries, so a flaky step fails the gate). Playwright builds the app against the server and runs the tests tagged `@gate`, each of which must pass:
  1. "password sign up lands on /account with cookies no page can read and no refresh token in any answer"
  2. "sign out clears both cookies and /account then sends you to sign in"
  3. "a wrong password shows the error from Orvano"
  4. "every page passes axe"
  5. "the typed notes page lists, adds, toggles and deletes the user's own notes (spec 0036, AC-16)"
  6. new: "another user sees none of your notes (owner rule)": user A adds a note, user B signs up in a fresh context and sees "No notes yet."

  One run signs up at most 10 users, inside the bundle's limit of 20 password sign ups per address per hour (spec 0026); anonymous API calls stay under 120 per minute per address.
- **AC-10**: **An agent adds a column through MCP**: the run issues an agent token as the admin (`POST /v1/agent_tokens` with `Orvano-Project`, `{ "name": "gate-agent", "scopes": ["database.read", "database.write"], "expires_in_seconds": 3600 }`, `201`, keeping its `agt_` id), then, with the official MCP TypeScript SDK client over Streamable HTTP at `<url>/mcp` with `Authorization: Bearer <token>`: `initialize` answers the server `orvano`; `tools/list` includes `plan_migration`, `apply_migration`, `describe_schema` and `get_project_overview`; `get_project_overview` shows the table `notes`; `plan_migration` with `{ "description": "add_priority", "operations": [{ "type": "add_column", "table": "notes", "column": "priority", "column_type": "enum", "values": ["low", "normal", "high"], "default": "normal" }], "dry_run": true }` answers a dry run envelope and stores nothing, then the same without `dry_run` answers a plan with `destructive: false` and its `mig_` id; `apply_migration` with that id succeeds; `describe_schema` lists `priority` on `notes`. As the admin, `GET /v1/audit_events?action=migration.applied&actor_type=agent&actor_id=<agt id>` holds exactly one event, naming `gate-agent`. The token is revoked at the end of the step (`DELETE /v1/agent_tokens/{id}`, `204`).
- **AC-11**: **The change reaches the types**: after AC-10, `orvano types --lang ts --out orvano-types.ts` writes a row type for `notes` with `priority: "low" | "normal" | "high" | null`, the copied app's `npm run typecheck` and `npm run build` still pass with it, and test 5 of AC-9 passes again against the changed table.

*Local proof, the agent run and the record*

- **AC-12**: **Local mode** proves the run before any tag, with the same bundle files and defaults as a live run except plain HTTP on `localhost`. `tools/alpha-gate/local.sh up` checks ports 80 and 3100 are free, then builds into a scratch folder outside the checkout: both images from the checkout (`docker compose -f deploy/compose.yaml -f deploy/compose.build.yaml build` with `ORVANO_VERSION=0.3.0-gate.local`, which tags `ghcr.io/orvanohq/orvano:0.3.0-gate.local` and `...orvano-executor:0.3.0-gate.local` locally); the bundle with `release-bundle.sh`; the npm `.tgz` with `pnpm --filter orvano build`, `release-stamp.sh` and `pnpm pack`; and the CLI with `dotnet publish cli/Orvano.Cli -c Release -r <host rid> -p:Version=0.3.0-gate.local`. It then runs `server-up.sh 0.3.0-gate.local --bundle <archive> --domain http://localhost --project-name orvano-gate --dir <scratch>/server` and prints the `gate.ts run` line with `--url http://localhost`, `--cli`, `--sdk`, `--digests` and the token variable. `local.sh down` runs `server-up.sh --reset` for that project and removes the scratch folder and the two local image tags. The CLI accepts plain HTTP only for loopback addresses (`InstanceUrl`), which matches.
- **AC-13**: **A coding agent drives MCP itself**: `node tools/alpha-gate/src/gate.ts mcp --url <url> list|call <tool> [<json arguments>]`, with the agent token in `ORVANO_AGENT_TOKEN`, is a thin MCP client (the same SDK client as AC-10) that prints each answer as JSON, so a coding agent in a terminal can read the tools and decide its own calls. Each counted gate run is accompanied by one such run: a coding agent, given only the URL, a fresh agent token (`database.read`, `database.write`, issued and later revoked by the maintainer in the console or with `gate.ts token issue|revoke`) and the goal "add an optional due date to the notes table", discovers the tools, plans and applies the change itself, and the report records the agent and model, its goal, each call and its result. Connecting an editor's MCP client (`claude mcp add --transport http …`) is an equal alternative, recorded the same way.
- **AC-14**: **Known gaps** are written on a docs page, `docs/start/known-gaps` ("Known gaps in the alpha"), linked from the docs home and from [Install a release](https://orvano.dev/docs/start/install-a-release/): what Phase 1 does not have yet (with the feature that brings each), what is rough (unsigned CLI binaries, no install script, no upgrade or backup command, no stable API promise, one server only), and every problem the gate runs found that is not fixed, each with its issue link. The page is in the sidebar under "Start here" and `website/tests/docs.spec.ts` lists it.
- **AC-15**: **The record**: each gate run that counts is committed as `docs/reviews/<date>-gate-private-alpha-<local|live>.md` (the `report.md` plus the agent transcript of AC-13, with no secret). The gate **passes** only when a live run (AC-1, AC-2) passes every step of AC-5 to AC-11, its agent run (AC-13) succeeds, and the known gaps page (AC-14) is published; then scope row 41 is marked done. Until then the row stays in progress with the missing step named.

## Decision

**Chosen option**: Option 2: a scripted gate run against a release, from the published artifacts, with the Next.js sample as the todo app.

The gate is two scripts and a record: `server-up.sh` brings a tagged release up on a new VPS from the bundle alone, `gate.ts` drives everything a tester would do from their own machine using only published artifacts (CLI from the GitHub Release, `orvano` from npm, images from GHCR), and the passing run's report is committed beside a public known gaps page.

**Implementation skills**: `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`) · `caddy-reverse-proxy` (`dimdasci/vps-setup`, `.claude/skills/caddy-reverse-proxy/`) · `playwright-best-practices` (`.claude/skills/playwright-best-practices/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

**Data model sketch**: no platform schema change. The gate creates, on the fresh server only, the project table `notes` through the committed migration file (AC-8):

| Column | Type | Required | Default | Notes |
|---|---|---|---|---|
| `id`, `created_at`, `updated_at`, `owner_id` | system | yes (`owner_id` nullable) | set by Orvano | `owner_id` is the signed in user on insert (spec 0032) |
| `title` | `text` | yes | none | |
| `done` | `boolean` | no | `false` | |
| `priority` | `enum` (`low`, `normal`, `high`) | no | `normal` | added by the agent in AC-10 |

Rules (spec 0030): `read`, `update` and `delete` allow `owner`; `create` allows `users` (any signed in user).

**State transitions**: a gate run moves through `preflight → claim → project → cli → migrate → types → app → mcp → types_after → app_after → report`; any failed step ends the run as `failed` with that step named. A server is fresh only before `claim`; a second run against the same server stops at `preflight`.

**API surface** (all existing; the gate adds no endpoint):

| Step | Call | Auth | Expected |
|---|---|---|---|
| Fresh | `GET /healthz`, `GET /readyz`, `GET /v1/setup` | none | `200`, `200`, `{"claimed":false}` |
| Claim | `POST /v1/setup/claim` (`setup_token`, `organization_name`, `name`, `email`, `password`) | setup token + `Origin` | `201`, `__Host-orvano_session` cookie |
| Session | `GET /v1/account/session` | cookie | `200`, `csrf_token` |
| Project | `POST /v1/projects`, `POST /v1/platforms` | cookie + `Orvano-Csrf` + `Origin` | `201`, `201` |
| CLI login | `POST /v1/account/cli_logins`, `.../{user_code}/approve`, `.../exchange` | none, cookie, none | `200` each, `orl_` token |
| Migrate, types | `orvano migrate up`, `migrate status`, `types --lang ts` | CLI token | exit `0` |
| App | the sample's Server Actions through `orvano/next` | end user sessions | the `@gate` tests pass |
| Agent token | `POST /v1/agent_tokens`, later `DELETE /v1/agent_tokens/{id}` | cookie + CSRF + `Origin` + `Orvano-Project` | `201`, `204` |
| MCP | `POST /mcp` (`initialize`, `tools/list`, `tools/call`) | `Bearer ora_…` | as AC-10 |
| Audit | `GET /v1/audit_events?action=migration.applied&actor_type=agent&actor_id=<agt>` | cookie (admin) | one event naming `gate-agent` |

**Value sourcing**:

| Action | Value | Source |
|---|---|---|
| `server-up.sh` | version, domain | its arguments |
| `server-up.sh` | `POSTGRES_PASSWORD`, `ORVANO_MASTER_KEY`, `ORVANO_SETUP_TOKEN` | generated on the server (`openssl rand`), written to `.env` only |
| `server-up.sh` | image digests | `docker image inspect --format '{{index .RepoDigests 0}}'` after `up`, written to `digests.txt` |
| `gate.ts run` | server URL, version | arguments |
| `gate.ts run` | setup token | `ORVANO_GATE_SETUP_TOKEN` (printed once by `server-up.sh`) |
| `gate.ts run` | `Origin` for cookie calls | the origin of `--url` |
| `gate.ts run` | admin email, organization name | fixed: `gate-admin@gate.example.com`, "Alpha gate" |
| `gate.ts run` | admin password, end user emails and passwords | generated per run (`crypto.randomBytes`); end users by the Playwright tests (`@example.com` addresses, as today) |
| `gate.ts run` | CLI binary | GitHub Release `orvano-cli-<version>-<rid>.tar.gz` (`.zip` on Windows), rid from `process.platform`/`process.arch` (AC-7), or `--cli` |
| `gate.ts run` | CLI token | minted over HTTP (start, approve with the admin cookie, exchange) |
| `gate.ts run` | `orvano` package | npm `orvano@<version>`, or `--sdk` |
| `gate.ts run` | the table's definition | `examples/next/orvano/migrations/20261209000000_notes.json` |
| `gate.ts run` | expected types | `examples/next/orvano-types.ts` after line 1 |
| `gate.ts run` | the column the agent adds | fixed in AC-10 (`priority` enum) |
| `gate.ts mcp` | the agent's calls | chosen by the agent at run time (AC-13) |
| report | step results, durations | measured by the run |
| report | digests | `--digests <file>` (the server's `digests.txt`); "not given" otherwise |
| `gate.ts token issue` | agent token for AC-13 | `POST /v1/agent_tokens` with the admin session from `secrets.json` |

**Key invariants**:
- The gate never builds anything on the fresh server and never uses the repo's workspace packages in live mode: only the bundle, GHCR images, the GitHub Release CLI and the npm package.
- The gate adds no endpoint, no setting and no code path to Orvano; it only calls what a tester can call.
- No secret reaches stdout, the report or git: setup token printed once by `server-up.sh`; everything else in `secrets.json` (mode `600`) under `--out`, which `.gitignore` covers (`alpha-gate-*/`).
- The committed sample is not changed for the gate: the copy in `--out` is edited, never `examples/next`.
- `@gate` tests need nothing beyond an Orvano URL and project: no Mailpit, no server key.
- The CLI in the gate never reads or writes the maintainer's own CLI config (`ORVANO_CONFIG_DIR` under `--out`).

**Security model**: the gate holds the instance admin's credentials for its own throwaway server only. The agent token has `database.read` and `database.write`, no `admin`, a one hour life, and is revoked at the end of AC-10; the AC-13 agent token is issued the same way and revoked after. The fresh server keeps the bundle's network split (only Caddy publishes ports). After a live run the maintainer either destroys the server or rotates the admin password before giving anyone access.

**Configuration required**: none in Orvano. Script inputs only:
- `ORVANO_GATE_SETUP_TOKEN`: the setup token `server-up.sh` printed, read by `gate.ts run`
- `ORVANO_AGENT_TOKEN`: the agent token `gate.ts mcp` uses (AC-13)
- options: `--url`, `--version`, `--cli`, `--sdk`, `--digests`, `--out` (`gate.ts`); `--domain`, `--bundle`, `--dir`, `--project-name`, `--reset` (`server-up.sh`)

**Critical test scenarios**:
- Happy path: local mode `local.sh up`, then `gate.ts run` passes every step, then `local.sh down` leaves no container or volume, verifies **AC-3** to **AC-12**
- Live: a fresh VPS with `v0.3.0-alpha.3` passes every step, verifies **AC-1**, **AC-2**, **AC-15**
- Reset: after a failed run, `server-up.sh --reset` and a new `server-up.sh` give a server that passes preflight again, verifies **AC-3**, **AC-5**
- Not fresh: a second `gate.ts run` against the same server stops at preflight with "this server is not fresh", verifies **AC-5**
- Limits on: the `@gate` tests pass with the bundle's rate limits, auth limits and breached password check on, verifies **AC-3**, **AC-9**
- Owner rule: the second user sees none of the first user's notes, verifies **AC-9**
- Agent limits: the agent token without `admin` can add a column (non destructive) and the audit row names the agent, verifies **AC-10**
- Bad bundle: `server-up.sh` with a bundle whose sum does not match stops before writing `.env`, verifies **AC-3**
- Plain HTTP refusal: `gate.ts run --url http://example.com` is refused, verifies **AC-12**

## Build plan

Tracer Bullet: the thinnest whole run first (local stack, claim, CLI, migrate, types, app, MCP, report), proven locally end to end, then the tag and the live run.

1. `examples/next`: the migration file, `@gate` tags on the five named tests, the new owner isolation test, and `tests/server.ts` with `mailpit_url` optional in its type (the magic link test skips without it), satisfies **AC-8**, **AC-9**
2. `tools/alpha-gate/` as a private workspace package `@orvano/alpha-gate` (Node 26 TypeScript run directly, strict, ESLint and Prettier, `@modelcontextprotocol/sdk`): `gate.ts run` with every step, the report writer, `gate.ts mcp` and `gate.ts token issue|revoke`, satisfies **AC-4** to **AC-11**, **AC-13**
3. `tools/alpha-gate/server-up.sh` and `local.sh`, shellcheck clean, satisfies **AC-3**, **AC-12**
4. Wiring: `.gitignore` (`alpha-gate-*/`), `ci-changes.sh` (the package into the `web` job's lint and typecheck; the shell scripts into `release-check`'s shellcheck), the `orvano` image's install layer copies the new `package.json`, satisfies **AC-4**
5. Unit tests for the runner's pure parts (argument checks, URL refusal, the copy and package rewrite, the types comparison, report redaction) with `node --test`, satisfies **AC-4**, **AC-9**, **AC-12**
6. Local proof: `local.sh up`, `gate.ts run`, the AC-13 agent run by a coding agent, `local.sh down`; commit `docs/reviews/<date>-gate-private-alpha-local.md`; fix what it finds, satisfies **AC-5** to **AC-13**, **AC-15**
7. The known gaps page, its links, the sidebar and `website/tests/docs.spec.ts`, plus `tools/alpha-gate/README.md` (the checklist) and a line in `RELEASING.md`, satisfies **AC-14**
8. After merge, with the maintainer's approval: tag `v0.3.0-alpha.3` and approve the release; create the fresh server and its DNS name; run `server-up.sh` there and `gate.ts run` plus the agent run from the maintainer's machine; commit the live report; mark scope row 41 done, satisfies **AC-1**, **AC-2**, **AC-15**

## Consequences

**Positive**:
- Phase 1 ends on evidence a tester can reproduce: the exact published artifacts, on a machine nobody prepared.
- The gate runner stays useful: every later alpha release can run it again in a few minutes, and the agent build test (feature 80) can start from its MCP client.
- The SDK test server, the sample and the gate share one table definition, and the types check catches drift between them.

**Negative / tradeoffs**:
- The live run needs a paid VPS and a DNS change, and a person to approve the tag, the release and the server; it cannot run in CI.
- The gate is not in CI, so it can rot between releases; the unit tests and lint keep the runner honest, and running it is part of each alpha release from now on (`RELEASING.md`).
- `@gate` tags tie the sample's tests to the gate; a test that starts needing Mailpit must lose its tag.
- The local mode serves plain HTTP on `localhost` because the CLI has no way to trust Caddy's local authority; HTTPS is proven by the smoke test and by the live run.

**Neutral**:
- A new private workspace package (`@orvano/alpha-gate`), so the `orvano` image's install layer copies one more `package.json`.
- The netcup instance stays as it is (until 2026-12-28, when it was wiped for the live run, AC-1).

## Follow-up

- [ ] Run the gate in the release workflow's `Fresh server check` job on every tag (Docker on a GitHub runner, `http://localhost`), so each release proves the todo path without a person; decide at feature 100 (public beta).
- [ ] The Dart and Flutter path (`orvano_flutter` against a fresh server) is not part of this gate; the agent build test (feature 80) or the public beta (feature 100) should add a mobile step.
