# Verify: Custom domains and HTTPS · spec 0083

These steps run a real `orvano` from this checkout against Postgres 17 with no Compose: `dotnet server/src/Orvano.Host/bin/Debug/net10.0/Orvano.Host.dll` with `ASPNETCORE_URLS=http://127.0.0.1:7683`, `Api__PublicUrl=http://localhost:7683`, `Sites__BaseUrl=http://sites.localhost:7683`, fresh `Sites__RootPath` and `Storage__RootPath` folders, a master key, `Sites__Domains__AllowLocalNames=true` and `Sites__Domains__Dns__Servers` pointing at a local CoreDNS whose zone you edit. A local Caddy runs the shipped `deploy/Caddyfile`, with `orvano:8080` replaced by `127.0.0.1:7683` and the custom domain block's issuer set to `tls internal` (no public authority signs a `.test` name). Claim the instance, approve a CLI login and exchange it for an `orl_` token, then run the CLI with `ORVANO_URL`, `ORVANO_TOKEN` and `ORVANO_PROJECT`. With `curl`, reach a name through Caddy with `--connect-to <name>:443:127.0.0.1:<port>` and Caddy's root certificate.

## Commands

- [x] `orvano domains create --domain Shop.Example.Test. --target '{"site":"shop"}'` → `shop.example.test`, `pending`, not `active`, the TXT name and value, `routing: 1 items` (the `CNAME` to `localhost` with `--json`) → AC-1, AC-3, AC-15
- [x] `orvano domains create` with `localhost`, `sites.localhost`, `x.sites.localhost`, `*.example.test`, `10.0.0.1` → `domain.reserved` or `domain.invalid` with a hint → AC-1, AC-3
- [x] `orvano domains verify shop.example.test` with no TXT record → `record_missing`, still `pending`; again within 10 seconds → `429` with `Retry-After` → AC-5
- [x] Add the TXT record to the zone, verify → `verified`, `active`; `orvano domains list` shows it → AC-4, AC-5
- [x] `GET /sites/tls/ask?domain=shop.example.test` from loopback → `200 ok`; an unregistered name, a pending one and a name AC-1 refuses → `404 no` → AC-11
- [x] Through Caddy: `https://shop.example.test/` serves the site's production page with a certificate from Caddy's local authority; `/v1/account/session` on that host is the site's page, not the API; `/sites/tls/ask` there answers `404`; `http://shop.example.test/x` → `308` to `https`; no answer sets a cookie → AC-9, AC-13, AC-16
- [x] A name no project holds gets no certificate through Caddy (the handshake fails, Caddy logs the ask's refusal) → AC-11, AC-13
- [x] Signed in to the console on `localhost`, a request from the origin `https://shop.example.test` with the session cookie: `GET /v1/projects` answers with no `Access-Control-Allow-Origin` (a page there cannot read it), the preflight answers `405`, and a `POST` with the CSRF header answers `403` `auth.csrf_failed`. The browser pane cannot resolve `.test` names, so this ran with curl → AC-16
- [x] Promote another deployment: the domain serves it at once; `orvano domains update shop.example.test --target '{"site":"shop","deployment_id":"sdp_…"}'` pins it with `X-Robots-Tag: noindex` → AC-4, AC-9
- [x] Remove the TXT record and let the scheduled `sites.domains.check` run: first `record_missing` with `failing_since` set, still `verified`, rechecked hourly; with `failing_since` moved 73 hours back: `domain.unverified` with `record_missing`, the domain answers `404` and the ask refuses it → AC-6, AC-17
- [x] A second project adds `shop.example.test` and puts its own token in the TXT record: verify → `held_elsewhere`, the holder loses it, the next scheduled check (within 5 minutes) verifies the second project → AC-6
- [x] `orvano sites delete shop --yes` → its domains stay, detached (`target` null, `domain.updated`) → AC-12
- [x] `orvano domains delete shop.example.test --yes` → gone; the audit log holds `domain.created`, `domain.verified`, `domain.updated`, `domain.deleted` with no token → AC-4, AC-17
- [x] No log line of `orvano` or Caddy, no event payload and no audit diff holds either verification token → AC-17
- [x] `deploy/smoke-test.sh` (with a `DOCKER_CONFIG` that has no `credsStore`): the custom domain step (CoreDNS on the edge network, the site on `https://shop.example.test` through Caddy) and the DNS provider step (five modules, each snippet adapts with no credential in the JSON) → AC-13, AC-14

## Covered by tests, not by hand

- Names, Unicode, reserved names, the cap, dry runs, paging, the second project's add: `DomainTests`, `DomainUnitTests` → AC-1, AC-3, AC-4
- The TXT reader on a real resolver (split strings, CNAME, too many records, a silent server): `DomainDnsTests`; the guard's single lookup path: `DomainDnsAllowListTests` → AC-7
- The cooldown, the automatic checks, the grace, the transfer, `make_due`: `DomainCheckJobTests` → AC-5, AC-6
- The host set, the branches, the marker header, the ask's caller check: `DomainRoutingTests`, `DomainThreadTests` → AC-8, AC-9, AC-11
- Functions on a domain (path and query, the invoke rule, cookies both ways, the run record), the detach on function delete: `DomainFunctionTests` with the fake executor, `AnswerHeadersTests` for the executor's `Set-Cookie` lines. Not run by hand: this machine's Docker could pull no image during the verify, so no real executor ran → AC-10, AC-12
- Cookie names and reads, the console's `document.cookie`, the SQL functions' allow list: `HostOnlyCookieTests`, `FindRouteAllowListTests` → AC-16
- Contract, events, errors, schedules, consumers, grants: the pinned tests and `ContractCases` → AC-17, AC-18
