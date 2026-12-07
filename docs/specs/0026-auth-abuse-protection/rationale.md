# 0026. Auth abuse protection: rationale

## Context

The auth endpoints are the first ones a script targets: sign in to guess passwords, sign up to find which emails exist, and the email sends to fill someone's inbox or to keep voiding the link they are waiting for. Today Orvano has only stopgaps. The API's anonymous rate limit (spec 0006) allows 120 requests a minute per address for everything. Spec 0018 locks an email after 5 wrong passwords. Specs 0018, 0021 and 0024 allow one email of a kind per minute (or 5 or 15 minutes) per address. Spec 0016 and its successors limit failed token lookups. Each earlier spec named feature 27 as the place where real per address and per email limits arrive, and specs 0021 and 0022 left one gate class each (`SignInEmailGate`, `OAuthGate`) as the plug in point.

Several forces pull against each other. Limits must be strict enough to stop a script but loose enough for an office behind one NAT, and the right numbers differ between a hobby app and a busy one, so they must be settable per project, while a self hoster expects defaults that work untouched. v1 runs a single `orvano` process (spec 0001) with no Valkey, so where counters live decides whether every sign in pays a database write. Every state change needs an outbox event unless a spec names an exception. A server rendered app built with `orvano/next` (spec 0023) reaches Orvano from its own server, so all its users look like one address: per address limits would lock them out together, and sessions record the server's address. Any way of trusting a forwarded address must not let a browser pick its own.

The console's Auth area is one page today (email templates and recent emails), and feature 28 adds Users and Sign in methods right after this feature, so the page structure chosen now is the one both build on. Leaving the decision open means the endpoints stay open to guessing and flooding, which the project tagged Beta precisely because a mistake here is a security hole.

## Options considered

### Option 1: Limits in the Auth gates, counted in memory, per project overrides, a scoped forwarding key

Every limited endpoint calls one `AuthLimiter` with a named limit, the address and the email, right after its shape checks. Counters are fixed windows in process memory. Per project overrides live in one `auth.security_settings` row read through a short cache. A server key with a new narrow scope may name the end user's address in a header, swapped in early in the pipeline.

**Pros**:
- No database write per limited request; no new outbox exception.
- Limits sit next to the flows that know the email and the moment before expensive work.
- Reuses the gates earlier specs prepared, the key lifecycle of spec 0013 and its audit.

**Cons**:
- Counts reset on restart and do not span processes.
- Every limited endpoint needs a call added by hand.

### Option 2: A generic per endpoint policy in the API pipeline

Mark endpoints with a policy (`.RateLimit("sign_in")`) and let a pipeline stage count, like spec 0006's tiers.

**Pros**:
- One mechanism for any endpoint, declarative.

**Cons**:
- The pipeline runs before the body is read, so per email limits are impossible there without parsing bodies twice.
- Per project settings would have to reach Infrastructure, crossing the module boundary.

### Option 3: Counters in Postgres, like the failure lock

Extend spec 0018's throttle table pattern to every limit.

**Pros**:
- Survives restarts and would work with several processes.

**Cons**:
- A write per sign in, sign up and send, on the hottest anonymous paths.
- Needs a new named outbox exception and a trim job.

### Option 4: A challenge (CAPTCHA or proof of work)

Require a solved challenge on sign up and sends.

**Pros**:
- Raises the cost per request for distributed attacks.

**Cons**:
- Needs a third party or client work in every SDK and app; not in the locked design; hurts accessibility.

## Rationale

Option 1 fits the forces best. The single process of v1 makes memory counters exact, which removes the write per request that Option 3 costs and the outbox exception it would need; the restart reset is a small gap because the persistent failure lock and the resend rules remain. Per email limits need the parsed body, which only the endpoint has, so Option 2 cannot meet the scope row's "per email" clause without breaking the module boundary. Option 4 is a later addition at most; the design spec names rate limits, not challenges.

Per project overrides in one `jsonb` document, rather than a full copy of every value, keep an operator's later change to an instance default reaching every project that never overrode it. Allowing only loosening, never switching off, keeps a misclick from leaving a project open; the operator keeps the one switch for load tests.

The forwarding key reuses spec 0013's keys because they already have creation, rolling, revoking, expiry, last used tracking and audit; a new scope that no endpoint requires makes a key that can do nothing but vouch for an address, which is the least power the app's server needs. Swapping the address before Auth's identify stages means every address based limiter, including the token lookup limiters spec 0021 worried about for shared addresses, sees the real user.

The console splits Auth into sub pages driven by one list because feature 28 adds two more pages; a tab strip of real routes keeps deep links and the browser's back button working in the static export, and a new page is one list entry.

Defaults follow common practice for hosted auth (about 30 sign ins per 5 minutes per address, a handful of emails per hour per address) and stay well above what one honest user does, while capping a single address at roughly 8,600 sign in attempts a day instead of the 170,000 the anonymous rate limit allowed (which also bounds spec 0018's throttle rows from made up emails).
