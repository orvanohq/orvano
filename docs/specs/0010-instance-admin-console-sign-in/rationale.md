# 0010. Rationale: Instance admin and console sign in

The decision record for [spec 0010](index.md). A build does not need this file.

## Context

> ⚠️ Premise note: this feature builds its own session layer instead of adopting a finished auth library, which is the classic "reinventing auth" failure pattern. Sessions, CSRF and cookies are each a place where a small mistake becomes a breach. The framing that keeps it safe: own only the thin part that has to fit Orvano's `/v1` pipeline (where a token is looked up, which error code answers, which events and audit rows are written), and take every primitive from audited code (libsodium for Argon2id, the .NET random generator, SHA-256 and HMAC from the runtime). Keep the layer small enough to review in one sitting, and run it at Beta with `/test` and the security review (feature 99).

A fresh Orvano instance has no accounts, and the console has no sign in. Spec 0003 shipped every console page public on purpose, because no page held data yet. That changes now: feature 13 adds members, feature 14 projects, feature 15 server keys. Each needs to know who is calling, and the first person has to come from somewhere.

The forces:

- **Self hosted and exposed.** The reference install puts `orvano` behind Caddy on a public domain. The design spec says "the dashboard creates the instance admin" at first run, so there is a window between `docker compose up` and that first visit when anyone who finds the URL could get there first.
- **Locked choices.** Argon2id for passwords (spec 0001), host only cookies with CSRF protection (design spec, security), the `auth.accounts` table owned by the Auth module (spec 0005), and "an `admin` member of the one organization is the instance admin" (spec 0005). The organization and members live in the Projects module.
- **Module rules.** One transaction never spans two modules (spec 0001), and every state change writes its outbox event (root `AGENTS.md`). First run has to create an account (Auth) and an organization with an admin member (Projects).
- **The `/v1` pipeline already exists** (spec 0006) with empty `Identify` and `Authorize` stages waiting for this feature, its own problem codes (`auth.required`, `auth.forbidden`), idempotency keys and dry runs on every change, and a contract generated from code (spec 0007). Spec 0007 also asked that the contract endpoints stay open once sign in exists.
- **The console is a static export** (spec 0003): no server rendering, no middleware, no route handlers. Every check runs in the browser or in `orvano`.
- **No SDK yet.** The TypeScript SDK is feature 21, in M2.
- **No SMTP yet.** Password reset by email is M2 (feature 19), so a forgotten admin password needs another way back.
- **Later credentials share the same gate.** API keys (15), agent tokens (38), CLI logins (36) and end user sessions (18) all go through the same two stages later.
- **Security critical.** The feature is tagged Beta, so it also gets `/test`.

Not deciding leaves every later endpoint either open to anyone or guarded by an ad hoc check, and leaves the first run open to whoever is fastest.

## Options considered

### Option 1: Our own small session layer in the `/v1` pipeline (chosen)

A new Auth module stores accounts and sessions. A session is 32 random bytes in a `__Host-` cookie; the database keeps its SHA-256. The `Identify` stage turns the cookie into the caller, and the `Authorize` stage checks CSRF and `Origin`, denies by default and enforces surfaces. Passwords use Argon2id through NSec. A setup token from the logs guards the claim.

**Pros**:
- Fits the pipeline exactly: the problem codes, idempotency, dry runs, the contract and the tenant context all work the way specs 0006 and 0007 set them.
- A session can be ended at once, by sign out, a password change or the host command, because the server holds it.
- No Data Protection key ring to store, encrypt (spec 0009 expected this feature to) and back up.
- Later credential kinds each add one branch to `Identify`; nothing here has to be undone.
- Small: one table of sessions, a hash, an HMAC and a cookie.

**Cons**:
- We own the session code and its bugs. Every rule (expiry, CSRF, cookie attributes) has to be written and tested by us.
- Two small queries on every signed in request.

### Option 2: ASP.NET Core authentication: the cookie handler, antiforgery and authorization policies

Register the framework's cookie authentication (an encrypted ticket in the cookie, with Data Protection keys in `core`), its antiforgery service for CSRF, and authorization policies for the anonymous and surface rules.

**Pros**:
- Widely used, documented, reviewed code for the ticket format and its encryption.
- Policies and `[AllowAnonymous]` are familiar to any ASP.NET Core developer.

