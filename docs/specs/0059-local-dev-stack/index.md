# 0059. Local dev stack: `orvano dev` runs the release's own Compose file plus a small dev layer on loopback, then claims the instance, signs the CLI in, points email at a built in inbox and makes a project

**Date**: 2026-12-11
**Status**: Accepted

## Summary

`orvano dev` gives you a full Orvano on your own machine with one command. The CLI carries the release's own `compose.yaml` inside its binary and adds a small dev layer on top: plain HTTP on `127.0.0.1` only, a Mailpit inbox at `/mail`, a "Local dev" label for the console, and its own names so it never collides with another stack. On the first start it makes every secret at random, claims the instance as a new admin with a random password it shows you once, signs the CLI in, saves the email settings and creates a project, so you can work at once. `orvano dev stop`, `status`, `logs` and `reset` manage it; your data stays in Docker volumes until you reset.

## Requirements

**User stories**:
- As an app developer, I want one command that runs a complete Orvano locally so that I can build and test offline without a server.
- As an app developer, I want the emails my app sends to land in a local inbox so that I can test sign in links and codes without a mail account.
- As an app developer, I want the CLI signed in and a project ready after that command so that my next command (`orvano db migrate up`, the SDK) just works.
- As a coding agent, I want the same command to work without a terminal (`--json`, `--no-input`) so that I can set up a safe place to experiment.
- As a security minded developer, I want the local stack reachable only from my own machine and its admin password random so that nobody on my network can use it.

**Acceptance criteria** (the contract, each one checkable on its own):

*Start*
- **AC-1**: `orvano dev` (the same as `orvano dev up`) on a machine with Docker and nothing else Orvano related brings up `caddy`, `orvano`, `orvano-executor`, `docker-socket-proxy`, `postgres` and `mailpit` under the Compose project `orvano-dev-<name>` (`--name`, default `default`, matching `^[a-z][a-z0-9]{0,12}$`), waits until every service is healthy and `GET http://localhost:<port>/healthz` answers `200`, runs the seed steps (AC-4 to AC-7) and prints the summary (AC-8). It exits `0`.
- **AC-2**: Before it starts anything, `up` checks that `docker` runs, its daemon answers and runs Linux containers (`docker version --format {{.Server.Os}}` is `linux`; else `cli.docker_unavailable`, exit `9`), that `docker compose version --short` is 2.24.4 or newer (a leading `v` and a suffix such as `-desktop.1` are ignored; else `cli.docker_compose_too_old`, exit `9`, the version `!override` needs), and that the port is free unless this stack already holds it (`cli.dev_port_in_use`, exit `7`, hint `--port`). "This stack holds it" means `docker compose ps` of this project lists caddy publishing that port; otherwise the CLI tries to bind `127.0.0.1:<port>`. `--port` takes 1024 to 65535. `--email` (an account email: one `@`, 3 to 254 characters) and `--project-name` (1 to 63 characters, no control characters) are checked before any side effect (`cli.usage`). A second `up`, `stop` or `reset` of the same name while one runs answers `cli.dev_busy` (exit `7`).
- **AC-2a**: Every `docker` the CLI runs gets the CLI's environment with every variable named `ORVANO_*`, `COMPOSE_*`, `POSTGRES_*` or holding `__` removed, so an exported production setting can never reach the dev stack and Compose reads only the state folder's `.env`; `PATH`, `HOME` and `DOCKER_*` stay. The `dev` commands ignore `ORVANO_URL`, `ORVANO_TOKEN` and `ORVANO_PROJECT`: the seed talks only to `http://localhost:<port>` with the token it made.
- **AC-3**: The stack is not healthy within `--wait-timeout` (default 300 seconds) or Compose fails: `cli.dev_start_failed` (exit `1`) with the failing service names and the hint `orvano dev logs`. The stack is left as it is, so `up` again carries on from there.

