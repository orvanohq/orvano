# 0089. Install script and server init: rationale

## Context

Today a self hoster installs Orvano by hand ("Install a release", spec 0029 and spec 0040): download the deploy bundle, check it, copy `.env.example`, generate a database password, a master key and an executor token with `openssl`, set the domain, start Compose, find the setup token in the logs, claim the instance in the browser, then set up SMTP on the console. Every step is a chance to get something wrong, and the ones that matter most (a weak password, a master key that is never backed up, an `.env` anyone on the machine can read) fail in silence.

The design spec promises one command (`curl -fsSL https://get.orvano.dev | sh`, and `orvano server init` doing the same from the CLI) that checks Docker, asks for the domain, the admin email and SMTP, writes the files with generated secrets to `/opt/orvano` and starts the stack, on a clean 2 vCPU, 4 GB server. Features 94 (setup check), 95 (upgrades) and 92 (landing page install steps) build on it, so its folder, its files and its CLI become the base every later server command reads.

Forces: the script runs as root on someone else's server and generates the secrets that protect everything else (Beta workflow level). The CLI is a Native AOT binary under MIT that may reference only `Orvano.Wire`, and already knows how to drive Docker Compose and claim an instance (`orvano dev`, spec 0059). Saving SMTP needs a signed in admin, and the claim refuses plain HTTP except to a loopback host (`HttpsGuard`). On a fresh server DNS may not point at it yet, so HTTPS may not work when the install ends. Releases are prereleases for now, so GitHub's "latest release" address does not exist yet.

The cost of not deciding: features 94 to 96 have no installed layout to build on, and the alpha keeps a manual path that only careful people get right.

## Options considered

### Option 1: Thin script that installs the verified CLI; `orvano server init` does the install (chosen)

The script only checks the machine, offers to install Docker, downloads the CLI archive for the release, checks it against `SHA256SUMS`, installs it and runs `orvano server init`. The CLI carries `compose.yaml`, `Caddyfile` and `.env.example` embedded at its own commit, asks the questions, writes the files, starts the stack and finishes setup through the orvano container's address on the Docker network.

**Pros**:
- One implementation of the install, in C#, tested with the CLI's fakes and the real harness; the script stays short enough to read before piping it.
- The CLI ends up on the server, ready for the later `server` commands.
- Finishing through the container's address works before DNS and HTTPS do, and keeps the password on the machine.
- Reuses what `orvano dev` already has (Compose calls, the claim, the cookie session, the scrubbed environment).

**Cons**:
- A larger download than a shell only install (the CLI binary, tens of MB).
- glibc only, as the CLI is.
- The password is typed in a terminal.

### Option 2: Everything in shell, `server init` a second copy in C#

The script does the whole install with `openssl`, `sed` and `curl`, and `orvano server init` reimplements it.

**Pros**:
- No binary download for the script path; works on musl.

**Cons**:
- Two implementations that drift; generating and placing secrets in shell is where quoting bugs live.
- The shell copy has no unit tests worth the name, and the claim and SMTP calls in `curl` would have to handle cookies, CSRF and retries by hand.

### Option 3: Script plus browser finish

The script (or the CLI) writes the files and starts the stack, then prints a one time setup link. The admin and SMTP are done in the browser; the SMTP answers seed the database through a new `ORVANO_SMTP_*` setting read at first start.

**Pros**:
- No password in a terminal.

**Cons**:
- A new server setting that puts the SMTP password in plain text in `.env` and a second way SMTP gets saved, against spec 0017's "SMTP lives in the database".
- The admin email asked by the installer would go unused or need yet another setting.
- Needs DNS and HTTPS to work before the person can finish.

### Option 4: A `cloud-init` or image based install (Packer images, marketplace images)

Ship prebuilt server images per cloud.

**Pros**:
- Fastest start on those clouds.

**Cons**:
- One image per cloud and per release, far more release machinery, and no answer for a server you already have. A later addition, not the base.

## Rationale

Option 1 puts the install where the project already tests Docker and API flows, so the part that generates secrets and claims the instance is covered by the same kind of tests as `orvano dev`, and the shell script shrinks to the bits only a shell can do (it must run before any binary exists). It also leaves the CLI on the server, which the upgrade, backup and status commands of features 95 and 96 need anyway.

