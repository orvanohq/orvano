# 0009. Secrets encryption: envelope encryption with a data key per project, wrapped by a local master key

**Date**: 2026-12-01
**Status**: Accepted

> Amended 2026-12-01 by [spec 0010](../0010-instance-admin-console-sign-in/index.md): feature 12 uses no ASP.NET Core Data Protection, so there is no key ring to encrypt; it still sets the actor that `data_key.created` records, through the `Identify` stage.

> Amended 2026-12-02 by [spec 0012](../0012-projects-platforms/index.md): under *Delete*, the connection may also be the project provisioner's owner connection, which deletes a project in one owner transaction. It is still never a tenant transaction.

> Amended 2026-12-06 by [spec 0017](../0017-smtp-auth-emails/index.md): the feature 19 handoff is done: the SMTP password is protected in the instance scope (purpose `email.smtp.password`), its request type takes it as a `SecretValue`, and no response returns it. The project scope adds the purpose `email.auth.variables` for the sealed link or code in an `email.send_auth` job payload.

> Amended 2026-12-06 by [spec 0021](../0021-magic-link-passcode/index.md): adds `IKeyedHash`, an `HMAC-SHA256` under a key derived with HKDF from the current master key for a named purpose (`auth.passcode` first). Rotating the master key changes every keyed hash, which voids pending sign in codes.

> Amended 2026-12-06 by [spec 0022](../0022-google-apple-sign-in/index.md): the feature 24 handoff is done: Google client secrets and Apple private keys are sealed with project scope under the purposes `auth.oauth.google_client_secret` and `auth.oauth.apple_private_key` (context the provider name), and `IKeyedHash` gains the purposes `auth.oauth.verifier` and `auth.oauth.nonce`.

## Summary

This spec builds the one building block that keeps stored secrets unreadable in the database: SMTP passwords, sign in provider credentials and, later, function secrets. Each project gets its own data key (the key that encrypts its values), the instance gets one too, and every data key is itself encrypted ("wrapped") by a master key that lives only in the server's settings, never in Postgres. For building, this means one new table, a small service in `Orvano.Infrastructure`, a `SecretValue` type that prints as `[redacted]`, a background job that rotates the master key, and three new settings for self hosters. It ships no `/v1` endpoint: the features that own secrets (12, 19, 24, 56) call it.

## Requirements

**User stories**:
- As a self hoster, I want a stolen database dump or backup to give away no SMTP password, provider credential or project secret, so that a leak of the database is not a leak of my users' accounts.
- As a self hoster, I want to replace the master key without downtime and without touching any stored secret, so that rotating it is a routine job.
- As a self hoster, I want Orvano to refuse to start with the wrong master key, so that I find out at once and not when sign in or email quietly break.
- As a contributor building SMTP, sign in providers or function secrets, I want one call to protect a value and one to read it back, so that I never touch a key or a cipher.
- As a contributor, I want a secret to be impossible to log or return by accident, so that a careless log line is not an incident.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `ISecretProtector.ProtectAsync` followed by `UnprotectAsync` with the same scope, purpose and context returns the same text, for a project scope and for the instance scope. Protecting the same value twice gives different bytes. The result is the version 1 format below and is exactly 45 bytes longer than the value's `UTF-8` bytes. A value is 1 to 65,536 bytes of `UTF-8`; anything else throws `ArgumentException`, as does a purpose or a context that breaks its grammar, any text that is not valid Unicode, and `default(SecretScope)`.
- **AC-2**: `UnprotectAsync` fails with `SecretProtectionException` and reason `AuthenticationFailed` when the scope is another project, the instance in place of a project (or the reverse), the purpose differs, the context differs or is missing, or any single byte of the stored value was changed. An unknown version byte or a value shorter than 46 bytes fails with `UnknownFormat`. A changed `wrapped_key` row fails with `AuthenticationFailed` (and an `Error` log naming the data key), one with a wrong length or version byte with `UnknownFormat`. No failure returns any part of the plaintext.
- **AC-3**: The first `ProtectAsync` for a scope creates exactly one row in `core.data_keys`, wrapped by the current master key, committed in its own transaction, with one audit row `data_key.created`. Twenty concurrent first calls for one project leave one row and one audit row, and every returned value opens. The key stays when the caller's transaction rolls back. A later call adds no row. `UnprotectAsync` never creates a key. The key creation never marks the request's `Idempotency-Key` committed. With no actor set, the audit row records `system`; otherwise the caller's actor.
- **AC-4**: During a dry run (spec 0006), `ProtectAsync` for a scope with no key writes nothing (no key row, no audit row) and still returns a value that the same request can open with `UnprotectAsync`.
- **AC-5**: Startup stops with an error that names the setting and never shows its value when: neither `Secrets:MasterKey` nor `Secrets:MasterKeyFile` is set; both are set; a key is not base64 of exactly 32 bytes; a key is 32 equal bytes; a key file is missing, unreadable or empty; a previous key equals the current key; more than 8 previous keys are given; `Secrets:DataKeyCacheTtl` is outside 0 to 1 hour. `contract export` still runs with no key set.
- **AC-6**: When any row of `core.data_keys` was wrapped by a master key that is not in the configured keyring, startup stops before the instance is ready, with one error that names each missing master key ID and how many data keys need it. With no rows, any valid key starts. Before startup is ready, `ProtectAsync` and `UnprotectAsync` throw the readiness error and write nothing.
- **AC-7**: Started with a new current key and the old key under `Secrets:PreviousMasterKeys`, the `secrets.rewrap` job rewraps every data key. Afterwards every row carries the current master key ID and a `rewrapped_at`, there is one audit row `data_key.rewrapped` per key, every value written before the rotation still opens, and no consumer row was changed. `ProtectAsync` and `UnprotectAsync` keep working while the job runs. A job that is killed part way finishes on the next start. When it finishes, one log line names the previous master key IDs that can now be removed, and a later start with only the new key succeeds. A data key whose row was damaged is logged at `Error` and skipped; every other key is still rewrapped, and the job finishes saying the previous keys are not yet removable.
- **AC-8**: `ISecretKeys.DeleteProjectKeyAsync` deletes the project's key row and writes one audit row `data_key.deleted` inside the caller's transaction. After the commit, every value of that project fails with reason `KeyNotFound` in the same process, even when another call read the row while the delete was still open, and no other project is affected. When the caller rolls back, the key and its values still work. In a dry run the row stays and Postgres refuses a raw commit.
- **AC-9**: A `SecretValue` gives `[redacted]` from `ToString()`, from string interpolation, as a log template argument and when written as JSON. It is read from a JSON string. Its plaintext comes out only through `Reveal()`. In the contract it is `type: string`, `format: password`, `writeOnly: true`.
- **AC-10**: With the log level at `Debug`, across a protect and unprotect round trip through HTTP, a validation failure, each crypto failure, each startup failure of AC-5 and AC-6, and a full rotation: the captured logs, every problem body, `core.audit_events`, `core.jobs` and `core.idempotency_keys` contain neither the plaintext, nor a master key (as base64 or hex), nor a data key. `core.idempotency_keys.request_hash` is an HMAC keyed from the master key, not a plain hash of the body. An unhandled `SecretProtectionException` answers `500` `internal.error` with no crypto detail.
- **AC-11**: The app login has full rights on `core.data_keys` and no project role can read it. The project wall test exempts exactly five tables, the four of spec 0008 plus `core.data_keys`. A source scan of `server/src/` lets only `server/src/Orvano.Infrastructure/Secrets/`, the core migrations and `CoreDbContext.cs` name `core.data_keys`, and lets only the `Secrets` folder use `AesGcm`. Tests and docs are not scanned.
- **AC-12**: With a warm cache, `ProtectAsync` and `UnprotectAsync` send no SQL. A cached data key is dropped after `Secrets:DataKeyCacheTtl` (default 5 minutes) and its bytes are zeroed once no call still holds it; a key in use is never zeroed under that call. A value of `00:00:00` turns the cache off.
- **AC-13**: The `Orvano.Secrets` meter exposes the instruments in *Observability*, and service defaults export it. `ISecretKeys.GetStatusAsync` returns the current master key ID, the number of data keys, and for each configured previous key how many data keys still need it.
- **AC-14**: `deploy/compose.yaml` passes `ORVANO_MASTER_KEY`, `ORVANO_MASTER_KEY_FILE` and `ORVANO_PREVIOUS_MASTER_KEYS` to `orvano` only (never to the executor); `.env.example` documents them with no value; the smoke test makes a key, and proves that a stack with no key never becomes healthy and logs the setting's name. The AppHost makes a dev key once and keeps it in the contributor's user secrets. Each test factory uses a fresh random key. No key value is in the repo.
- **AC-15**: The docs site has a secrets encryption page (what is protected, making a key, backing it up, rotating it, a lost key) with a compiling sample, `deploy/README.md` has the key steps, and the amendments in *Where this spec changes earlier documents* are applied.

