# 0013. API keys: rationale

The decision record for [spec 0013](index.md). `/develop` builds from `index.md` and may skip this file.

## Context

> ⚠️ Premise note: This spec fixes sixteen scope names while none of them has an endpoint to guard yet (the first arrive with feature 28). A name chosen before its service is designed can fit badly, and a scope name is part of every stored key. The engineer chose to fix the list now so that names are settled once and the console and docs are real from day one. That is sound while no instance is in the wild: until v1.0 a rename costs one line here. The follow up list holds a check per service, and after v1.0 a rename is a breaking change.

Until now every caller of Orvano is a person with a console session. A backend, a cron job or a function has no way to call the API, and the first `server` endpoints (user management in feature 28, rows in feature 31, server transactions in feature 32) cannot be built or tested without a caller of their own kind. The design spec says what that caller is: a server key, `ork_…`, with scopes, bound to one project, with an expiry, shown once and stored hashed. It also says a server key skips permission rules. That one sentence sets the tier: a key is the most powerful credential a project has after an admin's session, so this feature is Beta.

Five earlier specs left work here on purpose. Spec 0005 named the table and its columns, reserved the `ork` prefix and the `key` ID, and listed `api_key` as an actor type. Spec 0006 gave keys their own rate limit tier and said which surfaces they may call. Spec 0010 said a key gets its own branch in `Identify` and no CSRF. Spec 0011 said creating and revoking keys needs a developer, and that `client` and `server` endpoints take no role mark because their callers are judged another way. Spec 0012 left two questions open by name: how a key sets the project, and what a key plus a different `Orvano-Project` header means.

The design spec is silent in four places that had to be settled before a table was written: what a scope is and which ones exist, whether expiry is forced, how a key is rotated, and whether a key can be edited. It also names no endpoint a key could call today, which matters because the build approach is Tracer Bullet: the first slice must run the whole pipe.

The forces: Orvano is self hosted and run by small teams, so every background job, cache and setting is something a self hoster must understand at 2am. Its callers are often coding agents, so a refusal must say what is wrong and what to do. Module boundaries are a hard rule, and the pipeline already has one gate (`Authorize` in the Auth module) that every later credential will pass. And a mistake here is quiet: an endpoint that forgets its check does not fail, it just lets every key in.

## Options considered

### Option 1: An opaque random secret, looked up by hash on every request, with a fixed scope list and one mark per endpoint

The secret is random bytes behind a prefix. The server stores its SHA-256, finds the row with one indexed read through a narrow database function, and builds the caller from the row. Scopes come from one list in `Orvano.Wire`; each `client` and `server` endpoint names the one it needs, and a test fails the build when one does not. A roll makes a successor and shortens the old key's life.

**Pros**:
- A revoke, an expiry and a project delete all apply on the next request, in every process, with nothing to flush.
- The stored form is useless to a thief, and a fast hash is safe because the secret is 240 random bits.
- The whole state of a key is one row a person can read.
- The scope mark and its test turn "did every endpoint check the key" from a review question into a build failure.

**Cons**:
- One database read per key call, and no key call works while Postgres is down.
- The lookup must cross the project wall, because the project is what the lookup finds.
- Scope names are fixed before most services exist.

### Option 2: A signed, self describing key

The key is a signed token (a JWT, or a similar format) that carries the project, the scopes and the expiry, signed with the project's signing key from spec 0012. The server checks the signature and reads the claims, with no database read.

**Pros**:
- No read per request, and key calls keep working through a short database outage.
- No read across projects: the token names its project.

**Cons**:
- Revoking needs a deny list that every process checks on every request, which is the database read again, or a cache that lets a revoked key live on.
- Rotating the project's signing key (feature 18) would end every server key at once.
- The secret is several hundred characters long, and anyone who holds it can read its claims.
- "Last used" has nowhere to live without a write path of its own.

### Option 3: A key ID plus a secret, with a slow hash

The key is `ork_<key id>_<secret>`. The server loads the row by ID and checks the secret against an Argon2id hash, as it does for passwords.

**Pros**:
- A leaked key names its own row, so support and secret scanners can point at it without a hash.
- A slow hash protects even a short secret.

**Cons**:
- Argon2id at the password settings costs tens of milliseconds and 64 MiB per check, on every request, and spec 0010 already has to queue password checks.
- The secret here is long and random, so the slow hash buys nothing.
- The row is still in an unknown project, so the read across projects stays.

### Option 4: Keys now, scope checks later

Build the table, the endpoints and sign in by key, store the scopes, and leave enforcing them to the first service that has a `server` endpoint.

**Pros**:
- The smallest build, and no scope name is fixed before its service exists.

**Cons**:
- The scope row's "done when" cannot be met: an under scoped key cannot be refused.
- The first service would design the check under its own deadline, and the next would copy it or not.
- Keys made in the gap would carry scopes nobody had defined.

## Rationale

The design spec already chose the shape of Option 1 in one line ("shown once, stored hashed"), and the forces agree with it. A self hoster who revokes a leaked key at 2am needs it dead now, not after a cache expires; one indexed read per request buys exactly that, and it is the same cost a console session already pays (spec 0010). Option 2 moves that read into a deny list and adds a coupling to signing key rotation that feature 18 would then have to design around. Option 3 pays the price of a password check on every request to protect a secret that needs no protecting. Option 4 defers the one part that is easy to get quietly wrong.

The scope mark belongs in the same gate as the role mark. Spec 0011 put the role check in Auth's `Authorize` and made a test fail the build on an unmarked `management` endpoint; this spec does the same for `client` and `server` endpoints, because the failure is the same: an endpoint that forgets its check lets everyone in. Putting the check in Auth's stage, fed by a small value the key stage sets, keeps one place that says no, and lets agent tokens (feature 38) plug in without a third stage. The refusal of a bad key goes through the same gate for a second reason: `Identify` runs before the rate limit, so only an answer from `Authorize` is counted.

The engineer's choices all pull the same way: explicit over implied. A key stores a list, not a wildcard; `write` does not include `read`; scopes and expiry cannot be edited; a header that names another project is an error, not ignored. Each one costs a little comfort and removes a way for a key to hold more power than the person who reviewed it saw. For a credential that skips permission rules, that trade is right.

The read across projects is the one real cost. It is unavoidable for any design in which the secret alone identifies the caller, so the answer is to make it narrow: it takes a hash, returns one row, is closed to `PUBLIC`, and a scan test keeps its name in one folder, exactly as spec 0012 did for web origins.
