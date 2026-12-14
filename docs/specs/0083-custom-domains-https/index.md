# 0083. Custom domains and HTTPS: a project proves a domain with a DNS TXT record, Orvano routes it to a site or a function through host branches that reach no API, Caddy issues its certificate on demand only after the ask endpoint says yes, and a custom Caddy image takes the wildcard sites certificate through a DNS challenge

**Date**: 2026-12-14
**Status**: In Progress

## Summary

This spec lets you serve a site or a function on your own domain, such as `shop.example.com`, with HTTPS. You add the domain to a project, put one TXT record in your DNS to prove you own it, and point the name at your Orvano server. Once Orvano has seen the record, it routes the name to the site (its production deployment, or one deployment you pin) or to the function, and Caddy gets a certificate for it on the first visit, after asking Orvano whether the name is really registered. The same record is checked again every day, so a domain you stop owning stops working. For the wildcard sites domain (`*.sites.<domain>`), Orvano ships its own Caddy image with DNS plugins for Cloudflare, Route 53, DigitalOcean, Hetzner and Porkbun: you pick yours and give its token to Caddy through the environment, and one wildcard certificate then covers every site and preview.

## Requirements

**User stories**:
- As an app developer, I want to put my site on `www.example.com` with HTTPS, so that my users see my own address.
- As an app developer, I want an API on `api.example.com` answered by a function, which may set its own cookies, so that my backend lives on my domain.
- As an app developer, I want a staging domain pinned to one deployment, so that testers keep a stable address while production moves.
- As a self hoster, I want certificates issued only for names my tenants proved they own, so that nobody can make my Caddy request certificates for names they do not control or burn my Let's Encrypt limits.
- As a self hoster, I want one wildcard certificate for every site and preview through my DNS provider, with the token kept in my environment only, so that previews do not each take a certificate.
- As an operator of the console, I want no tenant page on any domain to reach the API, read my session or set a cookie the console would trust.