## Decision

**Chosen option**: Option 1: our own small envelope format on AES 256 GCM from .NET, with data keys in Postgres and the master key in settings

Every value is encrypted with AES 256 GCM under its scope's data key and bound to its scope, purpose and context; every data key is wrapped with AES 256 GCM under a key derived from the master key; the master key comes from a setting or a file and rotates through a keyring and a background rewrap job.

**Implementation skills**: `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `aspire` (`microsoft/aspire-skills`, `.claude/skills/aspire/`) · `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`)

Where this spec and the `postgresql-best-practices` skill differ, this spec wins: `core.data_keys` carries `project_id` but has no row level security (see *Security model*).

Your answers, fixed as requirements:

- **Scope of this feature**: the building block only. No `/v1` endpoint. Project secrets endpoints come with feature 56, provider credentials with 19 and 24.
- **Secrets with no project**: one instance data key, the same shape as a project key.
- **Master key source**: `Secrets:MasterKey` or `Secrets:MasterKeyFile`. Startup fails when neither is set.
- **Rotation**: a keyring in settings and a background rewrap job. Secret values are never rewritten.
- **Cipher**: AES 256 GCM from `System.Security.Cryptography`. No new package.
- **Key creation**: on first use.
- **Data key rotation**: not in v1. Every stored value names its data key, so it can be added later.
- **Redaction**: a `SecretValue` wrapper type, plus tests that search logs and bodies.
- **Wrong or lost master key**: refuse to start.
- **Binding**: scope and purpose always, plus an optional context.
- **Key housekeeping**: audit rows only, no outbox events (a named exception to the outbox rule).
- **Table guard**: exempt from the project wall, with an allow list test.
- **Dev key**: made and kept by the AppHost; random per test factory.
- **References**: none.

Calls made here (the reasoning and the runner up for each are in `rationale.md`):

- **Wrapping**: AES 256 GCM under a key derived from the master key with HKDF. One primitive for values and keys.
- **Master key ID**: derived from the key itself, never chosen by the operator.
- **Key creation transaction**: its own short transaction on its own connection, committed before the key is used or cached.
- **Dry run**: a throwaway key held for the request, nothing written.
- **IDs**: a data key is a plain UUIDv7. No new prefixed ID type, because no caller ever sees it.
- **Cache**: unwrapped data keys stay in memory for 5 minutes, at most 1,000 of them.
- **Rotation trigger**: startup enqueues one job with a dedupe key. It is not a blocking startup step.
- **Startup check**: by master key ID only, no trial decrypt.
- **Rotation audit**: one audit row per data key.
- **`SecretValue`**: holds a string; JSON output is the redacted text, not an exception.
- **Compose**: the host checks that a key is set. Compose does not use `:?`, because the key may come from a file.
- **Limits**: a value is at most 65,536 bytes; a purpose at most 100 characters; a context at most 200.
- **Errors**: no new error code. A consumer maps `SecretProtectionException` to its own answer.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, Security | "a per project data key wrapped by a KMS or a local master key" | A local master key in v1. A KMS can come later behind `MasterKeyring`. One more data key exists for the instance |
| Design spec, stack table | "Data Protection keys in Postgres" | Unchanged, and feature 12 is expected to encrypt that key ring with the instance data key (see *Handed to later specs*) |
| Spec 0002 | "The only secret is `POSTGRES_PASSWORD`" | Two secrets: `POSTGRES_PASSWORD` and `ORVANO_MASTER_KEY` |
| Spec 0005 | The wall convention test exempts four tables | Five: `core.data_keys` joins, with its reason |
| Spec 0005 | The `core` schema's tables | Adds `core.data_keys` |
| Spec 0005 | `AddOrvanoDatabase` registers `core` with no startup task | The core registration runs `SecretsStartup` in step 6 |
| Spec 0006 | `core.idempotency_keys.request_hash` is SHA-256 of the method, path, query and body | It is HMAC-SHA256 of the same bytes, keyed by the request hash key derived from the current master key. A plain hash of a body that holds a password can be brute forced from a dump. A key retried across a master key rotation answers as a mismatch, which the 24 hour window makes rare |
| `AGENTS.md` rule | "Every state change writes its outbox event in the same transaction" | Data key housekeeping (made, rewrapped, deleted) writes an audit row and no outbox event, like the pipeline tables of spec 0008. For `/sync` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Infrastructure/Secrets/` | New folder. Public: `SecretValue`, `SecretScope`, `ISecretProtector`, `ISecretKeys`, `SecretKeyStatus`, `MasterKeyUse`, `SecretProtectionException`, `SecretFailure`, `SecretsOptions`, `SecretsMetrics`, `AddOrvanoSecrets`. Internal: `MasterKeyring`, `DataKeyStore`, `DataKeyCache`, `SecretFormat`, `SecretProtector`, `SecretsOptionsValidator`, `SecretsStartup`, `RewrapDataKeysJob`, `SecretValueJsonConverter` |
| `server/src/Orvano.Infrastructure/Core/` | `CoreDbContext` gains `DataKeyRecord` (for migrations only); one migration, `AddDataKeys`; the core registration gains the startup task |
| `server/src/Orvano.Infrastructure/Api/Contract/` | The schema rule for `SecretValue` |
| `server/src/Orvano.Infrastructure/Api/Idempotency/IdempotencyMiddleware.cs` | `RequestHashOf` becomes an HMAC keyed by `MasterKeyring.RequestHashKey` |
| `server/src/Orvano.Infrastructure/Database/DatabaseServiceCollectionExtensions.cs` | The core registration's startup task |
| `server/src/Orvano.Host/Program.cs` | Calls `AddOrvanoSecrets` |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | Adds the `Orvano.Secrets` meter |
| `server/src/Orvano.AppHost/AppHost.cs` | The `master-key` secret parameter, passed to `orvano` as `Secrets__MasterKey` |
| `server/tests/Orvano.IntegrationTests/` | `OrvanoAppFactory` (the key settings), the secrets probe, the test classes in *Critical test scenarios*, `ProjectWallTests` (the exempt list), `ContractCases` (the probe) |
| `server/tests/Orvano.ArchitectureTests/` | `SecretsAllowListTests` |
| `deploy/compose.yaml`, `.env.example`, `README.md`, `smoke-test.sh` | The three settings, the key steps, the smoke checks |
| `website/src/content/docs/docs/concepts/secrets-encryption.mdx`, `website/samples/typescript/generate-master-key.ts` | The docs page and its sample |