Finishing the setup through the container's address is what makes "one command" true on a brand new server: DNS and certificates take time, but the bridge network is there the moment the stack is healthy, and the claim and SMTP calls never leave the machine. `HttpsGuard` exists to keep a password and a session cookie off the network in clear; a request from the host to its own container meets that intent, and the session is signed out at once. Option 3 avoids the terminal password but adds a second SMTP path and plain text SMTP credentials, which costs more than it saves. You chose Option 1's way of finishing, with SMTP optional and a failed test only a warning, so a missing mail account never blocks an install.

Integrity through `SHA256SUMS` over HTTPS is what the release already publishes, and it is the honest level until feature 98 adds signatures; making up a signing key now would need a secret this feature may not create. Docker comes from Docker's own apt repository with the key fingerprint pinned, not the convenience script Docker itself calls unfit for production, and only after a yes. Testing Ubuntu 24.04 and Debian 12 covers the systems most small servers run, and refusing musl early beats a confusing loader error from the CLI.

For Coolify and Dokploy, both own ports 80 and 443 through Traefik, so Orvano's Caddy cannot sit at the edge. Sending the platform's proxy straight to `orvano:8080` works with no new setting: Orvano already trusts `X-Forwarded-For` and `X-Forwarded-Proto` from private addresses one hop back (spec 0006), so the claim and sign ins see HTTPS, and the TLS ask endpoint (spec 0083) still refuses public callers because the forwarded client address is public. What this shape cannot do is serve the sites wildcard and custom domains, which depend on Caddy's on demand TLS; the page says so plainly instead of inventing a half working variant.

## Cross check

A read only review on another model (Sonnet) found 44 points; every fix is in the spec. The ones that changed a decision:

- The script no longer asks GitHub's API for the newest release. A released script is always stamped with its version and `get.orvano.dev` points at that asset, so the API lookup only added JSON parsing in `sh`, a rate limit and a second copy of spec 0077's channel rule. An unstamped copy now needs `--version`.
- A fresh folder with the `orvano` project's volumes still in Docker is refused (`cli.server_state_exists`): new secrets over an old database would lock Postgres out or make stored secrets unreadable.
- `.env` is written first, and a folder holding only this command's own files counts as empty, so a run cut short is finished by the next run instead of refused.
- The stack is started with an explicit pull (its own error, since the GHCR packages must be public) and a health wait of its own instead of `up --wait`, which gives up at the first `unhealthy` mark that slow first migrations on 2 CPUs can cause.
- An SMTP failure after the claim is a warning, never a stop: the claim cannot be undone, and a rerun skips SMTP on a claimed instance.
- Rootless Docker and `userns-remap` are detected and refused instead of only being listed as not covered; Docker Desktop for Linux and a remote `DOCKER_HOST` fall back to the browser claim (`cli.server_unreachable`).
- Every line the command writes passes a redactor holding each secret, because Compose can echo `.env` fragments in its errors.
- The harness checks `oom_kill 0` and the stack's memory in use, since a container capped at 4 GiB can never report more.

## Platform notes

From the Coolify v4 and Dokploy docs, read while writing this spec (to be checked again when the page is written):

- Coolify: a Docker Compose Empty resource takes the pasted file; a domain is attached per service with the container port as a suffix (`https://orvano.example.com:8080`); magic variables generate secrets (`SERVICE_HEX_64_<ID>`, `SERVICE_REALBASE64_<ID>` for true base64 of random bytes); published `ports:` bypass the proxy; wildcard certificates need Traefik's DNS challenge. The docs do not say how `internal: true` networks or a socket mount behave, so the page asks you to check those.
- Dokploy: a Compose service with a Domains tab that sets the service and container port and adds Traefik labels; UI variables land in a `.env` beside the file and reach containers only through `${VAR}` or `env_file` (Orvano's file uses `${VAR}`, so that works); `container_name` is discouraged; isolated deployments avoid name clashes (Orvano's services are named `postgres`, `orvano`, so turn it on). No documented wildcard recipe.
- Neither documents whether its Traefik sends `X-Forwarded-Proto`; Traefik does by default, and the Traefik check in `verify.md` proves Orvano accepts it.

## References

Omitted (no references section requested).
