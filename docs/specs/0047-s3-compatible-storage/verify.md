# Verify: S3 compatible storage · spec 0047 · updated 2026-12-10 (run against the real `Orvano.Host` Release build on both backends)

_Steps derived from spec 0047 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): start Postgres 17 and a Versity S3 gateway (`versity/versitygw:v1.12.0 posix /tmp`, the image the tests use) in Docker, and make a bucket with `curl --aws-sigv4 "aws:amz:us-east-1:s3" --user <key>:<secret> -X PUT http://127.0.0.1:57070/<bucket>`. Run `dotnet server/src/Orvano.Host/bin/Release/net10.0/Orvano.Host.dll` with `ASPNETCORE_ENVIRONMENT=Production`, a fresh database per run, and the `Storage__*` variables exactly as `deploy/compose.yaml` passes them: every `Storage__S3__*` present, unset ones empty (`ForcePathStyle` empty included), `AllowHttp=false` (the gateway is on loopback). Claim the instance with the token from the logs, make a project, a bucket `docs` with rules read owner, create users, update owner, delete owner, and a server key with `auth.*` and `storage.*`; make users A and B and a session for each through `/v1/users`. Every step runs twice: once with `Storage__Backend=local`, once with `s3`.

## Both backends, the same answers

- [x] A uploads 3 MiB + 11 bytes in one request → `201`, `size` and `sha256` match; the download is the same bytes as an attachment → AC-1, AC-4, AC-5
- [x] B on A's file: download, read, sign and delete → `404` each → AC-4
- [x] A signs a link → it serves the bytes with no credential; one changed signature character → `4xx` → AC-4
- [x] A replaces the file with 500,000 new bytes → `200`, the download is the new bytes, the old signed link stops working → AC-4, AC-8
- [x] Resumable upload of 20 MiB + 7 bytes in 8 MiB chunks: the second chunk cut after 3 seconds at 1 MiB/s (a real dropped connection) → `HEAD` says 11,534,336, more than one chunk and less than two; nothing is in the bucket for it yet; the rest sent from there finishes as a file whose size, hash and download match, and its part is gone from local disk → AC-6
- [x] Traversal: `files/..%2f..%2f..%2fetc%2fpasswd/content`, `files/%2e%2e/content`, `files/fil_..%2f..%2fx/content`, `HEAD uploads/upl_%2e%2e` and `HEAD uploads/..%2f..%2fprojects` → `400` or `404`; an upload named `../../etc/passwd` → `400` → AC-11
- [x] A deletes the resumable file → `204`, then `404`; within seconds the running pipeline's `storage.delete_blobs` removes its bytes (2 blobs → 1, in the bucket on S3, on disk on local) → AC-8
- [x] Where the bytes live: on S3 the bucket holds `orvano-store.json` and the live blobs under `projects/<prj>/`, and `RootPath/projects` holds no file; on local the root holds them → AC-1, AC-9
- [x] Neither run logged an error or critical line (startup migration probes and the first readiness polls aside), and no log line holds the S3 secret → AC-12
- [x] Totals: local 38 of 38, S3 40 of 40 (S3 adds the three "where the bytes live" checks)

## Startup refusals

- [x] The local run's database (one file on disk) started with `Storage__Backend=s3` on an empty bucket → exit 1, critical "The bytes of this database's 1 newest files are not in the S3 bucket orvano-empty at http://127.0.0.1:57070 (Storage:S3:Bucket), and Storage:Backend is s3", with the move guide link and `Storage:AllowMissingFiles` → AC-10
- [x] The same with a wrong secret → about 20 probe attempts over 60 seconds at `Information`, then exit 1, critical "Orvano cannot use the S3 bucket … The S3 store answered put with HTTP 403 (SignatureDoesNotMatch). Check Storage:S3:ServiceUrl, …"; the wrong secret is nowhere in the log → AC-3, AC-12
- [x] `docker compose config` renders every `Storage__S3__*` empty and `Storage__Backend: local` by default, and passes the values when `.env` sets them → AC-13

## Found and fixed during this run

- Two log lines read badly: the sample refusal ended "(Storage:S3:Bucket) (Storage:Backend is s3)" and the probe retry ended ".; trying again". Both reworded in `StoreCheck`.

## Covered by the integration tests instead of by hand

- The 12 storage classes (trait `Storage=blobs`, 118 tests) pass with `ORVANO_TEST_STORAGE=s3`, and the CI job "Storage tests on S3" runs them on every .NET change → AC-4
- Multipart sends, ranged reads, a store missing an object, the metrics, MD5 instead of SHA-256, a tampered staged file refused by the store, prefix deletes in pages, the sweep and stale multipart uploads, bad settings, probe failures by cause: `S3StorageTests` → AC-2, AC-3, AC-5, AC-7, AC-8, AC-12, AC-14
- A failed send at the finish keeping the part and the offset one byte short, then the resend finishing: `S3StorageTests.A_resumable_upload_keeps_its_part_on_disk_until_the_finish_sends_it_and_survives_a_failed_send` → AC-6
- The marker written once, a second database refused, a foreign marker refused, the sample check on both backends and `AllowMissingFiles`, the grants on `recent_blobs` and `store_identity`: `StoreCheckTests`, `RecentBlobsAllowListTests`, `DatabaseStartupTests` → AC-9, AC-10
- The validator and the part size: `S3OptionsUnitTests` → AC-2
