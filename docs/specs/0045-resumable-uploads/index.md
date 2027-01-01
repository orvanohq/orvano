# 0045. Resumable uploads: tus 1.0.0 (creation, termination, expiration) on both storage route sets, partial bytes under the bucket's folder, one leased writer per upload, and SDKs that choose the mode and resume

**Date**: 2026-12-10
**Status**: Accepted

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): `orvano storage cp` sends a file above 10 MiB over tus in 8 MiB chunks, resumes from `HEAD` after a dropped connection, and reads the finished file with `bucket_upload.get`.

> Amended 2027-01-01: on a user client, every tus request of one upload goes out as the user who started it (AC-20, spec 0019 AC-10).
>
> Amended 2027-01-01: in the Dart SDK one upload stays with the user who started it (AC-21).

## Summary

Big files now upload in pieces over tus (an open protocol for resumable uploads: create an upload, send chunks at a stated offset, ask how far it got, carry on). If the connection drops, the client asks Orvano how many bytes arrived and sends only the rest. Every check the one request upload makes (the bucket's rules and the key's scopes, the size and type limits, the name and metadata rules, the owner rule) runs when the upload is created, again on every chunk, and again when the last byte arrives, and the finished upload becomes an ordinary file: same SHA-256, same download headers, one `storage.file.created` event with its audit row. The TypeScript, Dart and Flutter SDKs use tus on their own for files above 10 MiB and resume after a dropped connection without the app doing anything.

## Requirements

**User stories**:
- As an app user on a train, I want my 2 GB video upload to continue where it stopped when the signal comes back, so that I never start over.
- As an app developer, I want to call the same `file.upload` for a 3 KB avatar and a 3 GB video, so that the SDK picks one request or chunks for me.
- As an app developer, I want any standard tus client (such as `tus-js-client` or Uppy) to work against Orvano with my user's token, so that I can use the tools I know.
- As an operator, I want abandoned uploads removed with their bytes, and no caller able to fill the disk with half finished uploads, so that storage stays bounded.
- As an app user, I want no other user able to add to, finish, cancel or even see my unfinished upload, so that nobody can slip bytes into my file.