*Seed (first start only; each step recorded and skipped once done)*
- **AC-4**: Secrets: on first start the CLI writes `.env` in the state folder with `POSTGRES_PASSWORD` (64 hex characters), `ORVANO_MASTER_KEY` (base64 of 32 bytes), `ORVANO_EXECUTOR_TOKEN` (base64 of 32 bytes) and `ORVANO_SETUP_TOKEN` (32 characters of `0123456789ABCDEFGHJKMNPQRSTVWXYZ`, the setup token alphabet), all from `RandomNumberGenerator` (characters picked with `GetInt32`, so no bias). No setting has a fixed or default value. The folder is mode `0700` and `.env` and `state.json` `0600` on Unix; later starts reuse them. "First start" means no `.env` and no container or volume of the Compose project. A project with containers or volumes but no `.env` or no `state.json` (the folder was deleted) answers `cli.dev_state_lost` (exit `7`, hint `orvano dev reset`) instead of making new secrets that the old data would refuse.
- **AC-5**: Admin: the CLI makes a password of 24 characters of `0123456789abcdefghjkmnpqrstvwxyz` (120 bits, `GetInt32`; it passes the console password rules: 12 to 256 characters, not the email), writes it with the email to `state.json` before it claims, waits until `GET /readyz` answers `200` (up to 120 seconds), then claims the instance (`POST /v1/setup/claim` with `Origin: http://localhost:<port>`) as `--email` (default `admin@orvano.localhost`), name `Local admin`, organization `Local dev`. The claim answers the session as the `Set-Cookie` `__Host-orvano_session`, which the CLI reads itself and sends back as a `Cookie` header (no cookie jar: .NET would not send a `Secure` cookie over `http`). It waits until `GET /v1/account/session` answers `access` `member` and `role` `admin` (up to 60 seconds). A claim answering `409` (an earlier run claimed but stopped before recording it) signs in with the stored email and password (`POST /v1/account/sessions`); if that works the claim counts as done, else `cli.dev_state_lost`. A `400` `setup.token_invalid` (the `.env` token no longer matches) is `cli.dev_state_lost` too. The password is printed in the summary of the first run that completes after making it (`state.json` records that it was shown), and again only with `orvano dev status --show-password`.
- **AC-6**: CLI login: with that session the CLI starts a CLI login (`client_name` `orvano dev on <host name>`, control characters removed and cut to 100 characters), approves it (`POST /v1/account/cli_logins/{user_code}/approve` with the cookie, `Orvano-Csrf` from the session body's `csrf_token`, and the same `Origin`), exchanges it once (an answer that it is still pending is retried every second for up to 10 seconds), saves the `orl_` token in `credentials.json` for `http://localhost:<port>`, and signs the console session out (`DELETE /v1/account/session` with cookie, CSRF and `Origin`). It sets `default_url` to that URL only when no `default_url` is saved. On every later `up`, a saved token that `GET /v1/account/session` refuses with `401` is replaced the same way after a password sign in (`POST /v1/account/sessions`) with the stored admin password, again signing that session out. A refused password sign in (the admin changed it in the console, or the account is locked) answers `cli.dev_login_failed` (exit `3`) with the hint to run `orvano login --url http://localhost:<port>` or `orvano dev reset`.
- **AC-7**: Email and project: the CLI saves the instance SMTP settings (`PATCH /v1/email/smtp`: host `mailpit`, port `1025`, security `none`, from `no-reply@orvano.localhost`, name `Orvano local`) and creates the project `--project-name` (default `local`); a `409` because the name exists takes the project with exactly that name from every page of `GET /v1/projects`. With `--link` it links the current folder to that project exactly as `orvano link` does (`.orvano/link.json` holding the local URL and the project ID).

*Output*
- **AC-8**: The summary names the URL, the console (`/console/`), the inbox (`/mail/`), the image tag, the admin email, the password (AC-5, only on the run that first shows it), the project name and ID, the linked folder if any, and the next step. `--json` prints one document: `name`, `state`, `url`, `console_url`, `mail_url`, `image_tag`, `admin` {`email`, `password` (`null` unless this run shows it)}, `project` {`id`, `name`}, `linked` (path or `null`), `created` (whether this run made the stack). Compose's own progress goes to stderr, never stdout, and with `--json` it is not printed at all (stderr stays one JSON error object on failure).

*The dev layer*
- **AC-9**: Only `caddy` publishes a port, exactly `127.0.0.1:<port>:80/tcp` (`--port`, default `7480`); Postgres, Mailpit's SMTP port and every other service publish nothing. Caddy serves plain HTTP (`auto_https off`) only to the host names `localhost`, `*.localhost`, `127.0.0.1` and `::1`; any other `Host` answers `421`, so a web page that rebinds its own name to `127.0.0.1` cannot read the inbox or call the API. `/mail` and `/mail/*` go to Mailpit (web root `/mail`) and everything else to `orvano`. `Api:PublicUrl` is `http://localhost:<port>`.
- **AC-10**: The dev layer sets `Api__LocalDev=true` on `orvano`. `GET /v1/setup` answers `{claimed, local_dev}`; `local_dev` is `Api:LocalDev` (default `false`) and changes nothing else in the server. The console reads it once and, when true, shows a "Local dev" badge in the top bar and on the sign in and setup screens, with a link to the inbox at `/mail/`; it meets WCAG AA like every screen.
- **AC-11**: The dev layer gives the executor `Executor__Sandbox__Instance=dev<name>`, and the `.env` sets `ORVANO_SANDBOX_SUBNET_POOL` (which `compose.yaml` already passes) to a pool of its own: the first of `10.214.0.0/16` to `10.245.0.0/16` that no other dev stack's `state.json` in the config folder holds, picked at first start and kept (all 32 taken: `cli.usage` naming `reset`). So its sandbox objects and networks never share names, labels or a pool with a production stack (`main`, `10.213.0.0/16`), the smoke test or another dev stack; the executor still skips any subnet that overlaps an existing Docker network (spec 0053, AC-3), and runs everything else of the executor, the socket proxy and the functions volume exactly as `compose.yaml` does. `--runtime-registry <registry>` writes `ORVANO_RUNTIME_REGISTRY` into `.env` (stored for later starts), so functions build and run locally once feature 55 lands, with no change to the dev files.
- **AC-12**: `deploy/compose.yaml`, `deploy/Caddyfile` and `deploy/.env.example` hold no dev setting: no `mailpit`, no port published on `127.0.0.1` (a `127.0.0.1` inside a health check is fine), no `Api__LocalDev`, no `/mail`, no `auto_https`, no `ORVANO_DEV_` or `ORVANO_SANDBOX_INSTANCE`. A test fails otherwise, the release bundle stays those three files, and the smoke test renders `compose.yaml` plus the dev layer with `docker compose config` and checks that caddy publishes only `127.0.0.1:<port>:80`.

*Pinning*
- **AC-13**: The binary embeds `deploy/compose.yaml`, `deploy/dev/compose.dev.yaml` and `deploy/dev/Caddyfile` at build time and writes them into the state folder on every `up` and `stop`, so the files always match the binary. The image tag is the CLI's version, or `--image-tag <tag>`. A test fails if the embedded `compose.yaml` differs from `deploy/compose.yaml`.
- **AC-14**: `state.json` records the image tag the data was made with and whether it came from the CLI version or the flag. A later `up` with another tag (an upgraded CLI, or another `--image-tag`) answers `cli.dev_version_changed` (exit `7`) naming both, with the hint to run `orvano dev reset` or pass `--image-tag <old>`; until v1.0 the baselines are regenerated, so old data cannot be upgraded in place. Before Compose runs, the CLI checks both images with `docker image inspect ghcr.io/orvanohq/orvano:<tag> ghcr.io/orvanohq/orvano-executor:<tag>`; when either is missing and the tag holds `-dev` (a development build, never published), it answers `cli.dev_images_missing` (exit `5`) with the build command from a checkout (`ORVANO_VERSION=<tag> POSTGRES_PASSWORD=unused ORVANO_EXECUTOR_TOKEN=unused docker compose -f deploy/compose.yaml -f deploy/compose.build.yaml build orvano orvano-executor`). Any other missing image is pulled by Compose (its default pull policy, `missing`). A tag never has a leading `v` (release tags are `vX.Y.Z`, images `X.Y.Z`).

*Stop, status, logs, reset*
- **AC-15**: Every `up` runs `docker compose up -d --wait --remove-orphans`, so a changed setting (a new `--port`, a new runtime registry) recreates only the services it touches; links made for an old port keep the old URL and need `orvano link` again. `orvano dev stop` runs `docker compose down` (containers and networks go, volumes stay) and removes the containers and networks labeled `orvano.instance=dev<name>`. `up` again finds the same data, admin, login and project and seeds nothing again. Stopping a stack that is not running exits `0` and says so. _Amended 2027-01-01: `stop` ends with `cli.dev_start_failed` (exit `1`), naming them, when Docker keeps sandbox containers or networks._
- **AC-16**: `orvano dev status` reports `state` (`running`, `unhealthy`, `stopped` or `not_created`), each service's state and health, the URL, inbox, image tag, admin email, project and, with `--show-password`, the password. It reads the existing state folder and asks Docker by project name only, so it works with a damaged folder. When Docker answers it exits `0` whatever the state (a report, not a check); when Docker does not, `cli.docker_unavailable`. `--json` prints one document. `docker compose ps --format json` is read both as one JSON array and as one object per line.
- **AC-17**: `orvano dev logs [service ...] [--follow] [--tail <n>]` passes through `docker compose -p orvano-dev-<name> logs` (default `--tail 200`), by project name only. A stack never made answers `cli.dev_not_created` (exit `5`). With `--json` and without `--follow` it prints `{"lines": [{"service", "text"}]}`; `--json --follow` is `cli.usage`.
- **AC-18**: `orvano dev reset` removes the stack with its volumes (`docker compose -p orvano-dev-<name> down -v --remove-orphans`, by project name only, so it works when the state folder is gone or damaged), the containers, networks and images labeled `orvano.instance=dev<name>`, the state folder, the saved CLI token for the local URL and `default_url` when it is that URL. It asks first at a terminal; without a terminal it needs `--yes`, else `cli.confirmation_required` (exit `8`). It never removes pulled images, link files in project folders or anything of another Compose project. _Amended 2027-01-01: when Docker keeps a volume or a sandbox object, `reset` stops with `cli.dev_start_failed` (exit `1`), names it and keeps the state folder and the saved token, so it can be run again; a network alone counts as a stack to remove._

*CLI rules (spec 0031)*
- **AC-19**: Every `dev` command honors `--json`, `--no-input` and non interactive mode, the fixed exit codes and the `cli.` error codes, and refuses `--url` (`cli.usage`: the local URL comes from `--port`). `--dry-run` on `up`, `stop` and `reset` checks Docker, Compose and the port, prints the plan (files, Compose command, seed steps still to do) and writes no file, starts or removes nothing and calls no API. Ctrl+C answers `cli.interrupted` (`130`) and leaves the state folder as it is; containers Compose had started stay (the check in `verify.md` confirms Compose does not stop them), so `up` again carries on.

*Docs*
- **AC-20**: `/docs/cli/local-dev/` explains `orvano dev` and its subcommands, the inbox, the seeded admin, persistence and reset, dev builds and the limits, with a TypeScript sample that compiles against the SDK and points it at the local instance. The CLI reference lists the commands and the new error codes, and the docs sidebar test counts the page.

## Decision

**Chosen option**: Option 2: the release's own Compose file plus a dev layer, both embedded in the CLI.

`orvano dev` runs `docker compose -p orvano-dev-<name> -f compose.yaml -f compose.dev.yaml --env-file .env` in a state folder the CLI writes from files embedded at build time, then seeds the instance through the public API.

**Implementation skills**: `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`) · `caddy-reverse-proxy` (`dimdasci/vps-setup`, `.claude/skills/caddy-reverse-proxy/`) · `mailpit-integration` (`Aaronontheweb/dotnet-skills`, `.claude/skills/mailpit-integration/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`)

