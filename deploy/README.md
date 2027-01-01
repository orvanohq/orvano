# deploy

Everything you need to run Orvano on one Linux server with Docker Compose: Caddy in front with automatic HTTPS, the `orvano` host, Postgres 17 behind it, and the `orvano-executor` beside it, which reaches Docker only through `docker-guard` and `docker-socket-proxy` to run function code in sandboxed containers.

| File | What it is |
|---|---|
| `compose.yaml` | The stack. Images only |
| `compose.build.yaml` | Adds the build steps for the three Orvano images (for contributors and CI) |
| `Caddyfile` | HTTPS for your domain, the sites wildcard and every custom domain, all proxied to `orvano` |
| `orvano.Dockerfile`, `orvano-executor.Dockerfile`, `orvano-caddy.Dockerfile` | The three images (`orvano-caddy` is Caddy with five DNS provider plugins, spec 0083). They build with the repo root as context |
| `.env.example` | Every setting, with no secret value (no password, no master key) |
| `smoke-test.sh` | The end to end check CI runs on every change |
| `install.sh` | The install command for a fresh server (spec 0089): installs Docker if you say yes, the `orvano` CLI from the release, then runs `orvano server init`. Each release stamps its version in |
| `install-test.sh` | Runs `install.sh` and `orvano server init` on a fresh Ubuntu 24.04 or Debian 12 container capped at 2 CPUs and 4 GB, as CI does |
| `dev/compose.dev.yaml`, `dev/Caddyfile` | The dev layer `orvano dev` puts over `compose.yaml` on your own machine (spec 0059): plain HTTP on `127.0.0.1`, Mailpit at `/mail/`. Never for a server |

