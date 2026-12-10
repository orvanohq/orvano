# 0047. S3 compatible storage: rationale

## Context

Feature 45 (`docs/scope/storage.md`) asks for a second place to keep file bytes: any S3 compatible store instead of the server's disk, through configuration alone, with the same behaviour. The design spec locks storage as "local disk or S3" and lists AWS S3, Cloudflare R2 and MinIO; spec 0001 names "Local disk by default, with an S3 API adapter". Specs 0041 and 0045 already built the seam for it: every byte goes through the internal `IBlobStore`, keys are built only from typed IDs (`BlobKey`, `UploadKey`, `BucketPrefix`), and the sweep, deletes, downloads and resumable uploads call nothing else.

The forces are mostly about keeping promises the earlier specs made. Spec 0041 promises that the size, SHA-256 and type checks run while the bytes stream, and that a refused upload never lands beside real files. Spec 0043 promises that a file's bytes leave only through `DownloadHeaders` (attachment, `nosniff`, a sandbox CSP), that private files need a check or a signed link that only replace, delete, expiry or a master key rotation voids, and that `file.serve` is the only link server. Spec 0045 promises tus with any chunk size, cut back of unrecorded bytes on a resend, and a dropped connection that keeps what arrived. S3 itself has different shapes: objects are written whole, multipart parts must be at least 5 MiB (except the last) and cannot be cut back, a single `PUT` tops out at 5 GiB, and stores that call themselves S3 compatible disagree on the newer checksum headers (the AWS SDK v4 sends CRC checksums by default, which several stores reject).

Orvano v1 is one process per instance (scale out is deferred, spec 0001), runs on a small server, and its sweep deletes any project prefix whose project the database does not know. That last point matters more with S3 than with disk: a bucket is easy to share by mistake (two instances, staging and production, a restored database), and a sweep against another instance's bucket would delete its files. Switching backends without copying the bytes would make every file answer `503` with nothing to say why.

The testing force: the whole storage suite must run against a real S3 server in a container. MinIO, the usual answer, archived its repository in April 2026 and stopped publishing community images in late 2025, so it gets no fixes; LocalStack needs an auth token since March 2026.

## Options considered

### Option 1: S3 blob store with a local work folder, downloads streamed through Orvano (chosen)

`S3BlobStore` implements `IBlobStore` on the AWS SDK. Staging (`tmp/`) and unfinished upload parts stay on local disk through a `LocalBlobStore` over `RootPath`; a commit sends the checked file to S3 (single `PUT` with the SHA-256 as its checksum up to 100 MiB, multipart with part MD5s above). Downloads stream from S3 through Orvano's existing headers, with ranged `GET`s for `Range`.

**Pros**:
- Every promise of 0041, 0043 and 0045 holds with no change to their code paths: the checks run on the local file, tus keeps any chunk size and cut back, headers and links stay Orvano's.
- The store verifies a checksum Orvano computed on the checked bytes.
- Small: one class plus a stream, one client, no new protocol.

**Cons**:
- A local work folder is still needed, sized for uploads in flight.
- Downloads cost Orvano's bandwidth; the finish of a large resumable upload waits for the send.
- Ties unfinished uploads to the one process's disk (fine while scale out is deferred).

### Option 2: tus parts as S3 multipart uploads, uploads streamed straight to S3

Map each tus upload to an S3 multipart upload (as spec 0045 guessed); buffer chunk tails under 5 MiB as small objects (the tusd `s3store` design); stream one request uploads straight into S3 under a staging key and copy on commit.

**Pros**:
- No local disk at all; would survive scale out.
- No second read of a large file at the finish.

**Cons**:
- Parts cannot be cut back, so a resend after a lost answer (spec 0045, AC-7, AC-15) needs extra bookkeeping of which part holds which bytes, and the database offset and the store can disagree after a crash.
- The SHA-256 and the sniff need their own pass over S3 objects, or a running hash state persisted between chunks.
- A copy on commit above 5 GiB is itself a multipart copy; many more S3 calls per upload and many more failure modes, for a scale out that is deferred.

### Option 3: presigned URLs for downloads (and uploads)

Keep option 1's writes but redirect downloads to a short lived presigned `GET`, with `response-content-disposition` and `response-content-type` overrides.

**Pros**:
- Bytes go from the store to the client directly; Orvano's bandwidth stays free.

**Cons**:
- The store cannot add `Content-Security-Policy`, `X-Content-Type-Options`, `Cross-Origin-Resource-Policy` or `Referrer-Policy`, which spec 0043 requires on every file download; not every compatible store honours the overrides.
- Signed links would carry two signatures with two expiries, and spec 0043's voiding (replace, delete, rotation) would no longer hold for a URL already handed out.
- Exposes the store's address and puts the store's CORS and egress in every app's path. A good later step behind a CDN, not now.

### Option 4: a FUSE mount or an external gateway, keep `LocalBlobStore`

Mount the bucket as a folder (`s3fs`, `rclone mount`, `mountpoint-s3`) and leave Orvano unchanged.

**Pros**:
- No code.

**Cons**:
- Rename, flush and `SetLength` (which the local store and tus rely on) are slow, emulated or unsupported; errors surface as odd IO exceptions; an extra moving part on the host that the Compose stack cannot ship.