**Acceptance criteria**:
- **AC-1**: Tus 1.0.0 core plus the `creation`, `termination` and `expiration` extensions, on two route sets like the file endpoints (spec 0041, AC-6): `client` routes under `/v1/storage/{bucket}/uploads` (`.AllowsGuests()` only so a guest gets the clear `403` of AC-5, scope `storage.write`, names `upload.*`) and `management` twins under `/v1/storage/buckets/{bucket}/uploads` (developer, `.AllowsAgents(storage.write)`, names `bucket_upload.*`), one handler per action: `upload.create` (`POST`), `upload.head` (`HEAD .../{upload_id}`), `upload.append` (`PATCH .../{upload_id}`), `upload.cancel` (`DELETE .../{upload_id}`), and the JSON read `upload.get` (`GET .../{upload_id}`, scope `storage.write`, viewer on the twin). Every tus request (create, head, append, cancel) must send `Tus-Resumable: 1.0.0`; a missing or other value answers `412` `storage.tus_version_unsupported` with `Tus-Version: 1.0.0`. The pipeline's own stages run first (a missing or refused credential `401`, a role, scope or project refusal `403` or `404`, the rate limit `429`), then the tus header, then the request's header shapes, then the checks each AC lists in its order. Every tus answer, errors included, carries `Tus-Resumable: 1.0.0`. A `HEAD` answer has no body (HTTP), so a `HEAD` refusal is its status alone; clients act on the status. Standard clients read `404` on `HEAD` as "start a new upload" (`tus-js-client` does with a stored fingerprint); Orvano never answers `410`. `upload.get` needs no tus header. Not supported, and documented: `OPTIONS` discovery, `creation-defer-length`, `creation-with-upload`, `checksum` and `concatenation` (a tus client must not depend on them; `tus-js-client` and Uppy do not by default).
- **AC-2**: The tus operations carry a new endpoint mark `.Tus()`, which the contract exports as `x-orvano-tus: true` and which lets `EndpointConventionChecker` accept `HEAD` on that endpoint alone (every other endpoint keeps `GET`, `POST`, `PATCH`, `DELETE`). `Orvano.SdkGen` skips `x-orvano-tus` operations as it skips `x-orvano-websocket` and `x-orvano-url`; `upload.get` and `bucket_upload.get` are generated normally. The contract describes each tus operation's headers (request and response) and statuses, `contract export --check` passes, and `ContractCases` has one real call per operation (10).
- **AC-3**: Create: `POST .../uploads` with `Upload-Length` (required, 1 to 19 digits, no sign, no leading zero except `0` itself) and `Upload-Metadata` (optional, tus form: comma separated `key base64value` pairs, keys `^[A-Za-z0-9_.-]{1,64}$`, values standard base64, at most 32 KiB in all, no key twice, sent as one header line; a repeated `Upload-Metadata` header answers `400` `storage.upload_invalid`). Read keys: `name`, else `filename`, is the file's name (spec 0041's name rules, AC-10); `filetype`, else `type`, the declared content type; `metadata`, a JSON object (spec 0041's metadata rules); `owner_id`, a `usr_` ID. Other keys are ignored (Uppy sends `relativePath`), a key with no value is an empty string, and a value that is not valid base64 or not UTF-8 answers `400` `storage.upload_invalid`. A missing or bad `Upload-Length` (including a value past the largest 64 bit integer), an `Upload-Defer-Length`, or a body (`Content-Length` above 0 or any `Transfer-Encoding`) answers `400` `storage.upload_invalid`. A bad name, metadata or owner answers `400` `request.validation_failed` naming the key as the field (`name`, `metadata`, `owner_id`), as in spec 0041, AC-7; no name at all is `required` on `name`. On success it inserts the upload row and answers `201` with `Location` (the upload's path on the route set that was called), `Upload-Offset: 0`, `Upload-Expires` (RFC 9110 date) and the `ResumableUpload` JSON body. `Upload-Length: 0` finishes at once (AC-8) and answers `201` with the finished upload.
- **AC-4**: Size and type at create: `Upload-Length` above the file limit (the smallest of the bucket's `max_file_size` and `Storage:MaxFileSize`; `Storage:MaxUploadSize` is the one request limit and does not apply) answers `413` `storage.file_too_large` naming the limit and its setting. A declared type that is well formed, not `application/octet-stream`, and not allowed by a non empty `allowed_mime_types` answers `415` `storage.mime_type_not_allowed` (a declared type can still lose to the sniffed one later, AC-7 and AC-8). Nothing is written on a refusal.
- **AC-5**: Access at create, in this order after the bucket lookup (spec 0043, AC-5): a bucket closed to the caller answers `404` `storage.bucket_not_found`; a guest answers `403` `storage.permission_denied` with the detail "a resumable upload needs a caller it can be bound to (a user, a key, an agent or a member); a guest uploads in one request"; `CanEver(create)` false answers `403`; then after the metadata the final owner follows `OwnerFor` (spec 0043, AC-6: a user's upload is the user's, an agent's without `admin` has none, a bypass caller's, such as a developer's on the twin or a server key's, is the `owner_id` key or none, any user as spec 0043 allows them; another owner answers `403`) and `CanCreate(caller, bucket, owner)` false answers `403`. The owner, name, declared type and metadata are fixed at create and stored on the row.
- **AC-6**: Binding: the row stores its creator, the request's actor type and ID from `ITenantContext` (`user` and the user ID, `api_key` and the key ID, `agent` and the agent token ID, `account` and the account ID). Every later request on the upload (head, append, cancel, get) finds it only in the request's project, in the path's bucket, on its route set's surface or the other (surfaces are not stored), and only when the request's actor type and ID equal the stored creator; anything else, including a malformed or unknown `upload_id`, another bucket's upload, an expired one (AC-10) and one whose project or bucket was deleted, answers `404` `storage.upload_not_found` with the same body, so another caller learns nothing (to a standard client this `404` means start over, which is all it may do). A second session or a refreshed token of the same user, or a CLI login of the same account, is the same creator. No request reads an upload's partial bytes back: there is no download of an unfinished upload.
- **AC-7**: Append: `PATCH .../{upload_id}`. Header shapes first: `Content-Type: application/offset+octet-stream` (else `415` `storage.upload_media_type`) and `Upload-Offset` (required, same digit rules as `Upload-Length`, else `400` `storage.upload_invalid`). Then, before reading a byte of the body (so an `Expect: 100-continue` client is refused before it sends): the binding (AC-6); the bucket as it is now (gone or closed: `404` `storage.bucket_not_found`), `CanCreate(caller, bucket, stored owner)` (else `403` `storage.permission_denied`, the upload kept); the stored length against the bucket's current file limit (above: `413` and the upload deleted); a finished upload (AC-9); the expiry (an append that starts before `expires_at` runs to its end); `Upload-Offset` equal to the stored offset (else `409` `storage.upload_offset_mismatch` with the stored `Upload-Offset` header); a `Content-Length` above the bytes still missing (`413` `storage.file_too_large`, the upload kept); and the lease (AC-11, else `423` `storage.upload_busy` with `Retry-After: 1`). The offset is compared before the lease, so a wrong offset answers `409` even while another append holds the lease; tests pin both orders. The offset is also compared before the `Content-Length`, so a chunk sent again after its answer was lost learns `409` and asks `HEAD`, never a final `413` (amended during `/test`: a live run found the old order answering `413` to a resent chunk). Then the body streams onto the partial blob, counted; at the first byte past the missing count it stops, the blob is cut back to the offset the request started at, and the answer is `413` `storage.file_too_large` (the upload kept at its old offset). A body that ends normally answers `204` with the new `Upload-Offset` and `Upload-Expires`. When the stored offset first reaches the sniff length (512 bytes, or the whole length when smaller), the first bytes are read back and the type is decided with spec 0041's rules (`MimeTypes.Decide` on those bytes and the declared type); not allowed by the bucket as it is now answers `415` `storage.mime_type_not_allowed` in place of the `204` and deletes the upload. Rules and limits are read once per append, before its body, so a change made while one chunk streams applies from the next append (or at the finish, which reads them again on locked rows); this is accepted and documented. A `PATCH` with an empty body at the right offset answers `204` and changes nothing but the expiry.
- **AC-8**: Finish: the append that brings the offset to `Upload-Length` (or a create with length `0`) finishes the upload in the same request, before its answer. It first records the offset as `Upload-Length` minus 1 (AC-12). Still holding the lease, and renewing it every 20 seconds as an append does, it reads the whole partial blob once to count its size and compute its SHA-256 and first bytes (the bytes at rest are what is hashed; about a second per GiB on an SSD, and the SDKs allow for it in the last chunk's timeout, AC-20), decides the type (spec 0041, AC-9), then in one storage transaction: `IProjectDirectory.HoldAsync`, the bucket row `FOR SHARE` (gone or closed: `404` `storage.bucket_not_found`), `CanCreate(caller, held bucket, stored owner)` (else `403`), the length against the held bucket's file limit (`413`), the type against its allow list (`415`), the upload row `FOR UPDATE` (still receiving and leased by this request, else `423`); then it inserts the file row (spec 0041's `FileRecord` with a new blob ID), writes `storage.file.created` and its audit row exactly as the one request upload does (same payload, same `AuditDiff`, the guest rule never applies), marks the upload finished with the file's ID, moves the partial blob to the file's blob key, and commits through the outbox commit path. A refusal in that sequence (`403`, `404`, `413`, `415`) deletes the upload and its bytes and answers the refusal. Any other failure (database, disk) answers `503` `storage.unavailable` or the platform error, moves the blob back if it was moved, and leaves the upload receiving at one byte short of its length (AC-12), so the client sends the last byte again. (Amended 2026-12-31: a commit that fails with no answer from Postgres may have gone through, so the blob is moved back only once the upload's row, read again under its lock, says it did not. When the database cannot be asked, the bytes stay: `HEAD` then tells the client which, at the full length the upload is finished; one byte short, the last byte is sent again, which on S3 finishes and on disk answers `404`, since the part was moved (AC-12), so the client starts over.) The finished `204` carries `Upload-Offset` equal to the length, `Upload-Expires` and `Orvano-File-Id`.
- **AC-9**: A finished upload stays readable to its creator until it expires: `HEAD` answers its length as the offset plus `Upload-Expires` and `Orvano-File-Id`; `upload.get` answers `ResumableUpload` with `file` set to the stored file (`StoredFile`) as the one request upload's `201` would, whatever the read rule says (the creator just wrote it), or `file: null` when the file was deleted since; every append answers `409` `storage.upload_finished` with `Upload-Offset` equal to the length and `Orvano-File-Id`, whatever its offset and body (a retried last chunk whose answer was lost lands here: `tus-js-client` retries a `409` with a `HEAD`, reads the full offset and succeeds; the Orvano SDKs read `upload.get`); cancel answers `409` `storage.upload_finished` (the file is deleted with `file.delete`, under its own rules). Finishing writes exactly one `storage.file.created`, so the realtime `storage.{bucket}` channel sees a finished upload once, however many times the last chunk is retried.
- **AC-10**: Expiration: an upload expires `Storage:Uploads:IdleLifetime` (default 24 hours) after its create or its last append that moved its offset, but never later than `Storage:Uploads:MaxLifetime` (default 7 days) after its create; a finish sets it to `IdleLifetime` after the finish. Every create, append and head answer carries `Upload-Expires`. An expired upload answers `404` `storage.upload_not_found` at once, before the trim removes it. The job `storage.uploads.trim` (every 15 minutes) deletes, per project under `HoldAsync`, rows past `expires_at` whose lease is free or lapsed, and their partial blobs after the commit; the daily `storage.sweep` also deletes partial blobs older than 1 day that no row names. A test shows an abandoned upload's row and bytes are gone after the trim.
- **AC-11**: One writer per upload: an append claims a lease on the row in one statement (`lease_id` a new UUID, `lease_until` now plus 60 seconds, only where the row is receiving, its offset equals `Upload-Offset` and the lease is free or lapsed), renews it every 20 seconds while the body streams, and releases it when it ends. A second append (or a cancel) while the lease is held answers `423` `storage.upload_busy` and touches nothing. A renewal that fails (the database is unreachable, or the row no longer names this lease) stops the writer: it stops reading the body, answers `503` `storage.unavailable` if the client is still there, and moves no offset. The trim deletes only rows whose lease is free or lapsed, so a stalled writer whose lease lapsed may find its row and blob gone; its writes go to an unlinked file and its row updates match nothing. Writes to the partial blob go through a file handle opened without sharing, and every row update after the claim names the lease, so a writer whose lease lapsed (a stalled process) can no longer move the offset. The lease is decided by the application clock (`TimeProvider`), so tests can lapse it.
- **AC-12**: A dropped connection keeps what arrived: when an append's body ends early (the client went away, Kestrel's minimum data rate cut it, the request was aborted), the bytes already written are flushed to disk and the stored offset becomes the written count, at most `Upload-Length` minus 1 (an upload reports its full length only once it is a file), and the lease is released; this runs with no request cancellation, and the handler catches the early end (`BadHttpRequestException`, `IOException`, `OperationCanceledException` from the request abort) and writes no answer to a client that is gone. The stored offset is the truth: an append first cuts the partial blob back to the stored offset, so bytes written but never recorded (a crash) are dropped and sent again. An append that finds the partial blob shorter than the stored offset (a crash after the finish moved it and before the commit) deletes the upload and answers `404`, so the client starts over; the orphan file blob is left to the sweep (spec 0041, AC-15). A test cuts a connection halfway through a chunk, asks `HEAD`, and finishes from the offset it answered, and the file's SHA-256 equals the original's.
- **AC-13**: Cancel: `DELETE .../{upload_id}` (termination) with the binding of AC-6 deletes the row in a storage transaction that queues the partial blob's delete (`storage.delete_blobs`, now also taking upload keys), answers `204`, and a later request on it answers `404`. A leased upload answers `423`. No event, no audit row (AC-17).
- **AC-14**: Limits on open uploads: a create counts the receiving uploads of the same creator in the project (`Storage:Uploads:MaxPerCaller`, default 20) and of the project (`Storage:Uploads:MaxPerProject`, default 1,000) under the project's storage advisory lock, and the sum of the declared lengths of the project's receiving uploads plus this one against `Storage:Uploads:MaxPendingBytesPerProject` (default 100 GiB), and at any limit answers `409` `storage.upload_limit_reached` naming it. Finished uploads do not count. The disk itself is not measured: a full disk answers `503` `storage.unavailable` at the append that hits it.
- **AC-15**: Where bytes live: the partial blob of an upload is `<RootPath>/projects/<project id>/<bucket id>/uploads/<upload id as 32 hex digits>`, built only from typed IDs by `UploadKey` (a grammar checked key like `BlobKey`, which `LocalBlobStore` also checks resolves inside `RootPath`), created mode 600 in a folder of mode 700. `IBlobStore` gains `AppendAsync(UploadKey, long fromOffset, Stream, long maxBytes)` (cuts the blob to `fromOffset`, appends up to `maxBytes`, flushes to disk, answers the written count and whether it stopped over the limit; an early end of the source answers what was written), `ReadHeadAsync(UploadKey, int count)`, `HashAsync(UploadKey)` (size, SHA-256 and head in one read), `CommitUploadAsync(UploadKey, BlobKey)` and `UncommitUploadAsync(BlobKey, UploadKey)` (a rename, never overwriting) and `DeleteUploadAsync(UploadKey)`. Deleting a bucket's prefix (spec 0041, AC-5) and a project's folder (AC-18) remove its partial blobs. No name, metadata or header text reaches a path; tests send upload IDs such as `../x`, `upl_../../`, `%2e%2e` and file names with traversal in `Upload-Metadata`, and find each refused or stored as text, with nothing written outside the bucket's folder.
- **AC-16**: `Idempotency-Key` and `Orvano-Dry-Run`: the tus create, append and cancel carry `.IgnoresIdempotencyKey()` (the header is accepted and ignored; tus is its own retry safety: an append is keyed by its offset, a repeated cancel answers `404`, a repeated create makes a second upload that expires unused). `Orvano-Dry-Run: true` on create runs every check of AC-3 to AC-5 and AC-14, answers in spec 0006's dry run shape (`200` `DryRunResult` whose `status` is `201` and whose `result` is the `ResumableUpload` it would make, with an ID that is never stored), records the upload folder it would write to with `RecordFile`, and writes nothing; on append it runs every check before the body (AC-7, a `Content-Length` is required, else `400` `storage.upload_invalid`), reads no byte (a chunked dry run body has no length and is refused with that `400`), answers `DryRunResult` with `status` `204`, sets `Upload-Offset` to the offset it would reach and `Connection: close`, and changes nothing; on cancel it runs every check, records the blob it would delete and changes nothing. A dry run only agent token can therefore only dry run.
- **AC-17**: Events and outbox: the upload rows are working state with no event and no audit row, a new named outbox exception: rows of `storage.uploads` written by the create and every append (offset, expiry, lease), deleted by a cancel, a refusal, or the trim. The only event is the finish's `storage.file.created` (AC-8) with its audit row, in the finish's transaction. Every test host's audit coverage check passes.
- **AC-18**: Project and bucket deletes: `storage.uploads.bucket_id` references the bucket `ON DELETE CASCADE`, so deleting a bucket deletes its uploads with its files and its prefix job removes their bytes; `storage.forget_project` deletes the project's upload rows with its other rows. An upload whose bucket or project is gone answers `404` (AC-6).
- **AC-19**: The shipped Caddy needs no change and the docs say why: `reverse_proxy` streams request bodies (no `request_body` limit, no request buffering) and sets no body read timeout, Kestrel's per request body limit is raised by the handler to the bytes still missing, and Kestrel's minimum data rate (240 bytes per second after 5 seconds) cuts stalled senders, which AC-12 turns into a resumable stop. CORS lets browsers use tus on `client` routes: the allowed request headers gain `Tus-Resumable`, `Upload-Length`, `Upload-Metadata` and `Upload-Offset` (`Content-Type` is already allowed, which covers `application/offset+octet-stream`), and the exposed response headers gain `Tus-Resumable`, `Tus-Version`, `Upload-Offset`, `Upload-Length`, `Upload-Expires` and `Orvano-File-Id` (`Location` and `Retry-After` are already exposed). `PATCH` and `DELETE` are already allowed methods and `HEAD` needs no preflight. Tus requests count in the caller's ordinary rate limit tier, one per request; a chunk is one request. The live verify uploads a file above 50 MiB through the Compose stack's Caddy and resumes it after a dropped connection.
- **AC-20**: TypeScript SDK: `file.upload` on `createClient` and the server client, and `bucket_file.upload` on `@orvano/management`, keep their generated signature and answer (`StoredFile`) and gain hand written options `resumable` (`"auto"` default, `"always"`, `"never"`), `chunkSize` (default 8 MiB, 256 KiB to 100 MiB), `onProgress({ sent, total })`, `onUploadCreated(uploadUrl)` and `uploadUrl` (continue an upload made earlier, for example after a page reload). A `uploadUrl` is used only when it is the same route set and bucket path as the call and its `HEAD` answers an `Upload-Length` equal to the file's size; a `404`, another length or another path starts a new upload instead (an app that picked another file of the same size is its own concern, and the docs say to keep one `uploadUrl` per file). In `"auto"` it uses tus when the file is larger than 10 MiB (10,485,760 bytes) and the caller is not a guest (a user client with no session uploads in one request), and never with `dryRun` (a dry run always uses one request). Over tus it creates the upload with the form's `name`, `metadata` and `owner_id` and the file's name and type in `Upload-Metadata`, sends `Blob.slice` chunks, and on a network error, a timeout, a `5xx` other than `501`, `409` `storage.upload_offset_mismatch`, `423` or `429` (honouring `Retry-After` up to the transport's cap) asks `HEAD` and continues from its offset (a `409` `storage.upload_finished`, or a `HEAD` offset equal to the length, goes straight to `upload.get`; a `404` on `HEAD` starts the upload again from its first byte, once), waiting 0, 1, 3, 5, 10 and 20 seconds between attempts (the attempts start over after any progress), so a dropped connection resumes with no app code; other `4xx` answers throw `OrvanoError` as today. The first request, the create or the `HEAD` of a kept `uploadUrl`, is sent again after the same failures and waits (amended 2027-01-01). After the last chunk it reads `upload.get` (or `bucket_upload.get`) and answers its `file`. A chunk attempt may take the client's `timeout` or the chunk's size at 32 KiB per second, whichever is longer; the last chunk adds the file's size at 50 MiB per second for the finish's hash. The tus requests go through a core only sender built from the same settings, credential and `401` recovery as the transport (`create-transport.ts`), not through the `Transport` seam, which stays as spec 0015 defines it. An `AbortSignal` stops the upload and leaves it on the server for `uploadUrl` until it expires. All the tus requests of one upload go out as the user who started it: once another user is signed in, the upload throws the failure it was retrying, or `OrvanoError` `sdk.user_changed` when there was none.
- **AC-21**: Dart SDK and Flutter: `file.upload` on `Orvano` and `OrvanoServer` (and the management twin where the Dart SDK has it) picks the mode the same way (same threshold, options as named parameters, same retry rule, `upload.get` at the end). `OrvanoUpload` gains `OrvanoUpload.ranged({required length, required fileName, contentType, required Stream<List<int>> Function(int start, int end) read})`; bytes and ranged uploads resume from any offset; a stream upload goes over tus by holding one chunk in memory at a time, so it resumes within the chunk that was cut. `orvano_flutter` adds `OrvanoUploadFile.fromFile(File)` (on `dart:io` platforms) built on `File.openRead(start, end)`. A dropped connection resumes with no app code. One upload stays with the user who started it (spec 0020, AC-12): when another user, or none, is signed in, no further request goes out and the call throws the failure it was recovering from, or `OrvanoUserChangedException` (`sdk.user_changed`) between two chunks. The first request (the create, or the `HEAD` of a kept `uploadUrl`) is sent again after the same failures and waits as a chunk, and a stream's source is canceled once its last byte is read or the upload ends.
- **AC-22**: Both SDKs' unit tests cover the mode choice, chunking, the retry and resume rules against a fake transport (offsets, `409`, `423`, a cut chunk), and their integration tests upload a file above the threshold through the shared SDK test server and check its SHA-256, size and type, plus one forced resume. `generate --check` passes.
- **AC-23**: Docs: `/docs/storage/resumable-uploads/` after Permissions (when the SDKs switch to tus, the threshold and options, resuming after a reload with `uploadUrl`, using `tus-js-client` or Uppy directly with the headers they need, the extensions supported and not, expiry and limits, the `404`, `409`, `412`, `413`, `415` and `423` answers, Caddy and other proxies) with a compiled TypeScript sample (`resumable-upload.ts`: a signed in user uploads a large `Blob` with `onProgress`) and a compiled Dart sample; `/docs/storage/buckets-files/` points to it for files above the one request limit; the sidebar test is updated.

