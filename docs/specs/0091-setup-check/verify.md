# Verify: Setup check · spec 0091

These steps run a real `orvano` from this checkout (`dotnet server/src/Orvano.Host/bin/Debug/net10.0/Orvano.Host.dll`) against a Postgres 17 container and a Mailpit container, with no Compose: a master key, a setup token, breached password checks off, fresh `Storage__RootPath`, `Sites__RootPath` and `Functions__SourcePath` folders, `Console__RootPath` set to the built `console/out`, and `Executor__BaseUrl` pointing at a port where nothing listens (so the function runner row needs attention). Two runs share one database:

- **Run A, a local install**: `ASPNETCORE_URLS=http://127.0.0.1:7691`, `Api__PublicUrl=http://localhost:7691`, `Sites__BaseUrl=http://sites.localhost:7691`. The console is driven in a browser at `http://localhost:7691/console/`.
- **Run B, a public domain**: `ASPNETCORE_URLS=http://127.0.0.1:7692`, `Api__PublicUrl=https://orvano.example.com`, `Sites__BaseUrl=https://sites.example.com`, `Sites__Domains__RoutingAddresses=203.0.113.24`, the default resolvers (1.1.1.1, 9.9.9.9). Read with curl and run A's session cookie. Nothing is created anywhere: the lookups are reads of names that have no records.

Verified 2026-12-15 on `feat/setup-check`.

## UI / manual (run A)

- [x] Claim the instance on `/console/setup/` → the console lands on `/console/setup-check/`, titled "Setup check · Orvano" → AC-20
- [x] The page: "Finish setting up Orvano", the mockup's lead line, the bar and "2 of 4 required checks passed"; Domain, HTTPS and Wildcard DNS for sites `Optional` (local); Function runner `Needs attention` ("Orvano could not reach orvano-executor. Check that the container is running.") with Check again and How to fix; Database and backups `Passed` ("PostgreSQL 17.12 answered. Automatic backups come in a later version…"); Admin account `Passed` ("admin@verify.test is the instance admin."); Email (SMTP) `Needs attention` with Set up SMTP; GitHub deploys `Optional` with Connect GitHub; the footer line and Create first project (no project yet); the live region "Checks finished: 2 of 4 required checks passed." → AC-1, AC-5, AC-9, AC-12, AC-13, AC-14, AC-15, AC-16, AC-17, AC-18, AC-19
- [x] Check again → the console sent `GET /v1/setup/checks?max_age=15` on open and `?max_age=0` on the click (network log) → AC-18
- [x] Set up SMTP → `/console/settings/#email`, scrolled to the Email section; the Setup check section ("Check the domain, HTTPS, the function runner, the database, email and DNS for sites, each with its fix." and Open setup check) leads Instance settings → AC-19, AC-20
- [x] Save SMTP (Mailpit, `127.0.0.1:55492`, no encryption) and Open setup check → a new read; Email (SMTP) `Passed`, "Orvano signed in to 127.0.0.1:55492 (no encryption)."; Mailpit holds 0 messages, so the check sent no email → AC-4, AC-15, AC-19
- [x] Mailpit stopped, Check again → Email (SMTP) `Needs attention`, "Could not connect to 127.0.0.1:55492: Connection refused", with Send test email and Edit SMTP; Send test email shows the server's error inline → AC-15, AC-19
- [x] Mailpit started again, Send test email → "Sent to admin@verify.test."; Mailpit holds one message to admin@verify.test, "Orvano test email" → AC-19
- [x] Projects page → "2 setup checks need attention." with Open setup check, read with `max_age=300` → AC-21
- [x] ⌘K, "health" → Go to, Setup check; Enter opens the page → AC-20
- [x] Create first project → the New project dialog; Escape closes it → AC-17

## Commands

