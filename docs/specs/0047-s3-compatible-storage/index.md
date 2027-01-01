# 0047. S3 compatible storage: a second blob store chosen by `Storage:Backend`, unfinished uploads kept in the local work folder, downloads streamed through Orvano, and a store marker that refuses the wrong store

**Date**: 2026-12-10
**Status**: Accepted

## Summary

You can now keep file bytes in any S3 compatible store (AWS S3, Cloudflare R2, Backblaze B2, MinIO, Garage, SeaweedFS and others) instead of the server's disk, by setting a few `Storage:S3:` values and `Storage:Backend` to `s3`. Nothing else changes for apps: the same rules, links, headers, checks and errors, because the S3 store plugs into the same blob store seam (the one internal interface every storage feature writes and reads bytes through). Uploads still land in a small local work folder first, where Orvano counts, hashes and checks them, then the exact same bytes go to S3; downloads stream through Orvano so every security header stays. A marker in the bucket ties it to its database, and a startup sample of the newest files checks their bytes are really there, so Orvano refuses to start against another instance's bucket or against a store that is missing its files, instead of quietly deleting or losing them.

## Requirements

**User stories**:
- As a self hoster, I want my files in S3 or R2 instead of on the server's disk, so that the disk can be small, the bytes survive the server, and I pay for storage by use.
- As an app developer, I want nothing to change in my app when the operator moves to S3, so that my uploads, downloads, links and rules keep working.
- As an operator, I want Orvano to refuse to start against the wrong bucket or a store missing its files, with a message naming the setting, so that a typo or a forgotten copy never deletes or hides data.
- As a contributor, I want the whole storage test suite to run against a real S3 server, so that both backends stay equal.

