# Deploy

## Overview

What a self hoster runs: the Docker Compose file, the Caddyfile and the Dockerfiles for the `orvano` and `orvano-executor` images (published to GHCR). Feature 4 (Compose stack skeleton, spec 0002) built the first version; `README.md` here is the self hoster documentation.

## Conventions

- One Linux server, Caddy in front with automatic HTTPS, Postgres 17 behind `orvano`, the executor beside it. No Valkey, no MinIO in v1.
- Pin the Postgres image to the `17` tag, the same as the AppHost and Testcontainers setups.
- The executor reaches Docker only through `docker-socket-proxy`; never mount the raw Docker socket into `orvano`.
- Logs are structured JSON on stdout; health is `/healthz` and readiness is `/readyz`.
- `compose.yaml` names images only and never holds `build`; `compose.build.yaml` holds nothing but `build`. Required settings use `${NAME:?NAME is required}`, and no setting has a default password.
- Only `caddy` publishes ports. Three networks: `edge` (caddy, orvano), `data` and `executor` (both `internal: true`); the executor never joins `data`.
- Spec 0053 adds two networks: `docker` (`internal: true`, only `docker-socket-proxy` and the executor) and `egress` (a plain bridge, the executor only, for its egress proxy). The executor never joins `data` or `edge`. `docker-socket-proxy` (`wollomatic/socket-proxy:1.14.0`) is the only service that mounts `/var/run/docker.sock`, read only; its command flags are the allowlist, and the AppHost and the executor tests read them from `compose.yaml`, so change them only here.
- `ORVANO_EXECUTOR_TOKEN` is required and goes to `orvano` and the executor (`Executor__Token`); `.env.example` lists it with no value. The sandbox settings (`ORVANO_SANDBOX_*`, `ORVANO_EGRESS_*`, `ORVANO_BUILD_BASE_IMAGES`, `ORVANO_DOCKER_PROXY_URL`) go to the executor only. The smoke test runs `executor status` in `orvano` and expects exit `0`.
- The Orvano images are chiseled (no shell), run as `$APP_UID`, and get `read_only`, a `/tmp` tmpfs and `cap_drop: [ALL]`. Their final Dockerfile stage has no `RUN` step, which keeps the arm64 build free of emulation.
- The `orvano` image builds the console in a `console` stage on the builder's own platform and copies `console/out` to `/app/console`. Keep its Node image in step with `.nvmrc` and its pnpm with the root `packageManager`; `--ignore-scripts` is needed because the root `prepare` script installs git hooks.
- The master key settings (`ORVANO_MASTER_KEY`, `ORVANO_MASTER_KEY_FILE`, `ORVANO_PREVIOUS_MASTER_KEYS`) go to `orvano` only, never to the executor, and `.env.example` lists them with no value. A stack with no key never becomes healthy: `orvano` exits with code 1 and names the setting, as it does for any setting it refuses at startup. The smoke test checks both, the exit on a one off `compose run` container so the restart policy cannot hide it (spec 0009).
- `ORVANO_SETUP_TOKEN` (`Auth__SetupToken`, optional) goes to `orvano` only, and `.env.example` lists it commented out with no value; unset, `orvano` logs a new setup token at each start until the instance is claimed. The smoke test checks both, then claims the instance through Caddy over HTTPS with the token from the logs, reads the session, creates an invitation and reads it back (spec 0011), emails an invite and finds its link on the public URL in Mailpit (spec 0024), creates a project, registers a web platform on it with `Orvano-Project` creates an API key, calls `GET /v1/api_key` with it, revokes it and sees `401` `api_key.revoked` (spec 0013), issues an agent token, reads `GET /v1/agent_token` with it, revokes it and sees `401` `agent_token.revoked` (spec 0033), starts a user session with an `auth.read,auth.write` key, reads it, refreshes it and signs out (spec 0016), signs a user up and in with a password, asks for a reset, reads the link from Mailpit, resets and signs in with the new password (spec 0018), sends a passcode and a magic link to new emails, reads each from Mailpit and signs in with each (spec 0021), sets a user's labels with the server key, lists users by that label and reads the sign in methods (spec 0027), deletes the project (spec 0012), reads `GET /v1/audit_events?limit=1` as the admin (spec 0014), resets the admin's password from an emailed console link and swaps to the new session (spec 0024), and signs out (spec 0010).
- `ORVANO_BREACHED_PASSWORD_CHECK` and `ORVANO_BREACHED_PASSWORD_RANGE_URL` go to `orvano` only, with defaults in `compose.yaml` (on, Pwned Passwords); `.env.example` lists both commented out (spec 0018).
- `ORVANO_AUTH_LIMITS_ENABLED` (`Auth__Limits__Enabled`, default `true`) goes to `orvano` only and is the operator's switch for every auth limit of spec 0026; `.env.example` lists it commented out. The smoke test reads a project's default security settings through Caddy.
- `ORVANO_MCP_ENABLED` (`Ai__Mcp__Enabled`, default `true`) goes to `orvano` only and turns the MCP server at `/mcp` off (`404`) when `false`; `.env.example` lists it commented out. The smoke test issues an agent token and sends `initialize`, `tools/list` and a `get_project_overview` call through Caddy (spec 0035). It also reads the resources `orvano://events` and `orvano://docs/start/mcp`, calls `search_docs` and gets the prompt `debug_request` (spec 0069).
- `ORVANO_MCP_OAUTH_ENABLED` (`Ai__OAuth__Enabled`, default `true`) goes to `orvano` only and turns the OAuth sign in for MCP clients off (its routes answer `404`, and `/mcp` keeps the plain challenge); `.env.example` lists it commented out. The smoke test reads both metadata documents through Caddy, registers a client and checks `resource_metadata` in the `/mcp` challenge (spec 0063).
- Uploaded files (spec 0041) live in the named volume `orvano-storage`, mounted on `orvano` at `/var/lib/orvano/storage` (`ORVANO_STORAGE_PATH`, `Storage__RootPath`). The image makes that folder in the build stage and copies it owned by uid 1654, mode 700, so a new volume takes that owner; the final stage stays free of `RUN`. The README's backup note names the volume, and the smoke test uploads a file through Caddy and reads it back after down and up.
- Webhooks reach only public addresses unless an operator sets `ORVANO_WEBHOOKS_ALLOW_PRIVATE_RANGES` (comma separated CIDR ranges, passed to `orvano` as `Webhooks__AllowPrivateRanges`, empty by default; `.env.example` lists it commented out, spec 0057). Metadata addresses stay refused under any range.
- File bytes may live in an S3 compatible bucket instead (spec 0047): `ORVANO_STORAGE_BACKEND` and `ORVANO_S3_ENDPOINT`, `_REGION`, `_BUCKET`, `_ACCESS_KEY_ID`, `_SECRET_ACCESS_KEY`, `_FORCE_PATH_STYLE` (passed empty by default), `_ALLOW_HTTP` and `_SHA256_CHECKSUMS` go to `orvano` only as `Storage__Backend` and `Storage__S3__*`, every one passed even when empty; `.env.example` lists them commented out. The `orvano-storage` volume stays on S3 (staged writes and unfinished uploads). No S3 server ships in Compose.
- Image transforms (spec 0049): `ORVANO_STORAGE_TRANSFORMS_CACHE_MAX_BYTES` (default 1 GiB) and `ORVANO_STORAGE_TRANSFORMS_MAX_CONCURRENT` (default 2) go to `orvano` only as `Storage__Transforms__*`; `.env.example` lists them commented out. The cache sits in `orvano-storage` under `cache/` on both backends. The image carries Skia's native library from `SkiaSharp.NativeAssets.Linux.NoDependencies` (amd64 and arm64, glibc only), and the smoke test asks for `?w=1&format=webp` through Caddy to prove it loads.
- Function runtimes (spec 0055): `orvano-runtime-node22.Dockerfile`, `-dart3` and `-dotnet10` build the runtime images `FROM` an upstream image pinned by tag and `@sha256:` digest (a unit test checks the major and the digest), copy `runtimes/<id>/bin/` and `shim/` into `/opt/orvano/`, and declare no `VOLUME`, `ENTRYPOINT` or `USER`. `build-runtimes.sh [registry]` builds the three with the repo's version tag (the AppHost uses `orvano-dev`). `ORVANO_RUNTIME_REGISTRY` (default `ghcr.io/orvanohq`) goes to `orvano` and the executor and must be the same on both; build sources live in the named volume `orvano-functions` on `orvano` at `/var/lib/orvano/functions` (`ORVANO_FUNCTIONS_PATH`), made in `orvano.Dockerfile` owned by uid 1654, mode 700. The release builds and promotes the three runtime images with the other two.
- A release (spec 0029) promotes both images on GHCR by digest after its smoke test, and ships `compose.yaml`, `Caddyfile` and `.env.example` (with `ORVANO_VERSION` set) as the deploy bundle, so those three must work with no clone and no build. `deploy/smoke-test.sh` with `ORVANO_SMOKE_IMAGE_TAG=<tag>` is pull mode: it pulls that tag, never reads `compose.build.yaml` and never builds.
- After any change here, run `deploy/smoke-test.sh` (needs Docker, bash, curl, jq, openssl; publishes Caddy on free loopback ports Docker picks through an override in its temporary folder, never 80 and 443, and checks that `compose.yaml` itself publishes exactly 80/tcp, 443/tcp and 443/udp). CI runs it on every push to main and on every pull request that touches the stack (`.github/scripts/ci-changes.sh`). Its contract step compares `/v1/contract/openapi` through Caddy with the committed `contract/openapi.json`, so build the images from the same commit as the files.
- `dev/compose.dev.yaml` and `dev/Caddyfile` are the dev layer `orvano dev` puts over `compose.yaml` (spec 0059): caddy on `127.0.0.1:${ORVANO_DEV_PORT}` only (`ports: !override`, Compose 2.24.4 or newer), plain HTTP, `421` to any Host but a loopback name, Mailpit at `/mail/`, `Api__LocalDev` and the executor instance `dev<name>`. The CLI embeds both plus `compose.yaml`, so a change to `compose.yaml` ships in the next CLI too. No dev setting ever goes into `compose.yaml`, `Caddyfile` or `.env.example`: `DevAssetTests` and the smoke test's dev layer step fail otherwise, and that step runs a real Caddy on the dev Caddyfile.