- [x] Run A, `GET /v1/setup/checks` with no session → `401 auth.required` → AC-1
- [x] Run A, admin session, `?max_age=0` → `required` 4, `passed` 3, the eight IDs in order: `domain`, `https`, `sites_dns` `optional` `local`; `function_runner` `attention` `executor_unreachable`; `database` `connected_no_backups`; `admin` `admins_present`; `smtp` `signed_in`; `github` `optional` `not_connected` → AC-1, AC-5, AC-9
- [x] `max_age=-1` and `3601` → `400 request.validation_failed`; `max_age=soon` → `400 request.invalid` → AC-3
- [x] Two `max_age=15` reads answer the same `checked_at`; two `max_age=0` reads within 5 seconds answer one newer `checked_at` (the minimum interval) → AC-3
- [x] `core.audit_events` and `core.events` hold 6 rows each before and after four reads → AC-4
- [x] `GET /setup/probe/<43 characters>` → `200`, `text/plain`, `Cache-Control: no-store`, a 43 character answer; `/setup/probe/abc` → `404`; the same nonce with `Host: demo.sites.localhost:7691` → `404` → AC-11
- [x] The host log holds no probe answer, password, master key or setup token. ASP.NET Core's own request lines name the nonce's path only because this run started outside the content root, so `appsettings.json` (which sets `Microsoft.AspNetCore` to `Warning`) was not loaded; run B, started in its folder, has no such lines → AC-4
- [x] Run B, `?max_age=0` → `required` 7, `passed` 3; `domain` `attention` `no_records`, "orvano.example.com has no A or AAAA record. Add the record below.", record `orvano.example.com A 203.0.113.24`; `https` `attention` `waiting_for_domain`; `sites_dns` `attention` `no_wildcard`, record `*.sites.example.com A 203.0.113.24`; `github` stays `optional` → AC-1, AC-6, AC-8, AC-9
- [x] Run B's log names neither the probe name (`orvano-check-…`) nor an address → AC-4

## Covered by tests, not by hand

- A reached domain with a trusted Let's Encrypt certificate and a working wildcard, `points_elsewhere` with the sites records, `untrusted`, `lookup_failed`, `loopback` and the address rules (never probing loopback, link local or metadata addresses): `SetupCheckTests`, `SetupHostCheckUnitTests` → AC-6 to AC-9. Probing a real third party's address by hand was left out on purpose.
- `InstanceProbe` as the only socket outside `DomainDns` in Sites: `DomainDnsAllowListTests` → AC-10
- Developer and viewer `403 auth.role_required`, an API key and an agent token refused, with no writes: `SetupCheckTests`, `RoleCoverageTests` → AC-1
- A throwing, hanging or wrong ID source becomes `check_failed` within the timeout, single flight, the 15 second `check_failed` reuse: `SetupCheckUnitTests` → AC-2, AC-3
- The SMTP probe's `tls_failed` and `auth_failed`, the GitHub verdicts: `SetupCheckUnitTests`, `SetupCheckTests` → AC-15, AC-16
- A missing source stops startup: `SetupCheckTests` → AC-2
- The loading rows ("Checking…", `aria-busy`), a failed read with Try again, a developer's note with no call, the notice's absence when all passed or on failure, the palette for admins only, the `#email` and `#github` links, axe in the loading, attention and all passed states and on the Projects notice: `console/tests/setup-check.spec.ts`, `palette.spec.ts` → AC-17 to AC-22
- Contract, SDKs and CLI: `contract export --check`, `SdkGen generate --check`, `ContractCases`, `ReaderTests` (311), the generated `orvano setup check` docs → AC-23
- The docs page has a section per check and a row per reason of the spec's table: `website/tests/docs.spec.ts` → AC-24

## Build notes (where the build differs from the spec's text)

- `SetupProbeRouteTests` is not its own class: the route's checks (good and bad nonces, a site host and a custom domain host `404`, no probe path in the contract) are the probe route test in `SetupCheckTests`.
- The docs sample runs `orvano setup check --json` rather than the management SDK, which is never published (AC-24 amended).
- Verify found that after an SMTP or GitHub change the console's next read still sent `max_age=15`, so a server run up to 15 seconds old, from before the change, could come back. `forgetSetupChecks` now makes the next read ask for `max_age=0`; `console/tests/setup-check.spec.ts` checks it.