To run Orvano on your own machine for development, use `orvano dev` from the CLI instead of these steps: see the [local dev stack](https://orvano.dev/docs/cli/local-dev/) docs.

## Install on a server

On a fresh Ubuntu 24.04 or Debian 12 server, one command installs Docker, the CLI and the stack in `/opt/orvano`, with new secrets in `.env`, and claims the instance for you:

```bash
curl -fsSL https://get.orvano.dev | sudo sh
```

For one exact version, use that release's own copy, `https://github.com/orvanohq/orvano/releases/download/v<version>/install.sh`. The [install docs](https://orvano.dev/docs/start/install/) cover the questions it asks, the flags for an unattended install, running it again and backups; [Coolify and Dokploy](https://orvano.dev/docs/start/coolify-and-dokploy/) covers a server where a platform owns ports 80 and 443. To test the script itself, run `deploy/install-test.sh ubuntu` (needs Docker, bash and jq; it removes everything it makes).

The rest of this page is the same stack by hand, from a clone of the repo.

## Run it

You need Docker Engine with Compose v2. From this folder in a clone of the repo, create your settings file once. This writes a random password made of letters and digits:

```bash
cp .env.example .env && echo "POSTGRES_PASSWORD=$(openssl rand -hex 32)" >> .env
```

Then add a master key, which protects the secrets Orvano stores (see [The master key](#the-master-key) below, and back it up):

```bash
echo "ORVANO_MASTER_KEY=$(openssl rand -base64 32)" >> .env
```

And the token `orvano` sends the executor:

```bash
echo "ORVANO_EXECUTOR_TOKEN=$(openssl rand -base64 32)" >> .env
```

Then build and start the stack. `--wait` returns once every service is healthy:

```bash
docker compose -f compose.yaml -f compose.build.yaml up --build --wait
```

Check it through Caddy (the `-k` skips certificate checks, see below for trusting it instead):

```bash
curl -k https://localhost/healthz
```

You should see `{"status":"ok"}`. `/readyz` answers the same way while Postgres is reachable, and `503` with `{"status":"unavailable"}` while it is not.

### Claim your instance

The first visit to a fresh instance creates its admin. So that nobody who finds your server first can take it, the form asks for a setup token that only someone who can read the server's logs has:

```bash
docker compose -f compose.yaml -f compose.build.yaml logs orvano | grep "setup token"
```

Open `https://localhost/console/` (or your domain), enter the token, your name, email and a password of at least 12 characters, and your organization's name. You are signed in, and the token stops working. A new token is made at each start until the instance is claimed. To choose the token yourself, for example from an install script, set `ORVANO_SETUP_TOKEN` in `.env` before the first start.

The console needs HTTPS (or `localhost`): it signs you in with a secure, host only cookie, which browsers drop over plain HTTP.

### A lost admin password

Set a new one on the server. Every session of the account ends and its sign in lock is cleared:

```bash
docker compose -f compose.yaml -f compose.build.yaml exec orvano dotnet Orvano.Host.dll account reset-password --email you@example.com
```

It asks for the new password twice, without showing it. `account list` prints the accounts. See [First run](https://orvano.dev/docs/start/first-run/) for more.

The steps here build the images from a clone, which is what contributors and CI do. To run a released version instead, pulling the published images with no clone and no build, follow [Install a release](https://orvano.dev/docs/start/install-a-release/): it uses `compose.yaml` on its own, so drop `-f compose.build.yaml` from every command here.

To stop the stack, keeping your data and certificates:

```bash
docker compose -f compose.yaml -f compose.build.yaml down
```

Add `-v` only if you want to delete the Postgres data and Caddy's certificates too.

## Settings

All of them live in `deploy/.env`, which git ignores. The ones you are most likely to set are below; the [settings page](https://orvano.dev/docs/operate/settings/) lists every one with its default.

| Setting | Required | What it does |
|---|---|---|
| `POSTGRES_PASSWORD` | yes | The password of the bundled Postgres. Letters and digits only, because it goes inside a connection string |
| `ORVANO_EXECUTOR_TOKEN` | yes | The secret `orvano` and the executor share, 32 characters or more: `openssl rand -base64 32` |
| `ORVANO_VERSION` | yes | The image tag to run, such as `0.3.0-beta.3`. `.env.example` in a clone carries `0.3.0-dev` (an image you build yourself); the release bundle carries its own version |
| `ORVANO_DOMAIN` | no | The domain Caddy serves. Default `localhost` |
| `ORVANO_CONSOLE_DOMAIN` | no | A domain of its own for the console, such as `console.example.com`. Empty keeps the console on `ORVANO_DOMAIN`. See [The console's own address](https://orvano.dev/docs/operate/console-address/) |
| `ORVANO_CONSOLE_URL` | no | The console's full address, when it is not `https://` and `ORVANO_CONSOLE_DOMAIN` (your own proxy on another port) |
| `ORVANO_MASTER_KEY` | yes, or the file | The master key: base64 of 32 random bytes, from `openssl rand -base64 32` |
| `ORVANO_MASTER_KEY_FILE` | instead of the key | A path inside the container to a file holding the key, such as a Compose secret |
| `ORVANO_PREVIOUS_MASTER_KEYS` | no | Old master keys, separated by commas, only while rotating or after restoring an old backup |
| `ORVANO_STORAGE_PATH` | no | Where uploaded files live inside the container. Default `/var/lib/orvano/storage`, where the `orvano-storage` volume is mounted; change both together |
| `ORVANO_STORAGE_TRANSFORMS_CACHE_MAX_BYTES` | no | The image transform cache size in bytes, on the storage volume. Default 1 GiB; `0` turns the cache off |
| `ORVANO_STORAGE_TRANSFORMS_MAX_CONCURRENT` | no | How many image transforms run at once. Default 2; each can use about 300 MB of memory |
| `ORVANO_RUNTIME_REGISTRY` | no | Where `orvano` and the executor pull the function runtime images from, as `<registry>/orvano-runtime-<id>:<version>`. Default `ghcr.io/orvanohq`; set a mirror you control, or the name you gave `deploy/build-runtimes.sh` |
| `ORVANO_FUNCTIONS_PATH` | no | Where uploaded function sources wait for their build inside the container. Default `/var/lib/orvano/functions`, where the `orvano-functions` volume is mounted; change both together |
| `ORVANO_SITES_TLS` | no | How the sites wildcard gets certificates: `on_demand` (default, one per site name) or a DNS provider for one wildcard certificate (`cloudflare`, `route53`, `digitalocean`, `hetzner`, `porkbun`), with its credentials in `ORVANO_DNS_API_TOKEN`, `ORVANO_DNS_API_KEY` and `ORVANO_DNS_API_SECRET`, or `AWS_*` for Route 53. Caddy only |
| `ORVANO_DOMAIN_DNS_SERVERS` | no | The resolvers custom domain checks ask for the TXT record. Default `1.1.1.1,9.9.9.9`; keep public ones |
| `ORVANO_DOMAIN_ROUTING_ADDRESSES` | no | This server's public addresses, separated by commas: the `A` and `AAAA` records a bare custom domain is told to use. Empty names none |
| `ORVANO_SETUP_TOKEN` | no | The setup token that claims a new instance, 24 to 128 characters of 0-9 and A-Z without I, L, O and U. Unset: a new one in the logs at each start. Ignored once claimed |

If `POSTGRES_PASSWORD`, `ORVANO_EXECUTOR_TOKEN` or `ORVANO_VERSION` is missing, Compose refuses to start and names it. If no master key is set, Compose starts, but `orvano` stops at once with exit code 1 and an error that names `Secrets:MasterKey`, and never becomes healthy (the key may come from a file, so Compose cannot check it). Any other setting `orvano` refuses at startup does the same and names that setting. Compose restarts the container after a growing delay, so `docker compose ps` shows it restarting until you fix the setting.

### The master key

Orvano encrypts every secret it stores (SMTP passwords, sign in provider credentials, project secrets) with a data key per project, and wraps each data key with the master key. The master key never goes into Postgres, so a stolen database dump or backup gives away no secret. In return:

- **Back the key up apart from the database.** Without it, every stored secret is lost for good. Keep an old key for as long as you keep a backup made under it.
- **Orvano refuses to start with the wrong key.** If a data key in the database was wrapped by a master key it does not have, it stops and logs that key's ID (never the key itself) and how many data keys need it.

To keep the key out of `.env`, put it in a file next to `compose.yaml`, readable by the container's user (uid 1654), and uncomment the two `secrets:` blocks in `compose.yaml`:

```bash
openssl rand -base64 32 > orvano_master_key && sudo chown 1654 orvano_master_key && chmod 400 orvano_master_key
```

Then set `ORVANO_MASTER_KEY_FILE=/run/secrets/orvano_master_key` in `.env` and leave `ORVANO_MASTER_KEY` unset. Set only one of the two.

To rotate the key, with no downtime for your data (only a restart):

1. Stop every `orvano` process: `docker compose -f compose.yaml -f compose.build.yaml stop orvano`.
2. Move the current key to `ORVANO_PREVIOUS_MASTER_KEYS`, and set a new one as `ORVANO_MASTER_KEY` (`openssl rand -base64 32`).
3. Start again. A background job rewraps every data key with the new key; no stored secret is rewritten.
4. Wait for the log line "Master key rotation finished". It names the previous keys you can remove.
5. Remove the old key from `ORVANO_PREVIOUS_MASTER_KEYS` at any later restart.

See [Secrets encryption](https://orvano.dev/docs/concepts/secrets-encryption/) for restoring an old backup and for what to do if a key is lost.

### The second database login

On its first start, Orvano creates a second Postgres login named `orvano_app` (the user in your connection string plus `_app`) and serves every request through it. You set nothing for it: its password is derived from `POSTGRES_PASSWORD`, and it follows that password at the next start if you change it. The login you configure is used only while Orvano starts and when it creates a project. See [Project isolation](https://orvano.dev/docs/concepts/project-isolation/) for why.

If you restore a backup, restore it as the `orvano` login with `--no-owner`. Orvano then creates its roles again on the next start, by itself.

### Backups

Orvano backs itself up every night: the database, the uploaded files and the site files, encrypted under the master key, into `ORVANO_BACKUP_PATH` on the server (default `/opt/orvano/backups`) or an S3 bucket of its own. The folder must exist and belong to uid 1654:

```bash
sudo mkdir -p /opt/orvano/backups && sudo chown 1654:1654 /opt/orvano/backups && sudo chmod 700 /opt/orvano/backups
```

[Backups and restore](https://orvano.dev/docs/operate/backups/) covers the schedule, how to back up now, S3 and how to restore. Copy the backups off the server, and keep the master key apart from them.

### The SQL console logins

Each database of a project gets one more Postgres login for the [SQL console](https://orvano.dev/docs/database/sql-console/), named after its schema with `_sql` added (`prj_<id>_sql` for the `default` database). It can only read that database's tables, and Orvano sets its password itself, derived from `POSTGRES_PASSWORD`, the first time someone runs a query. The bundled Postgres needs nothing. If you point Orvano at your own Postgres, three things matter:

- These logins sign in with a password (SCRAM), so `pg_hba.conf` must accept `scram-sha-256` for them: a line for `all` users, or on Postgres 16 and later the user pattern `/^prj_.*_sql$/`.
- With `log_statement` set to `ddl` or `all`, Postgres logs every console query and the password verifier Orvano sends when it sets a login's password. Keep the default, `none`, or treat those logs as secret.
- When Orvano's database owner is not a superuser, the console stays off (`db.sql_unavailable`) until an administrator runs [one statement](https://orvano.dev/docs/database/sql-console/#a-postgres-of-your-own), again after a restore onto a new database.

### Client addresses behind a proxy

Orvano records each caller's IP address (in the audit log, and to count anonymous callers against the rate limit). It reads it from the `X-Forwarded-For` header Caddy adds, and trusts that header only from the containers `ORVANO_PROXY_HOSTS` names (`caddy`), on a loopback or private address (`Api__TrustedProxies`), going back one hop (`Api__ForwardLimit`). The bundled stack needs none of them changed. If another proxy talks to `orvano` straight, set `ORVANO_PROXY_HOSTS` to its host name in `.env`. Set the others on the `orvano` service, for example in a `compose.override.yaml`:

- If another proxy or load balancer sits in front of Caddy, raise `Api__ForwardLimit` to the number of proxies, such as `2`.
- If you ever publish Orvano's own port 8080, narrow `Api__TrustedProxies` to Caddy's address (`Api__TrustedProxies__0: 172.20.0.10/32`), or a caller could fake its address with the header.

See [Rate limits](https://orvano.dev/docs/api/rate-limits/) for the other `Api` settings.

### How long audit events are kept

Orvano keeps every audit event for ever by default. Events hold names, emails and IP addresses, so you may want to keep them for a set time instead: set `Audit__Retention` on the `orvano` service to a time span of at least 90 days, for example in a `compose.override.yaml`:

```yaml
services:
  orvano:
    environment:
      Audit__Retention: "180.00:00:00" # 180 days
```

Once an hour Orvano then removes older events and records each removal in the log itself. It never removes an event younger than 90 days; a shorter value stops `orvano` at startup with an error that names `Audit:Retention`. See [Audit log](https://orvano.dev/docs/start/audit-log/).

With a real domain in `ORVANO_DOMAIN`, point its DNS at your server and open ports 80 and 443. Caddy gets a Let's Encrypt certificate on its own. A name in `ORVANO_CONSOLE_DOMAIN` needs the same DNS record and gets its own certificate.

## Trust the local certificate

On `localhost`, Caddy signs the certificate with its own local authority, so browsers and tools warn until you trust its root. You can copy the root out and pass it to curl:

```bash
docker compose -f compose.yaml -f compose.build.yaml cp caddy:/data/caddy/pki/authorities/local/root.crt ./caddy-root.crt
```

```bash
curl --cacert caddy-root.crt https://localhost/healthz
```

To make your browser trust it, add `caddy-root.crt` to your system's trust store (on macOS, Keychain Access, System keychain, "Always Trust"). Or skip it and accept the warning, it is only your own machine.

## What runs where

- Only `caddy` publishes ports: 80 and 443 on TCP, 443 on UDP (HTTP/3).
- Seven networks: `client`, `edge`, `data`, `executor`, `docker`, `docker-socket` and `egress`; all but `client`, `edge` and `egress` have no way out to the internet. `caddy` reaches `orvano` only. `orvano` reaches Postgres and the executor. The executor cannot reach Postgres. On the `docker` network the executor reaches only `docker-guard`, which checks each request whole and passes on only the ones the sandbox needs. On `docker-socket` the guard alone reaches `docker-socket-proxy`, the one service that mounts the Docker socket (read only). The executor's own way out is the `egress` network, which carries only the function traffic its egress proxy allows.
- Function code runs in containers the executor creates on a separate internal network per project, with no route to Postgres, `orvano`, the Docker socket, the host or the internet. Check the sandbox with `docker compose -f compose.yaml exec orvano dotnet Orvano.Host.dll executor status`, which exits 0 when Docker and the runtime are ready. The [function sandbox page](https://orvano.dev/docs/start/function-sandbox/) covers gVisor, the egress allowlist and the risks that remain.
- The `orvano`, `orvano-executor` and `docker-guard` containers run as a non root user on a chiseled image (no shell, no package manager) with a read only root filesystem and no Linux capabilities. You debug them from their logs, or with a temporary debug container.
- Every log line from `orvano`, `orvano-executor`, `docker-guard`, `docker-socket-proxy` and `caddy` is one JSON object. Logs rotate at 10 MB, five files per container.
- `caddy` runs as uid 1654 with a read only root filesystem and no Linux capabilities. Before it starts, the one shot service `caddy-volumes` gives it its two volumes, then ends: `docker compose ps --all` shows it as exited with code 0. `Caddyfile` must be readable by every user (`chmod 644 Caddyfile`).
- The `client` network, which only `caddy` is on, has IPv6, so a visitor over IPv6 reaches Orvano with their own address. That needs Docker 27 or newer; set `ORVANO_IPV6=false` where Docker says it has no IPv6 address pool, then run `docker compose down` and `docker compose up -d`.
- Data lives in six named volumes: `postgres-data`, `orvano-storage` (uploaded files), `orvano-sites` (deployed site files), `orvano-functions` (function sources waiting for their build; nothing there needs a backup), `caddy-data` (certificates) and `caddy-config`.
- A function build starts from a runtime image (`orvano-runtime-node22`, `-dart3` or `-dotnet10`) of the same version as `orvano`, which the executor pulls the first time a project builds on it. To build them yourself instead, run `deploy/build-runtimes.sh ghcr.io/orvanohq` from a clone of the same version.

## Smoke test

`smoke-test.sh` starts the stack under its own project name (`orvano-smoke`) with its own throwaway settings, checks health, readiness during a Postgres outage, the network split, the logs and persistence, then removes everything it created. It needs bash, curl, jq and openssl beside Docker. It publishes Caddy on free loopback ports that Docker picks, not 80 and 443, so it runs beside your own stack:

```bash
./smoke-test.sh
```

## Contributors

You can run the same pieces without Compose through the Aspire AppHost, from the repo root:

```bash
dotnet run --project server/src/Orvano.AppHost
```

It starts Postgres 17, `orvano` and `orvano-executor` with a dashboard. There is no Caddy there; the smoke test covers the Caddyfile.