### Data model

One new table in `core`, built in this feature (`?` marks a column that may be null):

| Column | Type | Rules |
|---|---|---|
| `id` | `uuid` PK | `Guid.CreateVersion7()`, set by the app. Never shown to a caller |
| `project_id` | `uuid?` | Null is the instance key. No foreign key: the project lives in the `projects` schema, and a module never references another module's tables. A key row for a project that does not exist is prevented by the endpoints of features 14 and later checking the project first |
| `wrapped_key` | `bytea` | The wrapped data key, exactly 61 bytes (`ck_data_keys_wrapped_key`: `octet_length(wrapped_key) = 61`) |
| `master_key_id` | `text` | The ID of the master key that wrapped it (`ck_data_keys_master_key_id`: `master_key_id ~ '^[0-9a-f]{16}$'`) |
| `created_at` | `timestamptz` | |
| `rewrapped_at` | `timestamptz?` | Set by each rewrap |

- Indexes: `ux_data_keys_project_id`, unique on `(project_id)` with `NULLS NOT DISTINCT` (so there is at most one instance row); `ix_data_keys_master_key_id` on `(master_key_id)`.
- One row per project that ever protected a value, plus at most one instance row.
- No row level security. The table joins the exempt list of the wall test.
- The app login gets the default full rights (the table is in neither the insert only nor the read only list).
- No table holds a secret value. Each consumer keeps the protected bytes in its own `bytea` column. No table holds a master key.

**State transitions**: a data key row is created, rewrapped any number of times (only `wrapped_key`, `master_key_id` and `rewrapped_at` change; the data key itself never changes), and deleted. Nothing else.

### Keys and formats

**The master key** is 32 random bytes, given as standard base64 with padding (44 characters), as `openssl rand -base64 32` prints it.

From each master key, `MasterKeyring` derives three things with `HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm: masterKey, outputLength, salt: empty, info: label)`:

| Value | Output | Info label (`UTF-8`) |
|---|---|---|
| Master key ID | 8 bytes, as 16 lowercase hex characters | `orvano/secrets/master-key-id/v1` |
| Wrapping key | 32 bytes | `orvano/secrets/wrapping-key/v1` |
| Request hash key (current master key only) | 32 bytes | `orvano/idempotency/request-hash/v1` |

The ID is not secret. It is what logs, errors, audit rows and `master_key_id` show. The master key and the wrapping keys stay in pinned arrays (`GC.AllocateArray<byte>(32, pinned: true)`) for the life of the process.

**A scope** is the instance or one project. `SecretScope` is a `readonly record struct` with a private kind field (`Invalid`, `Instance`, `Project`) and `SecretScope.Instance` and `SecretScope.ForProject(ProjectId)`. `default(SecretScope)` has kind `Invalid`, and every protector call throws `ArgumentException` for it, so a forgotten scope never lands in the wrong one. Its text form is `instance`, or `project/` followed by the project's UUID in lowercase `D` format.

**Text to bytes**: the value, the purpose, the context and the scope's text form are encoded, and the value decoded, with `new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)` only. A string that is not valid Unicode (a lone surrogate) throws `ArgumentException` instead of being changed in silence.

**A wrapped data key** (61 bytes):

| Bytes | Content |
|---|---|
| 1 | Version, `0x01` |
| 12 | Nonce, from `RandomNumberGenerator` |
| 32 | The data key, encrypted |
| 16 | The GCM tag |

Its extra bound data is the `UTF-8` of `orvano/secrets/wrap/v1`, a line feed, the data key's ID in lowercase `D` format, a line feed, and the scope's text form. A row copied onto another project's row does not unwrap.

