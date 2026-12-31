# 0091. Setup check: eight live checks of the instance, one admin read and the first run page

**Date**: 2026-12-15
**Status**: Accepted

> Amended 2026-12-31 by [spec 0105](../0105-console-address/index.md): with a console address set, the `domain` and `https` checks look up and probe both hosts, the API's first.

## Summary

After you claim a fresh Orvano, the console takes you to a Setup check page that says, row by row, what works on this server and what still needs a fix: the domain, HTTPS, the function runner, the database (and its backups), the admin account, SMTP, wildcard DNS for sites and the optional GitHub App. Each module checks its own piece live when the page asks (a few seconds of server cache, nothing stored), and one admin only read, `GET /v1/setup/checks`, gathers them. The domain and HTTPS checks prove the name really reaches this server: Orvano looks the name up on the public resolvers it already uses for custom domains, then asks itself over HTTPS at each address for a one time value only it can answer. The page then stays one click away in Instance settings and the command palette, and the Projects page shows a small notice while a required check needs attention.

## Requirements

**User stories**:
- As the admin of a fresh install, I want to see right after I claim the instance which parts of my server work and which need a fix, so I can finish the setup before my team builds on it.
- As an admin, I want each problem to come with its fix beside it (the DNS record to add, the button to press, the page to open), so I do not have to read docs to find out what to do.
- As an admin who skipped SMTP or wildcard DNS during `orvano server init`, I want the page to explain exactly that gap, so I know auth emails and sites will not work yet.
- As an admin, I want to come back to the page later, and to be told on the Projects page when something broke, so a lapsed certificate or a dead SMTP login does not go unnoticed.

**Acceptance criteria**:

The read and its run:

- **AC-1**: `GET /v1/setup/checks` (operation `setup.get_checks`, `management`, `.RequiresRole(ApiRole.Admin)`, no project, no agent mark, no MCP tool; a CLI login of an admin may call it) answers `200` with `checked_at`, `required`, `passed` and `checks`: exactly eight entries in this order, `domain`, `https`, `function_runner`, `database`, `admin`, `smtp`, `sites_dns`, `github`. Each entry has `id`, `required` (boolean), `status` (`passed`, `attention` or `optional`), `reason` (a stable code from the *Reasons* table), `detail` (the sentence of the *Details* table, filled with its values) and `records` (DNS records to add: `name`, `type`, `value`; an empty array when there are none). `required` is `false` for `github` always, and for `domain`, `https` and `sites_dns` when their status is `optional`; it is `true` otherwise. The top level `required` counts the entries with `required: true` and `passed` counts those of them whose status is `passed`. A check is `optional` only when it is not required. A viewer or developer gets `403` `auth.role_required`; no session gets `401`; an API key, a user token and an agent token are refused.
- **AC-2**: The checks run live. Each module contributes its own checks through `ISetupCheck` (`Orvano.Contracts`), and `SetupChecks` (`Orvano.Infrastructure/Setup/`, beside the audit log's admin reads, spec 0014) runs every source at once, each under `Setup:Checks:TimeoutSeconds` (default 15). A source that throws or runs out of time gives each of its IDs `attention` with reason `check_failed` (its fixed detail; no exception text in the answer; the log line, at `Warning`, names the check IDs and the exception type only). The whole answer never waits longer than the timeout plus one second. Each source keeps inside the budget by itself: the host checks probe in parallel under one 12 second deadline (AC-7), the SMTP probe caps its conversation at the smaller of `Email:Smtp:Timeout` and 10 seconds (AC-15).
- **AC-3**: The query `max_age` (whole seconds, `0` to `3600`, default `15`; anything else is `400` `request.validation_failed`) lets a caller reuse the last finished run of this process when it is younger than `max_age`; a run holding any `check_failed` is reused only while it is younger than 15 seconds, whatever `max_age` says. Calls that arrive while a run is going join that run (single flight). A run starts at most once every `Setup:Checks:MinIntervalSeconds` (default 5) per process: a call inside that window gets the newest finished run, or joins the running one. Nothing is stored in the database; a restart forgets the last run.
- **AC-4**: The read changes nothing: no table, no outbox event, no audit row, no tenant log entry. No answer, log line or metric carries a secret: never the SMTP password, the master key, a setup token, the GitHub App's private key or secrets, or a keyed hash. No log line carries a DNS answer, a probed address or a nonce (`DomainDns` and `InstanceProbe` log nothing). The "never sends an email" rule is the read's: the console's "Send test email" button (AC-19) is the existing `smtp_settings.test`, a separate, explicit action.

Domain and HTTPS (owned by the Sites module, next to `DomainDns`):

- **AC-5**: The instance host is the host of `Api:PublicUrl`, which startup already guarantees is a valid origin, `https` unless the host is loopback (spec 0024). A local host (`localhost`, a name ending in `.localhost`, `.local`, `.internal`, `.home.arpa` or `.localdomain`, a loopback address, or any `http` URL) makes `domain` and `https` `optional` (not required) with reason `local`; no lookup or probe runs. An IP address that is not loopback skips DNS: `domain` is `attention` with reason `ip_address`, the probe of AC-7 runs at that one address (no SNI, `Host` the address), and `https` is `attention` with reason `ip_address` too (no public certificate names a bare address).
- **AC-6**: For a domain name, `DomainDns.ResolveAsync(name, type)` asks the resolvers of `Sites:Domains:Dns:Servers` for `A` and then for `AAAA` records, with the TXT check's cache off, timeout, one retry, TCP fallback and concurrency slots, the resolver following any `CNAME` chain (recursion desired). Each answer is `Found` (the addresses, at most 16 per type, more is `Error`), `Missing` (`NXDOMAIN`, or no record of that type) or `Error` (timeout, `SERVFAIL`, `REFUSED`, truncation, a broken answer, no free slot). Together: any `Found` gives the addresses to probe (an `Error` on the other type is noted in the detail); both `Missing` is `attention` reason `no_records`; otherwise `attention` reason `lookup_failed`. For `no_records`, `records` holds one `A` (IPv4) or `AAAA` (IPv6) record per address of `Sites:Domains:RoutingAddresses` (`ORVANO_DOMAIN_ROUTING_ADDRESSES`, comma separated, empty by default); with that setting empty, `records` is empty and the detail asks for an `A` record to the server's public address.
- **AC-7**: Every found address (at most 8, IPv4 first, in DNS order) is judged before any connection: a loopback address (`127.0.0.0/8`, `::1`) is never probed and counts as `loopback`; unspecified, multicast and link local addresses (`0.0.0.0`, `::`, `224.0.0.0/4`, `ff00::/8`, `169.254.0.0/16`, `fe80::/10`, so never a cloud metadata address) are never probed and count as not reached. Private ranges (`10/8`, `172.16/12`, `192.168/16`, `fc00::/7`) are probed on purpose: a LAN install is a real setup, and the probe sends nothing secret. `InstanceProbe` asks the others in parallel, under one 12 second deadline for the whole host source, over HTTPS on the URL's port, with the domain as SNI and `Host`, for `GET /setup/probe/<nonce>`, where `<nonce>` is 32 fresh random bytes per run, base64url without padding (43 characters). The expected answer is `IKeyedHash.Compute("setup.probe", <the 32 decoded bytes>)`, base64url without padding (43 characters). Each address ends as `reached` (the answer matched), `other` (an HTTP answer that did not match), or `not_reached` (refused, reset, timed out, a TLS failure before any answer). `domain` is `passed` (reason `reaches_this_server`) when one or more addresses are `reached` and none is `other` or `loopback`; addresses `not_reached` are listed in the detail with the hint that IPv6 is often off inside Docker. Otherwise `attention`: `loopback` when any address is loopback, else `points_elsewhere` when any is `other` (listing them), else `unreachable` (listing every address, with the hint that ports 80 and 443 must be open and that some cloud networks do not let a server reach its own public address, which the docs explain how to tell apart).
- **AC-8**: `https` reads the probe's TLS handshake with the first `reached` address. `InstanceProbe`'s certificate callback accepts every certificate so the answer can still be read, and records the `SslPolicyErrors`, the leaf and the chain status. `passed` (reason `trusted`) when there were no policy errors (the chain built to the system's roots, the name matched, nothing expired). The detail names the issuer (the leaf's issuer organization, else its issuer common name, else "An unnamed issuer's") and the expiry date, and adds "Caddy renews it on its own." only when the issuer organization is `Let's Encrypt`. `attention`: `expiring` when it is trusted but expires within 14 days (Caddy renews at 30 days left, so renewal is failing), `untrusted` for any policy error (a name mismatch, a chain that does not reach a system root such as Caddy's local authority or a staging certificate, an expired certificate), and `waiting_for_domain` when no address is `reached` (also when `domain` is `lookup_failed` or `no_records`). The `https` check never has `records`.
- **AC-9**: `sites_dns`, in this order: `optional` (not required) with reason `sites_off` when `Sites:BaseUrl` is empty; `optional` with reason `local` when the sites host is local by AC-5's rule (the Compose default `sites.localhost` on a local install); `optional` with reason `instance_local` when the sites host is public but the instance host is local, since there is then no name to probe under (nothing is looked up or probed). Otherwise `DomainDns` resolves `orvano-check-<16 random hex characters>.<sites host>` as in AC-6. `attention` with `no_wildcard` (both `Missing`) or `lookup_failed`. With addresses, each is `reached` without a new probe when the `domain` probe reached it; any other address is probed once by the same `InstanceProbe` with the instance host as SNI and `Host` (only the nonce answer counts here; the certificate is ignored, because the wildcard's certificate is a different one). `passed` (reason `wildcard_ok`) when every address is `reached`; else `attention` with `points_elsewhere` (any `other` or loopback) or `unreachable`. Every `attention` has `records`: `*.<sites host>` `A` and `AAAA` to the addresses the `domain` probe reached, else to `Sites:Domains:RoutingAddresses`, else one `CNAME` to the instance host. Nothing ever sends a request under a site name, so no on demand certificate is asked for.
- **AC-10**: The instance host and the sites host are the operator's own names, not a tenant's: the custom domain rule (Orvano never connects to a tenant's domain) and the outbound guard (`GuardedConnector`, for URLs a tenant chose) do not cover them, and `OutboundAddressRule` is not used because it refuses the private ranges AC-7 allows. Instead `InstanceProbe` is the only code outside `DomainDns` in the Sites module that opens a socket: `DomainDnsAllowListTests` changes from one allowed file to two (`Domains/DomainDns.cs` and `Setup/InstanceProbe.cs`) in both its name and its connects out scans. `InstanceProbe` connects only to an address `DomainDns` returned for the instance host or the sites probe name in the same run (or the IP of AC-5), uses no proxy (`UseProxy` off), follows no redirect, sends no cookie or credential, has a 3 second connect limit and a 5 second limit per address, reads at most 256 bytes of the answer, sets `ActivityHeadersPropagator = null`, and logs nothing. Its socket and TLS code sits behind `IProbeTransport`, so tests can route an address into the test host.
- **AC-11**: `GET /setup/probe/{nonce}` is mapped on the root outside `/v1` (from `MapSitesEndpoints`, like `/sites/tls/ask`), so it answers on any host the sites and custom domain branches do not take (the instance host, `orvano:8080`, a platform proxy's host) and never on a site host or a custom domain. It is anonymous, takes exactly 43 base64url characters (anything else `404`), decodes them to 32 bytes, answers `200` `text/plain` with the 43 character base64url keyed hash and `Cache-Control: no-store`, and is not in the contract. It takes no rate limit: it reads nothing and costs one HMAC, about as much as answering `/healthz`, and its answers are useless for anything else (a purpose used nowhere else, over data the caller chose). `SetupProbeRouteTests` pins the route, that the contract skips it, and the `404`s.

The other checks (each owned by the module whose concept it is):

- **AC-12**: `function_runner` (Functions module) reads `IExecutorClient.GetStatusAsync`: `passed` (reason `ready`) when Docker is reachable and supported and the runtime is available; `attention` otherwise with reason `executor_unreachable` (the call failed), `docker_unreachable`, `docker_unsupported` or `runtime_missing`, in that order of precedence.
- **AC-13**: `database` (the Backups module since spec 0092, AC-19): reads `SHOW server_version` and `current_setting('server_version_num')` on the app login, then the instance backups. `attention` with reason `old_version` under 17 and `unreachable` when the read fails; the backup reasons (`backup_ok`, `backup_pending`, `backups_off`, `no_backup`, `backup_failed`, `backup_stale`, `backup_key_missing`, `backup_folder_unwritable`, `newer_version`) are spec 0092's.
- **AC-14**: `admin` (Projects module, `Members/`): the instance's one organization from `IOrganizationDirectory.GetAsync`, its admins from `IMembershipDirectory.ListAdminAccountsAsync(organization, 3)` (by account ID, with the total), and their emails from `IAccountDirectory.GetManyAsync`. `passed` (reason `admins_present`) with one or more admins; `attention` with reason `no_admin` when there is no organization yet or no admin (only reachable through the database, since the caller is an admin, but kept so the check never lies).
- **AC-15**: `smtp` (Email module): no instance SMTP setting is `attention`, reason `not_configured`. With one, the new `SmtpSender.ProbeAsync` runs the same conversation as `SendAsync`, through the same checked connect, security and certificate trust, up to and including `AUTH` (when a username is saved) and then `QUIT`, sending no message, under the smaller of `Email:Smtp:Timeout` and 10 seconds. `passed` (reason `signed_in`, whose detail says "connected to" instead of "signed in to" when no username is saved, since no `AUTH` ran); or `attention` with reason `connect_failed` (connect step, including a timeout there), `tls_failed` (an `SslHandshakeException` or no STARTTLS offered) or `auth_failed` (authenticate step), with the `SmtpFailure` text in the detail (the same text a failed test send shows; it never holds the password, and a probe has no recipient).
- **AC-16**: `github` (GitHub module) is never required. No `github.app` row (no App, or a manifest flow not finished) is `optional`, reason `not_connected`. With an App, `PublicUrlCheck` decides: `unreachable` is `attention` reason `webhooks_unreachable`, `unlikely` is `attention` reason `webhooks_unlikely`, and `likely` or `unknown` is `passed` reason `connected`; the detail names the App's slug and adds the verdict's own reason sentence for every verdict but `likely`. (`PublicUrlCheck` asks the system resolver, so it can disagree with `domain`; the docs say so.)

The console:

- **AC-17**: A new page, `/console/setup-check/` (page key `setupCheck`, title "Setup check", console frame, rail `none` like the kit, so the top bar stays and no navigation list shows), draws the `SetupCheck` mockup: the heading "Finish setting up Orvano" while any required check is not `passed` and "Your server is set up" when all are, the mockup's lead line, a progress bar and "<passed> of <required> required checks passed", one row per check with its icon, title, status badge ("Passed", "Needs attention", "Optional"), the detail, any `records` in a monospace block with a copy button, and its fix (AC-19), then the footer "You can skip optional checks and come back from Instance settings." with "Create first project" (opens `NewProjectDialog` on this page) when the organization has no project, else "Go to projects". A signed in member whose role (`useRole`) is below admin sees the empty state "Only admins can run the setup check." and no call is made.
- **AC-18**: The page calls `setup.get_checks` with `max_age=15` when it opens (TanStack Query with `refetchOnWindowFocus` off, no interval, `staleTime` 15 seconds), shows every row as "Checking…" while the first run is going, and offers "Check again" beside the progress text and on each `attention` row whose reason is one of `no_records`, `lookup_failed`, `points_elsewhere`, `unreachable`, `loopback`, `untrusted`, `expiring`, `waiting_for_domain`, `no_wildcard`, `executor_unreachable`, `docker_unreachable` or `check_failed`. "Check again" calls with `max_age=0`, keeps the old rows visible and marks the list `aria-busy`. A failed call shows the console's `LoadError` with Retry. When a run finishes, a polite live region says "Checks finished: <passed> of <required> required checks passed."
- **AC-19**: Each row's fix, shown only when the status is not `passed`: `domain`, `https` and `sites_dns` show their records (if any), "Check again" (AC-18) and a "How to fix" link to `https://orvano.dev/docs/start/setup-check/#<id>` (with `_` as `-`); `function_runner` and `database` show the same docs link; `admin` links to Members; `smtp` shows "Set up SMTP" (Instance settings, Email section) when `not_configured`, else "Send test email" (calls `smtp_settings.test` to the signed in account's email and shows "Sent to <email>." or the server's error inline in a polite live region) and "Edit SMTP"; `github` shows "Connect GitHub" (Instance settings, GitHub section) when `not_connected`, else the GitHub section link. Saving or removing SMTP and creating or deleting the GitHub App in Instance settings invalidate the console's cached setup check answer.
- **AC-20**: After a successful claim the setup form goes to `/console/setup-check/` instead of Projects. Instance settings opens, for admins, with a "Setup check" section (one line and an "Open setup check" link). The command palette lists the page for admins only (minimum role admin; title "Setup check", keywords `setup`, `health`, `dns`, `https`, `smtp`).
- **AC-21**: On the Projects page an admin sees a notice above the cards while any required check is `attention`: "<n> setup checks need attention." (or "1 setup check needs attention.") with "Open setup check". It calls with `max_age=300` (focus refetch off), so a fix shows within five minutes and the checks run at most once every five minutes per process from the notice; a failed or pending call shows nothing. Non admins never see it and make no call.
- **AC-22**: The page, the Instance settings section and the Projects notice meet WCAG AA: each status is told in text, not by color alone (the badge word), the progress bar has `role="progressbar"` with its value, maximum and label, every button and copy button has a name, and the console Playwright suite runs axe on the page in its loading, attention and all passed states with no violations.

Delivery:

- **AC-23**: The contract, the TypeScript, Dart and C# SDKs and the CLI are regenerated. The CLI command is `orvano setup check` (`cli/commands.yaml`: `setup.get_checks: { command: setup check }`, with the `setup` path's help line; the generator tables only a `data` array, so the command prints the answer's fields as they are), and the generated CLI docs list it.
- **AC-24**: A docs page, `/docs/start/setup-check/` (after First run in `website/sidebar.mjs`), explains each check with a section per ID (the console's "How to fix" anchors), every `reason` and its fix, "Back up by hand" for the database row, the hairpin case, why the GitHub reachability and the domain check can disagree, the read and its `max_age`, and a compiling TypeScript sample that reads the checks (through `orvano setup check --json`, since `@orvano/management` is never published, like the other admin samples).

## Decision

**Chosen option**: Option 2: each module owns its checks behind `ISetupCheck`, run live by one admin read with a short in memory cache, and the domain and HTTPS checks prove themselves with a keyed self probe at the addresses the public resolvers return.

The console's Setup check page reads one admin endpoint that runs eight live checks contributed by the modules that own each concept; nothing is stored, and the instance proves that its own domain reaches it by asking itself for a value only it can compute.

**Implementation skills**: `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) for the read and its refetch rules · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) for the rows, badges and progress bar · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) for the page and axe tests · `caddy-reverse-proxy` (`dimdasci/vps-setup`, `.claude/skills/caddy-reverse-proxy/`) for how Caddy answers the probe and issues certificates · `mailpit-integration` (`.claude/skills/mailpit-integration/`) for the SMTP probe tests · `testcontainers-dotnet` (`.claude/skills/testcontainers-dotnet/`) for the integration tests

## Feature design

**Data model sketch**: none. The feature stores nothing; no schema changes. The last finished run lives in the memory of each `orvano` process (`SetupChecks`): `(StartedAt, FinishedAt, Answer, HasCheckFailed)`, plus the running task for the single flight.

In code (not stored):

| Type | Where | Fields |
|---|---|---|
| `ISetupCheck` | `Orvano.Contracts` | `IReadOnlyList<string> Ids`; `Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken)` |
| `SetupCheckResult` | `Orvano.Contracts` | `Id` (one of the eight), `Required` (bool), `Status` (`SetupCheckStatus`: `Passed`, `Attention`, `Optional`), `Reason` (string code), `Detail` (string), `Records` (`IReadOnlyList<SetupDnsRecord>`, never null) |
| `SetupDnsRecord` | `Orvano.Contracts` | `Name`, `Type` (`A`, `AAAA`, `CNAME`), `Value` |
| `SetupCheckIds` | `Orvano.Contracts` | the eight IDs in order |
| `SetupChecks` | `Orvano.Infrastructure/Setup/` | the run, the cache, the single flight, the fixed order, the counts and the coverage check |
| `AddressAnswer` | Sites `Domains/DomainDns.cs` | `Kind` (`Found`, `Missing`, `Error`), `Addresses` |

| Source (an `ISetupCheck`) | Module, folder | Ids |
|---|---|---|
| `HostSetupChecks` (with `InstanceProbe`, `IProbeTransport`, `SetupProbeEndpoint`) | Sites, `Setup/` | `domain`, `https`, `sites_dns` |
| `RunnerSetupCheck` | Functions, `Setup/` | `function_runner` |
| `DatabaseSetupCheck` | Infrastructure, `Setup/` | `database` |
| `AdminSetupCheck` | Projects, `Members/` | `admin` |
| `SmtpSetupCheck` | Email, `Smtp/` | `smtp` |
| `GitHubSetupCheck` | GitHub, `Reachability/` | `github` |

The coverage check runs when `setup.get_checks` is mapped (at startup, contract export included): the registered sources must cover the eight IDs exactly once, or startup stops naming the missing or doubled ID. A result whose `Id` is not one of its source's `Ids`, or a source that answers an ID twice or leaves one out, becomes `check_failed` for that source's IDs at run time and logs the source's type.

**Reasons** (the stable codes of `reason`; every one has a docs entry and a console fix):

| Check | `passed` | `attention` | `optional` |
|---|---|---|---|
| `domain` | `reaches_this_server` | `ip_address`, `no_records`, `lookup_failed`, `loopback`, `points_elsewhere`, `unreachable`, `check_failed` | `local` |
| `https` | `trusted` | `ip_address`, `expiring`, `untrusted`, `waiting_for_domain`, `check_failed` | `local` |
| `function_runner` | `ready` | `executor_unreachable`, `docker_unreachable`, `docker_unsupported`, `runtime_missing`, `check_failed` | none |
| `database` | `backup_ok`, `backup_pending` | `old_version`, `newer_version`, `backups_off`, `backup_folder_unwritable`, `backup_key_missing`, `backup_failed`, `no_backup`, `backup_stale`, `unreachable`, `check_failed` | none |
| `admin` | `admins_present` | `no_admin`, `check_failed` | none |
| `smtp` | `signed_in` | `not_configured`, `connect_failed`, `tls_failed`, `auth_failed`, `check_failed` | none |
| `sites_dns` | `wildcard_ok` | `no_wildcard`, `lookup_failed`, `points_elsewhere`, `unreachable`, `check_failed` | `sites_off`, `local`, `instance_local` |
| `github` | `connected` | `webhooks_unreachable`, `webhooks_unlikely`, `check_failed` | `not_connected` |

**Details** (the `detail` sentence per reason; `<…>` are values, lists are comma separated):

| Reason | Detail |
|---|---|
| any `check_failed` | This check did not finish. Check again in a moment. |
| `domain` `local` | <host> is a local address, so it needs no DNS record. |
| `https` `local` | A local install needs no public certificate. |
| `domain` `ip_address` | Orvano is set up with the address <ip>. Let's Encrypt gives no certificate for a bare address: set ORVANO_DOMAIN to a domain name that points here. |
| `https` `ip_address` | No public certificate names a bare address. Use a domain name to get HTTPS. |
| `reaches_this_server` | <domain> resolves to this server. (When some addresses were not reached: " Orvano could not reach <list> from inside the server; IPv6 is often off inside Docker.") |
| `no_records` | <domain> has no A or AAAA record. Add the record below. (With no routing addresses: "Add an A record for <domain> that points to this server's public address.") |
| `lookup_failed` (`domain`) | The DNS lookup of <domain> failed. Check again in a moment. |
| `loopback` | <domain> resolves to a loopback address (<list>), which works only on this machine. Point it to the server's public address. |
| `points_elsewhere` (`domain`) | <domain> resolves to <list>, which is not this server. Point it to this server, and remove any old A or AAAA record. |
| `unreachable` (`domain`) | <domain> resolves to <list>, but Orvano could not reach itself there on port <port>. Check that ports 80 and 443 are open. Some cloud networks do not let a server reach its own public address; if browsers can open the console, that is all this is. |
| `trusted` | <issuer> certificate, valid until <date>. (Plus " Caddy renews it on its own." for Let's Encrypt.) |
| `expiring` | The <issuer> certificate expires on <date> and has not been renewed. Check the caddy logs. |
| `untrusted` | The certificate for <domain> is not trusted by the system: <what failed: the name does not match / it is not signed by a public authority / it has expired>. |
| `waiting_for_domain` | HTTPS is checked once <domain> reaches this server. |
| `ready` | orvano-executor reached Docker <version> through the socket proxy, runtime <runtime>. |
| `executor_unreachable` | Orvano could not reach orvano-executor. Check that the container is running. |
| `docker_unreachable` | orvano-executor could not reach Docker through the socket proxy. |
| `docker_unsupported` | Docker <version> is too old: functions need Docker 25.0.5 or newer. |
| `runtime_missing` | Docker has no runtime named <runtime>. Install it or set the executor's runtime to runc. |
| `backup_ok` | PostgreSQL <version> connected. Nightly backup at <hh:mm> <zone> to <location>, kept <n> days. Last backup <age> ago. (On the local target it adds: Copy them off this server or use S3 so a lost disk does not take them too.) |
| `backup_pending` | PostgreSQL <version> connected. Nightly backup at <hh:mm> <zone> to <location>, kept <n> days. The first backup has not run yet. |
| `backups_off`, `no_backup`, `backup_failed`, `backup_stale`, `backup_key_missing`, `backup_folder_unwritable`, `newer_version` | Spec 0092, AC-19. |
| `old_version` | PostgreSQL <version> answered, but Orvano needs 17 or newer. |
| `unreachable` (`database`) | Orvano could not read from its database. |
| `admins_present` | <email> is the instance admin. / <email> and <n> others are admins. |
| `no_admin` | This instance has no admin. Run `account list` and `account reset-password` on the server. |
| `not_configured` | Auth emails (magic links, passcodes, password resets) and invitations need SMTP. |
| `signed_in` | Orvano signed in to <host>:<port> (<security>). (With no username saved: Orvano connected to <host>:<port> (<security>).) |
| `connect_failed`, `tls_failed`, `auth_failed` | <the SmtpFailure text> |
| `wildcard_ok` | *.<sites host> points to this server. |
| `sites_off` | Sites are off on this instance (no sites domain set). |
| `local` (`sites_dns`) | <sites host> is a local address, so it needs no DNS record. |
| `instance_local` | Orvano runs on the local address <host>, so it cannot check *.<sites host> yet. Check again once Orvano has a public domain. |
| `no_wildcard` | Add this record so hosted sites and preview links get their own addresses. |
| `lookup_failed` (`sites_dns`) | The DNS lookup under <sites host> failed. Check again in a moment. |
| `points_elsewhere` (`sites_dns`) | *.<sites host> points to <list>, which is not this server. |
| `unreachable` (`sites_dns`) | *.<sites host> points to <list>, but Orvano could not reach itself there. |
| `connected` | The GitHub App <slug> is connected. (Plus the reachability sentence for `unknown`.) |
| `webhooks_unreachable`, `webhooks_unlikely` | The GitHub App <slug> is connected, but <the PublicUrlCheck reason>. |
| `not_connected` | Create a GitHub App for this instance to deploy functions and sites on push. |

**State transitions**: none. Each run is computed from the live state of the server.

**API surface**:

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/setup/checks` (`setup.get_checks`) | GET | `max_age`: integer 0 to 3600 (opt, default 15) | `checked_at`, `required`, `passed`, `checks[]` (`id`, `required`, `status`, `reason`, `detail`, `records[]` of `name`, `type`, `value`) | session or CLI login, `.RequiresRole(ApiRole.Admin)` | 401, 403 `auth.role_required`, 400 `request.validation_failed` |
| `/setup/probe/{nonce}` (not in the contract) | GET | `nonce`: 43 base64url characters | `text/plain` 43 character base64url keyed hash | anonymous, any host but a site or custom domain | 404 on a bad nonce |
| `/v1/email/smtp/test` (`smtp_settings.test`, existing) | POST | `to` | as today | admin | as today |

**Value sourcing**:

| Action | Value produced / displayed | Source |
|---|---|---|
| `setup.get_checks` | `checked_at` | `TimeProvider` when the run finished |
| | `required`, `passed` | counted from `checks` by `SetupChecks` |
| | each check's `required` | set by its source per AC-1 |
| | the instance host and port | `Api:PublicUrl` (`PublicUrlOptions`, `PublicUrl.TryNormalize`); port 443 unless the URL names one |
| | the domain's addresses | `DomainDns.ResolveAsync` (`A`, `AAAA`) on `Sites:Domains:Dns:Servers` |
| | the nonce | `RandomNumberGenerator`, 32 bytes per run |
| | "this server" | the probe answer equals `IKeyedHash.Compute("setup.probe", nonce bytes)`, both base64url |
| | certificate issuer, expiry, errors | the probe's handshake: `SslPolicyErrors`, the leaf's `GetNameInfo(X509NameType.SimpleName, forIssuer: true)` and its issuer `O=`, `NotAfter`, the chain status |
| | `no_records` fix records | `Sites:Domains:RoutingAddresses` (IPv4 to `A`, IPv6 to `AAAA`) |
| | sites host | the host of `Sites:BaseUrl` |
| | the sites probe name | `orvano-check-` plus 16 hex characters from `RandomNumberGenerator` per run |
| | `sites_dns` fix records | addresses the `domain` probe reached, else `Sites:Domains:RoutingAddresses`, else `CNAME` to the instance host |
| | Docker version and runtime | `SandboxStatus.Docker.EngineVersion`, `SandboxStatus.Runtime.Name` from `IExecutorClient` |
| | Postgres version | `SHOW server_version`, `server_version_num` on the app login |
| | admin emails and count | `IOrganizationDirectory.GetAsync`, `IMembershipDirectory.ListAdminAccountsAsync(org, 3)`, `IAccountDirectory.GetManyAsync` |
| | SMTP host, port, security | the instance SMTP setting (`SmtpSettingsStore`) |
| | SMTP error text | `SmtpFailure.Text` from `SmtpSender.ProbeAsync` |
| | GitHub App slug | the `github.app` row (`AppStore`) |
| | webhook reachability | `PublicUrlCheck.CheckAsync` (spec 0066) |
| Console page | heading, progress, rows, badges | the answer; row titles are console constants: "Domain", "HTTPS", "Function runner", "Database and backups", "Admin account", "Email (SMTP)", "Wildcard DNS for sites", "GitHub deploys" |
| | admin or not | `hasRole(useRole(), "admin")` |
| | "Send test email" recipient | the signed in account's email (`useSession`) |
| | "Create first project" or "Go to projects" | `useProjectsQuery` (first page empty or not) |
| | docs links | hard coded `https://orvano.dev/docs/start/setup-check/#<id>`, like the console's other docs links |
| Projects notice | `<n>` | the answer's checks with `required: true` and status `attention` |

**Key invariants**:
- The eight IDs, in the fixed order, exactly once each, on every answer; `required` and `passed` always agree with `checks`; a check is `optional` only when it is not required.
- `domain` is `passed` only after an HTTPS answer equal to this instance's keyed hash of a nonce made for that run; DNS records alone never pass it.
- `https` is `passed` only when a connection that reached this instance completed a handshake with no policy error for the domain name.
- A check never connects to a tenant's domain, never sends a request under a site name, and never sends an email.
- The read writes nothing anywhere: no row, event, audit entry or tenant log entry.
- No secret value reaches an answer, a log line, a metric or an error returned to the caller; no DNS answer, probed address or nonce reaches a log line.

**Security model**: the read is `management`, admin only, like every instance setting (spec 0011); an admin's CLI login may call it, agents and keys cannot (no project, no agent mark). The answer shows the domain's DNS addresses (public anyway), admin emails (an admin already sees Members), the SMTP host and the mail server's error (the test send already shows these), and the GitHub App's slug; never a password, key or token. The probe endpoint is anonymous but harmless: it reads nothing and computes a keyed hash under a purpose used for nothing else (`setup.probe`), so its answers forge nothing, and the site and custom domain branches never reach it. `InstanceProbe` talks only to addresses the operator's own DNS gave for the operator's own names in the same run, sends nothing secret (the nonce is not a secret), and never touches loopback, link local or metadata addresses. Each run costs a handful of DNS queries, up to 16 short HTTPS requests and one SMTP login, no more than once every 5 seconds per process (every 5 minutes from the Projects notice); the endpoint is admin only, so no outside caller can make it run.

**Configuration required** (under `Setup:Checks:`, validated at startup with `ValidateOnStart`; no Compose change, the defaults fit):
- `Setup:Checks:TimeoutSeconds`: how long one source may take, 5 to 60, default 15.
- `Setup:Checks:MinIntervalSeconds`: the shortest time between two runs on one process, 1 to 300, default 5.

Existing settings it reads: `Api:PublicUrl`, `Sites:BaseUrl`, `Sites:Domains:Dns:Servers` (with its timeout and concurrency), `Sites:Domains:RoutingAddresses`, `Executor:BaseUrl` and `Executor:Token`, `Email:Smtp:Timeout`.

**Critical test scenarios**:
- Happy path: with `FakeDomainDns` answering `203.0.113.10` for the instance host and the sites probe name, a fake `IProbeTransport` that sends requests for that address into the test host and reports a trusted Let's Encrypt certificate valid for 60 days, plus Mailpit SMTP, `FakeExecutor` ready and a GitHub App row with `PublicUrlCheck` `likely`, an admin reads eight checks in order, `required` 7 and `passed` 7, `github` `passed` and not required, verifies **AC-1**, **AC-6** to **AC-9**, **AC-12** to **AC-16**.
- The real transport: unit tests against a local TLS listener (loopback refusal lifted only through an internal test constructor) for a trusted test chain, a self signed certificate, a name mismatch and an expired certificate, and for a listener that answers another value, verifies **AC-7**, **AC-8**, **AC-10**.
- Fresh install state (`server init` with SMTP skipped, no wildcard, no GitHub App): `smtp` `not_configured`, `sites_dns` `no_wildcard` with the `*.sites.<domain> A 203.0.113.10` record, `github` `optional` `not_connected`, the others `passed`; the answer is "5 of 7" like the mockup, verifies **AC-9**, **AC-15**, **AC-16**, **AC-17**.
- Domain verdicts: one address another value (`points_elsewhere`); all refused (`unreachable`, `https` `waiting_for_domain`); an IPv4 reached and an IPv6 not (`passed` with the note); a loopback answer (`loopback`, never probed); no records (`no_records` with routing address `A` and `AAAA` records); A error and AAAA missing (`lookup_failed`), verifies **AC-6** to **AC-8**.
- `https` verdicts: self signed (`untrusted`), expiring in 10 days (`expiring`), a non Let's Encrypt issuer (no Caddy sentence), verifies **AC-8**.
- `localhost`: `domain`, `https` and `sites_dns` `optional` `local`, `required` 4 with no GitHub App; an IP address (`ip_address` twice); `Sites:BaseUrl` empty (`sites_off`), verifies **AC-5**, **AC-9**.
- One source hangs past the timeout and another throws: their IDs are `check_failed`, the answer comes within the timeout plus one second, the log line names the IDs and the exception type and no message; a `max_age=3600` call 20 seconds later runs again because the last run had a `check_failed`, verifies **AC-2**, **AC-3**, **AC-4**.
- Two concurrent calls make one run; a `max_age=300` call after a run reuses it; `max_age=0` within 5 seconds reuses the newest run; `max_age=4000` and `max_age=-1` are `400`, verifies **AC-3**.
- SMTP against Mailpit: no auth (`signed_in`), a wrong password with Mailpit's auth on (`auth_failed`, the password nowhere in the answer or logs), a closed port (`connect_failed`); Mailpit's inbox stays empty in every case, verifies **AC-15**, **AC-4**.
- A viewer and a developer get `403`; an API key and an agent token are refused; `RoleCoverageTests` and `ContractCases` cover the operation, verifies **AC-1**.
- The probe route answers on the instance host and `404`s on a site host, a custom domain and for a bad nonce; the contract has no such path; `DomainDnsAllowListTests` passes with the two files and fails with a socket elsewhere in Sites; startup stops when a source is missing, verifies **AC-10**, **AC-11**, the coverage check.
- The read writes no `core.events`, `core.audit_events` or `logs.entries` row, verifies **AC-4**.
- Console (unit and Playwright with mocked answers): the claim lands on the page; loading, attention and all passed states render the mockup's rows, badges, records and fixes; Check again sends `max_age=0`; Send test email reports success and failure inline; a developer sees the empty state and no request is made; the Projects notice appears only for an admin with a required `attention` check; the palette lists the page only for admins; axe passes in each state, verifies **AC-17** to **AC-22**.

## Build plan

Tracer Bullet: one check through every layer first, then the rest.

1. The thread: `ISetupCheck`, `SetupCheckResult`, `SetupDnsRecord` and `SetupCheckIds` in `Orvano.Contracts`; `SetupChecks`, `SetupCheckOptions` and `setup.get_checks` in `Orvano.Infrastructure/Setup/` with the timeout, `max_age`, single flight, the `check_failed` rule and the coverage check; `DatabaseSetupCheck`; a temporary source answering `check_failed` for the seven other IDs (removed as each real one lands); contract export, `ContractCases`, `RoleCoverageTests`, the SDK and CLI regeneration with `cli/commands.yaml`; satisfies **AC-1** to **AC-4**, **AC-13**, **AC-23**.
2. The console thread: the `setupCheck` page entry, the page with the progress, rows, badges, loading, error and live region, the non admin state, the claim redirect; satisfies **AC-17**, **AC-18**, **AC-20** (redirect).
3. The modules' simple checks: `AdminSetupCheck` (Projects), `RunnerSetupCheck` (Functions), `GitHubSetupCheck` (GitHub, reusing `PublicUrlCheck`), `SmtpSetupCheck` with `SmtpSender.ProbeAsync` sharing `SendAsync`'s connect and authenticate steps (Email); satisfies **AC-12**, **AC-14** to **AC-16**.
4. The host checks in Sites: `DomainDns.ResolveAsync` with `AddressAnswer` and unit tests on its pure reader; `SetupProbeEndpoint`; `InstanceProbe` and `IProbeTransport` with the address rules, limits and certificate callback; `HostSetupChecks` for `domain`, `https` and `sites_dns`; `FakeDomainDns` gains addresses, plus a fake transport; `DomainDnsAllowListTests` extended; `SetupProbeRouteTests`; satisfies **AC-5** to **AC-11**.
5. The console fixes and surroundings: each row's fix (records with copy, Check again, Send test email inline, links), the cache invalidation on SMTP and GitHub changes, the Instance settings section, the palette entry, the Projects notice; satisfies **AC-19** to **AC-21**.
6. Tests: unit (reasons and details per check, the probe verdicts, the cache), integration against Testcontainers Postgres and Mailpit, console unit tests and the Playwright and axe suite; satisfies **AC-22** and the scenarios above.
7. Docs: `/docs/start/setup-check/` with the sample, the sidebar and its docs test; satisfies **AC-24**.

## Consequences

**Positive**:
- A fresh install from `orvano server init` (SMTP skipped, no wildcard) now explains its own two gaps, each with the exact fix.
- The domain check is a real end to end proof (public DNS, the port, the proxy, the certificate, this instance), not a guess from DNS alone, and it catches the moved server whose old address is still in DNS.
- Every module states its own health in its own words; feature 96 (backups) and 95 (updates) add their facts by changing one check each.
- Nothing is stored, so there is no table, migration, trim job or outbox exception.

**Negative / tradeoffs**:
- The self probe needs the server to reach its own public address (hairpin). Most hosts allow it; where a cloud network does not, `domain` reads `unreachable` though browsers work, and the detail and docs say how to tell the two apart.
- Each fresh run makes one real SMTP login; a strict mail provider may count it. The 5 second floor and the 5 minute notice cache keep it to a handful of logins in normal use.
- The checks run on whichever process answers; a second `orvano` process (not in v1) would keep its own cache.
- Live checks make the page take up to 15 seconds on a slow resolver or a dead executor; the rows show "Checking…" meanwhile.
- A new anonymous path, `/setup/probe/{nonce}`, outside `/v1`.

**Neutral**:
- `DomainDns` gains its first non TXT question; it stays the only resolver in Sites, and `DomainDnsAllowListTests` now allows `InstanceProbe` as the one other socket user.
- Root `AGENTS.md`'s custom domain rule and the server conventions' list of routes outside `/v1` gain a sentence each (`/sync`).
- The CLI gains `orvano setup check`; `orvano server status` (feature 95) can reuse the same read.

## Follow-up

- [x] Feature 96 (backups): replace `connected_no_backups` with the real backup facts (last backup, its age, its target) and reasons for a missing or failed backup (spec 0092, AC-19).
- [ ] Feature 95 (upgrades): `orvano server status` reads `setup.get_checks`, and an "update available" fact can join the page.
- [ ] If hairpin failures show up in the field, consider an optional outside view (a public probe service), which needs its own spec because it sends the domain to a third party.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).
