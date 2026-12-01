# 0009. Rationale: Secrets encryption

The decision record for [spec 0009](index.md). A build does not need this file.

## Context

Orvano will store secrets it must be able to read back: the instance's SMTP password (feature 19), Google and Apple sign in credentials per project (feature 24), webhook signing secrets, and the project secrets a function receives as environment variables (feature 56). These differ from API keys and tokens, which are stored as hashes because Orvano only ever compares them. A value that must be read back cannot be hashed, so it has to be encrypted, and the question is where the keys live and how they change.

The forces:

- **Self hosted on one small server.** The reference install is Docker Compose on 2 vCPU and 4 GB. There is no cloud key service to lean on, and a new container just for keys is a real cost for the operator.
- **The database is the thing that leaks.** Dumps, backups, a read only SQL console (feature 35) and SQL injection all expose rows. The design spec already promises that a secret is never readable from the database alone.
- **Projects are walled off from each other** (spec 0005), and a project can be deleted. Its secrets should become unreadable when it is.
- **Some secrets belong to no project.** SMTP is one config per instance, and the sign in cookie key ring is instance wide. The design spec's "per project data key" does not cover them.
- **Keys must be replaceable.** The scope asks for a master key that can be rotated, on a live instance, by an operator who is not a cryptographer.
- **Nothing guards an endpoint yet.** Sign in, members and API keys arrive in features 12 to 15, after this one. Whatever ships here cannot rely on a caller being checked.
- **Earlier rules bind this feature**: every state change writes an outbox event; a dry run changes nothing; the outbox writer marks a request's idempotency key as committed; a platform table with `project_id` gets the project wall; health bodies carry `status` only; contract mode runs with no settings.
- **A mistake here is a security bug.** The feature is tagged Beta, so it also gets `/test`.

Not deciding means features 19 and 24 each invent their own encryption in M2, with two formats, two key stories and no rotation.

## Options considered

### Option 1: Our own small envelope format on AES 256 GCM, data keys in Postgres, master key in settings

Each scope (a project, or the instance) has a random data key stored in `core.data_keys`, wrapped by a key derived from the master key. Values are encrypted with AES 256 GCM from .NET itself and carry a one byte version and the ID of their data key. The master key comes from a setting or a file; several can be configured during a rotation.

**Pros**:
- Fits every force: keys per project, an instance key, deletion that is final, and a rotation that rewrites one small row per project.
- No new package, no new container. The cipher is in the runtime and uses the CPU's AES support.
- Values can be bound to their project, purpose and row, so a copied value does not open elsewhere.
- The format is ours and versioned, so a KMS or data key rotation can be added without touching stored values.

**Cons**:
- We own a byte format and must test it hard. Home made crypto plumbing is where bugs hide, even on a standard cipher.
- The master key sits on the same server as the database.
- A lost master key loses everything, and only the operator can prevent that.

### Option 2: ASP.NET Core Data Protection for everything

Use the framework's Data Protection system, already planned for cookies, with a purpose string per project.

**Pros**:
- No format of our own. Key rotation, key IDs and authenticated encryption are built in and well reviewed.
- One key system for cookies and secrets.

**Cons**:
- Its key ring is instance wide. A "purpose" separates values but shares the key, so there is no per project key to delete and no way to make one project's secrets unreadable.
- It rotates on its own clock (90 days by default) and keeps every old key forever to read old values. Rotating the key that protects the ring is a separate, do it yourself problem, which is the very problem this feature exists to solve.
- It is designed for values with a lifetime (cookies, tokens), and its own guidance warns against using it for long lived data without care.

### Option 3: Encrypt inside Postgres with `pgcrypto`

Call `pgp_sym_encrypt` and `pgp_sym_decrypt` in SQL, passing the key with each statement.

**Pros**:
- No application crypto code at all.
- Works from any client that can run SQL.

**Cons**:
- The key travels to the database on every call and can land in statement logs, `pg_stat_statements` and error messages. The database, the thing assumed to leak, sees every key.
- No binding of a value to its row or purpose, and no clean rotation.
- Ties secret handling to an extension the operator's Postgres must have.

### Option 4: One master key encrypts every value directly

Skip data keys. Encrypt each value with the master key and a random nonce.

**Pros**:
- The simplest design by far: no key table, no cache, no wrapping.
- Nothing to create on first use, so no race and no dry run case.

**Cons**:
- Rotating the master key means finding and rewriting every secret in every module's tables, which needs each consumer to register its columns.
- Deleting a project cannot make its secrets unreadable; every row must be found and removed, including in backups.
- One key protects every value on the instance, so the limit on values per key under random nonces is shared by all projects.
- Goes against the design spec, which already settled on a data key per project.

## Rationale

The design spec had already chosen envelope encryption with a data key per project, and the scope asks for a rotatable local master key. That rules out Option 4 on the spec's own terms, and its rotation cost confirms the call: with data keys, a rotation touches one 61 byte row per project and no consumer needs to know it happened.

Option 2 is the boring choice and was the one to beat. It loses on the two forces that are specific to Orvano: there is no per project key to destroy when a project is deleted, and the master of its key ring is left for us to protect and rotate anyway. Data Protection stays in the stack for what it is built for, cookies, and feature 12 is expected to protect its key ring with the instance data key from this spec. So the two systems stack; they do not compete.

Option 3 fails the first force outright. The whole point is that the database does not hold what opens the secrets.

