# Verify: security follow-ups · spec 0101

Three runs back these steps.

- **L** (live): the shipped `deploy/compose.yaml` with the images of this checkout, claimed and driven through Caddy, with `ORVANO_OWN_ADDRESSES=1.1.1.1` standing for a server whose public address is `1.1.1.1`.
- **M** (smoke): `deploy/smoke-test.sh`.
- **S** (suite): the named test class, against real Postgres and real Docker.

Verified 2026-12-23 on Docker 28.1.1 (arm64, containerd image store) and Compose 2.35.1.

## Who is calling

- [x] Send refused keys from one address until it answers `429`, then use an agent token that worked before from the same address → `200` → AC-1 (L)
- [x] Sign in with 51 different emails and wrong passwords from one address → the first 50 answer `401`, then `429` `auth.sign_in_throttled`, and the admin's open session still works → AC-8 (L)
- [x] Sign up two people with one `Idempotency-Key` and different bodies, with no credential → two users; the second request sent again makes no third → AC-9 (L)
- [x] From another container on the `edge` network, call `orvano` directly with `X-Forwarded-For: 203.0.113.9` → the audit row names the container's own address, and its `X-Forwarded-Proto` counts for nothing → AC-14 (L)
- [x] Two sandboxed projects behind the executor, and a source nobody signed → AC-1 (S, `CallerAddressTests`, `ApiRouteTests`)

## Access

- [x] In the SQL console run `select 1`, then `pg_advisory_lock` and `pg_notify` → `200`, then `422` `db.sql_failed` twice → AC-2 (L)
- [x] A server whose owner login may not change those functions → the console answers `503` `db.sql_unavailable` until the documented statement ran → AC-2 (S, `SqlFunctionCatalogTests`)
- [x] Turn sign up off, then create a user with an agent token and with a server key → `403` `agent.approval_required`, and `201` → AC-17 (L)
- [x] Revoke the token, or remove its issuer, while its approved plan runs → the change waits for the plan, and the next one is voided → AC-7 (S, `ApprovalScenarioTests`)
- [x] Join a channel of a table the caller can never read, and of one that does not exist → one answer → AC-10 (S, `RealtimeProtocolTests`)
- [x] Send one signed GitHub body twice under other headers → acted on once → AC-15 (S, `GitHubWebhookTests`)

## Outbound and fairness

- [x] Create a webhook to `https://1.1.1.1/hook` and send a test event → `failed`, `address_not_allowed`, nothing sent → AC-3 (L)
- [x] A project SMTP server on this server's own address → refused by the same guard → AC-11 (S, `WebhookDeliveryTests`)
- [x] Several projects waiting for a transform → each gets its turn → AC-6 (S, `TransformGateTests`)

## The stack

- [x] `deploy/smoke-test.sh` → passes → AC-4, AC-12, AC-13 (M). In it: a visitor over IPv6 is recorded with their own address; Caddy and `docker-guard` run as uid 1654 with a read only root and no capability; `docker-guard` answers only the executor, and the socket proxy only `docker-guard`; Caddy keeps its certificate when its volumes belong to root
- [x] A function builds and runs through `docker-guard` → AC-12 (M)
- [x] Bodies and routes the sandbox never sends → `403`, and Docker makes nothing → AC-12 (S, `SocketProxyTests`, `DockerGuardTests`)
- [x] A build that writes past its cap → `disk_limit` → AC-5 (S, `FunctionBuildSecurityTests`, `BuildDiskTests`)
- [x] `deploy/restore-test.sh` → passes → AC-13
- [x] `deploy/install-test.sh debian` → passes, with IPv6 left on or turned off with a reason → AC-4
- [x] `deploy/upgrade-test.sh` on Linux → passes → AC-13
- [x] A running stack from the Compose file of `main` before this change, then `instance status` and `up` with the new one → both work, every service healthy, `/readyz` 200 → AC-4, AC-13
- [x] `Webhooks:AllowHttp` on a public server → startup refuses it and names it → AC-13 (S, `WebhooksOptionsTests`)

## Dependencies and documents

- [x] `pnpm audit` → no known vulnerabilities → AC-16
- [x] Build the docs site, then `pnpm --filter @orvano/website test:e2e` → 235 passed → AC-16
- [x] `.github/scripts/release-test.sh` → passes; with the old lockfile it names the four packages → AC-13, AC-16
- [x] `ThreatModelDriftTests`, `DocsSettingsTests` → pass → AC-18

## Not checked here

- [ ] A Linux server with public IPv6: the smoke test's visitor sits on the `client` network, not beyond the published ports.
- [ ] A Docker whose storage driver holds a container's size: this machine's does not, so `Builds:DiskQuota` `required` was seen refusing, and `auto` leaving the size out.