**Cons**:
- A stateless ticket cannot be ended on the server before it expires. Adding an `ITicketStore` to fix that brings back a session table anyway, plus the framework's handler around it.
- Needs Data Protection keys stored in Postgres and encrypted with the instance data key (spec 0009), plus a synchronous `IXmlEncryptor` bridge over an asynchronous protector.
- The handler's challenge and forbid flows answer redirects or bare statuses; making them answer spec 0006's problems means overriding events in several places.
- Antiforgery needs a token endpoint for a static console, which is the same work as our header with more moving parts.

### Option 3: Reuse the end user model: a short lived JWT plus a rotating refresh token

Give console accounts the same model end users get in feature 18: a 15 minute ES256 access token and a refresh token in an `httpOnly` cookie.

**Pros**:
- One token model for people and end users.
- The access token is checked with no database read.

**Cons**:
- Feature 18 has not designed it yet, so this feature would design end user sessions early, under the wrong name.
- A signed token cannot be ended for up to 15 minutes, so "sign out everywhere" and the reset command are not immediate.
- Needs a signing key per instance, its rotation and a JWKS endpoint for a console that lives on the same host.
- More moving parts (refresh, rotation, reuse detection) for a few admins on one instance.

### Option 4: ASP.NET Core Identity

`UserManager`, `SignInManager` and EF Core stores, with Identity's cookie and lockout.

**Pros**:
- Lockout, password rules and security stamps are built in.
- The best known .NET answer for "accounts with passwords".

**Cons**:
- Brings its own tables and schema shape (`AspNetUsers` and friends), which do not match the `auth.accounts` table that spec 0005 fixed.
- Its password hasher is PBKDF2, not Argon2id; replacing it is possible but leaves the rest of Identity's weight.
- It sits on Option 2's cookie handler, with the same mismatch with the `/v1` problems.
- Most of it (roles, claims, two factor, external logins, tokens) is unused or arrives later in another shape.

## Rationale

Option 1 wins because the parts that are hard to get right are the primitives, and those come from audited code, while the parts that have to fit Orvano (where the caller is set, which error answers, which events and audit rows are written, how dry runs and idempotency behave) are exactly what the framework options make awkward. Spec 0006 already built a pipeline with an `Identify` and an `Authorize` slot, problem codes for `401` and `403`, and a rule that every change writes its event; a server side session in that pipeline is a short piece of code that follows those rules, where the framework handler needs overriding in several places to follow them.

Being able to end a session at once matters here more than the cost of a database read. A self hoster's main recovery tools are "sign out everywhere" and the reset command, and a stateless ticket or a signed token cannot honour either right away. Two indexed queries per request are nothing on one instance with a few admins, and the design leaves room for a cache once one is measured.

Event driven first run follows the module rules without bending them: Auth owns the one fact only it can check (the token and the password), and Projects reacts. The cost is a moment of "finishing setup" in the console and a job that could get stuck, which spec 0008's retries and manual retry cover. The setup token closes the window between `docker compose up` and the first visit at almost no cost, and pinning it in settings leaves room for the install script to print it.

### Smaller calls