**A protected value** (the value's `UTF-8` length plus 45 bytes):

| Bytes | Content |
|---|---|
| 1 | Version, `0x01` |
| 16 | The data key's ID (`Guid.ToByteArray(bigEndian: true)`) |
| 12 | Nonce, from `RandomNumberGenerator` |
| n | The value's `UTF-8` bytes, encrypted |
| 16 | The GCM tag |

Its extra bound data is those first 17 bytes, followed by the `UTF-8` of the scope's text form, a line feed, the purpose, a line feed, and the context (nothing when the context is null).

- **Purpose**: 2 to 4 lowercase `snake_case` parts joined by dots, at most 100 characters (`^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,3}$`). It starts with the consumer's module, such as `email.smtp.password` or `auth.provider.client_secret`. A consumer keeps each purpose as a constant.
- **Context**: null, or 1 to 200 characters. An empty string is refused. A consumer passes what pins the value to its place, usually the row's ID. It is never logged.
- Every `AesGcm` is made with a 16 byte tag size (`new AesGcm(key, 16)`), one per operation.

### The public surface

```csharp
public sealed class SecretValue
{
    public SecretValue(string value);          // 1 to 65,536 bytes of UTF-8, else ArgumentException
    public string Reveal();
    public bool FixedTimeEquals(SecretValue other);
    public override string ToString();         // "[redacted]"
}

public interface ISecretProtector
{
    Task<byte[]> ProtectAsync(SecretScope scope, string purpose, SecretValue value, string? context, CancellationToken cancellationToken);
    Task<SecretValue> UnprotectAsync(SecretScope scope, string purpose, ReadOnlyMemory<byte> protectedValue, string? context, CancellationToken cancellationToken);
}

public interface ISecretKeys
{
    Task<bool> DeleteProjectKeyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, DateTimeOffset occurredAt, CancellationToken cancellationToken);
    Task<SecretKeyStatus> GetStatusAsync(CancellationToken cancellationToken);
}

public sealed record SecretKeyStatus(string CurrentMasterKeyId, long DataKeys, IReadOnlyList<MasterKeyUse> PreviousMasterKeys);
public sealed record MasterKeyUse(string MasterKeyId, long DataKeys);

public enum SecretFailure { UnknownFormat, KeyNotFound, AuthenticationFailed, MasterKeyMissing }
public sealed class SecretProtectionException : Exception { public SecretFailure Reason { get; } }
```

- `SecretValue` is a sealed class, not a record (a record prints its members). It has no implicit conversion and no value equality. It carries `[DebuggerDisplay("[redacted]")]` and `[JsonConverter(typeof(SecretValueJsonConverter))]`. The converter reads a JSON string and writes the JSON string `[redacted]`. A token that is not a string, an empty string, a string that is not valid Unicode, or one over the size limit gives a `JsonException` whose message never repeats the value, so the existing body error of spec 0006 answers: `400` with field error code `invalid_type` and its fixed message. That code is a little vague for an empty or oversized secret, and it is accepted for v1; the leak tests assert that exact body.
- `ISecretProtector` and `ISecretKeys` are scoped. `SecretProtector` implements `IDisposable` and zeroes its throwaway dry run keys when the scope ends. `MasterKeyring`, `DataKeyCache` and `SecretsMetrics` are singletons. `MasterKeyring` reads its settings on first use, never while services are registered, so contract mode never touches it.
- Both protector calls start with `DatabaseReadiness.ThrowIfNotReady()`, like `TenantDatabase` and `IdempotencyStore`. Kestrel serves before the startup steps finish, and without this a request could create a key under a wrong master key before the startup check refuses it.
- Every public type has XML docs. Everything else in the folder is `internal`.
- A consumer's use, in full:

```csharp
// Write: inside the handler, before the row is saved.
row.PasswordProtected = await protector.ProtectAsync(SecretScope.Instance, SmtpPurposes.Password, request.Password, row.Id.ToString(), ct);
// Read: only at the moment the secret is used.
var password = await protector.UnprotectAsync(SecretScope.Instance, SmtpPurposes.Password, row.PasswordProtected, row.Id.ToString(), ct);
```

### Protect

`ProtectAsync(scope, purpose, value, context, ct)`:

1. `DatabaseReadiness.ThrowIfNotReady()`. Check the scope, the purpose and the context (`ArgumentException`).
2. Get the scope's data key:
   1. From `DataKeyCache`, by scope (a rented entry, see *The data key cache*). A hit skips the rest of this step.
   2. From the request's throwaway key for this scope, when one exists (step 2.5).
   3. Open a new connection from the app login's `NpgsqlDataSource` and run `SELECT id, wrapped_key, master_key_id FROM core.data_keys WHERE project_id IS NOT DISTINCT FROM $1`. A row is unwrapped (see *Unwrapping a row*) and offered to the cache.
   4. No row, outside a dry run: make 32 random bytes and a UUIDv7, wrap with the current master key, and in one transaction on that connection run `INSERT INTO core.data_keys (id, project_id, wrapped_key, master_key_id, created_at) VALUES ($1, $2, $3, $4, $5) ON CONFLICT DO NOTHING`. When it inserted a row, write the audit row and commit. When it inserted none (another caller won), commit, run the select of step 2.3 again and use the winner's key. Offer the key to the cache only after the commit.
   5. No row, inside a dry run (`IDryRunContext.Active`): make a throwaway key and ID, keep them in the scoped `SecretProtector` for this scope, write nothing, and do not cache it.
3. Encrypt and return the bytes in the format above.

The transaction of step 2.4 is committed with a plain `CommitAsync`. It writes no outbox event, does not go through `ChangeCommitter`, and does not call `IdempotencyClaim.MarkCommittedAsync`: creating a key is not the request's change.

**The actor of step 2.4.** `AuditWriter` reads `ITenantContext.Actor`, which throws until an actor is set. When `TenantContextHolder.IsSet` is true, the audit row takes the caller's actor and organization. When it is false (a startup task, or code that runs before sign in sets one), step 2.4 runs in a child scope from `IServiceScopeFactory` whose `TenantContextHolder` is `Set(Actor.System)`, and the audit row records `system`. Probe tests send `X-Test-Actor`.

**Unwrapping a row** (step 2.3 here, step 3 of *Unprotect*, and the rewrap job):

- `master_key_id` is not in the keyring: `MasterKeyMissing`, logged at `Error`.
- `wrapped_key` is not 61 bytes or its first byte is not `0x01`: `UnknownFormat`.
- The GCM tag does not match: `AuthenticationFailed`, logged at `Error` as "Data key `<id>` failed to unwrap: the row was changed."

### Unprotect

`UnprotectAsync(scope, purpose, protectedValue, context, ct)`:

1. `DatabaseReadiness.ThrowIfNotReady()`. Check the scope, the purpose and the context (`ArgumentException`).
2. Fewer than 46 bytes, or a first byte other than `0x01`: `UnknownFormat`.
3. Read the data key ID. Find the key in the request's throwaway keys, then in `DataKeyCache` by ID, then with `SELECT project_id, wrapped_key, master_key_id FROM core.data_keys WHERE id = $1` on a new connection, unwrapped as in *Unwrapping a row* and offered to the cache. No row: `KeyNotFound`.
4. The key's scope (a throwaway key's too) is not the scope asked for: `AuthenticationFailed`, without decrypting.
5. Decrypt. A tag mismatch (`AuthenticationTagMismatchException`) is `AuthenticationFailed`.
6. Return the bytes as a `SecretValue`, decoded as strict `UTF-8`.

`KeyNotFound` means the secret is gone for good (its project's key was deleted). A consumer treats it as "this secret must be set again".

An exception's message names the reason, the scope, the purpose and the data key ID. It never carries the context, the bytes or the plaintext.

### The data key cache

A small class of our own, not `MemoryCache`: one entry must be reachable two ways, and its bytes must never be zeroed while a call still uses them.

- An entry is `{ ProjectId? Project, Guid Id, byte[] Key (pinned), DateTimeOffset Expires, int Leases, bool Evicted }`, guarded by a lock on the entry. Two `ConcurrentDictionary` maps point at the same entry: by scope and by data key ID.
- At most 1,000 entries (counted as entries, not map items). Adding one more evicts the entry that expires first.
- An entry expires `Secrets:DataKeyCacheTtl` after it was added (absolute, not sliding), read from `TimeProvider`. Every get checks expiry; every add sweeps all expired entries.
- A caller rents an entry (`Leases++`, refused when `Evicted`, which then loads again), builds its `AesGcm` from the bytes, and returns the lease. Evicting sets `Evicted` and removes both map items. The key bytes are zeroed with `CryptographicOperations.ZeroMemory` only when `Evicted` is set and `Leases` is 0, by whichever of the two happens last.
- With a TTL of `00:00:00` nothing is cached and every call reads the row.
- A rewrap does not touch the cache: the data key itself does not change.
- Tombstones: `DeleteProjectKeyAsync` records the project with an end time of now plus the TTL. While a tombstone stands, the cache refuses to add an entry for that project (loads still read the row and still work). This stops a concurrent call that read the row before the delete committed from caching a deleted key for a whole TTL. A rolled back delete costs only caching for that project for one TTL.

### Delete

`DeleteProjectKeyAsync(connection, transaction, projectId, occurredAt, ct)` requires the caller's open transaction on that connection (the same guard as the outbox writer). The connection must be an app login connection (a raw Npgsql connection, or a module `DbContext`'s), never a tenant transaction: project roles have no rights on `core`.

