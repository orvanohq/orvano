# 0089. Install script and server init

**Date**: 2026-12-14
**Status**: Accepted

> Amended 2026-12-31 by [spec 0105](../0105-console-address/index.md): `orvano server init` takes `--console-domain`, checks both names' DNS and certificates, and claims on the console host. A new code, `cli.server_console_domain`.

## Summary

This spec takes you from a bare Linux server to a running, claimed Orvano with one command: `curl -fsSL https://get.orvano.dev | sudo sh`. The script is small on purpose. It checks the machine, offers to install Docker from Docker's own package repository, downloads the `orvano` CLI from the release and checks it against the release's `SHA256SUMS`, then hands over to `orvano server init`. That command does the real work in one place: it asks for your domain, admin email and password and (optionally) SMTP, writes `.env` full of freshly generated secrets, `compose.yaml` and `Caddyfile` to `/opt/orvano` with tight permissions, starts the stack, claims the instance for you, saves SMTP and sends a test email. Running it again is safe: it never replaces a secret. A new CI job proves the whole path inside fresh Ubuntu 24.04 and Debian 12 containers capped at 2 CPUs and 4 GB, and a docs page explains how to run Orvano under Coolify or Dokploy instead.

## Requirements

**User stories**:
- As a self hoster with a fresh server, I want one command that leaves me with a running Orvano I can sign in to, so that I do not have to read the Compose docs or invent secrets.
- As a self hoster, I want the installer to tell me plainly what it needs (Docker, ports, a domain) and to offer to install Docker, so that a bare server is enough.
- As a self hoster, I want every secret generated for me and kept only in a file nobody else can read, so that a weak or leaked password never starts my instance.
- As an operator who automates servers (cloud init, Ansible), I want the same install with flags and no prompts, and a rerun that changes nothing, so that I can run it unattended and repeatedly.
- As a self hoster who already runs Coolify or Dokploy, I want a page that tells me how to run Orvano there, and what I give up, so that I do not fight two proxies for ports 80 and 443.

**Acceptance criteria** (the contract, each checkable on its own):

*The install script (`deploy/install.sh`, served as `install.sh` from each release)*