## Feature design

**Data model sketch**: no database table. Local files only, in `<config folder>/dev/<name>/` (the config folder of spec 0031: `ORVANO_CONFIG_DIR`, `$XDG_CONFIG_HOME/orvano`, `~/.config/orvano`, `%APPDATA%\orvano`):

| File | Written | Holds |
|---|---|---|
| `compose.yaml` | every `up`, `stop` | `deploy/compose.yaml` byte for byte |
| `compose.dev.yaml` | every `up`, `stop` | `deploy/dev/compose.dev.yaml` byte for byte |
| `dev.Caddyfile` | every `up`, `stop` | `deploy/dev/Caddyfile` byte for byte |
| `.env` (`0600`) | first `up`; `ORVANO_VERSION`, `ORVANO_DEV_PORT`, `ORVANO_PUBLIC_URL` and `ORVANO_RUNTIME_REGISTRY` lines rewritten each `up` | the four secrets (AC-4), `ORVANO_VERSION` (the tag), `ORVANO_DEV_PORT`, `ORVANO_PUBLIC_URL`, `ORVANO_SANDBOX_INSTANCE`, `ORVANO_SANDBOX_SUBNET_POOL`, optional `ORVANO_RUNTIME_REGISTRY` |
| `state.json` (`0600`) | each seed step | `version` 1, `name`, `port`, `image_tag`, `image_tag_source` (`cli` or `flag`), `runtime_registry` or null, `created_at`, `sandbox_pool`, `admin` {`email`, `password`, `shown` (bool)}, `claimed` (bool), `smtp_saved` (bool), `project` {`id`, `name`} or null |
| `lock` | while a command runs | nothing; opened with no sharing (AC-2) |