**Acceptance criteria**:
- **AC-1** (domain names): `DomainNames.TryNormalize` accepts a host name (Unicode is turned into its ASCII form through `IdnMapping`; a trailing dot dropped; lowercase) of at most 253 characters, at least two labels, each label 1 to 63 letters, digits or hyphens, not starting or ending with a hyphen, a last label that is not all digits; it refuses an IP literal, a single label, a wildcard (`*`), and a name whose last label is a special use name (`localhost`, `local`, `internal`, `test`, `example`, `invalid`, `onion`, `arpa`, `alt`; `home.arpa` is covered by `arpa`) unless `Sites:Domains:AllowLocalNames` is true (test hosts, the AppHost; startup logs a warning when it is true and `Api:PublicUrl` is not a loopback or local name); else `422` `domain.invalid` naming the rule. Only the last label is checked, so `example.com` is a valid name and `shop.example` is not. It refuses a name equal to the host of `Api:PublicUrl` (the console and API host), equal to the host of `Sites:BaseUrl` or under it (a site address), with `422` `domain.reserved`. A name above the instance host (such as `example.com` for `orvano.example.com`) is allowed: the console's cookies are `__Host-` cookies (AC-16).
- **AC-2** (the module and the table): the Sites module owns custom domains: the table `sites.domains` (data model) behind the project wall, the ID `DomainId` (`dom_`, in `Orvano.Wire/Ids/`), the folder `Domains/` and settings under `Sites:Domains:`. A domain targets at most one thing: a site (its production deployment), a site and one of its deployments (pinned), or a function of the same project (by `FunctionId`, through the new contract `IFunctionDirectory` answered by the Functions module), or nothing. A project may hold `Sites:Domains:MaxPerProject` (20) domains (`409` `domain.limit_reached`, counted under the advisory lock `orvano.sites.domains:<project>`), and a name once per project (`409` `domain.already_added`, the unique index `ux_domains_project_domain`). Any number of projects may hold the same name while it is `pending`; at most one may hold it `verified` (the unique partial index `ux_domains_verified`), so a domain is never claimable by a second project, and nobody can block its real owner by adding it first.
- **AC-3** (add): `POST /v1/domains` (`domain.create`, developer, `.RequiresProject()`) takes `domain` (required) and `target` (optional: `{"site": "<name>"}`, `{"site": "<name>", "deployment_id": "sdp_..."}` or `{"function": "<name>"}`, exactly one kind; else `400` `request.validation_failed`; a site, deployment or function the project does not have answers `422` `domain.target_not_found`). It makes a `pending` domain with a fresh `verification_token` (32 lowercase Crockford base32 characters from a CSPRNG, 160 bits), writes `domain.created` and answers `201` `Domain` with `Location` `/v1/domains/<domain>`. The answer names the record to create: TXT `_orvano-challenge.<domain>` with the value `orvano-verify=<token>`, and the routing records as a list of alternatives: a `CNAME` to `Sites:Domains:RoutingTarget` (default the host of `Api:PublicUrl`), plus `A` and `AAAA` records for each address in `Sites:Domains:RoutingAddresses` when the self hoster set it (empty by default). Orvano never guesses whether a name is an apex; the docs say an apex takes the `A`/`AAAA` records and any other name the `CNAME`. The first automatic check is due at once (`next_check_at` = now, so the next job run takes it, AC-6); before any check `checked_at`, `result`, `failing_since` read null. A dry run checks everything and writes nothing.
- **AC-4** (read, list, update, delete): `GET /v1/domains` (`domain.list`, viewer) pages the project's domains by name, then ID, with the shared `PageRequest` (`limit`, `after`) and its defaults. `GET /v1/domains/{domain}` (`domain.get`, viewer) answers one by its name (normalized as AC-1), or `404` `domain.not_found` (also for another project's domain). `PATCH /v1/domains/{domain}` (`domain.update`, developer) takes `target` (required: an object as in AC-3, or `null` to detach; omitted answers `400` `request.validation_failed`), writes `domain.updated` only when the target changed, empties this process's domain route entry (AC-9) and answers `200` `Domain`. `DELETE /v1/domains/{domain}` (`domain.delete`, developer) deletes the row, writes `domain.deleted` and answers `204`; the name stops routing at once on this process and within `Sites:Domains:RefreshSeconds` (5) on another. A dry run answers what it would and changes nothing. Every `Domain` answer holds `id`, `domain`, `url` (`https://<domain>`, whatever the status), `status` (`pending` or `verified`), `active` (verified and attached), `target` (`{"kind": "site", "site": <name>, "deployment_id": <id or null>}`, `{"kind": "function", "function": <name>}` or null), `verification` (`record_name`, `record_type` `TXT`, `record_value`, `checked_at`, `result`, `failing_since`, `next_check_at`, each null until it has a value), `routing` (a list of `{record_type, record_value}`: the `CNAME`, then any `A` and `AAAA`), `verified_at`, `created_at` and `updated_at`.
- **AC-5** (verify): `POST /v1/domains/{domain}/verify` (`domain.verify`, developer) checks the TXT record now through `DomainDns` (AC-7) and answers `200` `Domain`. The steps run in this order: (1) the claimant's own record first: when it is absent the result is `record_missing` (the name has no TXT record holding `orvano-verify=<this token>`: NXDOMAIN, no data, or other values only) or `dns_error` (a timeout, `SERVFAIL`, `REFUSED`, a truncated or broken answer), and nothing about any other project is read; (2) the record present and no other project holding the name verified: the row becomes `verified` (`verified_at`, the next recheck in `Sites:Domains:RecheckHours`, 24) and `domain.verified` is written in the same transaction; the unique partial index decides a race (the loser answers `held_elsewhere`); (3) the record present and another project holding the name verified: the result is `held_elsewhere`, and the same transaction enqueues `sites.domains.release` for the holder (AC-6, deduped by the holder's domain ID). The answer never says whether the holder's record is still there: `held_elsewhere` is the one result for every case of (3), and the docs say a domain whose old holder lost its record is verified automatically within minutes. Every result but `verified` records the check (`checked_at`, `result`) with no event (a named exception, AC-17). A verify of the same domain within `Sites:Domains:VerifyCooldownSeconds` (10) of its last check, or past `Sites:Domains:VerifiesPerMinute` (30) verifies in the project on this process (counted in memory), answers `429` `domain.verify_too_soon` with `Retry-After`. Verifying a `verified` domain checks again and answers it (still verified, or the recheck rule of AC-6). A dry run checks the domain exists and the cooldown, does no DNS lookup, writes nothing and answers the domain unchanged.
- **AC-6** (automatic checks, recheck and transfer): the job `sites.domains.check` (scheduled `*/5 * * * *` UTC, one run at a time: a run that cannot take the session advisory lock `orvano.sites.domains.check` ends at once) takes due rows across projects through the security definer function `sites.due_domains(p_limit)`: up to `Sites:Domains:ChecksPerRun` (500) rows, `verified` rows first (oldest due first), then `pending` rows with what is left, so pending claims can never starve a recheck. It holds each row's project (`IProjectDirectory.HoldAsync`) and checks it as AC-5 does, as the `system` actor, in the row's own project. `next_check_at` per state: a `pending` row is due every `Sites:Domains:PendingCheckMinutes` (15) until `Sites:Domains:PendingCheckHours` (48) after `pending_since` (set when the row is made and again when it goes back to `pending`), then null (only a manual verify checks it); a `verified` row is due `RecheckHours` after its last passing check. A `verified` row's `record_missing` sets `failing_since` (when null) and is due again in one hour; when `failing_since` is older than `Sites:Domains:GraceHours` (72) the row goes back to `pending` (detaching nothing, `pending_since` now) with `domain.unverified` (reason `record_missing`), and it stops routing and taking certificates. A `dns_error` changes no status and is due again in one hour; a passing check clears `failing_since`. The job `sites.domains.release` (payload: the holder's and the claimant's domain IDs; organization and project the holder's, so it runs as `system` there) checks the holder's record: definitely absent (`record_missing`), the holder goes back to `pending` with no grace (`domain.unverified`, reason `claimed_elsewhere`) and the claimant's row is made due now through the definer `sites.make_due(p_domain_id)`, so the next check run verifies it in its own project; any other result (present, `dns_error`) changes nothing, and the job never retries. Every status change a job makes writes its event and audit row in that row's own project, actor `system`. Recording a check writes no event (AC-17).
- **AC-7** (the DNS guard): `DomainDns` (`Domains/DomainDns.cs`) is the only code that queries DNS for a domain (`DomainDnsAllowListTests`: only it names the `DnsClient` package; no type in the Sites module makes an `HttpClient`, `Socket`, `TcpClient` or `Dns.GetHostAddresses` call). It asks only for `TXT` at `_orvano-challenge.<normalized domain>` with recursion desired, so the resolver follows a `CNAME` at that name (a delegation to a DNS vendor) and the TXT it answers counts; Orvano itself sends no second query for a name an answer gives and never connects to the domain. It compares each record's joined strings with `orvano-verify=<token>` in constant time over at most 64 records of at most 1 KiB each (more is `dns_error`). It uses the resolvers in `Sites:Domains:Dns:Servers` (comma separated `address[:port]` or `name[:port]`, a name resolved by the system resolver when the check runs) or, when empty, the system's resolvers (Compose sets `ORVANO_DOMAIN_DNS_SERVERS`, default `1.1.1.1,9.9.9.9`, public validating resolvers, so a tenant's name cannot probe a private split horizon zone; the self hosting page says a system resolver with internal zones lets any developer learn whether an internal name has a TXT record); a query takes at most `Sites:Domains:Dns:TimeoutMs` (3,000) with one retry, the client cache is off, and at most `Sites:Domains:Dns:MaxConcurrent` (8) queries run in the process (waiting at most the timeout, then `dns_error`). No TXT value, token or resolver answer reaches a log, event, audit row or answer: an answer says only the result. `OutboundAddressRule` decides who may call the ask endpoint (AC-11); it has no other use here because nothing connects to a tenant's domain.
- **AC-8** (the domain host set): `DomainRoutes` (singleton, behind the new contract `ICustomDomainRoutes`) keeps in memory every domain row's host with its project, status, target (site name and pinned deployment, or function ID) and whether it is active, read through the security definer function `sites.domain_routes(p_limit)` at startup and every `Sites:Domains:RefreshSeconds` (5) by a hosted service, and at once on this process after any change of this spec (create, update, verify, delete, a site delete, a job's status change). It keeps one entry per host: the verified row when there is one, else any pending row (a pending entry routes to the `domains` branch's `404` only). It skips, with an error log naming the domain ID, any row whose host equals the host of `Api:PublicUrl`, of `Sites:BaseUrl` or under it, or `Sites:Domains:RoutingTarget`, so a later change to those settings can never let a tenant's verified domain shadow the console, the API or a site address. At most `Sites:Domains:MaxRoutes` (100,000) rows are loaded; past it a warning names the count. A read that fails keeps the last set and logs a warning; an empty set before the first read matches only the marker (AC-9). `RefreshNowAsync` reads the set again at once, single flight, at most once a second (the ask endpoint calls it on a miss, AC-11).
- **AC-9** (host resolution and the two branches): a request leaves the shared pipeline after stage 1 for one of three host branches, matched in this order and each running stages 2 to 4 and its own handler only (spec 0076's `AddApiHostBranch`): `sites` (unchanged, a host one label under `Sites:BaseUrl`); `function_domains` (Functions module: the `Host` is in the domain host set as an **active** function domain); `domains` (Sites module: the request carries the header `Orvano-Custom-Domain` with any value, or its `Host` is in the domain host set in any status, and it is not an active function domain). Caddy's custom domain block (AC-13) sets `Orvano-Custom-Domain: 1` on every request it forwards, so a custom host never reaches the API even after its row is gone and while Caddy still holds its certificate; a client that sends the header to another host only takes the API away from itself (Caddy's instance and sites blocks remove it anyway, `header_up -Orvano-Custom-Domain`). Caddy picks a block by `Host`, not by SNI, so a client that pairs one name's TLS session with another `Host` only changes what its own request reaches; the marker comes from the block the `Host` chose. The `Host` is compared as spec 0076 does (port and a trailing dot dropped, no case, ASCII only, never `X-Forwarded-Host`). The `domains` handler answers an active site domain by turning it into a `SiteLabel` (the site's production label, or its preview label for a pinned deployment) and calling `SiteServer.ServeAsync(context, label)`, the entry point feature 82 owns (the seam, see *Feature design*), so a site on its domain is served, cached, rate limited (`site_requests`) and headed exactly as on its sites address, with `env_production` for an unpinned domain and `env_preview` plus `X-Robots-Tag: noindex` for a pinned one. Anything else on the `domains` branch (an unknown host with the marker, a pending, detached or function domain that is not active, a site with no production deployment) answers the plain text `404` of the Sites server with `nosniff`. No `/v1`, `/console`, `/mcp`, `/fn`, `/oauth`, `/github`, `/.well-known`, health or `/sites/tls/ask` route is reachable on a custom host, no credential or cookie of Orvano's is read there, and the `domains` branch sets no cookie.
- **AC-10** (functions on a domain): the `function_domains` handler runs the call through `FunctionCalls` (the one call path) with the project and function from the domain, exactly as `/fn` does, in the same order (caps, credential, the `/fn` rate limit tier, project, function and invoke rule, depth, budget, body), with these differences: the function sees the request's whole path (`/` and on, percent encoding kept) and query; the `Cookie` header reaches the function; the answer may carry `Set-Cookie` (each value its own header: the executor keeps repeated `Set-Cookie` values apart instead of joining them with a comma, and the domain answer writes one `Set-Cookie` header per value), the security headers `Content-Security-Policy`, `Content-Security-Policy-Report-Only`, `Referrer-Policy`, `Permissions-Policy`, `Cross-Origin-Opener-Policy`, `Cross-Origin-Embedder-Policy`, `Cross-Origin-Resource-Policy`, `X-Frame-Options` and `Strict-Transport-Security`, and the function's own CORS headers (`Access-Control-Allow-Origin`, `-Credentials`, `-Methods`, `-Headers`, `-Expose-Headers`, `-Max-Age`) beside spec 0062's allow list, `Vary` kept; Orvano answers no CORS preflight itself on a domain (an `OPTIONS` request is the function's to answer) and adds no CORS header; and Orvano sets only `X-Content-Type-Options: nosniff` and `Orvano-Run`, never the sandbox CSP of the instance host. A function key or a user token is still redacted from the answer (spec 0062), a CLI login or agent token is still refused, an API key needs `functions.write`, and a function that is missing, closed to the caller or detached answers the same `404` `function.not_found` problem as `/fn`. The run is recorded with trigger `http`. The function domain's handler lives in the Functions module (`Calls/DomainCallEndpoint.cs`) and shares `FnEndpoint`'s steps (one method, its path and answer rules chosen by a parameter).
- **AC-11** (the TLS ask endpoint): `GET /sites/tls/ask?domain=<host>` answers `200` `ok` for a site address (spec 0076, AC-13, unchanged) or for a name that is an **active** custom domain in the domain host set (AC-8). The database is never read per ask: a name AC-1 accepts that the set does not hold as active waits for `DomainRoutes.RefreshNowAsync` (single flight, at most one read a second in the process, so a flood of handshakes with random names costs at most one read a second) and is answered from the refreshed set, so a domain verified on another process gets its certificate on its first handshake. Everything else, a name AC-1 refuses included, answers `404` `no`. The endpoint answers only a caller whose address (after stage 1) is unknown (an in memory server), loopback, or refused by `OutboundAddressRule.Strict` (a private or special range: the Compose `edge` network, the AppHost); a public address gets `404` before anything is read. This means "a caller on Orvano's own network", not "Caddy": the self hosting page says `orvano:8080` must stay unpublished, and the answer is only whether a name is active. It still reads no credential, takes no rate limit and answers plain text. Caddy's instance, sites and custom domain blocks all answer `404` on `/sites/tls/ask` (defense in depth beside AC-9), so a public caller's forwarded request never reaches it.
- **AC-12** (detach on delete): a site delete (spec 0076, AC-3) detaches every domain of the site in its own transaction, before the site row goes (`site_id`, `deployment_id` set null), and writes `domain.updated` per domain with the deleting caller; a project delete removes the project's domains in `sites.forget_project` before its sites. Deployments leave only with their site, so a pinned deployment never disappears under a domain; the foreign keys from `sites.domains` are `NO ACTION`, so a future path that forgets to detach fails loudly instead of changing a domain without an event. The new consumer `sites_functions` (on `function.deleted`) enqueues `sites.detach_function`, which detaches the project's domains of that function as `system` and writes `domain.updated` per domain. Until it runs, the domain's calls answer `404` (the function is gone). A dangling function target of any status (a delete that raced an attach) is found by the daily `sites.sweep` through `IFunctionDirectory` and detached the same way.
- **AC-13** (Caddy and the custom image): `deploy/orvano-caddy.Dockerfile` builds `ghcr.io/orvanohq/orvano-caddy` with `xcaddy` from `caddy:2.11-builder` on the build platform (`GOOS`/`GOARCH` for the target), each plugin pinned by module version: `github.com/caddy-dns/cloudflare`, `github.com/caddy-dns/route53`, `github.com/caddy-dns/digitalocean`, `github.com/caddy-dns/hetzner/v2` (Hetzner's Cloud DNS API) and `github.com/caddy-dns/porkbun`; the final stage is `caddy:2.11` with only the built binary copied in (no `RUN`). `deploy/compose.yaml` runs that image (`${ORVANO_VERSION}`), `compose.build.yaml` builds it, the release builds, smoke tests and promotes it with the other images, and CI builds it for amd64 and arm64. `deploy/Caddyfile` gains: (a) snippets `sites_tls_on_demand` (today's behavior, the default), `sites_tls_cloudflare`, `sites_tls_route53`, `sites_tls_digitalocean`, `sites_tls_hetzner` and `sites_tls_porkbun`, the sites wildcard block importing `sites_tls_{$ORVANO_SITES_TLS:on_demand}`, each DNS snippet reading its credentials only as Caddy runtime placeholders (`{env.ORVANO_DNS_API_TOKEN}`, `{env.ORVANO_DNS_API_KEY}`, `{env.ORVANO_DNS_API_SECRET}`; Route 53 reads `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` and `AWS_REGION` itself), so the values never sit in the adapted config Caddy's admin API shows; (b) a catch all `https://` block with `tls { on_demand }`, `encode zstd gzip`, JSON logs, and a `route` that answers `404` on `/sites/tls/ask` and otherwise proxies to `orvano:8080` with `header_up Orvano-Custom-Domain 1`; (c) a catch all `http://` block that redirects to `https://{host}{uri}` (`308`), since a block with no host gets no automatic redirect (Caddy answers HTTP-01 challenges before it); (d) `header_up -Orvano-Custom-Domain` and `respond /sites/tls/ask 404` in the instance and sites blocks. The ask endpoint (`on_demand_tls`) now decides both the sites names and every custom domain. `compose.yaml` passes `ORVANO_SITES_TLS` and the five DNS variables to `caddy` only (never to `orvano`), each empty by default; `.env.example` lists them commented out with which provider reads which. With a DNS provider set, one wildcard certificate covers every site and preview, and `Sites:Tls:AskPreviews` no longer matters for them.
- **AC-14** (the DNS provider token): the provider token lives only in the self hoster's environment and Caddy's memory: Orvano never receives, stores, logs, answers or documents a value of it, no Orvano setting names it, and the docs say to use a token scoped to the one DNS zone with only DNS edit rights.
- **AC-15** (CLI): `orvano domains create|list|get|update|verify|delete` are generated commands (`cli/commands.yaml` group `domain`, command `domains`; `domain.delete` asks for confirmation). `create` and `get` print the TXT and routing records to make.
- **AC-16** (cookies and origins): every cookie Orvano sets is a `__Host-` cookie (spec 0076) and, newly pinned, every cookie Orvano reads is too (`HostOnlyCookieTests` scans `Request.Cookies[...]` and `Cookies.TryGetValue(...)` as well, and the console's source for `document.cookie`, which it never reads), so a page on any custom domain, even a parent of the instance host, can neither read, set nor shadow a cookie the console trusts. A session caller's unsafe request whose `Origin` is a custom domain answers `403` `auth.csrf_failed`, and a `management` read from that origin gets no CORS headers (integration tests). A project may still register its domain as a `web` platform to call its own `client` API; that is its choice.
- **AC-17** (events, audit and the outbox): `domain.created`, `domain.updated`, `domain.verified`, `domain.unverified` and `domain.deleted` (payload: domain ID, name, status, target IDs and, for `unverified`, the reason; never the token) each with its audit row (`AuditDiff`, the target as IDs), not deliverable to webhooks, triggers or realtime. Named exceptions to the outbox rule, added to the root `AGENTS.md` list in the same change: recording a check (`checked_at`, `check_result`, `failing_since`, `next_check_at`) and `sites.make_due` write no event.
- **AC-18** (contract, SDKs and docs): the six operations, their errors and the five events are in `contract/`; every operation has its `ContractCases` call; the SDKs and CLI tables are regenerated. A docs page *Custom domains* (`website/src/content/docs/docs/sites/custom-domains.mdx`: add, the two records, verify, apex names, targets, functions on a domain and their cookies, rechecks and transfer, limits) with a compiling sample `website/samples/typescript/add-domain.ts`, and the self hosting page gains the custom domain block, `ORVANO_SITES_TLS` with each provider's variables and token scope, and the wildcard DNS record.

## Decision

**Chosen option**: ownership by a TXT record checked through one guarded resolver, routing by an in memory domain host set plus Caddy's marker header into two host branches (Sites for sites, Functions for functions), certificates on demand behind the widened ask endpoint, and a custom Caddy image with five DNS plugins for the wildcard sites certificate.

A TXT record proves control of the zone without Orvano ever connecting to the domain; the host set keeps the branch matcher a memory lookup; the marker makes "never the API on a custom host" hold even for a removed domain whose certificate Caddy still holds.

**Implementation skills**: `caddy-reverse-proxy` (`.claude/skills/caddy-reverse-proxy/`, the catch all block, on demand TLS, the DNS challenge) · `docker-compose-patterns` (`.claude/skills/docker-compose-patterns/`) · `dotnet-webapi` (`.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`.claude/skills/postgresql-best-practices/`, the partial unique index and the definer functions) · `testcontainers-dotnet` (`.claude/skills/testcontainers-dotnet/`, the CoreDNS container)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Domains | Ownership is a TXT record at `_orvano-challenge.<domain>`, rechecked daily; Caddy is Orvano's own image with five DNS plugins |
| Spec 0002 | `caddy` runs `ghcr.io/orvanohq/orvano-caddy` (built from `caddy:2.11` with `xcaddy`), the catch all custom domain block, `ORVANO_SITES_TLS` and the DNS variables |
| Spec 0029 | The release builds, smoke tests and promotes a sixth image, `orvano-caddy` |
| Spec 0062 | A function also answers on its custom domains (AC-10): whole path, cookies both ways, its own CORS, no sandbox CSP; the executor keeps repeated `Set-Cookie` values apart |
| Spec 0076 | AC-13's ask endpoint answers active custom domains and only to a private or loopback caller; `SiteServer.ServeAsync(context, label)` (feature 82's seam); a site delete detaches its domains |
| Root `AGENTS.md` | The custom domain rule line, the two branches and the outbox exception |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Sites/Domains/` | `DomainEndpoints` (the six operations), `DomainStore`, `DomainNames`, `DomainTokens`, `DomainDns` (behind `IDomainDns`, the test seam), `DomainChecks` (the check step both verify and the job run), `DomainRoutes` (behind `ICustomDomainRoutes`) and `DomainRoutesRefresh`, `DomainServer` (the `domains` branch), `DomainJobs` (`sites.domains.check`, `sites.domains.release`, `sites.detach_function`, the `sites_functions` consumer) |
| `server/src/Modules/Orvano.Modules.Sites/` | `Serving/TlsAskEndpoint` (AC-11), `Serving/SiteServer` (the label entry point), `Sites/` (the site delete detaches), `SitesOptions` (`Domains:`), `SitesErrors`, `SitesEvents`, `SitesJobs`, `SitesMetrics`, `Persistence/` (the table, the four definer functions, `InitialSites` again) |
| `server/src/Modules/Orvano.Modules.Functions/` | `Calls/DomainCallEndpoint` and the shared steps of `FnEndpoint`, `CallAnswers` and `CallHeaders` (the domain rules), the `function_domains` branch, `Functions/FunctionDirectory` (behind `IFunctionDirectory`) |
| `server/src/Orvano.Executor/` | `RunInvoker.AnswerHeaders` keeps repeated `Set-Cookie` values apart (AC-10); a unit test |
| `server/src/Orvano.Contracts/` | `ICustomDomainRoutes` (`Find(string host)` answering `CustomDomainRoute`), `IFunctionDirectory` (`FindAsync(project, name)`, `NamesAsync(project, ids)`) |
| `server/src/Orvano.Wire/` | `Ids/DomainId`, `Sites/Domain` and its request types, `Events/DomainEvents.cs` |
| `deploy/` | `orvano-caddy.Dockerfile`, `Caddyfile`, `compose.yaml`, `compose.build.yaml`, `.env.example`, `README.md`, `smoke-test.sh` |
| `.github/` | The CI image build and `ci-changes.sh` inputs; `release.yml` and the release scripts (the sixth image) |
| `server/src/Orvano.AppHost/` | `Sites__Domains__AllowLocalNames=true` |
| `Directory.Packages.props` | `DnsClient` (1.8.x, Apache 2.0) |
| `cli/`, `contract/`, `sdks/`, `website/` | AC-15, AC-18 |
| `server/tests/` | Unit (`DomainNames`, the TXT match, the check state machine, the answer rules of AC-10), integration (`DomainTests`, `DomainCheckJobTests`, `DomainRoutingTests`, `DomainFunctionTests`, `DomainDnsTests` against CoreDNS), architecture (`DomainDnsAllowListTests`, `FindRouteAllowListTests` and `HostOnlyCookieTests` widened) |

### Data model

`sites.domains` (new, behind the project wall, index on `project_id`; regenerated into `InitialSites`):

| Column | Type | Rules |
|---|---|---|
| `id` | `uuid` | PK (`DomainId`) |
| `project_id` | `uuid` | required |
| `domain` | `text` | required, normalized (AC-1; a check on its characters and length); unique `(project_id, domain)` `ux_domains_project_domain`; unique `(domain) WHERE status = 'verified'` `ux_domains_verified` |
| `status` | `text` | required, check `pending` or `verified` |
| `verification_token` | `text` | required, 32 characters (a check) |
| `site_id` | `uuid` | null; FK `sites.id`, `NO ACTION` (AC-12 detaches first) |
| `deployment_id` | `uuid` | null; composite FK `(site_id, deployment_id)` to `deployments (site_id, id)`, `NO ACTION`; a check that it is null when `site_id` is |
| `function_id` | `uuid` | null (another module's ID, no FK); a check that `site_id` and `function_id` are not both set |
| `pending_since` | `timestamptz` | required; when the row last became `pending` (AC-6's window) |
| `verified_at`, `checked_at`, `failing_since`, `next_check_at` | `timestamptz` | null; index on `(status, next_check_at)` |
| `check_result` | `text` | null, `verified`, `record_missing`, `dns_error` or `held_elsewhere` |
| `created_at`, `updated_at` | `timestamptz` | required |

Security definer functions (`LANGUAGE sql`, `SET search_path = pg_catalog`, revoked from `PUBLIC`, granted to the app login through `AddOrvanoDbContext`, named only in `Domains/` and `Persistence/`, pinned by `FindRouteAllowListTests` widened): `sites.domain_routes(p_limit)` (every row's `domain`, `project_id`, `id`, `status`, the site's name, `deployment_id`, `function_id`; no token), `sites.due_domains(p_limit int)` (`id`, `project_id` and organization of rows due: verified first, then pending, each oldest first), `sites.holder_of(p_domain text)` (the verified row's `id`, `project_id` and organization, never its token; the release job reads the holder's own row under its project's wall), `sites.make_due(p_domain_id uuid)` (sets `next_check_at = now()` on a `pending` row; answers nothing).

### State transitions

A domain: absent → `pending` (create) → `verified` (a passing check, by verify or the job) → `pending` (a record missing past the grace, or a release after a claim elsewhere; `pending_since` now) → `verified` again → absent (delete, or the project's delete). Its target: null ⇄ a site, a pinned deployment or a function (update; a site delete or a function delete sets null). Active = `verified` and a target.

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/domains` | POST | `domain`, `target` | `201` `Domain` | developer | `domain.invalid`, `domain.reserved`, `domain.already_added`, `domain.limit_reached`, `domain.target_not_found` |
| `/v1/domains` | GET | paging | `Page<Domain>` | viewer | |
| `/v1/domains/{domain}` | GET | name | `Domain` | viewer | `domain.not_found` |
| `/v1/domains/{domain}` | PATCH | `target` | `Domain` | developer | `domain.not_found`, `domain.target_not_found` |
| `/v1/domains/{domain}` | DELETE | name | `204` | developer | `domain.not_found` |
| `/v1/domains/{domain}/verify` | POST | name | `Domain` | developer | `domain.not_found`, `domain.verify_too_soon` |
| any custom host | any | path | the site or the function | none (a function: as `/fn`) | plain `404`, `405`, `429`; a function's problems |
| `/sites/tls/ask` | GET | `domain` | `200` or `404` | private or loopback caller | |

All `/v1` operations are `management` with `.RequiresProject()`, a role mark and no agent mark and no MCP tool (feature 85 adds them with the sites tools: `.AllowsAgents(ApiScopes.SitesRead)` on list and get, `SitesWrite` on create, update and verify, and `domain.delete`, which takes a live address offline, through a `domain_delete` approval kind of spec 0061 and 0067; detaching or retargeting a verified domain is that kind too). Every change takes `Idempotency-Key` and `Orvano-Dry-Run`; a session needs `Orvano-Csrf`. They need no scope marks (no `client` or `server` surface).

### Value sourcing

| Value | Source |
|---|---|
| A domain's project | `ITenantContext.ProjectId` |
| The domain in a path | the path segment, normalized by `DomainNames` (AC-1), within the project |
| The verification token | `RandomNumberGenerator`, 20 bytes as Crockford base32, stored on the row |
| The TXT record name and value | `_orvano-challenge.` + domain; `orvano-verify=` + token |
| The routing record value | `Sites:Domains:RoutingTarget`, else the host of `Api:PublicUrl` |
| A target site and deployment | `SiteStore.FindAsync` by name, the deployment by ID within it |
| A target function and its name | `IFunctionDirectory` (Functions module) |
| Whether the record is present | `DomainDns` answer (AC-7) |
| Who holds a name verified | `sites.holder_of` |
| The routing addresses | `Sites:Domains:RoutingAddresses` (none by default; never guessed) |
| A custom host's route | `Host` → `DomainRoutes` (AC-8) |
| Whether a request came through Caddy's custom block | the `Orvano-Custom-Domain` header |
| Whether the ask's caller may ask | `HttpContext.Connection.RemoteIpAddress` after stage 1, `OutboundAddressRule.Strict` |
| `url` | `https://` + domain |
| The function domain's path | the raw request target's path (as `FnEndpoint.PathAfter` reads it), all of it |

### Key invariants

- At most one project holds a name `verified`; a name routes and gets a certificate only while `verified` with a target; a name stops being `verified` within `GraceHours` plus one hour of its record's definite absence, at once after another project proves it.
- On a custom host nothing but the `domains` or `function_domains` branch answers; neither reads an Orvano credential but what `/fn` reads, nor the console cookie, and `domains` sets no cookie.
- Only `DomainDns` asks DNS about a domain; nothing connects to one.
- No token, TXT value or DNS provider credential reaches a log, event, audit row or metric; the token reaches only `Domain` answers to the project's members (public by design, it is in DNS).
- Every status and target change writes its event and audit row in its transaction; check bookkeeping writes none (AC-17).

### Security model

- **Who adds and changes**: developers and up of the project (role marks); viewers read. No agent in this feature.
- **Ownership**: a TXT record the claimant can only publish by controlling the zone; one verified holder per name; rechecked daily, released after 72 hours of definite absence or at once after a new owner proves it. A pending claim blocks nobody.
- **Shadowing**: AC-1 refuses the instance host and the sites domain; `DomainRoutes` skips them again at every load, so a later settings change cannot let a held name shadow them (AC-8); the sites branch matches first; the domain branches never answer the API.
- **Certificates**: Caddy issues only after the ask endpoint answers `200`, which it does only for live site addresses and active domains, only to callers on Orvano's own network; a flood of handshakes with random names costs at most one set read a second. Caddy keeps a lost domain's certificate in its storage until it expires; a new verified owner is served with it, which is safe because no tenant ever holds a certificate key.
- **Cookies**: `__Host-` on every cookie Orvano sets and reads; a function's own cookies live on its own domain. A tenant on a parent domain of the instance host can only add cookies Orvano never reads.
- **DNS provider token**: Caddy's environment only, read as a runtime placeholder (AC-14).
- **Abuse**: the verify cooldown and per project verify rate, dry runs without lookups, the per project cap, the DNS concurrency cap and timeouts, the check job's verified first order, the `site_requests` and `/fn` tiers on traffic.
- **Transfer privacy**: a claimant learns only `held_elsewhere`, never whether the holder's record is there, and nothing about another project is read before its own record is proven.

### Configuration required

| Setting | Default | Rules |
|---|---|---|
| `Sites:Domains:MaxPerProject` | 20 | 1 to 1,000 |
| `Sites:Domains:AllowLocalNames` | false | test hosts and the AppHost only |
| `Sites:Domains:RoutingTarget` | empty (the host of `Api:PublicUrl`) | empty or a host name (AC-1 rules, local names allowed) |
| `Sites:Domains:RoutingAddresses` | empty | comma separated IPv4 and IPv6 addresses (Compose `ORVANO_DOMAIN_ROUTING_ADDRESSES`) |
| `Sites:Domains:RefreshSeconds` | 5 | 1 to 60 |
| `Sites:Domains:MaxRoutes` | 100,000 | 100 to 10,000,000 |
| `Sites:Domains:VerifyCooldownSeconds` | 10 | 0 to 3,600 |
| `Sites:Domains:VerifiesPerMinute` | 30 | 1 to 10,000, per project per process |
| `Sites:Domains:PendingCheckMinutes` | 15 | 5 to 1,440 |
| `Sites:Domains:PendingCheckHours` | 48 | 1 to 720 |
| `Sites:Domains:RecheckHours` | 24 | 1 to 168 |
| `Sites:Domains:GraceHours` | 72 | 1 to 720 |
| `Sites:Domains:ChecksPerRun` | 500 | 1 to 10,000 |
| `Sites:Domains:Dns:Servers` | empty (the system's); Compose `ORVANO_DOMAIN_DNS_SERVERS`, default `1.1.1.1,9.9.9.9` | comma separated `address[:port]` or `name[:port]` |
| `Sites:Domains:Dns:TimeoutMs` | 3,000 | 200 to 30,000 |
| `Sites:Domains:Dns:MaxConcurrent` | 8 | 1 to 256 |
| Compose `ORVANO_SITES_TLS` | `on_demand` | `on_demand`, `cloudflare`, `route53`, `digitalocean`, `hetzner` or `porkbun` (caddy only) |
| Compose `ORVANO_DNS_API_TOKEN`, `ORVANO_DNS_API_KEY`, `ORVANO_DNS_API_SECRET`, `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, `AWS_REGION` | empty | caddy only, never orvano; the self hoster's values |

Test hosts set `AllowLocalNames` true and replace `IDomainDns` with `FakeDomainDns` (records per name, a forced error); `DomainDnsTests` runs the real `DomainDns` against a CoreDNS container. The AppHost sets `AllowLocalNames` true.

### Observability

Meter `Orvano.Sites` gains `orvano.sites.domain_checks` (counter; `trigger` `verify` or `job`, `result`), `orvano.sites.tls_asks` (counter; `kind` `site` or `domain`, `answer`), and `orvano.sites.requests` gains the tag `address` (`site` or `domain`). Server logs name domain and project IDs, never the domain's name, a token or a record. Caddy's own JSON access logs hold the `Host` of every request, custom domains included; the self hosting page says so. The tenant log stream gets nothing new; function domain calls are runs as on `/fn`.

### Critical test scenarios

- Add a domain, verify with the record missing (`record_missing`), plant the record, verify (`verified`, `domain.verified`), and request `/` on the domain: the site's production page; pin a deployment: its files, `env_preview`, `noindex` (AC-3, AC-5, AC-9).
- On a domain host, `/v1/projects`, `/console/`, `/healthz`, `/mcp`, `/fn/...`, `/sites/tls/ask` answer the Sites server's `404`, with and without a session cookie and an `Authorization` header, and no answer sets a cookie; the same with only the marker header on an unknown host (AC-9).
- A function domain: the whole path and the cookie reach the function, its `Set-Cookie` and CSP come back, no sandbox CSP; a user token is consumed and redacted; an agent token is refused; a detached function domain answers `404` (AC-10).
- The ask: an active domain `200`, a pending or detached one `404`, an unknown name `404`, a reserved name `404`, a public caller `404` even for an active domain, a domain verified behind the set's back (another process) `200` on its first ask, a flood of random names reads the set at most once a second (AC-11).
- Two projects add the same name; the first verifies; the second, without its record, gets `record_missing` and no job; with its record, `held_elsewhere` and a release job that changes nothing while the first's record is there; the first's record is removed; the second verifies again (`held_elsewhere`); the release job unverifies the first (`domain.unverified`, `claimed_elsewhere`, actor system, the first's project) and the next check run verifies the second (actor system, its project) (AC-2, AC-5, AC-6).
- Recheck: a verified domain whose record goes missing keeps routing through the grace and stops after it, then is checked again as pending for `PendingCheckHours`; a `dns_error` changes nothing; with more due pending rows than `ChecksPerRun`, verified rows are still checked (AC-6).
- `DomainRoutes` skips a verified row whose name is the `Api:PublicUrl` host (planted with SQL) and logs an error (AC-8).
- A function domain answers its own CORS headers and `OPTIONS`; two `Set-Cookie` values come back as two headers (AC-10).
- Names: IP, single label, `*.x.com`, `localhost` without the setting, the public host, a site address, a 64 character label refused; Unicode turned into punycode; a parent of the instance host allowed (AC-1).
- A site delete detaches its domains with `domain.updated`; `function.deleted` detaches through the job (AC-12).
- CSRF from a domain origin answers `403`; no CORS on a management read; the cookie scan finds every read (AC-16).
- `DomainDns` against CoreDNS: present, other values only, NXDOMAIN, a silent server (timeout), more than 64 records (AC-7).
- Caddy: the image lists the five DNS modules; each snippet adapts; the smoke test's custom domain step (AC-13).

## Build plan

Tracer bullet first, then thicken:

1. **Thread** (AC-1, AC-2, AC-3, AC-5, AC-8, AC-9): `DomainId`, the table and `domain_routes`, `DomainNames`, `domain.create` and `domain.verify` with `FakeDomainDns`, `DomainRoutes`, the `domains` branch with the marker and `SiteServer.ServeAsync(context, label)`; one integration test that adds, verifies and serves `/` on the domain.
2. **The guard** (AC-7): `DomainDns` on `DnsClient`, its settings, the CoreDNS tests, `DomainDnsAllowListTests`.
3. **Operations** (AC-4, AC-12, AC-17): list, get, update, delete, the events and audit rows, the site delete detach, the cap.
4. **Checks** (AC-5, AC-6): the cooldown and verify rate, `sites.domains.check`, `due_domains`, the recheck and grace, `holder_of`, `sites.domains.release`, `make_due` and the transfer.
5. **Functions** (AC-10, AC-12): `IFunctionDirectory`, the executor's `Set-Cookie` fix, the `function_domains` branch, the shared `/fn` steps with the domain rules, the `sites_functions` consumer, `sites.detach_function` and the sweep's dangling check.
6. **The ask** (AC-11): active domains, `RefreshNowAsync` on a miss, the caller check.
7. **Isolation** (AC-9, AC-16): the branch tests, the cookie read scan, CSRF and CORS from a domain origin.
8. **Caddy** (AC-13, AC-14): the image, the Caddyfile, Compose, `.env.example`, the release and CI image lists, `ci-changes.sh`, the smoke test.
9. **Contract and docs** (AC-15, AC-18): export, SDK and CLI generation, `ContractCases`, pinned lists, the docs page and sample, the self hosting page.

## Consequences

- Caddy is now an Orvano image: each release builds it, and a Caddy or plugin update is an Orvano release.
- A custom domain needs its TXT record kept; removing it takes the domain offline after three days. The docs say so.
- Several `orvano` processes see a domain change within `RefreshSeconds`; the snapshot is a full read, fine up to the `MaxRoutes` cap.
- A tenant on a parent domain of the instance host can set cookies for it; Orvano never reads them, but the docs recommend a separate registrable domain for tenants who need cookie isolation from each other.

## Follow-up

- Feature 85: the console's domain screens, the agent marks and MCP tools named above, and the `domain_delete` approval kind.
- Feature 84: branch and pull request previews under the wildcard certificate this spec sets up.
- Wildcard custom domains (`*.example.com`), a routing check (does the name point at the server), redirects between a domain and its `www`, and DNS-01 for custom domains.
- More DNS providers, on request; a self hoster may build the image with others meanwhile (the docs show how).

## Amendments

- Build (2026-12-14): the Caddy image's Dockerfile is `deploy/orvano-caddy.Dockerfile`, not `deploy/caddy.Dockerfile`, so the release matrix's `deploy/<image>.Dockerfile` rule builds it like the other five images. `sites.domain_routes` takes `p_limit` (the `MaxRoutes` cap plus one, so a full set is detected without reading the rest). `deploy/*` already sends a change to the image and smoke jobs in `ci-changes.sh`, so no new input line was needed; CI gains the job `Image orvano-caddy (amd64 and arm64)`.