## Gotchas

- Dockerfiles build with the repo root as context (or `pnpm deploy`), because the server shares one .NET solution and one pnpm workspace.
- `deploy/.env` only fills Compose's own `${...}` variables; it never reaches a container. An `orvano` setting such as `Api__RateLimits__User`, `Api__TrustedProxies__0` or `Audit__Retention` goes under the service's `environment:`, for a self hoster in a `compose.override.yaml`.
- Orvano trusts `X-Forwarded-For` only from loopback and private ranges, one hop back (`Api:TrustedProxies`, `Api:ForwardLimit`, spec 0006). That is safe only while Caddy alone can reach port 8080; publishing that port needs a narrower list.
- The `orvano` image restores from project files alone, so every new module the Host references needs its `.csproj` copied into the restore layer of `orvano.Dockerfile`; otherwise publish fails with NETSDK1004. The build stage also copies `website/src/content/docs`, `website/samples` and `runtimes`, which the Ai module embeds as its docs pack (spec 0069); a new embedded input goes there too.
- The console stage installs from `package.json` files alone too, so a workspace package the console imports (today `sdks/ts/orvano` and `sdks/ts/management`, spec 0015) needs its `package.json` copied into the install layer and its source copied before the console build.
- The install layer copies every workspace manifest (`console`, `website`, `sdks/ts/*`, `examples/next`, `tools/alpha-gate`), so `pnpm install --frozen-lockfile` matches the lockfile; a new workspace package adds its `package.json` there, even one the console never imports.
- Caddy runs `respond` after `handle` and `reverse_proxy` in its own directive order, whatever order you write them; put a refusal that must come first and the proxies in one `route` block, as the dev Caddyfile does.

