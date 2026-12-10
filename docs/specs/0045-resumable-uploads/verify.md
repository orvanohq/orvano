# Verify: Resumable uploads · spec 0045 · updated 2026-12-10 (run against the Compose stack through Caddy, built from this branch)

_Steps derived from spec 0045 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): start the stack the way a self hoster does, through Caddy on `http://localhost` (`tools/alpha-gate/local.sh up` builds this checkout's images and starts them). Claim the instance, create a project `$P`, a bucket `videos` with `max_file_size` 100 MiB and rules read owner, create users, update owner, delete owner, a bucket `small` with `max_file_size` 1 MiB and `allowed_mime_types ["image/png"]` and the same rules, and a server key `$K` with `storage.read` and `storage.write`. Sign up two users, A and B, with the TypeScript SDK and keep their access tokens `$A` and `$B`. Every raw request below sends `Tus-Resumable: 1.0.0`, `Orvano-Project: $P` and a bearer.

## The SDKs, with a real dropped connection

- [x] TypeScript server client, `file.upload("videos", { file: <60 MiB + 7 bytes>, name: "big/clip.mp4" })` with a `fetch` that sends half of the third chunk's body as a stream and then breaks it (a real TCP cut mid body, through Caddy) → `HEAD` answers offset 20,971,520 (16 MiB plus the 4 MiB that arrived), the SDK sends from there, the file's `size` and `sha256` match the bytes, and the download matches too, as an attachment → AC-12, AC-20
- [x] The same run took about 1.2 seconds through Caddy with 8 MiB chunks; `onUploadCreated` gave `/v1/storage/videos/uploads/upl_…` → AC-19, AC-20
- [x] A signed in user's client in auto mode uploads 12 MiB → it goes over tus, `owner_id` is the user → AC-20
- [x] The SDK integration suites (TypeScript 19, Dart 22) each upload 12 MiB with a dropped second chunk against the SDK test server and resume → AC-20, AC-21

## The protocol by hand

- [x] Create with `Upload-Length: 1000` and a base64 `name` → `201`, `Location /v1/storage/videos/uploads/upl_…`, `Upload-Expires` a day ahead, `Tus-Resumable: 1.0.0` → AC-3, AC-10
- [x] With `$B`: `HEAD`, `PATCH`, `DELETE` and `GET` on A's upload → `404` each; with `$K` → `404` too (bound to its creator, not to the project) → AC-6
- [x] With no credential: create → refused, `HEAD` and `PATCH` → refused (found: a guest `HEAD` answered `500`; fixed, see below) → AC-5, AC-6
- [x] `PATCH` 400 bytes at offset 0 → `204`, `Upload-Offset: 400`; again at offset 0 → `409` `storage.upload_offset_mismatch`; `Content-Type: application/json` → `415`; no `Tus-Resumable` → `412` with `Tus-Version: 1.0.0` → AC-1, AC-7
- [x] 700 bytes at offset 400 of 1,000 → `413` and the upload kept at 400; the same 700 bytes at the stale offset 0 → `409`, not `413` (found: it answered `413`; fixed, see below) → AC-7
- [x] On `small`: `Upload-Length` 2 MiB → `413` at create; a 600 byte upload declared `image/png` whose bytes start `%PDF` → the first chunk (300 bytes) `204`, the second `415` once the first 512 bytes are in → AC-4, AC-7
- [x] `HEAD` on `..`, `upl_..`, `%2e%2e`, `upl_%2e%2e%2fx` and `..%2f..%2fprojects` → `400` or `404`; a create named `../../../etc/passwd` → `400` → AC-15
- [x] Cancel → `204`; `HEAD` then `404` → AC-13
- [x] CORS from a registered `web` origin: the preflight for `PATCH` allows `Tus-Resumable`, `Upload-Length`, `Upload-Metadata` and `Upload-Offset`; answers expose `Tus-Resumable`, `Tus-Version`, `Upload-Offset`, `Upload-Length`, `Upload-Expires` and `Orvano-File-Id` → AC-2, AC-19

## Another tus client

- [x] `tus-js-client` 4.3.1 in Node (installed in a scratch folder, not a repo dependency) with the docs' headers and `chunkSize` 4 MiB on 10 MiB + 5 bytes: aborted after the first chunk, `HEAD` says 4,194,304 of 10,485,765, a new `Upload` with `uploadUrl` resumes and finishes; the last answer's `Orvano-File-Id` names a file whose `sha256`, `size`, `mime_type` (`video/mp4` from `filetype`) and `name` (`tusjs/clip.mp4` from `filename`) match → AC-1, AC-23

## Found and fixed during this run

- A guest's `HEAD`, `GET`, `PATCH` or `DELETE` on an upload answered `500`: the binding read the tenant's actor, which a guest does not have. `UploadCreator.Of` now answers no creator for a guest, so every touch is `404`. Locked by `ResumableUploadSecurityTests.A_guest_cannot_start_an_upload_even_on_a_bucket_open_to_anyone`.
- A chunk sent again at a stale offset, longer than what the upload still missed, answered `413` (which every tus client treats as final) instead of `409`. The offset is now compared before the chunk's length; AC-7 is amended. Locked by `ResumableUploadSecurityTests.One_writer_at_a_time_…`.

## Covered by the integration tests instead of by hand

- Expiry and the trim, the lease and `423`, a lapsed lease taken over, racing last chunks making one file and one event, a dropped connection keeping exactly what arrived, the caps, the management twins, dry runs, the ignored `Idempotency-Key`, rules tightened between chunks, project and bucket deletes: `ResumableUploadTests`, `ResumableUploadExpiryTests`, `ResumableUploadSecurityTests`, `StorageCleanupTests` → AC-8 to AC-18
- One `storage.file.created` event and one audit row per finished upload, which is what the realtime `storage.{bucket}` channel delivers once: `ResumableUploadTests.A_file_sent_in_chunks_becomes_one_file_with_one_event_and_one_audit_row` and `Racing_last_chunks_make_one_file_with_one_event` → AC-17