- **Paths under `/v1/account` and `/v1/setup`.** Runner up: `/v1/auth/...`, which feature 18 will want for end users; sharing it would mix two kinds of caller under one prefix.
- **Organization creation in a job, enqueued by the consumer.** Runner up: the consumer writes the rows itself. Spec 0008 keeps consumers to quick database work, and a job gives retries, a dead state and a manual retry for free.
- **Claim record: a one row `auth.instance` table behind an advisory lock.** Runner up: the lock plus an "any account?" check and no table. The table also keeps the organization name, which Projects needs to redo a dead organization job at the next start without reading `auth` tables or a trimmed event (the cross check found that spec 0008's "retry of a dead job" has no hand yet).
- **Three token states (`Unknown`, `Token`, `Claimed`).** Runner up: an empty token meaning "claimed", which answered `409` on an unclaimed instance during the first moments of a start.
- **The throttle counts each attempt before its hash.** Runner up: check, hash, then count, which lets parallel guesses all pass the check (up to the IP limit of 120 a minute instead of 5 per 15 minutes).
- **The lock runs 15 minutes from the 5th attempt.** Runner up: until 15 minutes after the first failure, which can lock for a single second when the failures are spread out.
- **HTTPS guard on claim and sign in.** Runner up: let the browser drop the `Secure` cookie, which looks like a sign in that works and then loops back to the sign in page.
- **The caller's session is replaced on a password change.** Runner up: keep it, which leaves a thief who copied that same cookie signed in.
- **One normalized email column computed in C#.** Runner up: `lower(email)` in Postgres, whose result depends on the database's collation and can disagree with the .NET throttle key for non ASCII emails.
- **CSRF token derived from the session token by HMAC.** Runner up: a random token stored on the session row. The derived one needs no column, cannot drift from its session, and is useless without the cookie.
- **`SameSite=Strict`.** Runner up: `Lax`. The console's pages are static and public, and every API call is made by the page itself (same site), so `Strict` loses nothing and stops every cross site send.
- **`Origin` check against the request's own origin.** Runner up: a configured public URL setting. Caddy forwards `Host` and `X-Forwarded-Proto`, and spec 0006 already trusts them from private ranges, so no new setting is needed; `Auth:AllowedOrigins` covers the dev proxy only.
- **Argon2id at 64 MiB, 3 passes, 1 lane.** Runner up: OWASP's floor of 19 MiB and 2 passes. libsodium runs natively, so the stronger setting costs well under a second on the reference 2 vCPU box; libsodium supports one lane only.
- **A concurrency limit on hashing.** Runner up: none, relying on the IP rate limit. At 64 MiB a hash, a burst from many addresses could exhaust memory on a 4 GB server.
- **A literal `anonymous` actor on failed sign in audit rows, outside `ActorType`.** Runner up: a new `ActorType.Anonymous` in `Orvano.Wire`, which would leak into the event envelope's contract and every SDK as an actor that can never occur; or `system`, which would claim Orvano did it. Only failures against a real account are audited, so an anonymous caller cannot flood the insert only audit table with made up emails; the rest go to logs and the metric.
- **Failures counted on their own connection, also in a dry run.** Runner up: refuse dry runs on sign in, which breaks spec 0006's rule for every changing endpoint. Without this, a dry run would be an unthrottled password oracle.
- **No event for the session touch, the throttle counter or a hash upgrade.** Runner up: events for each. Nobody can act on them, and the touch alone would write an event every 5 minutes per active session. Spec 0009 set the precedent for named exceptions.
- **A cap of 50 sessions per account.** Runner up: no cap. Without one, a script that signs in repeatedly grows the table without bound until the trim job runs.
- **A `ses` prefix.** Runner up: plain UUIDs, as for data keys in spec 0009. Session IDs appear in events and audit rows that people read, so they get a prefix like every other visible ID.
- **Dev proxy through a Next rewrite.** Runner up: CORS with credentials for the dev server's origin. The proxy keeps the browser same origin in dev as in production, so the cookie and CSRF rules are the same in both.
- **A hand typed console client.** Runner up (your alternative): openapi-typescript now. Feature 17 brings Orvano's own generator, and this feature calls seven endpoints.
- **Host commands, not an HTTP recovery path.** Runner up: an environment variable that resets the password at boot. Shell access to the server is the right proof of ownership, and a command leaves nothing behind in `.env`.
- **NFKC before hashing.** Runner up: hash the raw text. The same password typed on two keyboards can differ in Unicode form; normalizing keeps it the same password.
- **12 character minimum for console accounts.** Runner up: 8, the end user rule. The admin account controls every project on the server, and there is no breach check here.
- **Email rule kept light (one `@`, length, no spaces).** Runner up: full RFC 5322 parsing. The email is a sign in name here, not a mailbox anyone sends to yet; feature 13 or 19 can tighten it when mail starts flowing.

### Agent Skills searched

A read only registry search for NSec, libsodium, Argon2id and .NET password hashing found nothing credible: the NSec hits were unrelated Nostr tools, and the Argon2 and password hashing hits were unconfirmed or for other stacks. The one confirmed hit (a Duende skill for the ASP.NET Core cookie handler) covers Option 2, which this spec does not use. No skill or MCP server was installed; the decline is recorded for `/sync`.