## Agent skills

- [docker-compose-patterns](../.claude/skills/docker-compose-patterns/): `docker/skills`, services, health checks, dependency order, volumes, dev overrides
- [caddy-reverse-proxy](../.claude/skills/caddy-reverse-proxy/): `dimdasci/vps-setup` (community, not the Caddy project), Caddyfile, reverse proxy, automatic HTTPS, DNS challenge, TLS troubleshooting. Spec 0002 wins where they differ; its certificate reset steps delete `caddy-data`

Declined: docker-buildx and docker-cicd skills (`full-stack-skills/docker-skills`, no `build-push-action` coverage)

## Related specs

- [0001 Stack and architecture](../docs/specs/0001-stack-architecture/index.md)
- [0002 Compose stack skeleton](../docs/specs/0002-compose-stack-skeleton/index.md)
- [0003 Console shell and design foundation](../docs/specs/0003-console-shell-design-foundation/index.md)
- [0006 API conventions](../docs/specs/0006-api-conventions/index.md)
- [0007 Contract pipeline](../docs/specs/0007-contract-pipeline/index.md)
- [0009 Secrets encryption](../docs/specs/0009-secrets-encryption/index.md)
- [0010 Instance admin and console sign in](../docs/specs/0010-instance-admin-console-sign-in/index.md)
- [0011 Members and roles](../docs/specs/0011-members-roles/index.md)
- [0012 Projects and platforms](../docs/specs/0012-projects-platforms/index.md)
- [0013 API keys](../docs/specs/0013-api-keys/index.md)
- [0014 Audit log](../docs/specs/0014-audit-log/index.md)
- [0016 Sessions and tokens](../docs/specs/0016-sessions-tokens/index.md)
- [0017 SMTP and auth emails](../docs/specs/0017-smtp-auth-emails/index.md): the smoke test saves SMTP settings for a Mailpit on the edge network and finds the test email there
- [0018 Email and password sign in](../docs/specs/0018-email-password-sign-in/index.md): the two breach settings; the smoke test's password and reset steps
- [0021 Magic link and email passcode](../docs/specs/0021-magic-link-passcode/index.md): the smoke test's passcode and magic link steps
- [0024 Console account emails](../docs/specs/0024-console-account-emails/index.md): `ORVANO_PUBLIC_URL` (defaults to `https://<ORVANO_DOMAIN>`); the smoke test's emailed invite and console reset steps
- [0054 Email sending and topics](../docs/specs/0054-email-sending-topics/index.md): the smoke test's topic email step (`List-Unsubscribe` through Caddy and its one click `POST`)
- [0056 Email templates, scheduling and log](../docs/specs/0056-email-templates-scheduling-log/index.md): the smoke test's template step (a template with variables sent through Caddy, rendered in Mailpit)
- [0026 Auth abuse protection](../docs/specs/0026-auth-abuse-protection/index.md): `ORVANO_AUTH_LIMITS_ENABLED`; the smoke test's security settings step
- [0035 MCP server v0](../docs/specs/0035-mcp-server-v0/index.md): `ORVANO_MCP_ENABLED`; the smoke test's MCP step
- [0027 User management and labels](../docs/specs/0027-user-management-labels/index.md): the smoke test's labels, user list and sign in methods step
- [0041 Buckets and files](../docs/specs/0041-buckets-files/index.md): the `orvano-storage` volume, `ORVANO_STORAGE_PATH`; the smoke test's upload and persistence steps
- [0057 Webhook endpoints and signed delivery](../docs/specs/0057-webhook-endpoints-signed-delivery/index.md): `ORVANO_WEBHOOKS_ALLOW_PRIVATE_RANGES`
- [0047 S3 compatible storage](../docs/specs/0047-s3-compatible-storage/index.md): `ORVANO_STORAGE_BACKEND` and `ORVANO_S3_*`
- [0029 Release pipeline](../docs/specs/0029-release-pipeline/index.md): the GHCR images, the deploy bundle and the smoke test's pull mode
- [0053 Function sandbox and executor](../docs/specs/0053-function-sandbox-executor/index.md): `docker-socket-proxy`, the `docker` and `egress` networks, `ORVANO_EXECUTOR_TOKEN` and the sandbox settings
- [0055 Function runtimes and builds](../docs/specs/0055-function-runtimes-builds/index.md): the runtime images, `build-runtimes.sh`, `ORVANO_RUNTIME_REGISTRY`, the `orvano-functions` volume and the smoke test's function build
- [0059 Local dev stack](../docs/specs/0059-local-dev-stack/index.md): `dev/`, the layer `orvano dev` adds, and the smoke test's dev layer step
- [0060 Function deployments and secrets](../docs/specs/0060-function-deployments-secrets/index.md): the smoke test's deploy step (`deploy=true`, a secret, an inline deploy, a rollback, and no log holding the value)
- [0062 HTTP triggers and direct calls](../docs/specs/0062-http-triggers-direct-calls/index.md): `ORVANO_EXECUTOR_API_UPSTREAM` (the executor's API route for functions, default `http://orvano:8080`); the smoke test's `/fn` call through Caddy and its probe function (caps, busy, timeout, user identity, redaction, the API route and key expiry)
- [0065 Tenant logs](../docs/specs/0065-tenant-logs/index.md): the smoke test finds the `/fn` print call's api entry and its redacted stdout line by request ID through Caddy
- [0066 GitHub App and push deploys](../docs/specs/0066-github-app-push-deploys/index.md): no Compose variable (`ORVANO_PUBLIC_URL` is all GitHub needs); the smoke test reads the App status through Caddy, refuses a delivery with no App, and checks the console's CSP `form-action` names `https://github.com`

_Drafted by /audit from the repo, worth a quick human pass. Edit freely: once a line stops matching this draft, later runs treat it as curated and will flag rather than overwrite it._
