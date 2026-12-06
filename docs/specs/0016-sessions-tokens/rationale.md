# 0016. Sessions and tokens: rationale

The decision record behind [index.md](index.md). `/develop` builds from `index.md` and may skip this file.

## Context

Orvano's design spec fixes the shape of end user sessions in one line: a short lived access JWT (15 minutes, ES256, a signing key per project with rotation and a JWKS endpoint) plus a rotating refresh token stored hashed, sign out and sign out of all devices, `httpOnly` cookies on the web through the Next.js SDK and secure storage on mobile. Every sign in method of M2 (email and password, magic link, passcode, Google, Apple) ends in this session, so a mistake here is a mistake in all of them, and the scope tags the feature Beta for that reason.

Several forces pull against each other. A JWT's appeal is that anyone can check it without asking the server, which is exactly what makes revoking it hard: a signed out user's token stays valid until it expires unless someone checks a list. Orvano already chose, for API keys (spec 0013) and console sessions (spec 0010), to pay one indexed read per request so a revoke applies at once; end user sessions face the same choice with more traffic. Refresh token rotation catches theft only if a reused token is treated as a theft signal, but real clients (two browser tabs, a Next.js server rendering several requests at once, a phone waking up with flaky network) send the same refresh token twice innocently, and a strict rule signs them out.

The feature also lands before any sign in method exists: feature 20 builds email and password after this one. Without some way to start a session, refresh, sign out and the JWKS can be shown only in tests, and Orvano's rule is that a feature counts as working only when it runs through the real surfaces. Spec 0012 left each project with exactly one signing key, made by a job after `project.created`, so a project can briefly have no key, and the one key per project index has to give way to rotation. Spec 0013 asked this feature to decide whether `Orvano-Project` stays required on `client` operations.

Finally, the web cookie: the design spec says the Next.js SDK keeps sessions in `httpOnly` cookies, but the scope wrote that clause into this server feature. A cookie Orvano sets on its own host is a third party cookie for an app on another site, which browsers increasingly block, and it would force CORS with credentials, which spec 0012 refused.

## Options considered

### Option 1: A short lived JWT checked against its session on every request, a rotating opaque refresh token with reuse detection and a short grace, and rotated per project keys

Orvano signs a 15 minute ES256 JWT carrying the session ID. On its own API it verifies the signature and reads the session row (and the key's status) on every request, so a sign out, a reuse or a key revoke applies to the next request. Other backends verify offline from a per project JWKS. The refresh token is a random secret stored as a hash; each use swaps it, the session remembers the previous hash, and the previous token sent again ends the session unless it arrives within a 10 second grace, in which case it gets back the same new token (kept encrypted for that window). A server key can create a user and start a session, which also serves custom sign in.

**Pros**:
- Instant revocation on Orvano, the same promise API keys and console sessions already make.
- Standard offline verification for other backends.
- Theft of a refresh token ends the session on the next refresh by either party, while parallel refreshes from one client are safe.
- The feature is provable end to end on the real app before feature 20.

**Cons**:
- Two reads per user request and a dependency on Postgres for every user call.
- Only one previous token is remembered; older stolen tokens are refused but not treated as theft.
- The grace needs the new token kept encrypted for a few seconds, one more use of the project's data key per refresh.
- Offline verifiers still accept a signed out token until it expires.

### Option 2: Stateless JWTs and a refresh token family table

Orvano verifies only the signature and expiry, never reading the session for an access token. Every refresh token ever issued is a row in a family (parent, child, used at); any reuse of a used token revokes the family, and a reuse interval returns the active child (the approach of several hosted auth services).

**Pros**:
- No database read on ordinary requests; user calls keep working while Postgres is briefly slow.
- Reuse detection across the whole history of a session.

**Cons**:
- A signed out or stolen access token keeps working on Orvano for up to 15 minutes, which the engineer refused.
- The token table grows by a row per refresh (about 96 per active session per day) and needs its own trim.
- Returning the active child within the interval still needs the child in clear or encrypted, the same cost as Option 1.

### Option 3: An opaque session secret as the main credential, JWTs made on demand

The client holds one long lived opaque session secret (a cookie on the web, the SDK on mobile) that Orvano looks up on every request; a short JWT is minted on request only for calling the developer's own backend (the approach Appwrite takes, with a one year session and no rotation).

**Pros**:
- The simplest model: one secret, one lookup, instant revocation, no refresh logic in clients.
- No signing in the hot path.

**Cons**:
- A stolen session secret works until it expires or is revoked, with no theft signal, because it never rotates.
- Contradicts the design spec's locked model (rotating refresh token, access JWT as the bearer).
- Cookie based web sessions need the app to be same site with Orvano, or third party cookies.

### Option 4: Option 1, but Orvano also sets its own `httpOnly` cookies

As Option 1, plus a cookie mode in which Orvano sets an `httpOnly` refresh cookie on its own host and reads it on refresh.

**Pros**:
- Web apps without a server (a static SPA) get `httpOnly` cookies too.

**Cons**:
- Works only when the app is same site with Orvano; otherwise browsers treat it as a third party cookie.
- Needs CORS with credentials and CSRF guards on `client` endpoints, reversing spec 0012.
- Duplicates what feature 25 already plans on the app's own domain.

## Rationale

Option 1 follows the line Orvano has already drawn twice: a self hoster who signs a user out, or sees a stolen token, needs it dead on the next request, and one indexed read is a price the project has accepted for keys and console sessions. Option 2 saves that read but brings back the 15 minute window the engineer explicitly refused, and its full family table costs more storage than it buys. Option 3 is simpler still, but it contradicts the locked design and gives no theft signal at all. The JWT keeps its real value in Option 1: other backends, functions and the developer's own API verify it offline from the JWKS, and the docs state plainly that offline verification trades instant revocation for no network call.

The grace and the single remembered hash are the deliberate middle of the refresh design. Strict reuse detection signs out real users whose clients refresh in parallel, which is common on the web and is why hosted services added a reuse interval; keeping the new token encrypted for ten seconds lets the duplicate get the same answer. Remembering every rotated hash would extend detection further back at the cost of a growing table; the common theft case (owner and thief both holding the same token) is caught by one previous hash, and an older token is still refused. The server key entry point answers the ordering problem honestly: it is the smallest real sign in, it is what a developer with their own identity system needs anyway, and it lets `/check verify` drive refresh, sign out and the JWKS on the running app. Moving the cookie clause to feature 25 (Option 4 rejected) keeps tokens out of third party cookies and keeps CORS without credentials, exactly as the design spec intended ("through the Next.js SDK").

Rotation stays manual because keys never leave the server and a scheduled rotation adds a moving part with little gain; the overlap of the access token lifetime plus five minutes lets cached verifiers catch up, and "revoke now" covers the one case where waiting is wrong, without signing anyone out, since refresh tokens do not depend on the signing key.