Docker objects: the Compose project `orvano-dev-<name>` and its volumes `postgres-data`, `orvano-storage`, `orvano-functions` (with feature 55), `caddy-data`, `caddy-config`; the executor's sandbox objects labeled `orvano.instance=dev<name>`.

**State transitions**: `not_created` → (`up`) → `running` ↔ (`stop` / `up`) `stopped`; `running` → `unhealthy` when a service fails its check; any → (`reset`) `not_created`. Seed steps run in order and each is recorded: `admin` written → `claimed` → login saved (in `credentials.json`) → `smtp_saved` → `project`.

**The dev layer, `deploy/dev/compose.dev.yaml`**:

```yaml
services:
  caddy:
    ports: !override
      - "127.0.0.1:${ORVANO_DEV_PORT:?ORVANO_DEV_PORT is required}:80"
    volumes:
      - ./dev.Caddyfile:/etc/caddy/Caddyfile:ro   # merged by target: replaces the production Caddyfile
    depends_on:
      mailpit:
        condition: service_healthy
  orvano:
    environment:
      Api__LocalDev: "true"
  orvano-executor:
    environment:
      Executor__Sandbox__Instance: ${ORVANO_SANDBOX_INSTANCE:?ORVANO_SANDBOX_INSTANCE is required}
      # the pool comes from ORVANO_SANDBOX_SUBNET_POOL in .env, which compose.yaml already passes
  mailpit:
    image: axllent/mailpit:v1.34.1      # the tag the smoke test and the AppHost use
    restart: unless-stopped
    security_opt: [no-new-privileges:true]
    environment:
      MP_WEBROOT: mail
      MP_MAX_MESSAGES: "1000"
    networks: [edge]
    healthcheck: { test: ["CMD", "/mailpit", "readyz"], interval: 10s, timeout: 3s, retries: 5, start_period: 10s }
```

