# 0059. Local dev stack: rationale

## Context

The design spec promises `orvano dev`: "a full local Orvano in Docker with dev defaults: no HTTPS, a fake SMTP inbox at `/mail`, seeded admin", the safe place for people and agents to experiment (scope feature 68, M6). Today a developer who wants a local Orvano has two paths, both made for someone else: the Aspire AppHost (needs a clone and .NET, made for contributors) and the self hoster Compose bundle (needs a domain or `localhost` with Caddy's local certificate authority, hand made secrets, a setup token copied from the logs, SMTP settings typed in, and a project made in the console). Neither is one command, and neither gives an agent a scriptable start.

The stack itself is settled: `deploy/compose.yaml` runs Caddy, `orvano`, `orvano-executor`, `docker-socket-proxy` and Postgres, and grows with every feature (feature 55 adds the runtime registry and the functions volume in parallel with this one). The release pipeline (spec 0029) ships that file with images tagged by version, and the CLI (spec 0031) is a Native AOT binary that references `Orvano.Wire` only and follows fixed rules for output, exit codes and non interactive use.

Forces: the local stack must not drift from what production runs, must never weaken a production file, must bind only to the developer's own machine, must make no fixed password, must coexist on one Docker daemon with a self hosted stack, the Compose smoke test and other dev stacks, and must keep working as later features add services. Until v1.0 each schema keeps one baseline migration that is regenerated on change (spec 0010), so data made by one version may not start under the next.

## Options considered

### Option 1: A separate, complete dev Compose file

A second file `deploy/compose.dev.yaml` that defines the whole stack again with dev values, embedded in the CLI.

**Pros**:
- Needs no Compose merge features; any Compose v2 works.
- The dev file reads on its own.

**Cons**:
- Two copies of every service, setting, network and socket proxy flag; each feature must change both, and the proxy allowlist is meant to live in one place (`deploy/AGENTS.md`).
- Drift is likely and silent: the dev stack would test something production does not run.

### Option 2: The release's own `compose.yaml` plus a dev layer, both embedded (chosen)

The CLI embeds `deploy/compose.yaml` byte for byte and a small `deploy/dev/compose.dev.yaml` that changes only what dev needs (`!override` for Caddy's ports, a dev Caddyfile, Mailpit, the local dev label, the executor's instance and pool).

**Pros**:
- Every production setting and later feature reaches the dev stack automatically.
- The dev layer is about thirty lines and easy to review; tests compare the embedded copy with the repo and keep dev values out of production files.
- Pinned with the binary: one CLI version, one set of files, one image tag.

**Cons**:
- Needs Compose 2.24.4 or newer for `!override` (released early 2024; Docker Desktop has shipped newer for a long time).
- Merge rules (lists append, volumes merge by target) must be understood; the smoke test renders the merge to catch a mistake.

### Option 3: Fetch the files from the GitHub release at run time

`orvano dev` downloads the deploy bundle of its own version and a dev layer from the release.

**Pros**:
- A dev layer fix could ship without a new binary.

**Cons**:
- Needs the network on every first start, which breaks the offline promise, and a checksum chain to trust.
- A development build of the CLI has no release to fetch.

### Option 4: No Docker; download and run the binaries directly

Run `orvano`, the executor and an embedded Postgres as native processes.

**Pros**:
- No Docker dependency.

**Cons**:
- The function sandbox needs Docker anyway (spec 0053), so "full Orvano" still needs it.
- A second way to run Orvano that production never uses; Postgres and Caddy per platform is a large build.

## Rationale

Option 2 keeps one source of truth. The production file is the stack; the dev layer is a short list of differences that a reviewer can read in a minute, and the two tests (equality of the embedded copy, no dev values in production files) plus the smoke test's rendered merge make drift and leaks fail loudly. Option 1's duplication would rot with every feature, and Option 3 gives up offline use and dev builds for little gain. Option 4 cannot run functions.

Seeding through the public API, rather than a hidden server switch, keeps the server free of a "dev mode" that could weaken production: the CLI does exactly what a person does in the console (claim with the setup token, approve a CLI login, save SMTP settings, create a project). The only server change is a label, `Api:LocalDev`, read by one anonymous endpoint, so even a misconfigured production server gains nothing but a badge.

### Design questions answered (the interview, answered by the building session with its recommendation)

These were settled without the engineer, as the parent session asked; each records the pick, why, and the runner up.

1. **How does the stack ship?** Embedded in the binary (pinned, offline, works for dev builds). Runner up: fetched from the release.
2. **How is it pinned?** Image tag = the CLI's version; `--image-tag` overrides for dev builds and for trying another release. The tag the data was made with is recorded, and a different tag is refused until reset, because baselines change before v1.0. Runner up: allow upgrades and hope the baselines match (they do not).
3. **One file or a layer?** A layer on the production file (Option 2).
4. **How is the admin made, and its password?** The CLI claims the instance through `POST /v1/setup/claim` with a setup token it generated, as a fixed email `admin@orvano.localhost` (overridable) and a random 120 bit password. The password is written to an owner only `state.json` before the claim, printed once, and shown again only with `status --show-password`. Never a fixed default password. Runner up: a server side seed switch (rejected: a production risk).
5. **How is the CLI signed in?** Through the normal device code flow, approved by the CLI itself with the claim's session, then that session is signed out. The token is saved like any CLI login. Runner up: give the CLI the console cookie (rejected: the CLI only takes `orl_` or `ora_` tokens).
6. **Does it set `default_url`?** Only when none is saved, so a fresh machine just works and an existing setup pointing at a real server is never changed.
7. **Is a project made, and is the folder linked?** A project named `local` is made; the folder is linked only with `--link`, since `orvano dev` may run from any folder (often the home folder). Runner up: link automatically (rejected: surprising writes).
8. **Where does the inbox live?** Mailpit as a service of the dev layer, behind Caddy at `/mail` (Mailpit's own web root setting), so one port serves the console, the API and the inbox. The instance SMTP settings point at it. The image tag matches the smoke test's and the AppHost's.
9. **Which port, and on which address?** `127.0.0.1:7480` by default (`--port`), never `0.0.0.0`; nothing else is published. 7480 avoids the common 3000, 5000, 8000 and 8080 and Supabase's 54321. `localhost` in the URL, because browsers treat it as a secure context, which the `__Host-` session cookie needs.
10. **HTTPS?** None: `auto_https off`. The server already allows HTTP on loopback (spec 0024's public URL rule, the claim's HTTPS guard).
11. **Persistence and reset?** Named volumes of the Compose project; `stop` keeps them, `reset` removes them with a confirmation (`--yes` without a terminal).
12. **Which subcommands?** `up` (also bare `dev`), `stop`, `status`, `logs`, `reset`. No `restart` (stop then up) and no `open` (the summary prints the links).
13. **How do the executor, runtime images and the functions folder fit?** The executor, the socket proxy and (with feature 55) the functions volume come unchanged from `compose.yaml`. The dev layer gives the executor its own instance name `dev<name>` and each stack its own pool from `10.214.0.0/16` to `10.245.0.0/16`, because the executor removes every sandbox object of its own instance at start (spec 0053, AC-11) and two executors with the default name `main` on one daemon would remove each other's. `--runtime-registry` passes `ORVANO_RUNTIME_REGISTRY` for locally built runtime images; released CLIs pull the runtime images of their own version from GHCR, as production does.
14. **More than one dev stack?** Yes, by `--name`; each has its own Compose project, state folder, executor instance, pool and port.
15. **What does the console show?** A "Local dev" badge with a link to the inbox, driven by `local_dev` on `GET /v1/setup`, so nobody mistakes a local console for production. Runner up: Caddy answering a marker file (rejected: a hidden second channel, and a production 404 on every load).
16. **Webhooks to the developer's machine?** Not in this feature: the outbound guard is a security rule (spec 0057) and widening it needs its own spec; recorded as a follow-up.
17. **Test tier?** Beta: the seeded admin and the published port are security relevant, so loopback binding, random secrets and file modes get explicit tests.

### Cross check

The drafted spec was cross checked on another model (Sonnet) for decision completeness against the server code. Every finding was applied:

- The production files test checked for any `127.0.0.1`, which the health checks hold; it now checks published ports and dev only names (AC-12).
- Caddy answered any `Host`, so a page could rebind its name to `127.0.0.1` and read the inbox's sign in links; it now answers only loopback names (AC-9).
- Compose lets exported variables beat `--env-file`, so a developer's production `POSTGRES_PASSWORD` or `ORVANO_VERSION` could leak into the dev stack; the child environment is scrubbed and the seed ignores `ORVANO_URL` and `ORVANO_TOKEN` (AC-2a).
- The `Origin`, cookie and CSRF handling of the seed were not named; they are now (AC-5, AC-6), including why there is no cookie jar.
- A crash between the claim and recording it would leave the next run on `409`; the CLI now signs in with the stored password instead (AC-5). A readiness wait covers the `503` right after start.
- A deleted state folder with volumes left would make new secrets the old data refuses; that is now `cli.dev_state_lost` (AC-4).
- Every dev stack shared one sandbox pool; each now gets its own (AC-11).
- The password and setup token alphabets, the refused password sign in (`cli.dev_login_failed`), the "port held by this stack" test, the image check and build command, the `status` exit rule, Windows containers, the project name match over every page, the client name cut, the exchange retry, `up` recreating changed services, both forms of `compose ps` JSON and the once shown password are all named now.
- Two behaviors of Docker the spec relies on (Compose leaves containers running when `up --wait` is interrupted; Mailpit's `readyz` honors its web root) are checked in `verify.md` rather than assumed.

## References

**Project sources**:
- `docs/design/spec.md`, the `orvano dev` row and "Local dev (users)"
- spec 0002 (Compose skeleton), 0010 (claim and setup token), 0017 (SMTP), 0024 (public URL and HTTP on loopback), 0029 (release bundle and image tags), 0031 (CLI rules), 0053 (executor instance and cleanup), 0055 (runtime registry, functions volume)
- `deploy/AGENTS.md`, `cli/AGENTS.md`, `deploy/smoke-test.sh`, `tools/alpha-gate/server-up.sh`

**Practices & standards**:
- Compose merge rules and `!override` (Compose 2.24.4)
- Secure contexts: browsers treat `http://localhost` as potentially trustworthy
