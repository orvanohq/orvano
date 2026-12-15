# Verify: install script and server init · spec 0089

These are the checks you can run to see feature 93 work for real. Each step names the acceptance criterion it proves. The ticked ones passed in the `/check verify` run of 2026-12-14 on commit `54d94e3b` (macOS host, Docker Desktop, arm64). The notes under each group say what that run saw.

## Commands

- [x] `bash deploy/install-script-test.sh` → `77 passed, 0 failed` under both `dash` and `bash`: every refusal (not Linux, unknown processor, not root, each missing tool, musl), the version order (flag, `ORVANO_VERSION`, stamped line, a leading `v`, `--version=`), the mirror rule, a tampered archive, a hash line with `*`, an archive listed twice or not at all, an archive without the binary, a binary that is a link or names another version, the arm64 archive name, the Docker states, `start_docker` choosing systemd or the init script, and a script cut short running nothing → AC-1, AC-2, AC-3, AC-4
- [x] `bash .github/scripts/release-test.sh` → `419 passed, 0 failed`, including the install script section (only the one line differs after stamping, executable, `sh -n`, a bad version refused) → AC-6
- [x] `actionlint .github/workflows/ci.yml .github/workflows/release.yml` and `shellcheck deploy/install.sh deploy/install-script-test.sh deploy/install-test.sh` → both clean → AC-6, AC-19
- [x] `dotnet test --project cli/Orvano.Cli.Tests` → 1011 total, 0 failed (7 integration tests skipped, as usual without the SDK test server); `ServerInitCommandTests` and `ServerAssetTests` cover the checks, the flags, the writes, the start, the claim, SMTP, HTTPS, the summary, the rerun, the lock, the dry run and redaction → AC-7 to AC-17
- [x] `dotnet test --project server/tests/Orvano.UnitTests` → 2137 passed, including `DocsPackTests` over the two new pages → AC-20
- [x] `deploy/install-test.sh ubuntu` (with `ORVANO_INSTALL_TEST_CLI` pointing at a linux-arm64 CLI built from the checkout) → `The install test passed on ubuntu:24.04.`, exit 0. It printed, in order: script refusals, `Docker 29.10.2 and orvano 0.0.0-installtest.1` from `install.sh --install-docker --no-init`, the tampered archive refused, `claimed, SMTP saved`, `modes and values`, `healthy, signed in` (readyz and a password sign in through Caddy), `test email delivered` (Mailpit), `already claimed, .env unchanged` on the rerun through `install.sh`, `no secret found`, `no OOM kill, 318 MiB in use` → AC-1, AC-3, AC-4, AC-5, AC-10 to AC-13, AC-16, AC-17, AC-18
- [x] `deploy/install-test.sh ubuntu` again after the review fixes (commit `39144731`), with the process sampler running during init and its rerun: passed, `no secret found` (the sampler saw `orvano server init` and `docker compose` running), 314 MiB in use → AC-17, AC-18
- [x] `deploy/install-test.sh debian` → passed on `debian:12` (323 MiB in use, no OOM kill). This run was on the commit before `54d94e3b`, which since only moved the systemd or init script choice into `start_docker`; the Ubuntu run above covers the new code → AC-18
- [x] `pnpm --filter @orvano/website lint` and `pnpm --filter @orvano/website build` → both pass; `dist` holds `/docs/start/install/` and `/docs/start/coolify-and-dokploy/` (with `.md` twins), `llms.txt` lists both, `install-a-release` links to the new page, the CLI reference has the `orvano server init` row and all 12 new codes, and the known gaps page now says `No setup check` → AC-20
- [ ] The `Install script test (ubuntu)` and `(debian)` CI jobs and `release-check` on the pull request → AC-19 (only the pull request's run can prove this)

Local workarounds in these runs, none of which are in the repo: Docker Desktop here could not pull, so `ubuntu:24.04`, `debian:12` and `traefik:v3` were loaded from the registry API by hand, and the three Orvano images were tagged `0.0.0-installtest.1` from local `0.3.0-dev` builds instead of being built by the harness. CI builds the real images from the checkout.

## UI / manual

- [x] A real terminal session (a pseudo terminal through `script`, in `debian:12`, with a stub `docker` that refuses the pull): `orvano server init --dir /srv/one --image-tag 0.0.0-installtest.1`. It asked, on stderr and in order: domain, admin email, `Admin name [Admin]`, `Organization [Orvano]`, the 12 character line, the password twice with no echo, and `Set up SMTP now? [Y/n]`. It then wrote `.env` (mode 0600), `compose.yaml` and `Caddyfile` (0644) in a 0700 folder and stopped with `cli.server_images_unavailable`, naming the tag and the GHCR packages → AC-8, AC-10, AC-11
- [x] The same session with SMTP: a short password got `The password is shorter than 12 characters.`, a mismatch got `The two passwords differ.`, and both were asked again. SMTP asked for host, `security ... [starttls]`, `port [587]`, the username, the password (no echo, only because a username was given), `From address [no-reply@localhost]` and the from name. Neither the admin nor the SMTP password was in `.env` → AC-8, AC-17
- [x] Coolify and Dokploy shape with Traefik v3.8.2 in front (a scratch Compose with `caddy` removed, Traefik on `edge` with the page's `orvano-strip` middleware and TLS): readyz 200 over HTTPS, claim 201, sign in 201. The audit row's `ip` (172.20.0.1) equals Traefik's client address, so `X-Forwarded-For` from the proxy is trusted. Port 8080 was not published. `Orvano-Custom-Domain: 1` sent on the instance host changed nothing (200 with and without), so the strip is defense in depth, as the page says → AC-21

## On a real server (netcup, Debian 13, 2 vCPU, 3.8 GB)

- [ ] A fresh install with the real domain `orvano-test.atteprojects.com`: the DNS lines, Let's Encrypt and the HTTPS check (AC-8, AC-14), with each prompt, timing and memory use recorded here. This waits for your go on the wipe and for the admin and SMTP details.

## Seen along the way

- The CLI needs `libssl` at run time. On a bare `debian:12` container without it, `orvano --version` works but `server init` aborts (`No usable version of libssl was found`, exit 134) at its first crypto call, before writing anything. Every real Debian and Ubuntu server has `libssl3`, since `openssh-server` and `curl` depend on it, and `install.sh` requires `curl`, so the supported path is fine. It is still worth a plain check or a line in the docs.

## Acceptance criteria coverage

- AC-1 ✅ script tests, harness · AC-2 ✅ script tests · AC-3 ✅ script tests, harness tamper step · AC-4 ✅ script tests, harness `--install-docker` · AC-5 ✅ harness rerun through `install.sh`, `--help`
- AC-6 ✅ release tests, actionlint
- AC-7 ✅ CLI tests · AC-8 ✅ terminal session, CLI tests · AC-9 ✅ CLI tests, harness `--no-input` · AC-10 ✅ harness, terminal session · AC-11 ✅ harness, terminal session · AC-12 ✅ harness sign in · AC-13 ✅ harness Mailpit · AC-14 ✅ CLI tests (the harness domain is `localhost`, which skips the HTTPS check by design) · AC-15 ✅ CLI tests, harness JSON · AC-16 ✅ harness rerun, CLI tests · AC-17 ✅ harness secret scan, CLI tests
- AC-18 ✅ harness on Ubuntu 24.04 and Debian 12
- AC-19 ⚠️ the CI side is still owed: it runs on the pull request
- AC-20 ✅ docs build · AC-21 ✅ Traefik run