**Acceptance criteria**:
- **AC-1**: `Storage:Backend` takes `local` (the default) or `s3`. With `s3`, every file blob is written to, read from and deleted from the configured S3 bucket under the same key as on disk (`projects/<prj>/<bkt>/<xx>/<blob>`), and none is written under `Storage:RootPath/projects/` except unfinished upload parts (AC-6).
- **AC-2**: The `Storage:S3:` settings are checked at startup (`ValidateOnStart`) whenever `Backend` is `s3`: `Bucket` is required and a valid S3 bucket name; `ServiceUrl` is empty (AWS) or an absolute `https` URL with no path, query or credentials (`http` only on a loopback host or with `AllowHttp: true`); `Region` is required when `ServiceUrl` is empty; `AccessKeyId` and `SecretAccessKey` are both set or both empty (empty means the AWS default credential chain: environment, profile, container or instance role, web identity). Each error names the setting and never prints a key or secret. With `Backend: local` the `S3` section is ignored.
- **AC-3**: At startup with `s3`, Orvano proves the bucket works before it marks itself ready: the Storage module's database startup task (which runs inside the database bootstrap, under its advisory lock) first writes, reads back and deletes a small probe object under `orvano-probe/` (with its SHA-256 checksum when `Sha256Checksums` is on), retrying for up to 60 seconds, then stops the process (exit code 1, never the bootstrap's endless database retry) naming the endpoint, the bucket and the store's error code (`AccessDenied`, `NoSuchBucket`, a timeout), never a credential. (Amended 2026-12-31: the 60 seconds also end a request the store took and never answered; after them only the probe object's delete may take up to 5 seconds more.)
- **AC-4**: Every behaviour of specs 0041, 0043 and 0045 holds unchanged on S3: one request upload, replace, update, delete, list, download (with `Range`, `ETag` the SHA-256, `Last-Modified`, attachment, `nosniff`, sandbox CSP, cache headers), signed and public links through `file.serve`, bucket rules and the owner rule, isolation between users and projects, dry runs, idempotency, events, audit rows, realtime file events, bucket and project deletes, and the sweep. The existing storage and resumable upload test suites pass on both backends.
- **AC-5**: The size, SHA-256 and type checks run on the same bytes that are stored: a one request upload is staged in the local work folder (`RootPath/tmp/`) and checked there exactly as today, then that file is sent to S3 (before the metadata transaction, where today's move already happens, on the request's cancellation token) and the staged file removed. A single `PUT` (up to 100 MiB) carries the SHA-256 Orvano computed as its `x-amz-checksum-sha256` (or, with `Sha256Checksums: false`, a `Content-MD5` of the staged file), so the store refuses bytes that differ; a larger object goes as a multipart upload whose every part carries its `Content-MD5`. A refused or failed send answers `503` `storage.unavailable`, aborts any multipart upload it started and leaves no file row.
- **AC-6**: Resumable uploads (spec 0045) keep their unfinished parts in the local work folder (`RootPath/projects/<prj>/<bkt>/uploads/<upl>`) on both backends; offsets, the lease, cut back on resend and dropped connections work as today. The finish hashes the local part and sends it to S3 under the new file's key (AC-5) while it holds the upload's lease and before it opens its transaction (no store call ever runs inside an open database transaction), on the request's cancellation token. Then it takes the locks and runs the checks as today; on success it commits the file row and then removes the local part. On a refusal, a lost lease, a failed transaction or a cancelled send, Orvano deletes the S3 object and keeps the local part (a refusal then ends the upload as today), so the client can send the last chunk again. The local backend follows the same order: it moves the part before the transaction and moves it back on the same outcomes. (Amended 2026-12-31: a commit that fails with no answer from Postgres may have gone through, so neither backend undoes it unless the upload's row, read again, says it did not (spec 0045, AC-8); the sweep removes the file's bytes if no row names them, and the local part kept beside S3 is swept once the upload's row is gone.)
- **AC-7**: Downloads stream from S3 through Orvano; Orvano never redirects to the store or hands out a store URL. A `Range` request reads only the asked bytes from S3 (a ranged `GET`). An object the store says is missing answers `503` `storage.unavailable` as a missing local file does, and a store error (timeout, `5xx`, `AccessDenied`) answers the same `503` and logs the operation, the key and the store's error code.
- **AC-8**: Deletes reach S3: a file delete or replace deletes the object through `storage.delete_blobs`; a bucket or project delete removes every object under its prefix (listed in pages, deleted in batches of up to 1,000) and its local upload parts. The daily sweep lists S3 objects by prefix and deletes the ones no file row names that are older than an hour (by the store's `LastModified`), deletes the prefixes of projects that no longer exist, aborts multipart uploads under `projects/` started more than a day ago, and still clears stale local staged files and parts.
- **AC-9**: A store marker ties each S3 bucket to its database. The `storage` schema holds one store identity (a UUID made at the first startup). At startup with `s3`, after the probe, Orvano reads `orvano-store.json` at the bucket root: when it names another identity, Orvano stops naming `Storage:S3:Bucket` and saying the bucket belongs to another Orvano database; when it is missing, Orvano writes it with `If-None-Match: *` and reads it back, stopping if it then names another identity (a store that ignores `If-None-Match` is caught by the read back or at the next start). The local backend has no marker (a disk folder is not shared by mistake the way a bucket is). (Amended 2026-12-31: each store call of the marker check and of AC-10's sample check has 60 seconds, a fixed limit like the probe's; a store that does not answer one in that time stops startup naming what Orvano was doing, the bucket and `Timeout`. The limit is per call, so a slow store that answers each one still starts.)
- **AC-10**: At every start, on both backends (after the marker check on S3, before writing a missing marker), Orvano samples the five newest file rows across all projects; when there is at least one and none of their blobs is in the configured store, it stops with a message saying the files' bytes are not in this store, naming `Storage:Backend` and the bucket or `RootPath`, and pointing at the move guide. `Storage:AllowMissingFiles: true` skips this sample check only (for an operator who knows the bytes are gone), never the marker check. Test hosts set it by default, because they reuse databases across hosts with fresh folders and buckets; the marker and sample tests turn it off.
- **AC-11**: Keys reach S3 only through `BlobKey`, `UploadKey` and `BucketPrefix`, checked against their grammar before every call; a listed key that does not parse is skipped, never read or deleted (except inside a deleted project's own prefix). No request text reaches a key. Orvano never sets an ACL or a bucket policy; it needs only object read, write, delete, list and multipart rights.
- **AC-12**: No credential reaches a log, a metric, a problem body or a validation error: the AWS SDK's own logging stays off, store errors are logged by operation, key, HTTP status and the store's error code only (never the exception's message), and a `ServiceUrl` is never echoed in a validation error (it may hold user info).
- **AC-13**: The Compose file passes the backend and the `S3` settings from `.env` (`ORVANO_STORAGE_BACKEND`, `ORVANO_S3_*`), empty by default; a docs page tells self hosters how to point Orvano at S3, R2, B2 or their own S3 server, the least rights the key needs, the lifecycle rule for abandoned multipart uploads, what stays on local disk, backups, and how to move existing files between backends.
- **AC-14**: The meter `Orvano.Storage` adds `orvano.storage.s3.requests` (counter, tags `operation` and `outcome`: `ok`, `not_found`, `error`) and `orvano.storage.s3.duration` (histogram in seconds, tag `operation`).

## Decision

**Chosen option**: Option 1: an S3 blob store on the AWS SDK behind the existing `IBlobStore` seam, with staging and unfinished uploads in the local work folder and downloads streamed through Orvano.

Add `S3BlobStore` (AWSSDK.S3) beside `LocalBlobStore`, chosen once at startup by `Storage:Backend`; it delegates staging and partial upload methods to a `LocalBlobStore` over the same `RootPath` and sends committed blobs to S3.

**Implementation skills**: `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `docker-compose-patterns` (`.claude/skills/docker-compose-patterns/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0045, Decision ("the S3 store (45) maps them to a multipart upload") and Follow-up "S3 multipart for partial blobs" | Not done that way: unfinished parts stay in the local work folder on both backends; the finish sends the whole file (AC-6). Mark the follow-up done by this spec |
| Spec 0041, *Handed to later specs* row 45 | Done: `Storage:Backend` chooses the store |
| `docs/design/spec.md`, the `minio (optional)` Compose service | No S3 server ships in Compose; Orvano points at a store you run or rent (rationale) |
| `deploy/AGENTS.md` ("No MinIO in v1") | Still true; add the `ORVANO_S3_*` settings |
| `server/AGENTS.md`, the Storage row and the `Storage:` settings line | `S3BlobStore`, `StoreCheck`, the new settings, the test switch |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `Directory.Packages.props` | `AWSSDK.S3` 4.1.4.3 (Apache 2.0) |
| `server/src/Modules/Orvano.Modules.Storage/Blobs/S3BlobStore.cs` | The S3 store: commits, reads, deletes, lists; delegates staging and parts to a `LocalBlobStore` |
| `Blobs/S3ReadStream.cs` | A read only, seekable stream over one object: the first read `GET`s the whole object, a seek closes it and the next read sends a ranged `GET` from the new position |
| `Blobs/S3Client.cs` | Builds the one `AmazonS3Client` from `S3Options` (path style, region, checksum mode `WHEN_REQUIRED`, timeouts), and the request meter wrapper |
| `Blobs/StoreCheck.cs` | The Storage module's database startup task: the probe (AC-3, S3 only), the marker (AC-9, S3 only) and the sample check (AC-10, both backends); store failures become one plain `InvalidOperationException` with no inner exception, so the bootstrap stops instead of retrying it as a database outage |
| `Blobs/IBlobStore.cs` | Adds `ProbeAsync`, `ReadMarkerAsync`, `TryWriteMarkerAsync` (create only; the local store answers that it keeps no marker) and `ExistsAsync(BlobKey)`; `CommitUploadAsync` takes the `BlobDigest` (for the checksum) and may copy, the caller removing the part after its commit |
| `Blobs/LocalBlobStore.cs` | `ExistsAsync`; no probe (the existing `StorageRootCheck` covers the folder) and no marker; `StagedPath` for the S3 store |
| `Uploads/UploadFinish.cs` | The send moves before the transaction (AC-6); every non success after it calls `UncommitUploadAsync`; after the commit, `DeleteUploadAsync` (a no op on disk, where the part was moved; removes the local part on S3), failures logged and left to the trim |
| `Cleanup/StorageCleanup.cs` | Also: `DeleteBlobsJob` logs a `BlobStoreUnavailableException` before it retries |
| `StorageOptions.cs` | `Backend`, `AllowMissingFiles`, `S3Options` and their validation |
| `StorageModule.cs` | Picks the store; `startupTask`, `functions: [recent_blobs]` and `appendOnlyTables: [store_identity]` on `AddOrvanoDbContext` |
| `StorageMetrics.cs` | The two S3 meters |
| `Persistence/` | `storage.store_identity` and `storage.recent_blobs` in a regenerated `InitialStorage` |
| `deploy/compose.yaml`, `deploy/.env.example`, `deploy/AGENTS.md` | The passed settings, commented |
| `website/src/content/docs/docs/storage/s3.mdx`, `website/astro.config.mjs` | The page "Store files in S3" in the Storage group |
| `server/tests/Orvano.IntegrationTests/Support/S3TestServer.cs`, `OrvanoAppFactory.cs`, `StorageTestSupport.cs` | The shared Versity gateway container, a fresh bucket per factory, `ORVANO_TEST_STORAGE=s3`, backend aware `Blobs()` and blob planting helpers |
| `server/tests/Orvano.IntegrationTests/S3StorageTests.cs`, `StoreCheckTests.cs` | S3 only tests: settings, probe, checksums, multipart, ranged reads, prefix deletes in pages, the sweep's aborts, markers, secrets never logged; the sample check on both backends |
| `server/tests/Orvano.ArchitectureTests/RecentBlobsAllowListTests.cs` | Only `Blobs/StoreCheck.cs` and `Persistence/` name `recent_blobs` or `store_identity` |
| `server/tests/Orvano.UnitTests/` | `StorageOptionsValidator` cases for `Backend` and `S3` |
| `.github/workflows/ci.yml`, `.github/scripts/ci-changes.sh` | A job "Storage tests on S3" that runs the storage classes with `ORVANO_TEST_STORAGE=s3` when `dotnet` runs |

### Data model

```
storage.store_identity              one row, no project wall (instance wide, no project_id)
  singleton    boolean      PK DEFAULT true CHECK (singleton)
  id           uuid         NOT NULL (random, made once)
  created_at   timestamptz  NOT NULL

storage.recent_blobs(max_rows integer)
  RETURNS TABLE (project_id uuid, bucket_id uuid, blob_id uuid)
  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog
  SELECT project_id, bucket_id, blob_id FROM storage.files ORDER BY created_at DESC, id DESC LIMIT least(max_rows, 20)
  REVOKE ALL FROM PUBLIC; EXECUTE granted to the app login through AddOrvanoDbContext(functions:)
```

The app login gets `SELECT, INSERT` on `storage.store_identity` through `appendOnlyTables` (never update or delete); the table has no `project_id`, so the project wall does not apply (as with the pipeline tables). `recent_blobs` is passed as `functions:` (EXECUTE for the app login, revoked from `PUBLIC` in the migration), is the only cross project read of `storage.files` outside a project's wall, returns IDs only, and only `StoreCheck` calls it (`RecentBlobsAllowListTests`). The identity row is inserted with `ON CONFLICT DO NOTHING` and read back, under the bootstrap's advisory lock.

**The marker object** (`orvano-store.json`, at the bucket root or `RootPath`):

```json
{ "orvano_store": 1, "id": "<store identity uuid>", "created_at": "<iso 8601>" }
```

### Flows

**Startup**: options validated → `StorageRootCheck` (the local work folder, both backends) → the database bootstrap → the Storage startup task, `StoreCheck`: (`s3`) the probe with retries for 60 seconds → (`s3`) ensure the identity row, read the marker, stop if it names another identity → (both, unless `AllowMissingFiles`) sample `recent_blobs(5)` and `ExistsAsync` each; if at least one row and none exists, stop → (`s3`, marker missing) write it create only, read it back, stop if it names another identity. Each store call after the probe has 60 seconds of its own. `contract export` clears configuration and runs no database bootstrap and no hosted service or startup validator, so none of this runs there.

**`IBlobStore` on S3, method by method**:

| Method | S3 behaviour |
|---|---|
| `StageAsync`, `DiscardAsync`, `AppendAsync`, `ReadHeadAsync`, `HashAsync`, `DeleteUploadAsync`, `ListUploadsAsync` | Delegated to the inner `LocalBlobStore` over `RootPath` (unchanged) |
| `CommitAsync(staged, key)` | Send the staged file (single `PUT` or multipart, AC-5), then delete the staged file |
| `CommitUploadAsync(upload, file, digest)` | Send the local part under the file key; keep the part (never a move) |
| `UncommitUploadAsync(file, upload)` | `DeleteObject` on the file key only; the part stays |
| `OpenReadAsync(key)` | `HeadObject` for the length (`404` answers `null`), then an `S3ReadStream` that sends its first `GET` only on the first read, ranged from the current position; a `304` or a range answer never reads the whole object |
| `ExistsAsync(key)` | `HeadObject`: `200` true, `404`/`NoSuchKey`/`NotFound` false, anything else (including `403`) throws |
| `DeleteAsync(key)` | `DeleteObject`; `204` and `404` are both done |
| `DeletePrefixAsync(prefix)` | List under `prefix/` in pages, `DeleteObjects` in batches of 1,000 (the SDK adds `Content-MD5`), throw when a `200` carries per key errors; abort open multipart uploads under the prefix; then delete the local folder (parts), so a retried job sees both |
| `ListProjectsAsync` | `ListObjectsV2` under `projects/` with delimiter `/`, united with the local `projects/*` folders (a deleted project with only local parts is still swept), deduplicated, grammar checked |
| `ListAsync(project)` | `ListObjectsV2` under `project/`, keys parsed with `BlobKey.TryParse`, others skipped; written time is `LastModified` |
| `DeleteStaleStagedAsync(cutoff)` | The local stale files, plus `ListMultipartUploads` under `projects/` and an abort of each started before the cutoff |
| `ProbeAsync` | `PUT`, `GET` and `DELETE` of `orvano-probe/<uuid>` |
| `ReadMarkerAsync`, `TryWriteMarkerAsync` | `GET` of `orvano-store.json` (`404` is none); `PUT` with `If-None-Match: *` (`412` answers false) |

**Errors on S3**: every call goes through one wrapper that times it for the meter, answers a `404` as not found where the method expects it, rethrows `OperationCanceledException` when the caller's token is cancelled, and wraps `AmazonServiceException`, `AmazonClientException`, `HttpRequestException`, `IOException`, `TimeoutException` and a `TaskCanceledException` that is not the caller's into `BlobStoreUnavailableException` (answered as `503` `storage.unavailable` by the existing catches), logging the operation, key, status and error code. Compensating deletes (after a failed transaction or a refusal) run on `CancellationToken.None`; if one fails too, the sweep removes the object after an hour, as it does an orphan on disk today.

**Dry runs** skip every send, delete and probe as today (`changes.DryRun.Active` before `PlaceAsync` and the finish's send) and record the same key text; the startup checks never run inside a request.

**One request upload on S3**: `StageAsync` (local, unchanged) → checks → `CommitAsync`: a single `PUT` with the checksum (size ≤ 100 MiB) or multipart (part size the larger of 64 MiB and the size divided by 10,000, rounded up to a MiB; parts sent one after another, each with its `Content-MD5`; any failure aborts the multipart upload) → delete the staged file → the transaction → on failure, `CleanUpAsync` deletes the object as today.

**Resumable finish on S3**: `HashAsync` (local part) → checks on locked rows → `CommitUploadAsync` sends the part under the file key (keeps the part) → the transaction commits → `DeleteUploadAsync` removes the local part. A failed transaction calls `UncommitUploadAsync`, which deletes the object and leaves the part.

**Download on S3**: `OpenReadAsync` sends `GET` (whole object) and answers a stream with `Length` from `Content-Length`, or `null` on `404`/`NoSuchKey`. ASP.NET's range handling seeks; the stream closes the open response and sends `GET` with `Range: bytes=<pos>-` on its next read.

### API surface

No endpoint, event, error code or contract change. Existing errors cover every new failure: `503` `storage.unavailable` for a store that refuses, times out or misses an object.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Any S3 call | endpoint, region, path style, bucket | `Storage:S3:ServiceUrl`, `Region` (default `us-east-1` as the signing region when `ServiceUrl` is set), `ForcePathStyle` (default true when `ServiceUrl` is set, false for AWS), `Bucket` |
| Any S3 call | credentials | `Storage:S3:AccessKeyId` and `SecretAccessKey`, else the AWS SDK default chain |
| Object key | key | `BlobKey.Path` / `BucketPrefix.Path` (typed IDs only) |
| Single `PUT` | `x-amz-checksum-sha256` | `StagedBlob.Sha256` or `BlobDigest.Sha256`, already computed on the staged bytes |
| Single `PUT` without SHA-256 checksums, each multipart part | `Content-MD5` | computed by reading the staged file (or that part of it) just before the send |
| Choice single or multipart | size | `StagedBlob.Size` / `BlobDigest.Size` against 100 MiB |
| Multipart part size | bytes | max(64 MiB, ceil(size / 10,000) rounded up to a whole MiB) |
| Download length | `Content-Length` | the first `GET`'s response |
| Sweep age | written time | the object's `LastModified` from `ListObjectsV2` |
| Stale multipart cutoff | started time | `ListMultipartUploads`' `Initiated`, older than one day (`SweepJob.StagedAge`) |
| Marker identity | id | `storage.store_identity.id` |
| Sample check | blobs | `storage.recent_blobs(5)` |
| S3 meters | operation | the store method's own fixed name (`put`, `multipart`, `get`, `head`, `delete`, `delete_batch`, `list`, `list_multipart`, `abort_multipart`, `marker`) |

### Key invariants

- File bytes on S3 are exactly the bytes Orvano counted, hashed and sniffed; the store verifies a checksum Orvano supplied on every `PUT` and every part.
- A key is never written twice: every commit writes a fresh `BlobKey` (UUIDv7); only the marker uses a create only write.
- Downloads never leave Orvano's header path (`DownloadHeaders.Apply`); no store URL reaches a client.
- An unfinished upload's bytes stay on local disk until its finish; a finished file's bytes live only in the store.
- Orvano never deletes anything outside `projects/` and its own marker and probe keys, and never starts against a store whose marker names another database.

### Security model

- Same access model as specs 0043 and 0045: every decision still comes from `StorageAccess` before any store call; the store sees only Orvano's own credential.
- The bucket stays private: Orvano sets no ACL and needs no public access; the docs tell operators to block public access and give a least rights policy (`s3:GetObject`, `s3:PutObject`, `s3:DeleteObject`, `s3:ListBucket`, `s3:ListBucketMultipartUploads`, `s3:AbortMultipartUpload`, `s3:ListMultipartUploadParts` on that one bucket).
- Transport: `https` by default; `http` only on loopback or with `AllowHttp` (a private network the operator vouches for).
- Credentials come from configuration or the environment, are bound only into the SDK's credential object and never logged (AC-12).
- Traversal: keys come only from typed IDs and are grammar checked (AC-11); the S3 key space has no `..` meaning, and listed keys are parsed before any action.

### Configuration required

`Storage:` (in `StorageOptions`, checked at startup):

| Setting | Values | Default | Compose |
|---|---|---|---|
| `Backend` | `local`, `s3` | `local` | `ORVANO_STORAGE_BACKEND` |
| `AllowMissingFiles` | bool | `false` | none (set by hand for a recovery) |
| `S3:ServiceUrl` | empty or absolute URL | empty (AWS) | `ORVANO_S3_ENDPOINT` |
| `S3:Region` | region name | empty; required without `ServiceUrl` | `ORVANO_S3_REGION` |
| `S3:Bucket` | S3 bucket name | required with `s3` | `ORVANO_S3_BUCKET` |
| `S3:AccessKeyId`, `S3:SecretAccessKey` | strings, both or neither | empty (default chain) | `ORVANO_S3_ACCESS_KEY_ID`, `ORVANO_S3_SECRET_ACCESS_KEY` |
| `S3:ForcePathStyle` | `bool?`; empty binds as not set | true with `ServiceUrl`, else false | `ORVANO_S3_FORCE_PATH_STYLE` (passed empty by default) |
| `S3:AllowHttp` | bool | `false` | `ORVANO_S3_ALLOW_HTTP` (`${...:-false}`) |
| `S3:Sha256Checksums` | bool | `true` | `ORVANO_S3_SHA256_CHECKSUMS` (`${...:-true}`) |

`Storage:RootPath` stays required on both backends: on S3 it holds only staged writes (`tmp/`) and unfinished upload parts, so it needs room for the uploads in flight (at most `Storage:Uploads:MaxPendingBytesPerProject` per project plus one request upload per concurrent request). The SDK timeout is 10 minutes per request and its standard retry mode keeps three retries; neither is a setting. The startup checks end sooner: the probe after 60 seconds (AC-3), and each call after it after 60 seconds (AC-9).

Tests: `ORVANO_TEST_STORAGE=s3` makes every `OrvanoAppFactory` that sets no `Storage:Backend` use the shared test S3 server with a fresh bucket; every test host sets `Storage:AllowMissingFiles: true` unless the test sets it.

### Observability

`orvano.storage.s3.requests` and `orvano.storage.s3.duration` (AC-14). Logs: a store error per failed call (warning: operation, key, HTTP status, error code), the probe's attempts (information) and failure (critical), the marker written (information), a refused start (critical, naming the setting), a part left after a finish (warning, upload ID). No readiness check calls S3: a store outage shows as `503` `storage.unavailable` on file calls and in the meters, and the API stays up.

### Critical test scenarios

- The existing storage classes (`Storage*Tests`, `ResumableUpload*Tests`, `RealtimeStorage*Tests`, marked with the trait `Storage=blobs`) run once per backend: in the main suite on disk, and in the S3 CI job with `ORVANO_TEST_STORAGE=s3`. Helpers that read or plant blobs (`Blobs()`, orphans and strays) go through the S3 client on S3; tests that age a blob on disk keep doing so on disk and advance the sweep's `TimeProvider` by two hours on S3 (the store sets `LastModified`); a test that is about the disk folder itself (`StorageRootCheck`, the root's entries) says so and runs on disk only, verifies **AC-1**, **AC-4**, **AC-6**, **AC-7**, **AC-8**
- Isolation on S3: user B cannot read, sign, download or change A's private file; a guest gets `404`; another project's key gets `404`; hostile names and IDs never reach a key, verifies **AC-4**, **AC-11**
- Checksums: the stored object's bytes equal the upload; a `PUT` whose checksum differs is refused and answers `503` with no row; a 130 MiB upload goes multipart and matches; a failed part aborts its multipart upload, verifies **AC-5**
- Resumable on S3: a dropped connection mid chunk resumes from `HEAD` and the SHA-256 matches; the local part is gone after the finish; a finish whose transaction fails leaves no object and keeps the part, verifies **AC-6**
- Ranged and missing reads: `Range: bytes=10-19` answers `206` with those bytes; an object deleted behind Orvano's back answers `503`, verifies **AC-7**
- Deletes and sweep: a bucket with more than 1,000 objects (with a small page size set by the test) is emptied; an orphan object older than an hour (by the test's clock) is swept, a young one kept; a stale multipart upload is aborted, verifies **AC-8**
- Settings: each bad `Storage:S3:` value stops startup naming its setting and never the secret; `local` ignores a broken `S3` section, verifies **AC-2**, **AC-12**
- Probe: a wrong secret, a missing bucket and an unreachable endpoint each stop startup with exit code 1 naming the bucket and the error code (not a database retry loop), and the secret appears in no log line, verifies **AC-3**, **AC-12**
- Markers: a second database against the same bucket refuses to start; a database with files against an empty bucket refuses (and starts with `AllowMissingFiles`); a fresh pair writes the marker once; on disk, a database with files and an empty `RootPath` refuses, verifies **AC-9**, **AC-10**
- Resumable finish order: the send happens before the transaction; a refusal at the finish (a tightened allow list) leaves no object; a finish whose transaction fails leaves no object and a part the client can finish, verifies **AC-6**
- Meters record S3 calls with their outcome, verifies **AC-14**
- Compose config renders with the new variables empty and set; the docs build and sidebar test include the page, verifies **AC-13**

## Build plan

1. The thread: `AWSSDK.S3`, `S3Options` and validation, `S3BlobStore` commit, read (`S3ReadStream`) and delete, the store choice in `StorageModule`, `S3TestServer` with a fresh bucket per factory and `ORVANO_TEST_STORAGE`, one upload and download round trip on S3, satisfies **AC-1**, **AC-2**, **AC-4**, **AC-7**
2. Same bytes: checksums on single `PUT`, multipart with part MD5s and abort on failure, the `503` mapping, satisfies **AC-5**, **AC-7**
3. Resumable: parts delegated to the local store, the finish's send, keep and remove, the failed transaction path, satisfies **AC-6**
4. Deletes and sweep: prefix deletes in pages and batches with local parts, listing for the sweep, stale multipart aborts, satisfies **AC-8**, **AC-11**
5. Startup safety: `storage.store_identity` and `recent_blobs` in a regenerated `InitialStorage`, `StoreCheck` (probe, marker, sample), `AllowMissingFiles` and its test host default, the allow list test, re pinned grants, satisfies **AC-3**, **AC-9**, **AC-10**, **AC-12**
6. Meters and logs, satisfies **AC-12**, **AC-14**
7. The storage suite on both backends: backend aware helpers, the trait on the storage classes, the S3 CI job and its `ci-changes.sh` entry, the S3 only tests, re pinned lists (grants, functions), satisfies **AC-4**
8. Close: Compose and `.env.example`, `deploy/AGENTS.md`, the docs page and sidebar, verify both backends against the real app, satisfies **AC-13**

## Consequences

**Positive**:
- Self hosters can keep bytes off the server, in any S3 compatible store, by configuration alone, with the same app behaviour.
- The bytes Orvano checked are the bytes the store keeps, proven by a checksum the store verifies.
- A wrong bucket, a shared bucket or a forgotten copy stops startup instead of hiding files or letting the sweep delete another instance's data.

**Negative / tradeoffs**:
- Every download passes through Orvano, so bandwidth is paid twice (store to Orvano, Orvano to client) and the server's network carries all file traffic. A CDN or presigned redirects come later (deferred).
- Orvano still needs a local work folder sized for uploads in flight, and the finish of a large resumable upload reads the part twice (hash, then send) and waits for the send.
- One schema change (a table and a function) before v1.0 means a regenerated `InitialStorage` and recreated dev databases.
- Moving files between backends is a manual copy (the key layout is the same, so `rclone` or `aws s3 sync` of `projects/` is enough), not a command.
- Large objects go up one part at a time; a 5 GiB file sends 80 parts in sequence.
- A store without `x-amz-checksum-sha256` support needs `Sha256Checksums: false`, which costs one extra read of each single `PUT`'s file for its MD5.

**Neutral**:
- Nightly backups (later feature) cover the database only when files live in S3; the store's own durability and versioning take over for the bytes.
- Image transforms (46) cache on local disk either way.

## Migration plan

**Strategy**: no data migration; configuration chooses the store.
**Phases**:
1. This release: existing instances stay on `local`; every start now runs the sample check, which passes while their bytes are on disk. Dev and test databases are recreated for the regenerated `InitialStorage` (pre v1.0 rule).
2. An operator who wants S3 stops Orvano, copies `RootPath/projects/` (without `*/uploads/` parts, which are not carried over) to the bucket root with `rclone copy` or `aws s3 sync`, sets `ORVANO_STORAGE_BACKEND=s3` and the `ORVANO_S3_*` values, and starts it. The sample check proves the copy before Orvano serves, then the marker is written.
**Rollback**: set `Storage:Backend` back to `local` while the local copy still exists; files uploaded in between exist only in the bucket and must be copied back the same way.
**Risks**: unfinished resumable uploads do not survive a move (clients start them over); a partial copy that happens to hold the five newest files passes the sample check, so the docs say to compare object counts.

## Follow-up

- [ ] Presigned downloads or a CDN in front of the store, if bandwidth through Orvano becomes the bottleneck (deferred: CDN).
- [ ] An `orvano storage move` command that copies `projects/` between backends and rewrites the marker (no feature yet).
- [ ] Parallel multipart parts for very large files, if measurements show the sequential send is too slow.