`deploy/dev/Caddyfile`: global `{ auto_https off; skip_install_trust }`, site `:80` with `encode zstd gzip`, a `421` for any host but `localhost`, `*.localhost`, `127.0.0.1` and `::1`, `redir /mail /mail/`, `handle /mail/* { reverse_proxy mailpit:8025 }`, `handle { reverse_proxy orvano:8080 }` and JSON logs to stdout. The Mailpit health check is its own `readyz` subcommand, which `verify.md` confirms honors `MP_WEBROOT`.

**Commands** (CLI, `cli/Orvano.Cli/Commands/Dev/`):

| Command | Options | Does | Key errors |
|---|---|---|---|
| `orvano dev` / `orvano dev up` | `--name`, `--port`, `--image-tag`, `--runtime-registry`, `--email`, `--project-name`, `--link`, `--wait-timeout` | AC-1 to AC-9, AC-13, AC-14 | `cli.docker_unavailable`, `cli.docker_compose_too_old`, `cli.dev_port_in_use`, `cli.dev_busy`, `cli.dev_start_failed`, `cli.dev_version_changed`, `cli.dev_images_missing`, `cli.dev_state_lost`, `cli.dev_login_failed` |
| `orvano dev stop` | `--name` | AC-15 | `cli.docker_unavailable`, `cli.dev_busy` |
| `orvano dev status` | `--name`, `--show-password` | AC-16 | `cli.docker_unavailable` (only when Docker does not answer) |
| `orvano dev logs [service ...]` | `--name`, `--follow`, `--tail` | AC-17 | `cli.dev_not_created`, `cli.usage` |
| `orvano dev reset` | `--name`, `--yes` | AC-18 | `cli.confirmation_required`, `cli.dev_busy` |

Options given to a later `up` that change a stored value: `--port` and `--runtime-registry` replace it (the public URL follows the port, and the CLI signs in again for the new URL); `--email` and `--project-name` apply only before the step they feed has run and otherwise print a notice that they were ignored.