That leaves Option 1, and its real cost is that we own a format. The spec keeps that cost small on purpose: one standard cipher for both layers, a version byte, fixed lengths, extra bound data on every operation, no knobs, and a test list that flips bytes and searches every log and table for plaintext. The other cost, the master key living on the same host as the database, is the honest limit of a self hosted single server: the protection is against a leaked database, not a taken over host. A KMS is the answer to that and has a named seam.

### Smaller calls

Each is a pick, the reason, and the runner up.

- **Wrap data keys with AES 256 GCM under an HKDF derived key.** One primitive for both layers, and the wrap can be bound to the key's ID and scope, so a wrapped key moved to another row fails. Runner up: AES key wrap (RFC 3394), the classic tool for this, with no room for bound data and a second primitive to test.
- **Derive the master key ID from the key.** The operator cannot mislabel a key, two keys cannot share an ID, and the startup check "is every needed key present" becomes a set comparison. Runner up: named keys such as `2026a:<base64>`, friendlier to read, and one typo away from a key that claims the wrong name.
- **Derive a wrapping key instead of using the master key directly.** The same secret feeds the ID, the wrapping and the request hash, and separate HKDF `info` labels (with an empty salt, the usual RFC 5869 practice) keep those uses apart. Runner up: use the master key as the AES key and hash it for the ID.
- **Key the idempotency request hash.** Spec 0006 stores a plain SHA-256 of each request body for 24 hours, and a body that carries a short SMTP password can be brute forced from a dump. An HMAC keyed from the master key closes that. Runner up: skip the hash for bodies that carry a `SecretValue`, which needs the middleware to know body types and loses the mismatch check on exactly those calls.
- **Our own cache, not `MemoryCache`.** One entry must be found by scope and by ID, and its bytes must not be zeroed while a call still uses them, nor be cached again after a delete. `MemoryCache` has one key per entry and runs eviction callbacks at its own pace. Runner up: no zeroing at all, which keeps `MemoryCache` and leaves keys in freed memory.
- **Check readiness on every protector call.** The host serves requests before startup finishes, so a request could otherwise make a key under a wrong master key and then block the next correct start. Runner up: refuse traffic until ready in middleware, a wider change than this feature needs.
- **Create a data key in its own transaction, committed before use.** If the key were made in the caller's transaction and cached, a rollback would leave a cached key that exists nowhere, and the next value protected with it would be lost for good. It also keeps the audit row away from the request's idempotency mark. Runner up: the caller's transaction, with no cache until commit, which needs a hook at every commit point.
- **A throwaway key in a dry run.** A dry run must write nothing, and its results are rolled back anyway, so a key held for the request is enough. Runner up: create the real key, a harmless write that still breaks the dry run promise.
- **A plain UUID for a data key, no prefixed ID type.** No caller ever sees one, and each new prefix widens `Orvano.Wire`. Runner up: a `dky_` prefix, useful only if keys were listed in an API.
- **Cache unwrapped data keys for 5 minutes.** Function runs (feature 56) will open several secrets per call, and a cache turns each into zero queries. Five minutes bounds how long a deleted key can linger in another process. Runner up: no cache, one indexed read per call, simpler and likely fine until functions arrive.
- **Rotation as a job enqueued at startup.** Startup is the only moment the keyring changes, the job queue already gives retries, a lease and a dedupe key, and the instance serves traffic meanwhile. Runner up: rewrap inside startup under the advisory lock, simpler to reason about but it delays readiness by the size of the instance.
- **Check the keyring by ID only at startup.** Because the ID is derived from the key, a matching ID is a matching key. Runner up: unwrap every row at startup, which reads the whole table on every start to catch only disk corruption.
- **One audit row per rewrapped key.** The audit log is per project (feature 16), so each project's history shows its own key event. Runner up: one row per batch, far fewer rows and no project attribution.
- **Audit rows only for key housekeeping.** Key rows are plumbing like the job and event tables, no consumer would react to them, and the first use path cannot go through the outbox writer without marking the idempotency key early. Runner up: one event when a rotation finishes, written by the job, which is safe but still a public event nobody asked for.
- **`SecretValue` holds a string.** Secrets arrive as JSON strings and leave as strings to SMTP and HTTP clients, so a byte buffer with zeroing would wrap a string that already exists. Runner up: a pinned byte buffer, honest only if the whole path avoided strings.
- **`SecretValue` written as JSON gives `[redacted]`.** A serializer that throws inside a response or a log sink turns a harmless mistake into a failed request. Runner up: throw, which is louder and would catch a response that wrongly tries to return a secret.
- **The host, not Compose, checks that a key is set.** The key may come from a file, and Compose's `:?` check cannot express "one of two". Runner up: require `ORVANO_MASTER_KEY` in Compose and make file users override the service.
- **Previous keys as one comma separated setting.** It maps to one line in `.env`. Runner up: an indexed list (`Secrets__PreviousMasterKeys__0`), the .NET way and awkward in an env file.
- **A 65,536 byte cap on a value.** It fits a PEM private key and any environment variable many times over, and stops the protector from becoming a blob store. Runner up: no cap.
- **No error code of its own.** This feature has no endpoint, and each consumer knows what a missing or unreadable secret means for its caller. An escaped exception is `internal.error`. Runner up: a shared `secrets.unreadable` code that every consumer would map the same way.
- **Refuse a previous key that equals the current key.** It always means the operator forgot to change one of the two lines. Runner up: ignore it with a warning.