- **AC-1**: The script is POSIX `sh` (it runs under `dash` and `bash`), wraps everything in functions and calls `main "$@"` on its last line, so a download cut short runs nothing. It refuses, with a plain one line reason on stderr and exit `1`, when: the system is not Linux; the machine is not `x86_64`/`amd64` (RID `linux-x64`) or `aarch64`/`arm64` (RID `linux-arm64`); the C library is musl (`/etc/alpine-release` exists, a `/lib/ld-musl-*` file exists, or `ldd --version` says musl when `ldd` exists); it does not run as root (the message shows `curl -fsSL https://get.orvano.dev | sudo sh`); or `curl`, `tar`, `sha256sum`, `mktemp`, `uname`, `awk` or `grep` is missing.
- **AC-2**: The version comes from, in order: `--version <v>` (or `--version=<v>`), the `ORVANO_VERSION` environment variable, else the stamped line `ORVANO_INSTALL_VERSION="<v>"` (each release stamps its copy; the repo copy holds `""`). With none of the three, the script stops with exit `1` and `pass --version <v>` (it never asks GitHub's API: a released script is always stamped). A leading `v` is dropped, and a version that is not SemVer (spec 0029's rule) is refused. Downloads come from `$ORVANO_DOWNLOAD_URL/v<version>/` (default `https://github.com/orvanohq/orvano/releases/download`); only an `https://` or `file://` base is accepted (`file://` is for tests and mirrors on disk: its `SHA256SUMS` comes from the same place, so it proves no more than the disk), and `curl` runs with `--proto '=https,file' --tlsv1.2 -fsSL --retry 3`.
- **AC-3**: The script downloads `SHA256SUMS` and `orvano-cli-<version>-<rid>.tar.gz` into a new `mktemp -d` folder (removed on exit by a trap), finds the archive's line in `SHA256SUMS` by an exact compare of the name field (`<hash>  <name>` or `<hash> *<name>`; exactly one line, a 64 character lower case hex hash), and stops with exit `1` and `the download of <file> does not match SHA256SUMS` on any difference, before anything is extracted. It then extracts only the member `orvano-cli-<version>-<rid>/orvano` with `--no-same-owner`, checks it is a regular file and not a link, checks that its `--version` prints exactly the version, and installs it as `/usr/local/bin/orvano` mode `0755` through `mktemp /usr/local/bin/.orvano.XXXXXX` (removed by the trap on failure) and a `mv`, so a failed run never leaves a half written binary. Any failure leaves an earlier `/usr/local/bin/orvano` untouched.
- **AC-4**: Docker counts as ready when `docker version --format '{{.Server.Version}}'` answers and `docker compose version --short` answers. When `docker` is missing, the script installs it only after a yes: `--install-docker`, or `y` to the question `Docker is not installed. Install Docker Engine from Docker's apt repository now? [y/N]` read from `/dev/tty`. With no terminal and no flag it stops with exit `1` and the hint to rerun with `--install-docker` or to install Docker first (with `--no-init` it warns instead and still installs the CLI). It installs only on `ID=ubuntu` or `ID=debian` from `/etc/os-release` (any other system gets Docker's install docs link and exit `1`), with `DEBIAN_FRONTEND=noninteractive`, `NEEDRESTART_MODE=a` and `apt-get -o DPkg::Lock::Timeout=300` (a fresh server's unattended upgrades hold the lock): `apt-get update`, install `ca-certificates`, `curl` and `gnupg`, download `https://download.docker.com/linux/<ID>/gpg` into the temporary folder, refuse (and delete it) unless the first `fpr:` line of `gpg --show-keys --with-colons` is exactly `9DC858229FC7DD38854AE2D88D81803C0EBFCD88`, install it as `/etc/apt/keyrings/docker.asc` (mode `0644`), write `/etc/apt/sources.list.d/docker.list` with `signed-by` that file, the architecture from `dpkg --print-architecture` and the codename (`UBUNTU_CODENAME`, else `VERSION_CODENAME`), `apt-get update` again (a failure here removes `docker.list` and says Docker's repository has no packages for this release, so install Docker yourself), install `docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin`, start Docker (`systemctl enable --now docker` when `/run/systemd/system` exists, else `service docker start`) and wait up to 60 seconds for `docker version` to answer. Docker present but its daemon down, or Compose missing, stops with a clear message and never reinstalls; Compose missing names the `docker-compose-plugin` package (Docker's repository) and `docker-compose-v2` (Ubuntu's own `docker.io`).
- **AC-5**: After the CLI and Docker are in place, the script runs `/usr/local/bin/orvano server init` with every argument it does not know itself, in their order, in place of itself (`exec`), after `ulimit -c 0` so no core dump of a run that holds passwords is written. When `( : </dev/tty )` succeeds, the command's standard input is `/dev/tty`, so the prompts work under `curl | sh`; otherwise standard input stays as it is and the CLI runs with no prompts (AC-9). `--no-init` stops after installing the CLI and prints `Next: run sudo orvano server init`. `--help` prints the script's own flags, points at `orvano server init --help` for the rest, and passes nothing on. The script prints its progress as `orvano install: <step>` lines on stderr and never prints, writes or logs a secret (it handles none).
- **AC-6**: Each release uploads the stamped `install.sh` (the repo file with only its `ORVANO_INSTALL_VERSION=""` line set to the version) beside the other assets and lists it in `SHA256SUMS`. The release dry run builds it, and the post publish check downloads it and checks its hash.

*`orvano server init`*

- **AC-7**: `orvano server init` exists in the CLI (spec 0031's rules apply: `--json`, `--dry-run`, `--no-input`, exit code classes; the codes are listed under *Error codes*). Before it asks anything or writes anything it checks, in this order:
  - the host is Linux (else `cli.server_unsupported`);
  - the folder (`--dir`, default `/opt/orvano`, an absolute path) is not a link and can be created and written: the folder itself when it exists, else its nearest existing parent; for the default folder that means running as root (else `cli.server_needs_root`, hint `sudo orvano server init`);
  - Docker answers with Linux containers and Engine `25.0` or newer (`cli.docker_unavailable`, the new `cli.docker_engine_too_old`), is not rootless and has no `userns-remap` (amended 2027-01-01: a `docker info` that fails is `cli.docker_unavailable`; `docker info --format '{{json .SecurityOptions}}'` holds neither `name=rootless` nor `name=userns`, else `cli.server_unsupported` naming it: the socket proxy needs the root Docker socket), and Compose is `2.24.4` or newer (`cli.docker_compose_too_old`);
  - on a fresh install (no `<dir>/.env`): Docker holds no container or volume of the Compose project `orvano` (`docker volume ls` and `docker ps -a` filtered by `label=com.docker.compose.project=orvano`; else `cli.server_state_exists`, with the hint to put the old `.env` back in the folder, or remove the old stack and its data with `docker compose -p orvano down -v`), and TCP ports 80 and 443 can be bound on both `0.0.0.0` and `::` (an address family the kernel does not support counts as free; else `cli.server_port_in_use`, naming the port and linking the Coolify and Dokploy page; amended 2027-01-01: UDP port 443 too, which Caddy publishes for HTTP/3, since Docker starts no container whose port is taken).

  It warns, without stopping, when: the machine has fewer than 2 CPUs (`Environment.ProcessorCount`) or less than 3.5 GiB of memory (`MemTotal` of `/proc/meminfo`); less than 10 GiB is free under the folder (its nearest existing parent) or under Docker's data root (`docker info --format '{{.DockerRootDir}}'`); an address of this machine's network interfaces lies in `10.213.0.0/16`, the default sandbox pool (naming `ORVANO_SANDBOX_SUBNET_POOL` in `.env`).
- **AC-8**: In a terminal it asks, in this order, on stderr:
  - the domain: `localhost`, or a DNS name of two or more labels, 253 characters at most, each label 1 to 63 of `a-z`, `0-9` and `-` with no `-` at either end, no trailing dot, already in ASCII (punycode for international names); it is trimmed and lower cased, a bare IP address is refused because Caddy's certificate needs a name, and anything else is asked again;
  - the admin email (spec 0010's email rule);
  - the admin's name (default `Admin`, trimmed, spec 0010's name rule);
  - the organization name (default `Orvano`, trimmed, 1 to 63 characters);
  - the admin password twice with no echo, after the line `12 characters or more. Known breached passwords are refused while the server can reach the internet.` (12 characters or more, both the same, asked again otherwise);
  - `Set up SMTP now? [Y/n]` and, on yes, the host, the security (`starttls` default, `tls` or `none`), the port (default by security: `587` for `starttls`, `465` for `tls`, `25` for `none`), the username (optional), the password with no echo (asked only when a username was given, and then required), the from address (default `no-reply@<domain>`, spec 0010's email rule) and the from name (optional).

  For a real domain it then looks up the domain's A and AAAA records and prints them with the line `check they point at this server`, or warns that the domain has no record yet and Caddy gets its certificate once it points here. It never asks for anything it reads from flags.
- **AC-9**: The command is interactive when spec 0031's rule says so (stdin is a terminal, no `CI`, no `--no-input`). With no prompts it needs `--domain`, `--admin-email`, `--admin-password-file`, and either `--smtp-host` with `--smtp-from` or `--no-smtp`; each missing one is `cli.input_required` naming the flag. On a rerun (AC-16) the admin and SMTP flags are needed, read and checked only when the instance is not claimed yet. The optional flags are `--admin-name`, `--organization`, `--smtp-port`, `--smtp-security`, `--smtp-username`, `--smtp-password-file`, `--smtp-from-name`, `--dir` and `--image-tag`. `--smtp-username` and `--smtp-password-file` come together or not at all. A password comes only from a no echo prompt or a `--*-password-file` (a path, or `-` for standard input when you run the CLI yourself, not under the script; read once, one trailing newline removed); no flag takes a password as a value. A bad value in a flag is `cli.input_invalid` naming the flag, with the rules of AC-8.
- **AC-10**: A fresh run first refuses a folder that already holds anything but the lock and this command's own leftovers (`cli.server_dir_not_empty`), before any prompt and before the folder's mode or contents change. On a fresh folder it then, in this order: creates the folder and sets its mode to `0700` (explicitly, whatever the umask); takes the lock (AC-16); checks the folder holds nothing but the lock and this command's own leftovers (`.env.*.tmp`, `compose.yaml`, `Caddyfile` and their `.tmp` files), else `cli.server_dir_not_empty`; writes `.env` (mode `0600`) and then `compose.yaml` and `Caddyfile` (mode `0644`, byte for byte the files embedded in this CLI, which equal `deploy/compose.yaml` and `deploy/Caddyfile` of its commit). `.env` comes first, so a run cut short is finished by the next run (AC-16). Every file is written to a new temporary file in the folder (created exclusive, with its mode set explicitly after creation), then moved into place; the folder and every target are refused when they are links. `.env` is the embedded `deploy/.env.example` with a header that names the command, the date and the warning to keep the file private and back up `ORVANO_MASTER_KEY` apart from the database, with the line matching `^ORVANO_VERSION=` set to `--image-tag` (default the CLI's own version; a CLI whose version holds `-dev` refuses to run without `--image-tag`, since no image of that tag is published), and these commented lines replaced in place by set ones, each matched as the whole line `# <NAME>=` (with or without its example value after the `=`; exactly one such line per name, which `ServerAssetTests` checks, so `ORVANO_MASTER_KEY` never matches `ORVANO_MASTER_KEY_FILE`): `POSTGRES_PASSWORD` (64 lower case hex characters), `ORVANO_MASTER_KEY` (base64 of 32 random bytes), `ORVANO_EXECUTOR_TOKEN` (64 lower case hex characters), `ORVANO_SETUP_TOKEN` (32 characters of the Crockford alphabet `0123456789ABCDEFGHJKMNPQRSTVWXYZ`) and `ORVANO_DOMAIN`. Every value comes from `RandomNumberGenerator`; no two installs share one. The files are owned by the user who runs the command (root for the default folder).
- **AC-11**: It starts the stack with `docker compose --project-name orvano --project-directory <dir> --file <dir>/compose.yaml --env-file <dir>/.env`, first `pull --policy missing` (a failure is the new `cli.server_images_unavailable`, naming the tag and saying the packages at `ghcr.io/orvanohq` must exist and be public), then `up --detach`, then it reads `ps --all --format json` every 2 seconds until all five services (`caddy`, `orvano`, `orvano-executor`, `docker-socket-proxy`, `postgres`) are running and healthy, for up to 600 seconds. An `unhealthy` service is not fatal before the deadline (its health check can trip while first start migrations run on 2 CPUs); a service that exited, or the deadline, is `cli.server_start_failed` naming the services that are not healthy, with the hint `docker compose --project-directory <dir> logs` and "run orvano server init again; it keeps your settings". Every `docker` call runs with spec 0059's `KeepVariable` unchanged: no `ORVANO_*`, `COMPOSE_*`, `POSTGRES_*` or `__` variable of the CLI's environment, while `PATH`, `HOME` and `DOCKER_*` stay, so only `.env` configures the stack. Compose's progress goes to stderr through the redaction of AC-17.
- **AC-12**: Once the stack is healthy, it reaches orvano directly on the Docker network, never through a published port, so this works before DNS and HTTPS are ready: the container from `docker compose ... ps -q orvano`, its address from `docker inspect --format` reading only the `IPAddress` of the network labeled `com.docker.compose.network=edge` (never the whole inspect document, which holds the container's environment), port `8080`, with `Host: localhost` and, on a change, `Origin: http://localhost` (the request's own origin, which `AuthorizeStage` accepts), and no HTTP proxy (the handler has `UseProxy` off). It waits up to 120 seconds for `/readyz`; no address, or `/readyz` unreachable after that, is `cli.server_unreachable` (Docker Desktop for Linux, a remote `DOCKER_HOST`), with the hint to finish in the browser at `https://<domain>/console/setup/` with the setup token from `<dir>/.env`. It reads `GET /v1/setup`, and when the instance is not claimed it claims it (`POST /v1/setup/claim` with the setup token from `.env`, the email, name, password and organization), keeping the `__Host-orvano_session` cookie by hand as `orvano dev` does. In a terminal, a password the server refuses (`request.validation_failed` on `password`, such as a known breached password) is asked again, up to three tries; with no terminal, or after the third, it stops with the server's reason (exit `6`). It then waits up to 60 seconds for the admin to be a member (as `orvano dev` does).
- **AC-13**: With SMTP given, it saves it with `PATCH /v1/email/smtp` on that session (cookie, `Origin` and `Orvano-Csrf`, 30 second timeout) and sends `POST /v1/email/smtp/test` to the admin email (60 second timeout). Neither failure stops the run, since the instance is already claimed and a rerun would skip SMTP: a refused or failed save is the warning `SMTP was not saved: <reason>. Your instance is claimed: sign in at https://<domain>/console/ and set SMTP on the Instance settings page.` (`smtp: failed`), and a failed test send is the warning that shows the mail server's error and says the settings are saved and can be fixed on that page (`smtp: test_failed`). Either way it then signs the session out (`DELETE /v1/account/session`). It saves no CLI login and writes no `credentials.json`.
- **AC-14**: For a real domain it then checks HTTPS through Caddy on this machine for up to 90 seconds: a TLS connection to `127.0.0.1:443` with the domain as SNI. `ok` only when the handshake completes, the chain validates against the system's roots and the certificate names the domain; anything else (a TLS alert because Caddy has no certificate yet, an untrusted chain) is `pending`, with the warning that DNS for the domain must point here with ports 80 and 443 open, that Caddy keeps trying, and that a domain whose AAAA record points elsewhere fails Let's Encrypt's check. For `localhost` it checks nothing and reports `local` (Caddy's own local certificate). Neither outcome fails the run.
- **AC-15**: It ends with a summary on stdout: the console address (`https://<domain>/console/`), the folder, the version, the SMTP result, the HTTPS result, every warning, the next steps (sign in, `orvano login --url https://<domain>` from your own machine, the wildcard DNS record `*.sites.<domain>` for sites) and the reminder to back up `<dir>/.env`. `--json` writes one document instead: `dir`, `domain`, `url`, `version`, `claimed` (`true`, or `false` when it was claimed before) and `already_claimed`, `smtp` (`saved`, `skipped`, `test_failed`, `failed`, `unchanged`), `https` (`ok`, `pending`, `local`) and `warnings` (every warning of the run, as strings).
- **AC-16**: Running it again is safe. The lock is an exclusive `FileStream` (`FileShare.None`, mode `0600`) on `<dir>/.init.lock`, taken right after the folder exists and held to the end (`cli.server_busy` while another run holds it). When `<dir>/.env` exists it never writes `.env` again and never regenerates a value; it reads the domain from it (`KEY=value` lines, comments and blank lines skipped, surrounding quotes and a trailing `\r` removed; amended 2027-01-01: each line as Compose reads it, so spaces around the name do not count, a quoted value ends at its closing quote and another one before ` #`, and the backup path `server init` writes is in single quotes when Compose would read it otherwise; no `ORVANO_DOMAIN` means `localhost`, the Compose default), and a `--domain` that differs is `cli.server_already_initialized` with the hint to edit `.env`. It writes `compose.yaml` or `Caddyfile` only when one is missing (a file that differs from the embedded one is left alone with a note that upgrades come with `orvano server upgrade`), skips the port and leftover state checks, starts the stack and reads `GET /v1/setup`. When the instance is claimed, it skips the claim and SMTP, ends with `claimed: false`, `already_claimed: true`, `smtp: unchanged` and exit `0`, and never reads a password file. When it is not claimed yet (an earlier run stopped after the start), it asks for or reads the admin and SMTP and claims as on a fresh install; when `.env` holds no `ORVANO_SETUP_TOKEN` (a manual install), it stops with `cli.server_claim_needs_token` pointing at First run.
- **AC-17**: No secret leaves `.env` and the claim and SMTP request bodies: the database password, master key, executor token, setup token, admin password and SMTP password never appear on stdout, stderr, in `--json`, in `--dry-run` output, in an error, in a process argument (every `docker` call takes `--env-file`, never a value) or in any file but `.env`. Every line the command writes, Compose's passed through output and every error's text pass a redactor holding each of these values and their JSON escaped and URL encoded forms (it replaces one with `[redacted]`; a value under 6 characters, which only an SMTP password can be, is not held, since it would hide ordinary words), and the command never runs `docker compose config` or reads a whole `docker inspect`. `--dry-run` runs the checks of AC-7 (the root need is a warning there, not a stop), then prints the plan (the folder and files with their modes, the setting names it would generate with no values, the Compose commands, and the claim, SMTP and test steps) and changes nothing.

*Proof and docs*

- **AC-18**: `deploy/install-test.sh <ubuntu|debian>` proves the whole path on a fresh distro container (`ubuntu:24.04` or `debian:12`) started privileged with `--cpus 2 --memory 4g` and a named Docker volume as its `/var/lib/docker` (so the inner Docker's overlay storage works). It:
  - serves a local release folder (the stamped script, a CLI archive built from the checkout for the host's architecture, `SHA256SUMS`) through `ORVANO_DOWNLOAD_URL=file:///release`;
  - runs the script with `--install-docker --no-init` and checks Docker runs and `orvano --version` (these containers have no systemd, so the `service docker start` branch runs; the `systemctl` branch is covered by a unit check of the script's choice only);
  - checks a tampered archive is refused and leaves the binary as it was;
  - loads into the inner Docker the five images the stack runs (the three Orvano images built from the checkout under one test tag, `postgres:17` and `wollomatic/socket-proxy:1.14.0`), so nothing is pulled and no registry login is needed;
  - starts Mailpit (`axllent/mailpit`, the smoke test's pin) on the inner Docker's default bridge with port `1025` published, and runs `orvano server init --no-input --image-tag <test tag> --domain localhost --admin-password-file ... --smtp-host <the inner bridge's gateway> --smtp-port 1025 --smtp-security none --smtp-from ...`;
  - checks the file modes and owners, every generated value's shape, that all five services are healthy, `https://localhost/readyz` through Caddy, a password sign in through Caddy (so the claim's cookie and password work for real), the test email in Mailpit, that no generated value, password or setup token appears in the command's output or in any container log, that the outer container's cgroup `memory.events` shows `oom_kill 0`, and that the server's anonymous memory once healthy (the outer container's cgroup `memory.stat`: the stack plus Docker itself, since the nested Docker has no memory controller of its own and `docker stats` reads 0 there) is under 3 GiB;
  - runs the command again and checks it exits `0` with `already_claimed: true` and `.env` unchanged;
  - cleans up only what it made (containers, volumes, network and its temporary folder, all named `orvano-install-test-*`), also on failure.
- **AC-19**: CI runs AC-18 on every pull request whose changed paths could change it (the new `install` output of `.github/scripts/ci-changes.sh`: `deploy/install.sh`, `deploy/install-test.sh`, every input of the `images` output, `cli/**` and `.github/scripts/release-install.sh`), as the job `Install script test` with one leg per distro, and runs `shellcheck` on `deploy/install.sh` (as `sh`) and `deploy/install-test.sh` in `release-check`.
- **AC-20**: The docs gain `/docs/start/install/` (the one command, what it asks, the flags for unattended installs, what lands in `/opt/orvano`, running it again, what to back up, the tested systems Ubuntu 24.04 and Debian 12 and that other glibc systems work with Docker installed first), `/docs/start/coolify-and-dokploy/` (per AC-21), the new `cli.` codes on `/docs/cli/reference/`, a pointer from `/docs/start/install-a-release/` to the script, and an install section in `deploy/README.md`. Every `orvano` command shown parses (`DocsCommandLineTests`). `RELEASING.md` says where `get.orvano.dev` must point (*Hosting*).
- **AC-21**: The Coolify and Dokploy page documents the one supported shape: the platform keeps ports 80 and 443 and its own proxy terminates TLS for the Orvano domain and forwards it to `orvano` on port `8080` (no Orvano `caddy` service); the Compose file is the release's `compose.yaml` with the `caddy` service removed; the required settings and how to generate them; that Orvano trusts the proxy's `X-Forwarded-For` and `X-Forwarded-Proto` because the proxy reaches it from a private Docker network (a proxy on a public address would not be trusted); to keep port `8080` unpublished; to strip an incoming `Orvano-Custom-Domain` header at the proxy; and what does not work in this shape (static sites on the wildcard and custom domains, both of which need Orvano's own Caddy) with the alternative of giving the server's ports to Orvano's Caddy. The shape is checked once by hand with a Traefik container in front of `orvano:8080` (claim and sign in over HTTPS, a client address from `X-Forwarded-For`), recorded in `verify.md`.

## Decision

**Chosen option**: Option 1: a thin `sh` bootstrapper that installs the verified CLI, and `orvano server init` in the CLI doing everything else, finishing setup through the Docker network.

One implementation of the install lives in the C# CLI (tested with the CLI's fakes and the harness), and the shell script only gets that CLI onto the machine safely.

**Implementation skills**: `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`) for the Compose calls and the harness, `caddy-reverse-proxy` (`dimdasci/vps-setup`, `.claude/skills/caddy-reverse-proxy/`) for the HTTPS check and the platform page, `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`) for the new CLI code.

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| `docs/design/spec.md`, *Install, upgrade, backup* | The script "writes `docker-compose.yml` and `.env`" | It writes `compose.yaml`, `Caddyfile` and `.env` (the repo's names since spec 0002), and `orvano server init` also claims the instance and saves SMTP |
| `docs/design/spec.md`, repo layout | `deploy/ ... install.sh` | Unchanged; `deploy/install-test.sh` joins it |
| Spec 0029 (release) | Eight assets, `SHA256SUMS` over the seven archives | Nine: `install.sh` joins them, and `SHA256SUMS` covers eight files |
| Spec 0059 (`orvano dev`) | `DevDocker` owns the Docker checks | The checks move to a shared `Core/DockerChecks` both use, with the same `KeepVariable`; `orvano dev` behaves the same |
| Spec 0040 (alpha gate) | `tools/alpha-gate/server-up.sh` installs a release by hand | Unchanged; it stays the gate's literal "Install a release" path |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `deploy/install.sh` | The script (AC-1 to AC-5), MIT like the CLI it installs (a header line says so) |
| `deploy/install-test.sh` | The harness (AC-18) |
| `deploy/install-script-test.sh` | The script's unit tests: every refusal, the version, mirror and `SHA256SUMS` rules, the member checks and `start_docker`'s choice, under `dash` and `bash` with stubbed commands (AC-1 to AC-5), run in `release-check` |
| `cli/Orvano.Cli/Commands/Server/` | `ServerCommands` (the `server` group, `init`), `ServerInit` (the order of AC-7 to AC-16), `ServerFolder` (paths, the lock, the emptiness rule, the atomic writes with modes), `ServerEnv` (the `.env` builder and reader, the generators), `ServerAnswers` (prompts and flags into one record, the domain and SMTP rules), `ServerStack` (the Compose arguments, pull, start and health wait, the container address), `ServerSetup` (readiness, claim, SMTP, test, sign out against the container address, and `ServerHttps`, the DNS lines and the HTTPS check), `ServerProbe` (the checks of AC-7 and the machine warnings through `CliHost` seams), `ServerModels` (the request, answer and result records and `ServerJsonContext`), `Redactor` |
| `cli/Orvano.Cli/Core/DockerChecks.cs` | Engine, Compose, rootless and `userns` checks and `KeepVariable`, shared with `orvano dev` |
| `cli/Orvano.Cli/Core/CliHost.cs` | `CliHost` becomes a record (the command wraps its writers with `with`) with new seams: `ReadSecret` (a no echo line), `Os`, `IsRoot`, `ProcessorCount`, `MemoryBytes`, `FreeBytes(path)`, `InterfaceAddresses`, `CanBind(int port, bool udp)` (binding `0.0.0.0` and `::`), `ResolveHost`, `CheckTls` (an address and an SNI name; null when the handshake validates, else the reason), `DirectHandler` (the `UseProxy` off handler for the container address); the real ones live in `Core/MachineProbe.cs` |
| `cli/Orvano.Cli/Orvano.Cli.csproj` | Embeds `deploy/Caddyfile` and `deploy/.env.example` (compose.yaml is already embedded) |
| `cli/Orvano.Cli/Core/CliErrors.cs` | The codes under *Error codes* |
| `cli/Orvano.Cli.Tests/Server/` | Unit tests through `Cli.RunAsync` with `FakeDocker`, `FakeApi` and fake seams; `ServerAssetTests` (embedded files equal the repo's; each generated name has exactly one `# <NAME>=` line in `.env.example`; `ORVANO_VERSION=` once) |
| `cli/commands.yaml` | Nothing: the command has no operation; `ServerInitCommandTests` pins it as `InitCommandTests` does for `init` |
| `.github/scripts/release-install.sh` | Writes the stamped `install.sh` (AC-6), tested by `release-test.sh` |
| `.github/workflows/release.yml` | The packages job runs `release-install.sh`; Collect adds `install.sh` to the `SHA256SUMS` list (8 files); Publish's upload list adds it (9 assets); the post publish check downloads it and `sha256sum --check` covers it |
| `.github/workflows/ci.yml`, `.github/scripts/ci-changes.sh` | The `install` output and the `Install script test` job (AC-19); shellcheck in `release-check` |
| `cli/Orvano.Cli.Tests/DocsCommandLineTests.cs` | Reads `sudo orvano ...` as an `orvano` command, so the install page's commands are parsed too |
| `website/src/content/docs/docs/start/install.mdx`, `coolify-and-dokploy.mdx`, `install-a-release.mdx`, `known-gaps.mdx`, `cli/reference.mdx`, the sidebar | AC-20, AC-21 |
| `deploy/README.md`, `RELEASING.md` | AC-20 |

### Error codes

| Code | Exit | When |
|---|---|---|
| `cli.server_unsupported` | 9 | Not Linux; rootless Docker or `userns-remap` |
| `cli.server_needs_root` | 4 | The folder cannot be created or written as this user |
| `cli.docker_unavailable` (existing) | 9 | No Docker, no daemon, not Linux containers |
| `cli.docker_engine_too_old` | 9 | Engine below 25.0 |
| `cli.docker_compose_too_old` (existing) | 9 | Compose missing or below 2.24.4 |
| `cli.server_state_exists` | 7 | A fresh folder, but Docker holds the `orvano` project's containers or volumes |
| `cli.server_port_in_use` | 7 | TCP 80 or 443 taken on a fresh install |
| `cli.server_dir_not_empty` | 7 | The folder holds other files and no `.env` |
| `cli.server_busy` | 7 | Another run holds `.init.lock`, or wrote `.env` while this fresh run asked its questions (run it again, as a rerun) |
| `cli.server_already_initialized` | 7 | `--domain` differs from `.env` |
| `cli.server_claim_needs_token` | 7 | Not claimed and no setup token in `.env` |
| `cli.server_images_unavailable` | 9 | `compose pull` failed |
| `cli.server_start_failed` | 1 | A service exited or not all healthy within 600 seconds |
| `cli.server_unreachable` | 9 | orvano has no edge address or `/readyz` never answered there |
| `cli.input_required`, `cli.input_invalid` (existing) | 2, 6 | AC-9 |

### The install script, step by step

1. Parse flags: `--version <v>` or `--version=<v>`, `--install-docker`, `--no-init`, `--help`; everything else is kept, in order, for `orvano server init`.
2. Checks of AC-1.
3. Version of AC-2.
4. Docker of AC-4 (before the CLI download, so a refusal costs nothing).
5. Download and install of AC-3.
6. Hand over of AC-5.

### Hosting

`get.orvano.dev` is a plain HTTPS redirect you set up once (Orvano's code never touches DNS). It points at one exact release's asset, `https://github.com/orvanohq/orvano/releases/download/v<version>/install.sh`, and the release job `Install link` moves it once the release passed its own checks (spec [0103](../0103-cloudflare-deploys/index.md), which replaced the plan to point it at `releases/latest` from the first stable release on). Until the redirect exists, the docs give the GitHub release address.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Script | Version | `--version`, `ORVANO_VERSION`, else the stamped line (AC-2) |
| Script | RID | `uname -m` (AC-1) |
| Script | Download base | `ORVANO_DOWNLOAD_URL`, else the GitHub release download address |
| Script | Archive hash | The release's `SHA256SUMS` |
| Script | Docker key fingerprint | The constant `9DC858229FC7DD38854AE2D88D81803C0EBFCD88`, Docker's published release key |
| Script | Docker repo codename and arch | `/etc/os-release`, `dpkg --print-architecture` |
| init | Folder | `--dir`, default `/opt/orvano` |
| init | Image tag | `--image-tag`, default the CLI's `Version` (refused when it holds `-dev`) |
| init | Domain, admin email, name, organization, password | Prompts or flags (AC-8, AC-9); on a rerun the domain comes from `.env` |
| init | SMTP host, port, security, username, password, from, from name | Prompts or flags; the port defaults by security, the from address to `no-reply@<domain>` |
| init | Generated secrets | `RandomNumberGenerator`, formats of AC-10 |
| init | `compose.yaml`, `Caddyfile`, `.env` template | The CLI's embedded copies of `deploy/` |
| init | orvano's address | `docker compose ps -q orvano`, then `docker inspect --format` of its `edge` network's `IPAddress` |
| init | Setup token for the claim | `ORVANO_SETUP_TOKEN` in `.env` |
| init | CSRF token | `csrf_token` of `GET /v1/account/session` after the claim |
| init | Claimed or not | `GET /v1/setup` `claimed` |
| init | Test email recipient | The admin email |
| init | CPUs, memory, free disk | `Environment.ProcessorCount`, `MemTotal` of `/proc/meminfo`, `DriveInfo` of the folder (nearest existing parent) and of `docker info --format '{{.DockerRootDir}}'` |
| init | Interface addresses | `NetworkInterface.GetAllNetworkInterfaces()` unicast IPv4 addresses |
| init | Rootless or `userns` | `docker info --format '{{json .SecurityOptions}}'` |

### Key invariants

- `.env` is written once per folder and never rewritten by this command; no run regenerates a secret.
- No secret value reaches anything but `.env` and the two request bodies (AC-17), and every output passes the redactor.
- The stack's settings come only from `.env` (the scrubbed environment of AC-11).
- The CLI's embedded `compose.yaml`, `Caddyfile` and `.env.example` equal `deploy/` at its commit (`ServerAssetTests`, beside `DevAssetTests`).
- The script installs nothing it has not checked against `SHA256SUMS`, and installs Docker only after a yes.
- A fresh install never starts over data Docker still holds for the `orvano` project.

### Security model

- The script runs as root and so does `server init` for the default folder. They are the operator's own tools on the operator's own server; nothing they do is reachable from the network.
- Integrity: HTTPS to GitHub plus `SHA256SUMS` from the same release. This catches a broken or swapped download from a mirror, not a compromised release; signatures come with feature 98, and the script checks them from then on.
- Docker comes only from Docker's apt repository, its key pinned by fingerprint.
- The claim goes over plain HTTP to the container's address on the host's own bridge network, which never leaves the machine; `Host: localhost` satisfies `HttpsGuard`, which is meant to keep cookies and passwords off the internet, and they stay on the machine here. Anyone who could read that bridge is already root or in the `docker` group. The session ends at once.
- `.env` is `0600` in a `0700` folder owned by root; the setup token in it does nothing once the instance is claimed.

### Configuration required

- `ORVANO_DOWNLOAD_URL` (script only): a mirror of the release downloads, `https://` or `file://`.
- `ORVANO_VERSION` (script only, as for Compose): the release to install.
- No new server or Compose setting.

### Critical test scenarios

- Happy path: the harness on Ubuntu 24.04 and Debian 12 (Docker installed by the script, init with SMTP, sign in through Caddy, email in Mailpit), verifies **AC-1** to **AC-5**, **AC-10** to **AC-15**, **AC-18**.
- Tampered archive refused and the old binary kept, verifies **AC-3**.
- Rerun keeps every secret, skips the claim and needs no admin flags; a run cut short after `.env` is finished by the next, verifies **AC-10**, **AC-16**.
- Leftover volumes of a removed folder refused, verifies **AC-7** (unit).
- A breached or short password asked again in a terminal, refused with no terminal, verifies **AC-8**, **AC-9**, **AC-12** (unit).
- Missing flags with no terminal, a bad domain, an IP, a username without a password, verifies **AC-8**, **AC-9** (unit).
- Old Docker, old Compose, rootless, busy port, not root, not Linux, verifies **AC-7** (unit).
- An unhealthy service before the deadline recovers; an exited one fails, verifies **AC-11** (unit).
- SMTP save failure and test failure are warnings and the run succeeds, verifies **AC-13** (unit).
- No secret in output, errors, JSON, dry run, process arguments, or Compose output that echoes one, verifies **AC-17** (unit over every scenario's captured output and `FakeDocker`'s argument lists, and the harness).
- Release stamping and `SHA256SUMS`, verifies **AC-6** (`release-test.sh`).

## Build plan

Tracer Bullet: first a thin thread through every layer (script, CLI, Compose, a fresh distro), then thicken.

1. `Core/DockerChecks` shared with `orvano dev`, the new `CliHost` seams and errors, the embedded `Caddyfile` and `.env.example` with `ServerAssetTests`; satisfies **AC-7**, **AC-10**.
2. Thin `orvano server init`: flags only, checks, `ServerEnv` and `ServerFolder` writing the three files, the pull, start and health wait, the summary, the redactor; unit tests; satisfies **AC-7**, **AC-9**, **AC-10**, **AC-11**, **AC-15**, **AC-17**.
3. Thin `deploy/install.sh`: checks, version, download, hash check, install, hand over (no Docker install yet), and `deploy/install-test.sh` running it on `ubuntu:24.04` with Docker preinstalled by the harness; satisfies **AC-1**, **AC-2**, **AC-3**, **AC-5**, **AC-18** (thin).
4. `ServerSetup`: readiness, claim, SMTP save and test, sign out, the HTTPS check; the harness checks the sign in and the Mailpit email; satisfies **AC-12**, **AC-13**, **AC-14**.
5. Prompts with `ReadSecret`, the retry on a refused password, the DNS lookup; satisfies **AC-8**.
6. Rerun, lock, leftover state, `--dry-run` and the secret scan in the unit tests and the harness; satisfies **AC-16**, **AC-17**.
7. Docker install in the script and the harness's `--install-docker` path on both distros, the tampered archive case, the 2 CPU and 4 GB caps; satisfies **AC-4**, **AC-18**.
8. Release stamping (`release-install.sh`, `release.yml`, `release-test.sh`); satisfies **AC-6**.
9. CI job and `ci-changes.sh` output, shellcheck; satisfies **AC-19**.
10. Docs pages, README, `RELEASING.md`, and the Traefik check for the platform page; satisfies **AC-20**, **AC-21**.

## Consequences

**Positive**:
- One command from a bare Debian or Ubuntu server to a claimed instance with SMTP checked.
- One install implementation, in the tested CLI; the shell script stays short enough to read before you pipe it.
- The CLI is on the server afterwards, ready for `orvano server upgrade`, `backup` and `status` (features 95 and 96).
- The harness gives features 94 and 95 a fresh server to test on.

**Negative / tradeoffs**:
- The admin password is typed into a terminal over SSH instead of a browser; it never leaves the machine but it is one more place it is typed.
- Checksums from the same release prove integrity, not who built it, until feature 98.
- `get.orvano.dev` needs an update per release. It was done by hand at first, and by the release from spec 0103 on.
- The platform shape (Coolify, Dokploy) loses sites on the wildcard and custom domains.
- Rootless Docker, `userns-remap` and Docker Desktop for Linux are refused or fall back to the browser claim.

**Neutral**:
- `compose.yaml` and the `Caddyfile` an install gets are the CLI's own; the deploy bundle stays for manual installs.
- Docker install covers Debian and Ubuntu only; elsewhere you install Docker first.

## Follow-up

- [ ] Feature 98: sign `SHA256SUMS` (or each asset) and make the script check the signature.
- [ ] Feature 95: `orvano server upgrade` replaces `compose.yaml` and `Caddyfile` from the new CLI and pins `ORVANO_VERSION`.
- [ ] Feature 94: the console setup check reads DNS, HTTPS and SMTP for real; `server init`'s checks stay first aid.
- [ ] A platform shape that keeps sites and custom domains behind another proxy (Caddy behind TCP passthrough), if people ask.
- [x] You (once): point `get.orvano.dev` at the release asset (*Hosting*). Done on 2026-12-28.
- [ ] You (once, before the release that ships this): make the `ghcr.io/orvanohq/orvano`, `orvano-executor`, `orvano-caddy` and `orvano-runtime-*` packages public, or `server init` stops at the pull with `cli.server_images_unavailable`.

## Rationale

See [rationale.md](rationale.md).