**API surface** (server, used by the CLI; one change):

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/setup` | GET | none | `claimed`, `local_dev` (new) | anonymous | none |
| `/v1/setup/claim` | POST | `setup_token`, `email`, `name`, `password`, `organization_name`; `Origin` | session cookie, `csrf_token` | anonymous | `400` `setup.token_invalid`, `409` already claimed |
| `/v1/account/session` | GET | cookie or `orl_` | `access`, `role`, `csrf_token` | session | `401` |
| `/v1/account/sessions` | POST | `email`, `password` | session cookie | anonymous | `401` |
| `/v1/account/cli_logins` (start, approve, exchange) | POST | `client_name`; cookie with `Orvano-Csrf` and `Origin`; `device_code` | `orl_` token | as spec 0031 | spec 0031's |
| `/v1/email/smtp` | PATCH | host, port, security, from | settings | `orl_`, admin | `422` |
| `/v1/projects` | POST, GET | `name` | `id` | `orl_`, developer | `409` name taken |
| `/v1/account/session` | DELETE | cookie | none | session | none |

**Value sourcing**:

| Action | Value produced / displayed | Source |
|---|---|---|
| up | Compose project name | `orvano-dev-` + `--name` (default `default`) |
| up | executor instance | `dev` + `--name` (at most 16 characters, the executor's rule) |
| up | sandbox pool | first free of `10.214.0.0/16` to `10.245.0.0/16` among the other dev stacks' `state.json`, kept in `state.json` |
| up | `Origin` of every cookie call | the URL, `http://localhost:<port>` (orvano rebuilds a request's origin from Caddy's scheme and `Host`) |
| up | session cookie, CSRF token | the claim's or sign in's `Set-Cookie` `__Host-orvano_session`; `csrf_token` of `GET /v1/account/session` |
| up | child process environment | the CLI's, minus `ORVANO_*`, `COMPOSE_*`, `POSTGRES_*` and names with `__` (AC-2a) |
| up | port, URL | `--port`, else `state.json`, else `7480`; URL `http://localhost:<port>` |
| up | image tag | `--image-tag`, else `state.json` when its source is `flag`, else the CLI's product version (`CliHost.Version`) |
| up | four secrets, admin password | `RandomNumberGenerator`, first start, kept in `.env` and `state.json` |
| up | admin email | `--email`, default `admin@orvano.localhost` (only before the claim) |
| up | admin name, organization | fixed `Local admin`, `Local dev` (labels, changeable in the console) |
| up | CLI login token | the exchange answer, saved in `credentials.json` |
| up | client name | `orvano dev on ` + `CliHost.MachineName` |
| up | SMTP settings | fixed: `mailpit`, `1025`, `none`, `no-reply@orvano.localhost`, `Orvano local` |
| up | project | `--project-name` (default `local`), the create answer or the list match |
| status | service states | `docker compose ps --all --format json` |
| status | state | derived: no state folder or no containers and no volumes → `not_created`; containers all running and healthy → `running`; some running but not healthy → `unhealthy`; none running → `stopped` |
| console | dev badge | `GET /v1/setup` `local_dev`, from `Api:LocalDev` |
| docs | sample URL | `http://localhost:7480`, the default port |

**Key invariants**:
- No published port binds anything but `127.0.0.1`; production files hold no dev setting (AC-9, AC-12).
- No secret or password is fixed or derived from anything but a fresh random source; none is printed except the admin password (AC-4, AC-5).
- Only loopback host names reach the stack through Caddy (AC-9), and no setting from the shell reaches Compose (AC-2a).
- The admin password is on disk before the claim, so a crash after the claim never loses access.
- A dev command touches only its own Compose project and the sandbox objects labeled with its own instance (AC-11, AC-15, AC-18).
- The CLI keeps referencing `Orvano.Wire` only; Docker is driven as a child process (`docker` with an argument list, never a shell).
- `Api:LocalDev` is a label: no server behavior reads it but `setup.get_status`.

**Security model**: The dev stack is reachable only from the machine (loopback publish) and only under loopback host names (no DNS rebinding into the inbox), serves HTTP only on loopback (the server already allows HTTP and `__Host-` cookies there), and its admin is a real admin with a random password kept in an owner only file, like `credentials.json`. Mailpit's web view has no sign in, which is acceptable only because it is loopback only. Every server rule (roles, scopes, RLS, the sandbox wall, the webhook guard, auth limits, the breach check) stays as in production; the dev layer turns none of them off. The executor's socket proxy and its allowlist come unchanged from `compose.yaml`. Beta test tier: the seeded admin and the published port are security relevant.

**Configuration required**:
- `Api:LocalDev` (`Api__LocalDev`, bool, default `false`): marks a local dev instance for the console; set only by the dev layer.
- In the dev `.env` only: `ORVANO_DEV_PORT`, `ORVANO_SANDBOX_INSTANCE` (new names, read only by `compose.dev.yaml`), plus the existing `ORVANO_VERSION`, `POSTGRES_PASSWORD`, `ORVANO_MASTER_KEY`, `ORVANO_EXECUTOR_TOKEN`, `ORVANO_SETUP_TOKEN`, `ORVANO_PUBLIC_URL` and optional `ORVANO_RUNTIME_REGISTRY`.