## Rationale

Option 1 keeps every earlier promise by construction. The checks of specs 0041 and 0045 already run on a local file, so sending that same file and letting the store verify the SHA-256 Orvano computed is the most direct way to guarantee "the same bytes" (the parent requirement), and it needs no change to `FileChanges` or the tus code beyond removing the part after a finish. Option 2 is the right design for a horizontally scaled deployment, but spec 0001 defers scale out, and its cost lands exactly on the hardest promises of spec 0045 (cut back and resend). Option 3 cannot meet spec 0043's header rules, and option 4 moves the risk into a tool Orvano does not control.

Streaming downloads through Orvano costs bandwidth but is what makes the claim "the same behaviour" true: the same headers, the same `Range` handling, the same `503` for missing bytes, the same link semantics. A CDN is already deferred in the scope; presigned redirects belong with it.

The store marker answers the switching question with "refused, and documented". Documentation alone does not stop the dangerous case: a second database pointed at a used bucket would have its daily sweep delete every project prefix it does not know. A random identity in the database and the same identity in the bucket make that impossible to miss, cost one small object, and also catch a typo in the bucket name. The sample check catches the opposite mistake (files in the database, bytes elsewhere) on either backend, and has an explicit escape for an operator who knows the bytes are gone. The marker is for S3 only (a disk folder is not shared by mistake the way a bucket is); the sample check runs on both backends. Both run once at startup, as the Storage module's database startup task under the bootstrap's advisory lock, after a probe that proves the bucket answers.

The client is the AWS SDK (`AWSSDK.S3` 4.1.4.3, Apache 2.0, weekly releases): the most used and best tested S3 client for .NET, and every compatible store tests against its behaviour. The MinIO .NET SDK (7.0.0, Apache 2.0, last released November 2025) is heavier and tied to a server that is no longer maintained. The SDK v4's default CRC checksums break several compatible stores, so the client runs with `RequestChecksumCalculation` and `ResponseChecksumValidation` set to `WHEN_REQUIRED`, and Orvano supplies its own SHA-256 (or MD5) explicitly. A spike against the Versity gateway confirmed: `x-amz-checksum-sha256` on a single `PUT` (a wrong one answers `BadDigest`), multipart parts with `Content-MD5` from a file position (`FilePath` plus `FilePosition`; an `InputStream` ignores `FilePosition`), ranged `GET`, `ListObjectsV2` with a delimiter, batch deletes, `If-None-Match: *` on a small `PUT` (`412` when the key exists), and a non seekable stream being refused (Orvano always sends a local file).

No S3 server joins the Compose file. Running one on the same server keeps the bytes on the same disk, adds a container to upgrade and back up, and buys nothing over the local backend; self hosters who want S3 point at a store they rent (S3, R2, B2) or run elsewhere (Garage, SeaweedFS). The docs show how.

Tests run against the Versity gateway (`versity/versitygw`, Apache 2.0, a 37 MiB image that starts in about a second, actively released) through Testcontainers' generic container; a test only dependency, never shipped. SeaweedFS (Apache 2.0) was the runner up: more complete, but a 284 MiB image and slower to start.

## Checksum and multipart sizes

A single `PUT` covers files up to 100 MiB (the default `Storage:MaxUploadSize`), so every one request upload is one call with a full SHA-256 check. Above that, multipart with parts of at least 64 MiB keeps the number of calls low and stays under S3's 10,000 part limit up to `Storage:MaxFileSize`'s ceiling of 1 TiB (parts grow to the size divided by 10,000). Part MD5s are the one checksum every compatible store verifies on parts; the SDK's own per part SHA-256 failed against the spike store.

## References

**Project sources**:
- `docs/design/spec.md`, the storage row and the Compose services table
- Spec 0001 (local disk with an S3 adapter; scale out deferred), spec 0041 (`IBlobStore`, `BlobKey`, the sweep), spec 0043 (download headers, signed links), spec 0045 (tus, parts, cut back, the finish)
- `server/AGENTS.md` (one baseline migration per schema, `ValidateOnStart`, startup tasks under the advisory lock, function grants through `AddOrvanoDbContext`)
- The installed `testcontainers-dotnet` and `docker-compose-patterns` skills

**Practices & standards**:
- Content integrity by store verified checksums (`x-amz-checksum-sha256`, `Content-MD5`)
- Least privilege credentials scoped to one bucket; private buckets with public access blocked
- Fail fast at startup on wrong configuration, with the setting named and secrets never echoed

## Cross check

A read only review on another model (2026-12-10) found no simpler design but several gaps, all applied: the resumable finish now sends before its transaction (no store call inside an open database transaction) and deletes the object on every non success; the marker is S3 only and test hosts allow missing files by default (they reuse databases with fresh folders and buckets); the probe moved into the startup task and its failures stop the process instead of looking like a database outage; every `IBlobStore` method's S3 behaviour, the exception mapping, `ExistsAsync`'s `403` rule, the grants (`appendOnlyTables`, `functions`), the `bool?` binding of empty Compose values, the dry run path and the sweep tests' clock are now named in the spec.