1. In a dry run, run `SELECT set_config('orvano.dry_run', 'on', true)` first, as `OutboxWriter` does, so the Postgres backstop refuses a raw commit.
2. `DELETE FROM core.data_keys WHERE project_id = $1 RETURNING id, master_key_id`.
3. For a deleted row, write the audit row `data_key.deleted` in the same transaction. Outside a dry run, evict the cache entry and record the tombstone. Return `true`. With no row, return `false` and write nothing.

There is no call that deletes the instance key.

### Audit rows

All through `IAuditWriter`, in the transaction that makes the change. `target_type` is `data_key`, `target_id` is the key's UUID in `D` format, and `project_id` is the key's project or null.

| Action | Written by | Actor | `diff` |
|---|---|---|---|
| `data_key.created` | Protect, step 2.4 | The caller, from `ITenantContext` | `before` null; `after` `{"scope": "project" or "instance", "master_key_id": ...}` |
| `data_key.rewrapped` | The rewrap job, once per key | `system` | `before` `{"master_key_id": old}`; `after` `{"master_key_id": new}` |
| `data_key.deleted` | `DeleteProjectKeyAsync` | The caller | `before` `{"scope": "project", "master_key_id": ...}`; `after` null |

`organization_id` comes from `ITenantContext.OrganizationId` for the two caller actions and is null for the job. `occurred_at` is one `TimeProvider` read per change (the caller's `occurredAt` for the delete).

### Startup

`AddOrvanoSecrets(configuration)` binds `SecretsOptions` to the `Secrets` section with `ValidateOnStart` and `SecretsOptionsValidator`, and registers the services, the job and the meter. It is mandatory: the host always calls it.

The core schema is registered inside `AddOrvanoDatabase`, before `AddOrvanoSecrets` runs, so `AddOrvanoDatabase` passes the core registration `startupTask: (sp, ct) => sp.GetRequiredService<SecretsStartup>().RunAsync(ct)`. `AddOrvanoSecrets` registers `SecretsStartup` as scoped. The bootstrap service runs it in step 6 of spec 0005, under the advisory lock, in its own scope, which `SecretsStartup` first sets to `Actor.System`. It uses the app login:

1. `AesGcm.IsSupported` is false: throw `DatabaseStartupException` naming the missing platform support.
2. `SELECT master_key_id, count(*) FROM core.data_keys GROUP BY master_key_id`.
3. Any ID that is not in the keyring: throw `DatabaseStartupException` with "N data keys are wrapped by master key `<id>`, which is not in Secrets:MasterKey or Secrets:PreviousMasterKeys. Put that key back and start again. Without it those secrets cannot be read.", listing every missing ID. This is the existing fatal path: the process logs it and exits with code 1.
4. Log one `Information` line: the current master key ID, the number of data keys, and per previous key how many data keys still need it.
5. For each configured previous key that no row needs, log one `Warning`: "Previous master key `<id>` is no longer needed. Remove it from Secrets:PreviousMasterKeys."
6. When any row has a `master_key_id` other than the current one, enqueue the rewrap job in a transaction with `IJobQueue.EnqueueAsync(connection, transaction, SecretsJobs.Rewrap, NoPayload.Value, new EnqueueOptions { DedupeKey = "secrets.rewrap" }, ct)`, commit, then call `CommitSignals.Flush()` so the job starts without waiting for a poll.
7. Refresh the stale keys gauge.

### Master key rotation

For the operator: stop every `orvano` process, make a new key, move the old one to `ORVANO_PREVIOUS_MASTER_KEYS`, set the new one as `ORVANO_MASTER_KEY`, start, wait for the log line, then remove the old key at any later restart. Every process must run with the same keyring: a process still on the old keyring gets `MasterKeyMissing` after a rewrap, and two processes with different current keys would rewrap back and forth.

`SecretsJobs.Rewrap` is `new JobDefinition<NoPayload>("secrets.rewrap", PipelineJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 })`, with the default retries. Its handler walks the table once by keyset, starting with `last` as the empty UUID:

1. In one transaction: `SELECT id, project_id, wrapped_key, master_key_id FROM core.data_keys WHERE master_key_id <> $1 AND id > $2 ORDER BY id LIMIT $3 FOR UPDATE SKIP LOCKED`, with the current master key ID, `last` and `Secrets:RewrapBatchSize`. An empty batch ends the walk.
2. For each row, unwrap it (see *Unwrapping a row*). On a failure, log it at `Error` with the key ID, count the row as damaged, and go on. Otherwise wrap with the current key under a new nonce, `UPDATE core.data_keys SET wrapped_key = $2, master_key_id = $3, rewrapped_at = $4 WHERE id = $1`, and write the `data_key.rewrapped` audit row.
3. Commit, set `last` to the batch's highest ID, add to the counter and refresh the gauge. Call the internal `AfterBatch` hook (null in production; tests use it to stop the job part way).

After the walk, `SELECT count(*) FROM core.data_keys WHERE master_key_id <> $1` (no `SKIP LOCKED`):

- More than the damaged count (rows were locked by a concurrent delete or create): throw `JobRetryException` with a 30 second wait.
- Equal to zero: log at `Information` "Master key rotation finished: N data keys now use master key `<id>`. These previous master keys can be removed: `<ids>`."
- Equal to the damaged count, above zero: finish, and log at `Error` "Master key rotation finished with N damaged data keys: `<ids>`. Keep the previous master keys until they are dealt with." A damaged key's secrets are already unreadable; the last resort in the docs page applies.

- A killed job is picked up again by its lease (spec 0008) or enqueued again by the next start. Rows already rewrapped are skipped by the `WHERE`.
- Keys are read from settings only at startup, so a rotation always begins with a restart.
- A restore of an old dump brings back rows wrapped by an old key. Startup then refuses until that key is listed as a previous key, and the job rewraps them. So an old master key is needed for as long as a backup made under it is kept.

### API surface

No `/v1` endpoint in the product. The surface is the two interfaces above.

| Member | Key inputs | Key outputs | Who may call | Key errors |
|---|---|---|---|---|
| `ISecretProtector.ProtectAsync` | scope, purpose, `SecretValue`, context | `byte[]` for a `bytea` column | Any module or Infrastructure code | `ArgumentException`; `SecretProtectionException` (`MasterKeyMissing`) |
| `ISecretProtector.UnprotectAsync` | scope, purpose, the bytes, context | `SecretValue` | Same | `ArgumentException`; `SecretProtectionException` (all four reasons) |
| `ISecretKeys.DeleteProjectKeyAsync` | the caller's connection and transaction, project, time | whether a key existed | Feature 14, when it deletes a project | `InvalidOperationException` (no open transaction) |
| `ISecretKeys.GetStatusAsync` | none | `SecretKeyStatus` | The operations feature | none |

**The test probe.** The test host gains one contract grade probe, `POST /v1/test/projects/{project_id}/secrets` (`test_secrets.create`, surface `Server`, built like the widget probe of spec 0007). Its body is `{"name": string, "value": SecretValue}`. It protects the value under that project with purpose `test.secret.value` and context `name`, keeps the bytes in a store inside the test host, logs the request object at `Debug`, and answers `201` with `name` and `protected_length`. It is what proves the HTTP thread, the contract schema and the leak tests.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Startup | The current master key | `Secrets:MasterKey`, or the trimmed text of the file at `Secrets:MasterKeyFile` |
| Startup | The previous master keys | `Secrets:PreviousMasterKeys` split on commas, plus one key per non empty line of the file at `Secrets:PreviousMasterKeysFile`; duplicates collapse by ID |
| Startup | A master key ID, a wrapping key | Derived from the master key with HKDF (see *Keys and formats*) |
| Protect | The scope, purpose, context | The caller's arguments |
| Protect | The data key | The cache, else `core.data_keys.wrapped_key` unwrapped, else 32 bytes from `RandomNumberGenerator` |
| Protect | The data key ID | `core.data_keys.id`, or `Guid.CreateVersion7()` for a new key |
| Protect | Each nonce | 12 bytes from `RandomNumberGenerator` |
| Protect | `created_at`, the audit `occurred_at` | One `TimeProvider.GetUtcNow()` read for the creation |
| Protect | Whether this is a dry run | `IDryRunContext.Active` |
| Protect, delete | The audit actor, organization, IP, request ID | `ITenantContext` when `TenantContextHolder.IsSet`; else `Actor.System` in a child scope, with no organization |
| Protect, unprotect | Whether startup is ready | `DatabaseReadiness` |
| Idempotency claim | `request_hash` | HMAC-SHA256 of the method, path, query and body, keyed by the request hash key derived from the current master key |
| Rewrap | The batch size | `Secrets:RewrapBatchSize` |
| Rewrap | The keyset position | The highest `id` of the previous batch, starting at the empty UUID |
| Cache | The tombstone end time | `TimeProvider` now plus `Secrets:DataKeyCacheTtl` |
| Unprotect | The data key ID | Bytes 2 to 17 of the protected value |
| Unprotect | The key's scope | `core.data_keys.project_id` |
| Rewrap | The current master key ID | `MasterKeyring` |
| Rewrap | `rewrapped_at`, the audit `occurred_at` | One `TimeProvider.GetUtcNow()` read per row |
| Rewrap | The audit actor | `system` (the job scope of spec 0008) |
| Delete | `occurred_at` | The caller's `occurredAt` argument |
| Status | Counts per master key | `SELECT master_key_id, count(*) FROM core.data_keys GROUP BY master_key_id` |
| Cache | The TTL | `Secrets:DataKeyCacheTtl` |

### Key invariants

- A master key, a wrapping key and an unwrapped data key exist only in process memory. None is ever written to Postgres, a log, an event, an audit row, a job payload or a response.
- Plaintext never has a column. It is never a SQL parameter. It crosses module code only as a `SecretValue`.
- A data key is committed before any value protected with it can be stored, so a stored value always names a key that exists (until that key is deleted on purpose).
- A data key never changes after it is made. Rotation changes only how it is wrapped.
- At most one data key per project and at most one for the instance (the unique index).
- At startup, every row's `master_key_id` is in the process's keyring (checked before it is ready). Keeping that true afterwards is the operator's part: every process runs with the same keyring.
- No protector call runs before startup is ready.
- A cached key's bytes are zeroed only when no call holds them.
- A dry run writes no key row and no audit row.
- A value is bound to its scope, purpose and context. It opens nowhere else.
- HTTP request and response body logging stays off, and Npgsql parameter logging stays off.

### Security model

**Who can call**: any code in the `orvano` process. The protector trusts the scope it is given, as `ITenantDatabase` trusts its project argument. Checking that a caller may act for a project is the job of the endpoint (features 12 to 15). The executor never gets a key or this service.

**In Postgres**: the app login has full rights on `core.data_keys`. Project roles have no rights on `core`. The table has no project wall, because the instance row has no project and the rewrap job reads every project; a wrapped key is useless without the master key. In return, only the `Secrets` folder may name the table (`SecretsAllowListTests`).

**What each kind of access gets**:

| Access | Gets |
|---|---|
| A database dump, a backup, or read access through SQL | Ciphertext and wrapped keys. No secret |
| Write access to the database | Can delete or damage keys and values (loss, not disclosure). Cannot forge a value, and cannot move one to another project, purpose or context |
| The server's settings (`.env`, `docker inspect`, the key file) plus the database | Everything. This is the master key's home |
| The memory of the `orvano` process | Everything in use at that moment |
| A bug in module code | Whatever that code asks the protector for. Keys per project limit what a leaked data key opens and make deletion final; they are not a wall between modules inside the process |

- Deleting a project's key row makes its values unreadable for good, in the live database. Backups made earlier still hold the wrapped key.
- With random nonces, one data key should protect well under 2^32 values. No project comes near that; data key rotation (deferred) is the answer if one ever does.
- Strings cannot be zeroed in .NET, so a revealed secret stays in memory until the garbage collector reuses it. Unwrapped data keys are zeroed when they leave the cache.

### Configuration required

| Setting | In `.env` | Default | Rules |
|---|---|---|---|
| `Secrets:MasterKey` | `ORVANO_MASTER_KEY` | none | Base64 of 32 random bytes. Exactly one of this and the file must be set |
| `Secrets:MasterKeyFile` | `ORVANO_MASTER_KEY_FILE` | none | A path inside the container to a file holding the same base64 text. White space around it is trimmed |
| `Secrets:PreviousMasterKeys` | `ORVANO_PREVIOUS_MASTER_KEYS` | empty | Old keys, separated by commas. Needed only during a rotation or after restoring an old backup |
| `Secrets:PreviousMasterKeysFile` | not mapped | none | A file with one old key per line, for file based setups |
| `Secrets:DataKeyCacheTtl` | not mapped | `00:05:00` | `00:00:00` (off) to `01:00:00` |
| `Secrets:RewrapBatchSize` | not mapped | `100` | 1 to 1,000. Internal tuning; tests set it to 1 |

**Parsing**, in one internal `MasterKeyMaterial.Load(options)` that both `SecretsOptionsValidator` and `MasterKeyring` call, so a file is read the same way twice (the ring keeps its result after the first load):

- An empty or white space string counts as not set.
- A key is decoded with `Convert.TryFromBase64String` after trimming and must give exactly 32 bytes, not all equal.
- `PreviousMasterKeys` is split on commas and each item trimmed; empty items are skipped. `PreviousMasterKeysFile` gives one key per non empty, trimmed line. A missing or unreadable `MasterKeyFile` or `PreviousMasterKeysFile` stops startup; an empty `PreviousMasterKeysFile` is allowed (no previous keys), an empty `MasterKeyFile` is not.
- Previous keys collapse by ID first. Then: more than 8 stops startup, and one whose ID equals the current key's stops startup (it always means a rotation was set up wrongly).
- Every failure names its setting and, for a file, its path. No message shows a key or part of one.

**Deploy and dev:**

- Compose passes the three mapped settings to `orvano` with `${NAME:-}`. It does not use `:?`, because the key may come from a file that the operator mounts. `compose.yaml` carries a commented example of a Compose `secrets:` entry mounted at `/run/secrets/orvano_master_key` with `ORVANO_MASTER_KEY_FILE` pointing at it, and the deploy README explains it.
- `.env.example` gains the three names, commented, with `openssl rand -base64 32` as the way to make a key.
- AppHost: a secret parameter `master-key` whose default is generated once (base64 of 32 random bytes from a small `ParameterDefault` subclass, since Aspire's `GenerateParameterDefault` makes random characters, not base64 of 32 bytes) and persisted in user secrets, passed with `WithEnvironment("Secrets__MasterKey", ...)`. Prove the overload and the persistence in build task 1, not at the end.
- Tests: `OrvanoAppFactory` sets a fresh random `Secrets:MasterKey` per factory, and takes an optional keyring (current and previous keys) so a second factory on the same database can play a restart with other keys. A test that passes `Secrets:MasterKey` as `""` gets no key (empty counts as not set); the AC-5 tests rely on this.

### Observability

The `Orvano.Secrets` meter, added to service defaults. No instrument carries a secret, a purpose's value or a context.

| Instrument | Kind | Tags |
|---|---|---|
| `orvano.secrets.operations` | counter | `operation` (`protect`, `unprotect`), `outcome` (`ok`, `unknown_format`, `key_not_found`, `authentication_failed`, `master_key_missing`) |
| `orvano.secrets.data_keys.created` | counter | `scope` (`instance`, `project`) |
| `orvano.secrets.data_keys.rewrapped` | counter | none |
| `orvano.secrets.data_keys.stale` | gauge | none. Data keys not wrapped by the current master key, refreshed at startup and after each rewrap batch |

Logs: the startup lines and the rotation line above; a failed unprotect logs at `Warning` with the reason, scope, purpose and data key ID; a `MasterKeyMissing` logs at `Error`. Health bodies carry `status` only (spec 0002), so `/readyz` says nothing about rotation: the signals are the log line, the gauge and `GetStatusAsync`.

### Docs site

`concepts/secrets-encryption.mdx`: what is encrypted and what is hashed; the two layers of keys in plain words; making a key; keeping it in `.env` or a mounted file; backing it up apart from the database; rotating it, step by step, starting with stopping every `orvano` process; restoring an old backup; a lost key and the last resort (`DELETE FROM core.data_keys WHERE master_key_id = '<id>'`, after which those secrets must be entered again). The sample `generate-master-key.ts` prints base64 of 32 random bytes with `node:crypto`, for a machine without `openssl`.

### Critical test scenarios

Integration tests on real Postgres unless marked.

- `SecretProtectorTests`: round trip for a project and for the instance; two protects differ; the length rule; the size, purpose and context limits; a lone surrogate in a value and in a context; `default(SecretScope)` (unit for the pure parts). Verifies **AC-1**.
- `SecretProtectorTests`: another project, instance against project, another purpose, another or missing context, each flipped byte position class (version, key ID, nonce, body, tag), a short value; a changed byte in a `wrapped_key` row and a wrong version byte there. Verifies **AC-2**.
- `DataKeyTests`: first use makes one row and one audit row; 20 parallel first calls make one row; the key survives the caller's rollback; unprotect of an unknown key ID makes no row; a request with an `Idempotency-Key` whose handler protects and then fails is not marked committed; a first use with no actor set records `system`, one through the probe with `X-Test-Actor` records that actor. Verifies **AC-3**.
- `DataKeyTests`: the probe under `Orvano-Dry-Run` leaves no row and no audit row, and the same request reads its value back. Verifies **AC-4**.
- `SecretsStartupTests`: each bad setting of AC-5 stops startup, naming the setting, with the key text absent from the logs; `contract export --check` passes with no key. Verifies **AC-5**.
- `SecretsStartupTests`: protect under key A, start a second host on the same database with key B only: startup fails and the log names A's ID and the count; an empty database starts with B; a protect call before the readiness signal throws and leaves no row. Verifies **AC-6**.
- `MasterKeyRotationTests`: protect values in three projects and the instance under A; start with B current and A previous; drive `RunJobsOnceAsync`; every row has B's ID and `rewrapped_at`; one audit row per key; old values open; the probe store's bytes are unchanged; protect and unprotect succeed between batches (`Secrets:RewrapBatchSize` 1, using the `AfterBatch` hook); a job cancelled through `AfterBatch` after one batch, its row set back to `queued` with an expired lease, finishes on a new host after `ReapOnceAsync`; the finish log names A's ID; a host with B only starts and warns nothing; with one row's `wrapped_key` changed, every other row is rewrapped, the job finishes with the `Error` line and does not loop. Verifies **AC-7**.
- `DataKeyTests`: delete in a committed transaction, then `KeyNotFound` at once, another project still opens; a load that read the row while the delete was open, finishing after the commit, does not bring the key back into the cache; delete in a rolled back transaction changes nothing; delete with no key returns `false`; delete in a dry run leaves the row and a raw commit is refused. Verifies **AC-8**.
- `SecretValueTests` (unit): `ToString`, interpolation, a logger template, `JsonSerializer` write and read, a non string token, the empty string. The contract test reads the test host's OpenAPI and finds `type: string`, `format: password`, `writeOnly: true` on the probe's `value`. Verifies **AC-9**.
- `SecretLeakTests`: with `Debug` logs captured, run the probe (also with a body that fails validation), each crypto failure through a probe that lets the exception escape, the startup failures and a rotation; then search the logs, every response body, `core.audit_events`, `core.jobs` and `core.idempotency_keys` for the plaintext, each master key in base64 and in hex, and each data key in base64 and in hex. The escaped exception answers `500` `internal.error`. The body error for an empty secret is `invalid_type`. The stored `request_hash` equals the HMAC of the request under the derived key and differs from its plain SHA-256. Verifies **AC-10**.
- `SecretsAccessTests` and `SecretsAllowListTests` (architecture): the app login's rights; a project role is refused; the exempt list is exactly five; the scan catches a planted `core.data_keys` query and a planted `new AesGcm` outside the folder. Verifies **AC-11**.
- `DataKeyCacheTests`: count SQL commands with a warm cache (zero); with a `ManualClock`, an entry is gone after the TTL and its bytes are zero; an entry rented, then expired, keeps its bytes until it is returned and is zero after; 1,001 scopes leave 1,000 entries; TTL zero reads every time (unit tests on `DataKeyCache` for the lease rules). Verifies **AC-12**.
- `SecretsStartupTests` and `MasterKeyRotationTests`: a `MeterListener` sees each instrument; `GetStatusAsync` before, during and after a rotation. Verifies **AC-13**.
- `deploy/smoke-test.sh`, and a manual AppHost run: the stack with a key becomes healthy; without one it does not and the log names `Secrets:MasterKey`; `.env.example` carries no key value; the AppHost keeps its key across two runs. Verifies **AC-14**.
- The docs build and its sample check, and a read of the amended documents. Verifies **AC-15**.

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 12. Instance admin & console sign in | Nothing to encrypt: spec 0010 uses no Data Protection key ring. It still sets the actor that `data_key.created` records, through the `Identify` stage |
| 14. Projects & platforms | Calls `DeleteProjectKeyAsync` in the transaction that deletes a project, after every module has dropped that project's secrets. Nothing may protect for that project afterwards, or a new key appears |
| 19. SMTP & auth emails | Done by spec 0017: instance scope, a `SecretValue` request field, never returned; plus the project scope purpose `email.auth.variables` |
| 24. Google & Apple sign in | Project scope, one purpose per credential kind |
| 56. Function deployments & secrets | The project secrets table and endpoints, and how plaintext reaches the executor for one run |
| Webhooks | Signing secrets under the project scope |
| Operations (install script, health page, backups) | The install script makes `ORVANO_MASTER_KEY`; the health page shows `GetStatusAsync`; the backup docs say to keep the key apart from the dumps and for as long as they are kept |
| A KMS, data key rotation (deferred) | `MasterKeyring` is the seam for a KMS (wrap and unwrap by key ID). Each value names its data key, so several keys per scope need only a wider unique index |
| The security review | The threat model lines in *Follow up* |

## Build plan

Ordered as a tracer bullet: task 1 is one thin thread from an HTTP request to an encrypted value and back, and tasks 2 to 8 thicken one strand each.

1. The thread: `SecretsOptions` with `MasterKey` only, `MasterKeyring` (ID and wrapping key), the `AddDataKeys` migration and the wall test's exempt list, `SecretScope` (with its invalid default), the strict `UTF-8` encoding, a first `SecretValue` (with its converter), `SecretFormat`, `SecretProtector` with the readiness check, key creation on first use and no cache, `AddOrvanoSecrets` in the host, the AppHost dev key (prove the `ParameterDefault` and persistence here), the factory's random key, the secrets probe, and a round trip test through HTTP, satisfies **AC-1**, **AC-3**
2. Binding and failures: the purpose and context grammar, `SecretProtectionException` and its four reasons, *Unwrapping a row*, the tamper tests, the race test, the audit row and its actor rule, the idempotency test, the dry run throwaway key and its disposal, satisfies **AC-2**, **AC-3**, **AC-4**
3. Settings and startup: `MasterKeyMaterial`, the key file, the previous keys (setting and file), `SecretsOptionsValidator`, the core startup task in `AddOrvanoDatabase`, `SecretsStartup` with the wrong key check and its log lines, the readiness test, the contract mode check, satisfies **AC-5**, **AC-6**
4. Rotation: `SecretsJobs.Rewrap` and its enqueue and flush at startup, `Secrets:RewrapBatchSize`, the keyset walk, damaged rows and the final count, the `AfterBatch` hook, the audit rows, the finish log lines, the restart and killed job tests, satisfies **AC-7**
5. Delete and cache: `ISecretKeys.DeleteProjectKeyAsync` with its dry run mark, `DataKeyCache` with leases, TTL, size limit, zeroing and tombstones, satisfies **AC-8**, **AC-12**
6. Redaction: the rest of `SecretValue`, the contract schema rule and the regenerated contract check, the request hash HMAC in `IdempotencyMiddleware`, `SecretLeakTests`, satisfies **AC-9**, **AC-10**
7. Hardening and observability: `SecretsAccessTests`, `SecretsAllowListTests`, the `Orvano.Secrets` meter in service defaults, `GetStatusAsync`, satisfies **AC-11**, **AC-13**
8. Deploy, docs and close: Compose (with the commented file example), `.env.example`, the smoke test and the deploy README; the docs page and its sample; the amendments to specs 0002, 0005 and 0006 and to the design spec; every suite, satisfies **AC-14**, **AC-15**

## Consequences

**Positive**:
- A database dump, a backup or a SQL read no longer gives away a provider credential, an SMTP password or a project secret.
- SMTP, sign in providers, webhooks and function secrets each add a `bytea` column and two calls. None of them handles a key or a cipher.
- Rotating the master key rewrites one small row per project and no secret value, with no downtime.
- A wrong key is found at startup, loudly, with the ID of the key that is missing.
- Deleting a project can make its secrets unreadable for good.
- A secret that travels as a `SecretValue` cannot be logged or returned by a careless line.
- No new package and no new service to run.

**Negative / tradeoffs**:
- A lost master key means every stored secret is lost. That is the point of the design, and it makes the key a second thing to back up, apart from the database.
- The master key sits in `.env` or a file on the server. Anyone with root on the host, or who can read the container's settings, has everything. A KMS would change that and is deferred.
- An old backup needs the master key it was made under, so old keys must be kept as long as old dumps.
- We own a byte format and its tests. A mistake there is a security bug, which is why this feature runs at Beta with `/test`.
- `core.data_keys` sits outside the project wall, guarded by a source scan. That is weaker than the wall, and acceptable only because its rows are useless without the master key.
- Key housekeeping breaks the "every state change writes an outbox event" rule on purpose. Nobody can subscribe to a key being made or rewrapped; the audit log is the record.
- No data key rotation in v1. A leaked data key stays valid for its project until that feature exists.
- A rotation writes one audit row per project, so an instance with 10,000 projects gets 10,000 audit rows per rotation.
- A deleted project's key can stay in the memory of another `orvano` process for up to the cache TTL. With one process (v1) it is removed at once.
- A rotation needs every `orvano` process stopped first, and all of them must run with the same keyring. A process still on the old keyring after a rewrap fails its secrets with `MasterKeyMissing`.
- The idempotency request hash now depends on the master key, so a request retried with the same `Idempotency-Key` across a rotation answers as a mismatch.
- We own a small cache with leases and tombstones instead of using `MemoryCache`. It is more code to test, and it is what keeps a key from being zeroed or brought back at the wrong moment.
- A damaged key row stops its secrets from opening and keeps the old master key needed until someone deals with it by hand.
- A secret revealed as a string cannot be wiped from memory.
- `SecretValue` written as JSON gives `[redacted]` in silence. A response that was meant to carry a secret would be wrong, not loud. No v1 response returns a stored secret, and the contract marks the type write only.
- There is no way to see rotation progress except the log, the gauge and `GetStatusAsync`, until the operations feature shows it.

**Neutral**:
- A fifth table joins the wall test's exempt list.
- The AppHost gains its first secret parameter. A contributor who wipes their user secrets gets a new dev key and must reset the dev database.
- The first job kind outside the pipeline's own cleanup jobs.
- Features 12, 14, 19, 24 and 56 each have a line waiting in *Handed to later specs*.

## Follow-up

- [ ] For `/sync`: add to `server/AGENTS.md` the secrets rules (protect with `ISecretProtector` into a `bytea` column, take secrets in requests as `SecretValue`, one constant per purpose, never log a context, treat `KeyNotFound` as "set it again", only the `Secrets` folder names `core.data_keys` or uses `AesGcm`), the `Secrets:` settings, the key file row, and the gotcha that a wiped AppHost key needs a fresh dev database.
- [ ] For `/sync`: note in root `AGENTS.md` that data key housekeeping is the named exception to the outbox rule.
- [ ] Add to the threat model when the security review runs: "the master key is readable by anyone with root on the host", "a `SecretValue` that is revealed into a string and then logged", "write access to the database can destroy keys", and "an old backup plus an old master key opens old secrets".