**CLI error codes** (new, on `/docs/cli/reference/`):

| Code | Exit | When |
|---|---|---|
| `cli.docker_unavailable` | 9 | `docker` not found, or its daemon does not answer |
| `cli.docker_compose_too_old` | 9 | Compose missing or older than 2.24.4 |
| `cli.dev_port_in_use` | 7 | something else listens on the port |
| `cli.dev_busy` | 7 | another `dev` command runs for this name |
| `cli.dev_start_failed` | 1 | Compose failed, or the stack was not healthy in time |
| `cli.dev_version_changed` | 7 | the tag differs from the one the data was made with |
| `cli.dev_images_missing` | 5 | a dev build of the CLI and its images are not local |
| `cli.dev_state_lost` | 7 | the project has data but the state folder or its admin no longer matches it |
| `cli.dev_not_created` | 5 | `logs` for a stack never made |
| `cli.dev_login_failed` | 3 | the stored admin password no longer signs in |

**Critical test scenarios** (each maps to an acceptance criterion):
- Happy path: from no state folder, `up` writes the files, runs Compose, waits, claims, logs in, saves SMTP, creates the project and prints the summary; a fake `docker` and the fake API record every call, verifies **AC-1**, **AC-4** to **AC-8**.
- Real run: `orvano dev` from nothing on the Mac against locally built images; console sign in with the shown password, the badge, an emailed console reset found at `/mail/`, `orvano --url ... whoami`, then `stop`, `up` (nothing seeded again), `reset`, verifies **AC-1**, **AC-9**, **AC-10**, **AC-15**, **AC-18** (in `verify.md`).
- Resume: a run interrupted after the claim carries on at the login step; a missing `state.json` with a claimed instance answers `cli.dev_state_lost`, verifies **AC-5**, **AC-6**.
- Failures: no Docker, Windows containers, old Compose, port taken, a busy lock, an unhealthy service, a changed tag, a dev build with missing images, a deleted state folder with volumes left, a claim that answers `409`, a refused password sign in, verifies **AC-2**, **AC-3**, **AC-4**, **AC-5**, **AC-6**, **AC-14**.
- Environment: an exported `ORVANO_VERSION`, `POSTGRES_PASSWORD` and `COMPOSE_FILE` never reach `docker`; `ORVANO_URL` and `ORVANO_TOKEN` change nothing the seed does, verifies **AC-2a**.
- Host names: through Caddy, `Host: evil.example` answers `421` on `/` and `/mail/`; `localhost` works, verifies **AC-9**.
- Loopback and production files: the rendered merge publishes only `127.0.0.1:<port>:80`; the production files carry no dev setting; the embedded files equal the repo's, verifies **AC-9**, **AC-12**, **AC-13**.
- Secrets: two first starts make different secrets and passwords, each of the stated length and alphabet; `.env`, `state.json` and the folder have owner only modes, verifies **AC-4**, **AC-5**.
- Isolation: `stop` and `reset` remove only objects of their own project and instance label (the fake records the filters), verifies **AC-11**, **AC-15**, **AC-18**.
- CLI rules: `--dry-run` writes and runs nothing that changes; `reset` without a terminal and without `--yes` exits `8`; `logs --json --follow` exits `2`; `--url` is refused, verifies **AC-17**, **AC-18**, **AC-19**.
- Server: `GET /v1/setup` answers `local_dev` false by default and true with `Api:LocalDev`; the console shows the badge only when true and passes axe, verifies **AC-10**.

## Build plan

Tracer Bullet: the thinnest whole thread first (files, Compose, health, claim), then thicken.

