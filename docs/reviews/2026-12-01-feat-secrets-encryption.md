# Review, feat/secrets-encryption, 2026-12-01

**Reviewed by**: sonnet (author on opus)
**Scope**: 58 files, branch vs main
**Verdict**: Approve with nits

## Summary
This branch adds envelope encryption for stored secrets: one AES GCM data key per project (plus one for the instance), wrapped by a master key from settings, a leased in memory key cache with tombstones, a rewrap job for rotation, a startup check, and an HMAC for the idempotency request hash. The crypto is sound. Every value is bound to its key ID, scope, purpose and context through the associated data, nonces are fresh random per operation, key bytes are zeroed on every path I traced, and no log, error message or metric carries plaintext or key bytes. I found no blockers or majors. The findings below are small and mostly about scale and operations.

## Minor
### 🟡 The by scope lookup cannot use the unique index, `server/src/Orvano.Infrastructure/Secrets/DataKeyStore.cs:16`
**Problem**: `WHERE project_id IS NOT DISTINCT FROM $1` is not an indexable condition in Postgres, so each cache miss on the protect path scans the whole `core.data_keys` table.
**Why it matters**: The table grows by one row per project. With tens of thousands of projects, every cold or expired lookup (every five minutes per active project, and every call when the TTL is zero) becomes a sequential scan on the hot path.
**Suggested fix**: Use two statements chosen by scope kind: `project_id = $1` for a project and `project_id IS NULL` for the instance. Both use the existing unique index.

### 🟡 A retried request across a rotation restart answers as a mismatch, `server/src/Orvano.Infrastructure/Api/Idempotency/IdempotencyMiddleware.cs:202`
**Problem**: The request hash key comes only from the current master key. A client whose request failed during the restart that applies a rotation retries with the same `Idempotency-Key`, and the hash no longer matches the stored one.
**Why it matters**: The spec accepts this and calls it rare, but a restart is exactly when clients retry, so the user sees a conflict instead of a replay for a mutation that may have already committed.
**Suggested fix**: On a hash mismatch, also try the hash keys derived from the previous master keys (they are already loaded) before answering with the mismatch error. If you keep the spec as is, say this in the rotation docs page so operators schedule rotations at a quiet time.

### 🟡 A key can be created for a project that does not exist or was just deleted, `server/src/Orvano.Infrastructure/Secrets/SecretProtector.cs:210`
**Problem**: `CreateAsync` commits the key row on its own connection, with no foreign key and no check against the tombstone (the tombstone only stops the cache from taking the key). A protect call that rolls back its own transaction, or one that arrives after the project delete committed and the tombstone expired, leaves a row nobody will ever delete.
**Why it matters**: It is a small leak of orphan keys, and a late protect after a delete silently "revives" a project scope. The spec chose a plain commit on purpose, so this is a known trade off, but nothing reports or cleans these rows.
**Suggested fix**: Either let the rewrap job or a small cleanup count rows whose project is gone, or document the orphan case. Do not add a foreign key (the wall design forbids it).

### 🟡 The tombstone starts before the delete commits, `server/src/Orvano.Infrastructure/Secrets/SecretProtector.cs:376`
**Problem**: `cache.Remove` runs inside `DeleteProjectKeyAsync`, before the caller commits. The tombstone lasts one TTL counted from that moment.
**Why it matters**: With a short TTL (it can be one second) and a slow commit, the tombstone can expire before the delete is visible, so a load that read the row can still be cached afterwards. With the default five minutes this is not reachable. A rollback leaves a harmless tombstone that only keeps the key out of the cache for one TTL.
**Suggested fix**: Raise the lower bound of `DataKeyCacheTtl` above zero to something like ten seconds, or document that tombstones assume a commit well inside the TTL.

### 🟡 Master key rotation across a rolling deploy is not safe, `server/src/Orvano.Infrastructure/Secrets/SecretsStartup.cs:28`
**Problem**: The startup check and the docs assume every `orvano` process stops before the new key is set. If one old process keeps running with only the old key while a new one rewraps, the old one cannot unwrap rewrapped rows and answers `MasterKeyMissing` until its cache entries expire.
**Why it matters**: The docs say to stop every process, so this is an operator risk rather than a code bug, but the failure shows up later as secrets that "break" under load, not at the deploy.
**Suggested fix**: Keep the docs step as is and add one sentence to the rotation guide that a rolling restart is not supported. Optionally make the rewrap job wait until it sees no other live host.

## Nits
- ⚪ `server/src/Orvano.Infrastructure/Secrets/SecretFormat.cs:91`, nonces are 96 random bits per value under one key, so the NIST limit of about 2^32 values per data key applies. That is far away for a project, but one line in the spec's consequences would record it, and the instance key is shared by all instance secrets.
- ⚪ `server/src/Orvano.Infrastructure/Secrets/SecretValue.cs:25`, the plaintext lives in an immutable string that cannot be zeroed. The class says to call `Reveal` only when needed, which is the best .NET allows; a short remark in the docs would set the expectation.
- ⚪ `server/src/Orvano.Infrastructure/Secrets/DataKeyCache.cs:146`, `Sweep` allocates a list on every offer and walks all entries. Fine at 1,000 entries, but a cheap check of the earliest expiry would skip the work.
- ⚪ `deploy/compose.yaml:64`, the master key is an environment variable, so it shows in `docker inspect` for anyone with Docker access. The file option is documented and is the better default for production; consider saying so in `.env.example`.
- ⚪ `server/src/Orvano.Infrastructure/Secrets/SecretProtectionException.cs:33`, the public constructors with only a message or inner exception default the reason to `UnknownFormat`, which could mislead a caller who builds one by hand.

## Strengths
- The associated data covers the header (version and key ID), scope, purpose and context for values, and the key ID plus scope for wrapped keys, with separate labels, so a value or a row moved anywhere fails authentication. Tests flip a byte at every part to prove it.
- The cache lease design is correct: the `Evicted` flag and lease count are both checked under the entry lock, so bytes are zeroed exactly once, either at eviction or at the last return, and never while in use. The cache takes its own pinned copy so callers can zero theirs.
- Key creation races are handled by the unique index with `ON CONFLICT DO NOTHING`, then loading the winner. A 20 caller concurrency test pins one row and one audit row.
- The rewrap job is restartable and safe: keyset by ID with `FOR UPDATE SKIP LOCKED`, a final count without the skip to retry when a locked row was missed, damaged rows logged by ID and skipped without looping, and the data key itself never changes.
- Validation and secrecy are careful: options errors name the setting and never show a key, the all equal key is refused, and the leak test searches logs, bodies, audit, jobs and idempotency rows for plaintext and keys in base64 and hex.
- The dry run wall trigger and the throwaway keys that never reach the cache or the database keep dry runs from writing anything.

## Test coverage
Coverage is strong. Unit tests cover the byte formats, the cache (TTL, 1,000 entry cap, lease zeroing, tombstone, copying) and the value type. Integration tests against Postgres cover round trips, every tamper position, concurrency, rollback of the caller's transaction, dry run create and delete, delete visibility and races, rotation including a stopped job and a damaged row, startup failures, contract output, the project wall and the leak search. Small gaps: no test where the rewrap job meets a row locked by another transaction (the final retry path), no test for a retry across a rotation (which the spec treats as expected), and no stress test that mixes cache expiry with rented leases under parallel load.
