# 0091. Setup check: rationale

## Context

A fresh Orvano comes up through `curl -fsSL https://get.orvano.dev | sudo sh` and `orvano server init` (spec 0089). That run claims the instance and can skip SMTP, and it never creates the `*.sites.<domain>` record. Its HTTPS check waits only 90 seconds, at install time, from the host itself. So the first admin signs in to a console that looks fine while auth emails cannot go out, sites have no addresses, and the certificate may still be pending. Nothing in the console says so. The design spec's first run promise ("DNS for the main and wildcard domains, HTTPS, test email, executor reachability") is unkept.

The facts live in different bounded contexts: the domain and its certificate (Sites already owns hosts, DNS lookups through `DomainDns` and the TLS ask), the executor (Functions), Postgres (Infrastructure), the admin role (Auth and Projects), SMTP (Email) and the GitHub App (GitHub). The modules may only talk through `Orvano.Contracts`, never each other's tables. Several facts can only be known by looking outward: what the world's DNS says, whether the domain really reaches this server, whether the certificate a browser gets is valid, whether the SMTP server accepts our login. Each outward look must respect the existing walls: every DNS lookup in Sites goes through `DomainDns` to the operator's resolvers, Orvano never connects to a tenant's domain, and nothing secret reaches an answer or a log.

The server does not know its own public address. In Docker, its interfaces carry private addresses, and asking a public "what is my IP" service would send the instance's details to a third party. So "the domain resolves to this server" cannot be checked by comparing addresses alone.

Feature 96 (backups) is not built, so the "Database and backups" row has no backup facts to read yet. The engineer decided: the page shows right after claim and then on demand (Instance settings, the palette, a Projects notice); admins only; checks run live with a short cache; the backups row passes on the database and carries a note until 96.

## Options considered

### Option 1: one setup module that checks everything itself

A new `Orvano.Modules.Setup` reads every fact directly: it resolves names with the system resolver, opens TLS to the domain, reads the SMTP settings and opens the password, calls the executor, asks GitHub's tables.

**Pros**:
- One place to read; easy to see every check at once.

**Cons**:
- It would read other modules' tables and open their secrets, which the module rules forbid, or it would need a dozen new contract interfaces that each leak one module's internals.
- A second DNS path beside `DomainDns`, and a second SMTP conversation beside `SmtpSender`, each of which drifts from the real one.
- A new module costs a project, a Dockerfile line and the solution entries for code that is mostly glue.

### Option 2: each module owns its checks behind `ISetupCheck`, one live read gathers them, a keyed self probe proves the domain (chosen)

`Orvano.Contracts` gains `ISetupCheck`. Each module registers the checks for its own concepts and reuses its own code path (Sites' `DomainDns`, Email's `SmtpSender`, Functions' `ExecutorClient`, GitHub's `PublicUrlCheck`). `Orvano.Infrastructure/Setup/` runs them all at once with a timeout, caches the last run in memory and answers one admin read. The domain check asks the public resolvers for the domain's addresses and then calls each address over HTTPS with the domain as SNI and `Host`, for a nonce's keyed hash that only this instance can compute.

**Pros**:
- Every check uses the same code that does the real work, so a passed check means the real path works.
- Fits the module rules: no shared tables, one small contract interface, each fact in its owner's language.
- The self probe proves the whole chain (public DNS, firewall, proxy, certificate, this instance) without any third party.
- Nothing stored: no migration, trim or outbox exception.

**Cons**:
- The self probe needs hairpin traffic to the server's own public address; a few cloud networks block it.
- Live runs are slower than reading stored results and make a real SMTP login per run.

### Option 3: scheduled checks stored in a table

A job runs the same checks every hour and stores each result; the page reads the table and "Check again" runs them now.

**Pros**:
- The page and the Projects notice open instantly; history is available.

**Cons**:
- A table, a migration, a trim, and an outbox exception or an event per state change, for facts that are cheap to compute.
- Runs every hour forever on idle instances, including the SMTP login, whether anyone looks or not.
- The engineer chose live runs.

### Option 4: DNS only checks (no self probe)

Compare the domain's `A` records with a configured address (`Sites:Domains:RoutingAddresses`) and read HTTPS from Caddy over the internal network.

**Pros**:
- No hairpin traffic; no new anonymous path.

**Cons**:
- The address setting is empty on most installs, so most domains could only be judged "has records", which does not catch a moved server or a closed port.
- Reading Caddy directly fails under Coolify or Dokploy (no Orvano Caddy) and needs a new setting for Caddy's address.

## Rationale

Option 2 follows the forces in Context. The module rules make Option 1 either illegal or a mess of leaky interfaces; letting each module answer for itself keeps the language local and, more importantly, makes each check exercise the real path: the SMTP check signs in through `SmtpSender`'s own checked connect, the DNS questions go through `DomainDns`'s resolvers, the runner check uses the executor client every function call uses. A check that runs a copy of the logic can pass while the real thing fails, which is the one thing a setup check must never do.

The keyed self probe answers the hardest question, "does my domain reach me?", without knowing the server's public address and without a third party. A nonce only lives for one run, and the answer is an HMAC under a purpose used for nothing else, so the anonymous path gives away nothing and cannot be replayed. Because the probe also completes a real TLS handshake under the domain name, the HTTPS check comes for free from the same connection and is right under Coolify and Dokploy too. The hairpin weakness is real but rare and honest: the check says "unreachable" with the addresses it tried, and the docs explain the case.

Live runs with a small cache (the engineer's choice) avoid a table and an idle schedule. Single flight, a 5 second floor and the one hour cache for the Projects notice keep the cost to a few DNS queries and one SMTP login per real look. The backup row passes on the database with an explicit note (the engineer's choice), because an amber row nobody can fix until feature 96 would teach admins to ignore amber rows.

The probe never touches a site name, so no on demand certificate is requested for a random label; the wildcard is judged by its DNS answer and, where needed, by probing its addresses under the instance's own name.