1. Dev assets: `deploy/dev/compose.dev.yaml` and `deploy/dev/Caddyfile`; embed them and `deploy/compose.yaml` in `Orvano.Cli.csproj`; the production files test and the embedded equality test; the smoke test's merge check, satisfies **AC-9**, **AC-12**, **AC-13**.
2. The process seam: `CliHost.RunProcess` (argument list, the scrubbed environment, stdout and stderr passthrough, cancellation) and `CliHost.IsPortFree`; `DockerCompose` (the one builder of every `docker` and `docker compose` argument list), satisfies **AC-2**, **AC-2a**, **AC-19**.
3. `dev up` thread: state folder, `.env` and `state.json` with modes, the lock, Docker and Compose checks, `compose up -d --wait`, the health wait, the claim with the admin written first, the summary and `--json`, satisfies **AC-1** to **AC-5**, **AC-8**.
4. Seed thickening: CLI login (start, approve, exchange, sign out the cookie), `default_url`, the stale login repair, SMTP, project, `--link`, step recording and resume, satisfies **AC-5** to **AC-7**.
5. Pinning: image tag rules, `cli.dev_version_changed`, `cli.dev_images_missing`, `--runtime-registry`, the executor instance and pool, satisfies **AC-11**, **AC-13**, **AC-14**.
6. `stop`, `status`, `logs`, `reset` with the sandbox object cleanup, confirmation and `--dry-run`, satisfies **AC-15** to **AC-19**.
7. Server and console: `Api:LocalDev`, `local_dev` on `GET /v1/setup` (and the smoke test's exact setup body, `SetupTests`, the CLI's own fake setup answers), contract export and SDK regeneration, the console badge and its Playwright and axe checks, satisfies **AC-10**.
8. Docs: `/docs/cli/local-dev/` with the TypeScript sample, the CLI reference rows and error codes, the sidebar test, `deploy/README.md` pointer, satisfies **AC-20**.

## Consequences

**Positive**:
- The local stack is the release's own stack: every production setting, the sandbox wall and feature 55's runtime settings reach it with no second file to keep in step.
- One command from nothing to a signed in CLI and a project; agents get the same through `--json --no-input`.
- Dev defaults live in two small files that never ship in the release bundle, and a test keeps them out of production.

**Negative / tradeoffs**:
- Needs Docker Compose 2.24.4 or newer for `!override`.
- Until v1.0 a CLI upgrade means `orvano dev reset` (the baselines change), and the data goes with it.
- A development build of the CLI needs locally built images (`--image-tag`), since none are published for `-dev` versions.
- Safari may refuse the `__Host-` cookie on `http://localhost`; the docs recommend a Chromium or Firefox based browser for the local console.
- Docker Desktop and Docker Engine on Linux are supported; Colima, Podman and rootless Docker are untested (the socket proxy mounts `/var/run/docker.sock`), and Windows containers are refused.
- A host VPN that routes part of `10.214.0.0/11` can clash with a sandbox network; Docker does not see host routes.
- Webhooks keep the production guard, so they cannot reach an app on the developer's own machine yet.

**Neutral**:
- The CLI gains a child process seam and its first non HTTP side effects; tests drive them through a fake `docker`.
- `GET /v1/setup` gains one field; the contract and both SDKs regenerate.

## Follow-up

- [ ] Let a dev stack's webhooks reach the developer's machine (`host.docker.internal`) without widening the production guard: needs its own spec under the webhook rules.
- [ ] Allow upgrading a dev stack's data in place once migrations are stable after v1.0 (feature 101).
- [ ] Optional loopback port for direct Postgres access (`psql`) if people ask for it.
- [ ] Seed a server API key and a web platform for the sample app when `orvano init` (feature 71) lands.

## Amendments

- 2026-12-12, during the build: the one builder of `docker` and `docker compose` argument lists is `DevDocker` (`cli/Orvano.Cli/Commands/Dev/DevDocker.cs`), not `DockerCompose`; the process seam is `CliHost.RunProcess` over `ProcessRunner`, whose `ProcessRun.KeepVariable` is the AC-2a filter.
- 2026-12-12, during verify: the dev Caddyfile keeps the `421` refusal and both proxies in one `route` block. Caddy orders `respond` after `handle`, so a catch all `handle` let every Host through (AC-9). The smoke test now runs a real Caddy on the dev Caddyfile and checks loopback names reach the proxy and any other Host, `/mail/` included, gets `421`.
- 2026-12-12, during verify: Compose recreates a container only when its configuration changes, so a `dev.Caddyfile` changed between two development builds of the same version takes effect after `orvano dev stop` and `up`. A released CLI changes version, which needs a reset anyway (AC-14).
- 2026-12-12, during the build: the docs sample is `samples/typescript/local-dev-inbox.ts`: it reads `orvano dev status --json` (a stack name is its optional argument), signs a user in with an emailed code through the SDK and reads the code from Mailpit's API under `/mail/`.

## Rationale

See [rationale.md](rationale.md).
