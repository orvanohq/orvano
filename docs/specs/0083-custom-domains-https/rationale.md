# 0083 rationale: custom domains and HTTPS

## Context

`docs/design/spec.md` settles the product: sites and functions on custom domains with automatic HTTPS through Let's Encrypt, HTTP-01 for single names and DNS-01 for the wildcard preview domain "via common DNS providers, e.g. Cloudflare", and an `ask` endpoint so Caddy only issues certificates for names registered in Orvano. Spec 0076 built the sites domain, the host branch and a first ask endpoint for site addresses, and left custom domains and the wildcard certificate to this feature. Spec 0062 put functions on the instance host under strict answer rules (no cookies, a sandbox CSP) and said custom domains could relax them. Spec 0002 already expected "a custom Caddy build with a DNS plugin".

The forces: a self hosted instance has several tenants who do not trust each other, so a name must be provably theirs before it routes or takes a certificate, and must stop being theirs when they lose it; Caddy's on demand TLS will try to issue for any name a client sends in a TLS handshake, so the ask endpoint is the only gate against issuing for names nobody registered and against burning Let's Encrypt's rate limits; and the console lives on the same instance, so no tenant page on any name may reach the API or a cookie the console trusts. The DNS provider token can edit the operator's whole zone, so it must never touch Orvano's database, logs or answers.

The engineer chose the DNS providers (2026-12-14): Cloudflare, Route 53, DigitalOcean, Hetzner and Porkbun. Everything else here was decided as a recommendation, autonomously, per the session's instructions.

## Options considered

### Ownership proof

1. **TXT record at `_orvano-challenge.<domain>`** (chosen). Proves control of the zone, works for apex names and for names that are already a `CNAME`, needs no connection to the domain, and is the pattern Vercel, Netlify and Cloudflare for SaaS use. Costs one extra record.
2. **CNAME to a per domain target** (`<token>.domains.<instance>`). Proves control too and doubles as routing, but an apex cannot be a `CNAME`, and it needs a wildcard on the instance's own zone.
3. **HTTP challenge** (Orvano fetches `http://<domain>/.well-known/orvano/<token>`). Proves only that the name points at this server right now, which a tenant whose old record still points here can pass for a name they lost, and it makes Orvano connect to tenant chosen names (the outbound guard's whole problem). Refused.

### Who owns domains

1. **The Sites module** (chosen): the host branch, the route cache, the ask endpoint and the sites domain already live there, and most domains target sites. Functions reach the domain table only through `ICustomDomainRoutes`, and Sites reaches functions only through `IFunctionDirectory`.
2. **A new Domains module**: cleaner naming, but it would need the site route cache and `SiteServer` through contracts, and a thirteenth module for one table.

### Routing a custom host

1. **An in memory host set plus Caddy's marker header** (chosen). The branch matcher must stay a memory lookup (`AddApiHostBranch` says so), and the set gives that. The marker closes the one gap a set cannot: after a domain is deleted, Caddy may still hold its certificate for weeks, and without the marker that name would fall through to the API pipeline, where a console sign in would set a session cookie on an origin the old tenant controls in DNS. A client can only use the marker to take the API away from itself.
2. **A database lookup in the matcher**: correct at every instant, but a query on every request whose host is not the instance's, inside a synchronous matcher.
3. **A second Kestrel port for custom domains**: the strongest split, but every test host (`TestServer` has no ports), the AppHost and the smoke test would need it, and functions would need a third.
4. **Refuse the API on any host but `Api:PublicUrl`'s**: strong too, but the executor reaches orvano as `orvano.internal`, the AppHost and tests use `localhost`, and some self hosters reach the API under another name. Too wide a change for this feature.

### Functions on a domain

1. **A second branch in the Functions module through `FunctionCalls`** (chosen): the one call path stays the one call path (root `AGENTS.md`), only the path and the answer rules differ.
2. **The Sites branch calling into Functions**: Contracts has no ASP.NET Core, so the call would need a copy of the HTTP model, and `/fn`'s steps would split across modules.

The answer rules relax on a domain because the origin is the tenant's own: the console's cookies are `__Host-` and never sent there, and a script there cannot reach the console's origin. That is exactly what spec 0062 deferred.

### The wildcard certificate

1. **Orvano's own Caddy image with DNS plugins, chosen by an environment variable** (chosen). Caddy's DNS challenge needs the provider compiled in; the image pins each plugin, and the Caddyfile picks a snippet with `import sites_tls_{$ORVANO_SITES_TLS:on_demand}` (tested with `caddy adapt` on `caddy:2.11`). Credentials are Caddy runtime placeholders, so they never sit in the adapted config.
2. **Bring your own wildcard certificate only**: no image to maintain, but every self hoster does manual renewals. Kept as the documented fallback for a provider without a plugin.
3. **Issue certificates inside `orvano`**: Orvano would hold certificate keys and the DNS token, the opposite of AC-14.

### Rechecks and transfer

A name proved once is not proved forever: domains expire and change hands. A daily recheck with a 72 hour grace keeps a brief DNS mistake from taking a site down, while a new owner who proves the name while the old record is gone takes it within minutes. The release runs as a job in the old holder's project, not inline in the claimant's verify: the audit writer takes its actor from the request, so an inline release would write a member of the new project into the old project's audit log, and one transaction would have to cross two projects' walls. The claimant's own record is checked first, and the answer is `held_elsewhere` whatever the holder's record says, so a verify never tells one tenant about another's DNS. Pending claims block nobody, so nobody can squat a name by adding it first. The check job takes verified rows before pending ones, so a pile of pending claims can never starve the daily recheck that takes a lost name offline.

(The cross check on another model also moved these into the spec: no database read per TLS ask, a single flight set refresh instead; `DomainRoutes` skipping instance hosts at every load; an `http://` redirect block; routing records as a list with optional `A`/`AAAA` from configuration; `NO ACTION` foreign keys with detach first; a pending window that restarts at unverify; a function's own CORS on its domain; dry run verifies without lookups.)

### The verification token

It is published in public DNS by design, so it is stored as plain text and shown to the project's members on every read, like other hosts do; its value gives nothing to anyone who cannot edit the zone. It still never reaches a log, event or audit row, so it never spreads beyond the project.

## Rationale

The design keeps every new path behind a gate that already exists or is a direct copy of one: the host branch machinery of spec 0076, `FunctionCalls` of spec 0062, the definer function pattern of `find_route`, the `__Host-` rule. The only new outside call is a DNS query, kept in one class with one record type, one name shape, caps and an allow list test. The marker header and the ask's caller check are defense in depth for the two places where a mistake would expose the console: a name Orvano no longer knows, and the ask endpoint being reached from outside.

## References

- `docs/design/spec.md` (Deployables, Sites, Repositories and domains), specs 0002, 0062, 0076, root `AGENTS.md`.
- Caddy: on demand TLS and the `ask` permission, the `{$ENV}` substitution before parsing, runtime `{env.*}` placeholders, `xcaddy` cross compilation (`GOOS`, `GOARCH`), the `caddy:2.11-builder` image.
- The `caddy-dns` plugins' READMEs: `cloudflare`, `route53` (falls back to the AWS environment variables), `digitalocean`, `hetzner/v2` (Hetzner's Cloud DNS API, a Cloud project token), `porkbun`.
- `DnsClient` (NuGet, Apache 2.0): a `LookupClient` on chosen servers with its cache off.