## Decision

**Chosen option**: Option 1: Orvano's own tus 1.0.0 server inside the Storage module's file endpoints, with partial bytes behind `IBlobStore` under the bucket's folder, a lease on the upload row for one writer, the finish reusing the one request upload's checks and transaction, and hand written tus clients in the SDKs behind the generated `file.upload`.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `caddy-reverse-proxy` (`.claude/skills/caddy-reverse-proxy/`) · `dart-add-unit-test` (`dart-lang/skills`, `.claude/skills/dart-add-unit-test/`)

Calls made here (each with its runner up):
- **Our own tus server, not `tusdotnet`.** The protocol's core is four small requests; what is hard is Orvano's own: rules on every chunk, the creator binding, the outbox finish, the problem bodies, the blob store seam that S3 (45) plugs into. `tusdotnet` owns its own store and pipeline, so every one of those would be a hook around it. Runner up: `tusdotnet` with a custom store, which still leaves the finish and the checks outside its flow.
- **Extensions: creation, termination, expiration.** `creation-with-upload`, `defer-length`, `checksum` and `concatenation` add paths no SDK needs (the finished file's SHA-256 already proves the bytes). `OPTIONS` discovery is left out: the tus core says a client may use it, no common client needs it, and the API allows no `OPTIONS` endpoint (CORS preflights stay with stage 5a). Runner up: `checksum` per chunk, which costs a hash per chunk on both sides.
- **Two route sets like the files**, so users and keys use `client` and the console (48), the CLI (67) and agents use `management`, with one handler. Runner up: `client` only, which leaves the console a gap to fill later.
- **Bound to the creator by actor type and ID**, read from `ITenantContext`, never from the request. Other callers, a different credential kind of the same person, and guests get `404` or never get an upload. Runner up: the upload URL as a bearer capability (tusd's model), which turns a leaked URL into write access.
- **Guests may not use resumable uploads.** A guest has nothing to bind to; the one request upload (up to `Storage:MaxUploadSize`) still works for them, and the SDKs choose it for a client with no session. Runner up: a secret upload token in a custom header, which stock tus clients would need configuring for.
- **Partial bytes under the bucket's folder** (`.../<bkt>/uploads/<upl>`), so bucket and project deletes already remove them and the S3 store (45) maps them to a multipart upload (changed by [spec 0047](../0047-s3-compatible-storage/index.md): the parts stay on local disk on both backends). Runner up: `tmp/`, which no delete job reaches.
- **The row's offset is the truth, and the hash is computed at the finish by reading the blob once.** .NET cannot save a SHA-256 state between requests, and a hash of the bytes at rest is the stronger proof. For a 5 GiB file this read takes seconds on the last request. Runner up: hashing chunk by chunk in process memory, which breaks on a restart or a second replica.
- **A lease column, not a held database lock**, so no connection is held while bytes stream (spec 0041's rule), a crashed writer frees the upload within 60 seconds, and `423` tells tus clients to retry (`tus-js-client` retries `423` and `409`). Runner up: a row lock held for the whole append.
- **An upload never reports its full length until it is a file**, so a client that lost the finish's answer sends the last byte again instead of believing a file exists that does not. Runner up: report the full offset and finish on the next `HEAD`, a read with side effects.
- **The finish moves the blob inside the transaction**, after the row, event and audit writes and before the commit, so the file row never names missing bytes and a failed commit moves the bytes back for a retry. Runner up: move first as the one request upload does, which loses the whole upload on a database blip.
- **No idempotency key, full dry run on create and cancel, a body free dry run on append.** The tus offset rule already makes every request safe to repeat, and the request hash cannot cover header carried values. Runner up: hash `Upload-Length` and `Upload-Metadata` into the key, which still cannot replay a `PATCH` body.
- **No event or audit row until the finish**, a named outbox exception for the working rows, like `auth.oauth_flows`: a file that is never finished never existed for subscribers, webhooks or the audit log. Runner up: `storage.upload.created`, which tells realtime about bytes nobody may read.
- **SDKs: hand written tus behind the generated `file.upload`**, no `tus-js-client` dependency (the SDKs have none today), at 10 MiB and 8 MiB chunks: small files keep one fast request; a large one loses at most one chunk to a drop. Runner up: a separate `uploadResumable` method, which makes every app pick the mode.
- **No CLI and no console work**: `orvano storage cp` is feature 67 and the console's storage page is still a stub (feature 48); both will call `bucket_file.upload`, which already picks the mode in `@orvano/management`.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Root `AGENTS.md`, outbox exceptions | spec 0045 adds the `storage.uploads` working rows (written by the create and every append, deleted by a cancel, a refusal at an append or the finish, or the trim); the finish rides on its `storage.file.created` |
| Root `AGENTS.md`, idempotency exceptions | the tus create, append and cancel (`.IgnoresIdempotencyKey()`) |
| `server/AGENTS.md`, conventions | `.Tus()` and `x-orvano-tus`; `HEAD` only on `.Tus()` endpoints; the Storage row (uploads, `UploadKey`, the lease, the trim); `Storage:Uploads:` settings |
| `tools/AGENTS.md` | SdkGen skips `x-orvano-tus` |
| `sdks/AGENTS.md` | the hand written upload seam in both SDKs and `OrvanoUploadFile` in Flutter |
| Spec 0041, *Handed to later specs* row 44 and AC-2's note | done: resumable uploads take `max_file_size` up to `Storage:MaxFileSize` |
| Spec 0006 | a fifth `.IgnoresIdempotencyKey()` user; `HEAD` allowed on `.Tus()` endpoints |
| `docs/design/spec.md`, Storage | resumable uploads are tus 1.0.0 at `/v1/storage/{bucket}/uploads` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Wire/Ids/UploadId.cs` | `upl_` typed ID |
| `server/src/Orvano.Wire/Api/ApiHeaders.cs` | The tus headers, `Orvano-File-Id`, the CORS lists |
| `server/src/Orvano.Infrastructure/Api/Conventions/`, `Api/Contract/` | `.Tus()`, `x-orvano-tus`, `HEAD` allowed only there, header descriptions in the export, the integration contract check of tus answers |
| `server/src/Modules/Orvano.Modules.Storage/Uploads/` | `UploadEndpoints` (the definitions mapped twice), `TusHeaders` (parse and write `Upload-Length`, `Upload-Offset`, `Upload-Metadata`, `Upload-Expires`), `UploadRecord` and `ResumableUpload`, `UploadLease`, `UploadFinish` (shares the checks and the insert with `FileChanges`), `UploadTrimJob` |
| `server/src/Modules/Orvano.Modules.Storage/Blobs/` | `UploadKey`; the new `IBlobStore` methods in `LocalBlobStore`; the sweep's partial blob pass |
| `server/src/Modules/Orvano.Modules.Storage/Files/FileChanges.cs` | `OwnerFor`, `HoldAsync`, the type check and the file insert with its event and audit row shared with the finish |
| `server/src/Modules/Orvano.Modules.Storage/Persistence/` | `storage.uploads` in a regenerated `InitialStorage` with its hand written SQL (project walls) |
| `server/src/Modules/Orvano.Modules.Storage/StorageOptions.cs`, `StorageErrors.cs`, `StorageMetrics.cs`, `Cleanup/` | `Uploads` settings, the seven codes, the meters, `DeleteBlobs` with upload keys, `forget_project` and the sweep |
| `server/tests/Orvano.IntegrationTests/Support/Contract/` | `ContractChecker` and `ContractCheckingHandler` accept `.Tus()` answers: `HEAD` and `204` with no body, the declared tus headers on every status |
| `server/tests/` | `ResumableUploadTests`, `ResumableUploadIsolationTests`, `ResumableUploadConcurrencyTests`, `ResumableUploadTrimTests`, a test with `tus-js-client` from the SDK test suite (AC-1), unit tests for `TusHeaders` and `UploadKey`, `ContractCases`, re pinned counts |
| `tools/Orvano.SdkGen/` | Skip `x-orvano-tus` |
| `sdks/ts/orvano/src/core/upload/`, `sdks/ts/management/` | The tus client, the mode choice and the wrapping of the generated `upload` |
| `sdks/dart/orvano/lib/src/core/`, `client/`, `sdks/dart/orvano_flutter/lib/src/` | `OrvanoUpload.ranged`, the tus client and the wrapping; `OrvanoUploadFile` |
| `website/src/content/docs/docs/storage/resumable-uploads.mdx`, `website/samples/` | The page and samples |

### Data model

```
storage.uploads
  id             uuid        PK (UUIDv7, shown as upl_…)
  project_id     uuid        NOT NULL, project wall, indexed
  bucket_id      uuid        NOT NULL REFERENCES storage.buckets(id) ON DELETE CASCADE
  creator_type   text        NOT NULL CHECK (creator_type IN ('user','api_key','agent','account'))
  creator_id     uuid        NOT NULL
  name           text        NOT NULL COLLATE "C" (checked as spec 0041, AC-10)
  declared_type  text        NULL (well formed or null)
  owner_id       uuid        NULL
  metadata       jsonb       NOT NULL DEFAULT '{}'
  length         bigint      NOT NULL CHECK (length >= 0)
  received       bigint      NOT NULL DEFAULT 0 CHECK (received >= 0 AND received <= length)
  state          text        NOT NULL CHECK (state IN ('receiving','finished'))
  file_id        uuid        NULL (set when finished; no foreign key, the file may be deleted later)
  lease_id       uuid        NULL
  lease_until    timestamptz NULL
  created_at     timestamptz NOT NULL
  updated_at     timestamptz NOT NULL
  expires_at     timestamptz NOT NULL
  INDEX (project_id, creator_type, creator_id) WHERE state = 'receiving'
  INDEX (expires_at)
  CHECK ((state = 'finished') = (file_id IS NOT NULL))
```

A bucket has many uploads (1:N, cascade). An upload names at most one file (when finished). The partial blob exists while the row is receiving; after the finish its bytes are the file's blob.

**State transitions**: `receiving` → `finished` (the finish, AC-8) → deleted (the trim, at `expires_at`). `receiving` → deleted (cancel, a refusal that deletes, or the trim). Nothing leaves `finished` but the trim.

### Flows

**Create**: Tus header; bucket lookup and the access order of AC-5; parse `Upload-Length` and `Upload-Metadata`; name, metadata and owner checks; limits (AC-4); in a storage transaction: the project advisory lock, the caps (AC-14), insert the row; commit (an idempotency mark is not needed: ignored key). Length `0`: the finish of AC-8 with an empty partial blob.

**Append**: Tus header, content type, `Upload-Offset`; short transaction: find the row by binding, the bucket and its checks; claim the lease (one `UPDATE ... RETURNING`); raise Kestrel's body limit for this request to the missing count; `AppendAsync` while a timer renews the lease; record the offset (capped at length minus 1 unless finishing) and release, with `CancellationToken.None`; the sniff check when the offset crosses 512; the finish when it reaches the length.

**Finish**: `HashAsync`; decide the type; the transaction of AC-8; after the commit, nothing more (the blob is already in place).

**Head**: find by binding (no lease needed); answer `200` with `Upload-Offset`, `Upload-Length`, `Upload-Expires`, `Cache-Control: no-store`, and `Orvano-File-Id` when finished.

**Trim**: per project with expired rows: `HoldAsync`, delete expired rows whose lease is free or lapsed, `RETURNING` their keys, commit, delete the partial blobs.

### API surface

All under `/v1`, `.RequiresProject()`. `{bucket}` is the bucket name, `{upload_id}` an `upl_` ID. Twins: `management` at `/storage/buckets/{bucket}/uploads...`, names `bucket_upload.*`, developer (viewer for `get`), `.AllowsAgents(storage.write)`.

| Name | Method and path | Key inputs | Success | Key errors |
|---|---|---|---|---|
| `upload.create` | `POST /storage/{bucket}/uploads` (tus) | `Tus-Resumable`, `Upload-Length`, `Upload-Metadata` | `201` `ResumableUpload`, `Location`, `Upload-Offset`, `Upload-Expires` | `400`, `403`, `404`, `409` limit, `412`, `413`, `415` |
| `upload.head` | `HEAD .../uploads/{upload_id}` (tus) | `Tus-Resumable` | `200` `Upload-Offset`, `Upload-Length`, `Upload-Expires`, `Orvano-File-Id` | `404`, `412` |
| `upload.append` | `PATCH .../uploads/{upload_id}` (tus, body `application/offset+octet-stream`) | `Tus-Resumable`, `Upload-Offset` | `204` `Upload-Offset`, `Upload-Expires`, `Orvano-File-Id` when finished | `403`, `404`, `409` offset or finished, `412`, `413`, `415`, `423`, `503` |
| `upload.cancel` | `DELETE .../uploads/{upload_id}` (tus) | `Tus-Resumable` | `204` | `404`, `409` finished, `412`, `423` |
| `upload.get` | `GET .../uploads/{upload_id}` | none | `200` `ResumableUpload` | `404` |

`ResumableUpload`: `id` (`upl_`), `bucket`, `bucket_id`, `name`, `length`, `offset`, `expires_at`, `created_at`, `file` (`StoredFile` or `null`).

New errors (each with a description, a hint and the docs link): `storage.upload_not_found` (404), `storage.upload_offset_mismatch` (409), `storage.upload_finished` (409), `storage.upload_limit_reached` (409), `storage.upload_busy` (423), `storage.tus_version_unsupported` (412), `storage.upload_media_type` (415). Reused: `storage.bucket_not_found`, `storage.permission_denied`, `storage.file_too_large`, `storage.mime_type_not_allowed`, `storage.upload_invalid`, `storage.unavailable`, `request.validation_failed`.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| create | project, caller, bypass | `ICallerDatabase.Project`, `ICallerDatabase.Caller` |
| create | creator type and ID | `ITenantContext` actor (spec 0006), never request text |
| create | length | `Upload-Length` |
| create | name | `Upload-Metadata` `name`, else `filename` |
| create | declared type | `filetype`, else `type`, lowercased with parameters dropped (spec 0041's rule), stored null when not well formed |
| create | metadata, owner | `metadata` and `owner_id` keys, then `OwnerFor` (spec 0043) |
| create | file limit | the smaller of the bucket's `max_file_size` and `Storage:MaxFileSize` |
| create, append, finish | `expires_at` | `TimeProvider` now plus `Storage:Uploads:IdleLifetime`, capped at `created_at` plus `MaxLifetime` |
| create | `Location` | the request's own route set path plus the new ID (relative, as spec 0041's creates) |
| append | lease ID and `lease_until` | a new UUID; `TimeProvider` now plus 60 seconds |
| append | stored offset | `storage.uploads.received` |
| append | bytes written | counted by `AppendAsync` |
| append | sniff bytes | `ReadHeadAsync`, the first 512 bytes |
| finish | `size`, `sha256`, head | `HashAsync` over the partial blob |
| finish | `mime_type` | `MimeTypes.Decide(head, declared_type)` |
| finish | file ID, blob ID | UUIDv7 made by the finish |
| finish | event, audit time | one clock read for the transaction |
| head, get | `Orvano-File-Id`, `file` | `storage.uploads.file_id`, the file row when it still exists |
| trim | which rows | `expires_at` before now and the lease free or lapsed |
| SDK | mode | `resumable` option, the file size against 10 MiB, whether the client has a credential, `dryRun` |
| SDK | resume offset | the `HEAD` answer's `Upload-Offset` |

### Key invariants

- A file row exists only for an upload whose every byte arrived and whose finish passed every check on locked rows; one finished upload writes one `storage.file.created`.
- Only the creator (same project, actor type and ID) can learn an upload exists, move it, finish it or cancel it; nobody reads its partial bytes.
- At most one append writes an upload at a time, and only the lease holder moves its offset.
- The stored offset never exceeds the bytes flushed to disk, and never equals the length while the upload is receiving.
- Every path on disk comes from typed IDs through `BlobKey` or `UploadKey`.
- An expired or abandoned upload leaves no row after the trim and no bytes after the trim or the sweep.

### Security model

- Access: the same `StorageAccess` decisions as the one request upload, at create, every append (before its body) and the finish (on locked rows); scopes and roles by the pipeline on every request; agents capped by their issuer's live role.
- Binding: the creator from the server's own actor, compared on every request; `404` for every mismatch.
- Disk: per upload by its length and the bucket's limit; per creator and project by the open upload caps; in time by expiry and the trim.
- Content: a finished upload is an ordinary file, served only through `DownloadHeaders` (attachment, `nosniff`, sandbox CSP).
- No secret in an upload URL: it names an upload the caller's credential must still own.

### Configuration required

`Storage:Uploads:` (in `StorageOptions`, checked at startup): `IdleLifetime` (1 hour to 7 days, whole seconds, default 24 hours), `MaxLifetime` (`IdleLifetime` to 30 days, default 7 days), `MaxPerCaller` (1 to 1,000, default 20), `MaxPerProject` (1 to 100,000, default 1,000), `MaxPendingBytesPerProject` (1 GiB to 1 PiB, default 100 GiB). Kestrel's `MinRequestBodyDataRate` keeps its framework default (240 bytes per second after a 5 second grace), set nowhere by Orvano. No Compose setting passes them.

### Observability

Meter `Orvano.Storage` adds `orvano.storage.resumable.uploads` (counter, tag `outcome`: `created`, `finished`, `cancelled`, `refused`, `expired`), `orvano.storage.resumable.appended.bytes` (histogram) and `orvano.storage.resumable.appends` (counter, tag `status`). The finish also counts in `orvano.storage.uploads` (`created`) and `orvano.storage.upload.bytes`. Logs: a lease renewal that fails (warning), a finish that could not move the blob back (error, upload ID only), the trim's counts (information). Never a metadata value or a name.

### Critical test scenarios

- Happy path: create, three appends, finish; the file's size, SHA-256, type, name, metadata and owner; one `storage.file.created` with its audit row; the download headers on the finished file; `upload.get` answers the file, verifies **AC-1**, **AC-3**, **AC-8**, **AC-9**, **AC-17**
- Isolation: user B (same project) and a key get `404` on head, append, cancel and get of user A's upload; a guest gets `403` at create; another project's credential gets `404`; B cannot finish A's upload by guessing its ID, verifies **AC-5**, **AC-6**
- Offsets: a wrong `Upload-Offset` answers `409` with the stored offset; a repeated append after its answer was lost; the last chunk sent twice writes one file and the second answers `409` `storage.upload_finished`; `tus-js-client` with a lost last answer still succeeds, verifies **AC-7**, **AC-9**
- Limits across chunks: `Upload-Length` over the limit (`413`), a chunk passing the length (`413`, offset unchanged), a bucket limit lowered mid upload, a lying declared type caught at 512 bytes, an allow list tightened before the finish, verifies **AC-4**, **AC-7**, **AC-8**
- Concurrency: two appends at once (one `423`), a cancel during an append (`423`), a lapsed lease taken over, two finishes racing (one file), rules tightened between chunks and before the finish, verifies **AC-8**, **AC-11**
- Dropped connection: a chunk cut halfway resumes from `HEAD`'s offset and the SHA-256 matches; a crash leaving unrecorded bytes on disk, verifies **AC-12**
- Expiry and trim: an idle upload answers `404` after `IdleLifetime`; the trim removes row and bytes; the sweep removes an orphan partial; cancel removes both, verifies **AC-10**, **AC-13**
- Path traversal: hostile upload IDs and names, verifies **AC-15**
- Dry runs and the ignored key, verifies **AC-16**
- Bucket and project delete remove uploads, verifies **AC-18**
- Caps per creator, per project and by pending bytes, verifies **AC-14**
- A stale `uploadUrl` (other length, other bucket) starts a new upload in both SDKs, verifies **AC-20**, **AC-21**
- Contract cases for the 10 operations, the SdkGen skip, SDK unit and integration tests, `tus-js-client` against the test server, the docs build, verifies **AC-2**, **AC-19** to **AC-23**

## Build plan

1. The thread: `UploadId`, the integration `ContractChecker` rules for `.Tus()` answers (a `HEAD` and a `204` with headers and no body, required tus response headers, `DryRunResult` on tus dry runs), `storage.uploads` in a regenerated `InitialStorage`, `UploadKey` and the new `IBlobStore` methods, `.Tus()` with `HEAD` and the contract mark, `upload.create`, `upload.append`, `upload.head` and `upload.get` on both route sets with the finish sharing `FileChanges`' checks, insert, event and audit row, the contract export and cases, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-6**, **AC-8**, **AC-9**, **AC-15**, **AC-17**
2. Checks and safety: the access order at create and on every append, size and type across chunks, the lease and `423`, dropped connections and the stored offset rule, the caps, satisfies **AC-4**, **AC-5**, **AC-7**, **AC-11**, **AC-12**, **AC-14**
3. The rest of the server: cancel, expiry and the trim job, the sweep pass, cascade and project cleanup, dry runs and the ignored key, CORS headers, meters, satisfies **AC-10**, **AC-13**, **AC-16**, **AC-18**, **AC-19**
4. SDKs: the SdkGen skip, regeneration, the TypeScript tus client and mode choice on all three clients, the Dart tus client, `OrvanoUpload.ranged`, `OrvanoUploadFile` in Flutter, unit and integration tests, satisfies **AC-20**, **AC-21**, **AC-22**
5. Close: docs page and samples, the sidebar test, the Compose verify through Caddy, AGENTS rows for `/sync`, satisfies **AC-19**, **AC-23**

## Consequences

**Positive**:
- Files up to `Storage:MaxFileSize` (5 GiB by default) upload from browsers and phones and survive drops, with the same rules and the same file at the end.
- Standard tus clients work with an Orvano token and two headers.
- The blob store seam now covers partial uploads, so S3 (45) maps them to its own multipart upload.

**Negative / tradeoffs**:
- The last request of a large upload reads the whole file once to hash it: seconds for gigabytes.
- Guests cannot resume; they upload in one request up to `Storage:MaxUploadSize`.
- No per chunk checksum: a corrupted chunk shows only as a SHA-256 the app did not expect (TCP and TLS already check every segment).
- An unfinished upload holds up to its length on disk until it is cancelled, finished or trimmed (at most 20 per creator, 1,000 per project, 24 hours idle by default).
- One new convention exception (`HEAD` on `.Tus()` endpoints) and one new outbox exception.

**Neutral**:
- `OPTIONS` discovery is not answered; the docs list the extensions.
- The SDKs gain hand written code beside the generated `upload`; the generator stays unaware of tus.

## Follow-up

- [ ] The storage console's drag and drop upload calls `bucket_file.upload` from `@orvano/management`, which already resumes (feature 48).
- [x] `orvano storage cp` uses the same management call (feature 67).
- [ ] The `checksum` extension and `OPTIONS` discovery, if a client needs them (no feature yet).
- [x] S3 multipart for partial blobs (feature 45): done another way by [spec 0047](../0047-s3-compatible-storage/index.md). Unfinished parts stay in the local work folder on both backends, and the finish sends the whole file to the store.
