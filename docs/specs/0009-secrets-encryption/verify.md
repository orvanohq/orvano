# Verify: secrets encryption · spec 0009 · updated 2026-12-01
_Steps derived from spec 0009 acceptance criteria and its Value sourcing table. `/check verify` runs these; `/test` locks the durable ones._

## Commands
- [x] `dotnet test --solution Orvano.slnx` → every suite passes, including `SecretProtectorTests`, `DataKeyTests`, `SecretsStartupTests`, `MasterKeyRotationTests`, `DataKeyCacheTests`, `SecretLeakTests`, `SecretsAccessTests`, `SecretsUnitTests` and `SecretsAllowListTests` → AC-1 to AC-13
- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` with no `Secrets__*` variable set → "The contract is current." → AC-5
- [x] `deploy/smoke-test.sh` → "Smoke test passed.", including the spec 0009 step (orvano gets the three settings, the executor none; a stack with no key logs `Secrets:MasterKey` and never becomes healthy) → AC-14
- [x] `pnpm --filter @orvano/website lint && pnpm --filter @orvano/website typecheck && pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` → the sample compiles, the page builds, axe passes on "Secrets encryption" in both themes → AC-15
- [x] `grep -rn "core.data_keys\|AesGcm" server/src --include='*.cs'` → only `Infrastructure/Secrets/`, the core migrations and `CoreDbContext.cs` → AC-11

## Behaviour (through a real host)
- [x] Protect a 1 byte value and a 65,536 byte value for a project and for the instance → each opens again, is 45 bytes longer than its UTF-8, starts with `0x01`; a second protect of the same value gives different bytes → AC-1
- [x] Open a value under another project, the instance, another purpose, another context, no context, and with one byte flipped in the nonce, body or tag → `AuthenticationFailed`; version byte `0x02` or 45 bytes → `UnknownFormat` → AC-2
- [x] Flip a byte in a `core.data_keys.wrapped_key` row (cache off) → `AuthenticationFailed` and one `Error` log "Data key <id> failed to unwrap: the row was changed" → AC-2
- [x] Fire 20 first protects for one new project at once → one `core.data_keys` row, one `data_key.created` audit row, all 20 values open → AC-3
- [x] Protect with no actor set, then through `POST /v1/test/projects/{project_id}/secrets` with `X-Test-Actor` → audit rows record `system`, then that account → AC-3
- [x] The same probe with `Orvano-Dry-Run: true` → `200` envelope with status `201`; no key row, no audit row → AC-4
- [x] Start with each bad setting (none, both, not base64 of 32 bytes, 32 equal bytes, missing or empty file, previous equal to current, 9 previous keys, TTL above 1 hour) → startup fails naming the setting, the key text in no log → AC-5
- [x] Protect under key A, restart with key B only → startup stops, logging "N data keys are wrapped by master key <A's ID>…" → AC-6
- [x] Hold the startup lock, call protect → `DatabaseNotReadyException`, no row → AC-6
- [x] Restart with B current and A previous, run the rewrap job with batch size 1 → every row has B's ID and `rewrapped_at`, one `data_key.rewrapped` per key, old values open, the finish log names A; a later start with B only warns nothing → AC-7
- [x] Damage one row, then rotate → others rewrapped, the job ends with the "damaged data keys" `Error` and does not run again → AC-7
- [x] Delete a project's key in a committed transaction → its values fail with `KeyNotFound` at once, another project still opens; a rolled back delete changes nothing; a dry run delete's commit is refused with `OR002` → AC-8
- [x] Log, interpolate and serialize a `SecretValue` → `[redacted]`; the probe's `value` in the test host's OpenAPI is `type: string`, `format: password`, `writeOnly: true` → AC-9
- [x] With `Debug` logs, run the probe, a validation failure, each crypto failure, the startup failures and a rotation → no log, body, `core.audit_events`, `core.jobs` or `core.idempotency_keys` row holds the plaintext, a master key or a data key; the escaped failure answers `500 internal.error` → AC-10
- [x] A project role (rules and bypass) selecting from `core.data_keys` → `42501`; the app login reads, updates and deletes → AC-11
- [x] With a warm cache, protect and unprotect again → no Npgsql command logged; with TTL `00:00:00` every call reads the row → AC-12
- [x] `ISecretKeys.GetStatusAsync` before, during and after a rotation → previous key counts 4, then falling, then 0; a `MeterListener` sees `orvano.secrets.operations`, `data_keys.created`, `data_keys.rewrapped` and `data_keys.stale` → AC-13
- [x] Run the AppHost twice → `master-key` is stored once in its user secrets, decodes to 32 bytes, and is the same on the second run → AC-14

## Value sourcing
- [x] The current key from `Secrets:MasterKeyFile` with surrounding blank lines and spaces → trimmed and used → Startup, the current master key
- [x] `Secrets:PreviousMasterKeys` plus a `PreviousMasterKeysFile` repeating one key → collapses to one previous ID → Startup, the previous master keys
- [x] The same master key on two hosts → the same 16 hex character ID; another key → another ID → Startup, a master key ID
- [x] Protect for scope, purpose and context A, open with B for each in turn → refused → Protect, the scope, purpose, context
- [x] Protect twice with the cache off → both values name the same data key ID (bytes 2 to 17) as `core.data_keys.id` → Protect, the data key and its ID
- [x] Two protects of one value → different nonces (bytes 18 to 29) → Protect, each nonce
- [x] `created_at` of a new key equals the audit row's `occurred_at` → Protect, one clock read
- [x] A dry run protect → no row; outside a dry run → a row → Protect, whether this is a dry run
- [x] An idempotent request's stored `request_hash` → equals HMAC-SHA256 under the key derived from the current master key, not plain SHA-256 → Idempotency claim, `request_hash`
- [x] Rewrap with batch size 1 over 4 keys → 4 batches, each `rewrapped_at` and audit `occurred_at` equal per row, actor `system` → Rewrap, batch size, keyset position, times, actor
- [x] A delete with a chosen `occurredAt` → the audit row carries that time → Delete, `occurred_at`
- [x] A value whose key ID points at another project's key → `AuthenticationFailed` (the key's scope comes from `core.data_keys.project_id`) → Unprotect, the key's scope
- [x] After a delete, a load that read the row before the commit → the key is not cached for one TTL (tombstone) → Cache, the tombstone end time

## Acceptance criteria coverage
- AC-1 … SecretProtectorTests, behaviour 1 · AC-2 … SecretProtectorTests, behaviour 2 and 3 · AC-3 … DataKeyTests, behaviour 4 and 5 · AC-4 … DataKeyTests, behaviour 6 · AC-5 … SecretsStartupTests, ContractExportTests, behaviour 7 · AC-6 … SecretsStartupTests, behaviour 8 and 9 · AC-7 … MasterKeyRotationTests, behaviour 10 and 11 · AC-8 … DataKeyTests, behaviour 12 · AC-9 … SecretsUnitTests, SecretLeakTests, behaviour 13 · AC-10 … SecretLeakTests, behaviour 14 · AC-11 … SecretsAccessTests, SecretsAllowListTests, ProjectWallTests, behaviour 15 · AC-12 … DataKeyCacheTests, SecretsUnitTests, behaviour 16 · AC-13 … MasterKeyRotationTests, behaviour 17 · AC-14 … smoke test, behaviour 18 · AC-15 … docs commands
