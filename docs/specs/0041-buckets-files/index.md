# 0041. Buckets and files: a Storage module with metadata in Postgres, bytes on local disk behind a blob store seam, streamed single request uploads and downloads served as attachments under a strict CSP

**Date**: 2026-12-09
**Status**: Accepted

> Amended 2026-12-10 by [spec 0042](../0042-realtime-connection-events/index.md): handed row 49 is done: `storage.{bucket}` reads each bucket's effective read rules through `IBucketReadRules` (Contracts), which the Storage module answers from `StorageAccess.RulesOf`. File events go to subscribers who may read the file; `bucket.*` events reload the rules and `bucket.deleted` ends the bucket's subscriptions.

> Amended 2026-12-10 by [spec 0043](../0043-storage-permissions-signed-urls/index.md): handed row 43 is done. Each bucket stores `rules` (read, create, update, delete), set on create and merged on update, and `StorageAccess.RulesOf` reads them; uploads follow the owner rule; lists filter by owner. `public` grants plain links only (`GET /v1/storage/files/{project_id}/{bucket}/{file_id}`, `file.serve`), never list, get or sign. Signed links that expire come from `file.sign_url` and `bucket_file.sign_url`. AC-6's "rules are always `PermissionRules.Empty`" and the "`public` grants nothing" notes no longer hold; downloads stay attachments, and inline serving is left to 46.

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): `bucket.deleted` gains an optional `approval_id`, set when a person's approval of an agent's `bucket.request_delete` ran it; an agent asks with `bucket.request_delete` and never deletes a bucket itself.

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): `orvano storage ls|cp|rm` are hand written over `bucket.list`, `bucket_file.*` and `bucket_upload.*`, and `orvano storage buckets ...` is generated. Buckets in `orvano.json` stay with feature 66.

> Amended 2026-12-14 by [spec 0075](../0075-config-as-code/index.md): buckets are in `orvano.json` (`storage.buckets`, by name, with `rules` and `public`), planned and applied by `orvano plan` and `apply`; a bucket delete needs `--confirm bucket:<name>`, and an agent's becomes `bucket.request_delete`.

## Summary

This spec adds storage: a project gets buckets (a name, a size limit, the file types it accepts, and a public or private flag), and files go into a bucket in one request, come back out as downloads, and can be listed, renamed, replaced and deleted. What Orvano knows about a file (who owns it, its size, its type, its SHA-256 fingerprint, your own JSON) lives in Postgres; the bytes live on the server's disk, under paths built only from Orvano's own IDs, so a file name can never reach the file system. Every download is sent as an attachment with `nosniff` and a sandboxing CSP (a browser rule that stops the file from running as a page), so an uploaded HTML or SVG file can never read your cookies. Who besides keys, members and `admin` agents may touch files comes next, in feature 43, which plugs bucket rules into the same seam.

## Requirements

**User stories**:
- As an app developer, I want to create a bucket with a size limit and a list of allowed file types, so that uploads that do not fit are refused before they cost me disk.
- As an app's server (with a server key), I want to upload a file in one request with its name and my own JSON, and get back its ID, size, type and SHA-256, so that I can store a reference to it.
- As a developer in the console or the CLI, I want to list, inspect, download, rename, replace and delete files, so that I can manage what my app stored.
- As an operator, I want an uploaded file never to run as a page on my Orvano domain, so that a malicious upload cannot steal a session.
- As a contributor building permissions and signed URLs (43), resumable uploads (44), S3 storage (45), image transforms (46), the file column (47), the storage console (48) and realtime (49), I want one access check, one blob store interface, one upload path and clear past tense events, so that each feature plugs in without reshaping this one.

**Acceptance criteria**:
- **AC-1**: A new module `Orvano.Modules.Storage` owns the schema `storage` with the tables `buckets` and `files` (*Data model*), both behind the project wall, with one baseline migration `InitialStorage`. It registers like every module (options checked at startup, errors, events, consumers, jobs, the `Orvano.Storage` meter) and is wired by the Host after the Database module.
- **AC-2**: `POST /v1/storage/buckets` (`bucket.create`, `management`, developer, `.AllowsAgents(storage.write)`, MCP tool `create_bucket`) takes `name` (required, `^[a-z0-9][a-z0-9_-]{0,62}$`, not `buckets`), `max_file_size` (optional, 1 to `Storage:MaxFileSize`, default the smaller of 50 MiB and `Storage:MaxFileSize`), `allowed_mime_types` (optional, at most 100 entries, each `type/subtype` or `type/*` in lowercase; `[]` or left out means any type; stored without repeats, sorted ordinally) and `public` (optional, default `false`), and answers `201` with the bucket and `Location`. A taken name answers `409` `storage.bucket_exists`; a project at `Storage:MaxBucketsPerProject` buckets (default 100) answers `409` `storage.bucket_limit_reached` (creates in one project take a per project advisory lock before counting, so the cap holds under concurrency). It writes `bucket.created` and its audit row. A `max_file_size` above `Storage:MaxUploadSize` is accepted (resumable uploads, 44, will use it); until then the request limit of AC-8 applies.
- **AC-3**: `GET /v1/storage/buckets` (`bucket.list`, viewer, `.AllowsAgents(storage.read)`, MCP tool `list_buckets`) pages buckets by name; `GET /v1/storage/buckets/{bucket}` (`bucket.get`, viewer, agents `storage.read`) answers one bucket or `404` `storage.bucket_not_found`. A bucket answers `id` (`bkt_`), `name`, `max_file_size`, `allowed_mime_types`, `public`, `created_at`, `updated_at`.
- **AC-4**: `PATCH /v1/storage/buckets/{bucket}` (`bucket.update`, developer, agents `storage.write`) changes any of `max_file_size`, `allowed_mime_types` and `public` (the name never changes; each field validated as on create; a plain JSON body whose left out fields stay, `PATCH` with `Optional<T>` as spec 0006 sets) and writes `bucket.updated` with its audit row; a body that changes nothing answers `200` and writes nothing. Existing files are never checked again against new limits.
- **AC-5**: `DELETE /v1/storage/buckets/{bucket}` (`bucket.delete`, developer, no agent mark) deletes the bucket and every file row in it in one transaction, writes one `bucket.deleted` (with `file_count`) and its audit row and no per file event, queues `storage.delete_blobs` for the bucket's folder, and answers `204`. The bytes are gone once the job runs; the API never serves them after the commit. A known limit: a bucket with millions of files deletes in one long transaction.
- **AC-6**: Files have two equal route sets (*API surface*): `client` routes under `/v1/storage/{bucket}/files` (`.AllowsGuests()`, `storage.read` or `storage.write`, names `file.*`) and `management` twins under `/v1/storage/buckets/{bucket}/files` (viewer or developer, `.AllowsAgents` with the same scopes, names `bucket_file.*`). Both run one handler per action. Every action decides access only through `StorageAccess` with the request's `PermissionCaller` (spec 0030) and the bucket's rules, which in this feature are always `PermissionRules.Empty`: a bypass caller (server key, project member, agent with `admin`) may do everything, and a caller under rules (app user, guest, agent without `admin`) is answered `404` `storage.bucket_not_found` for every file action, as a table with no rules answers nothing (spec 0030, AC-15). The bucket's `public` flag is stored and answered but grants nothing until feature 43. So an agent without `admin` sees buckets in `list_buckets` but gets `404` from `list_files`; the tool descriptions and the error's hint say so.
- **AC-7**: Upload: `POST .../files` (`file.upload` and `bucket_file.upload`) takes `multipart/form-data` with exactly one part named `file` (its `filename` is the default name, its `Content-Type` the declared type) and optional text parts `name`, `metadata` (a JSON object, at most 8 KiB as sent, nested at most 32 deep) and `owner_id` (a `usr_` ID, checked for shape only, never looked up), in any order: at most 4 parts, 32 KiB of text parts in all, a boundary of at most 70 characters, at most 16 headers and 16 KiB of headers per part. The bytes stream to a temporary file while their size and SHA-256 are counted; nothing buffers the whole file in memory, and no database connection is held while bytes stream. It answers `201` with the file and a `Location` on the route set that was called, writes `storage.file.created` (resource: the bucket name) and its audit row. A body that is not multipart, a missing, repeated or unnamed `file` part, a part with another name, a text part that is not UTF-8, too many parts or too much text answers `400` `storage.upload_invalid`; a bad `name`, `metadata` or `owner_id`, or no name at all (no `name` part and no `filename`), answers `400` `request.validation_failed` naming the field. (Amended 2026-12-31: `metadata` that holds `\u0000` or half of a surrogate pair in a name or a string is bad too, here, in an update and in a resumable upload, since `jsonb` cannot hold it; from 2027-01-01 so is a number of more than 1,000 digits, its exponent written out (SR-38), and metadata that takes more than 32 KiB, four times its limit, with every number written out (`too_large`, SR-38). Metadata stored before that still reads and is checked only when it is sent again.)
- **AC-8**: Size: the limit for one request is the smallest of the bucket's `max_file_size`, `Storage:MaxUploadSize` (default 100 MiB) and `Storage:MaxFileSize` (which may have dropped below a stored bucket value). A `Content-Length` over the limit plus 64 KiB of multipart overhead is refused before a byte is read; a body that passes the limit while streaming is cut off at the first byte over it. Both answer `413` `storage.file_too_large` with the limit and the setting it came from in the detail, send `Connection: close` (the rest of the body is not read), write nothing, and leave no file on disk. A file exactly at the limit is accepted; an empty file is accepted. The endpoints carry a static request size limit of `Storage:MaxUploadSize` plus 64 KiB (so stage 9 never buffers them); Kestrel's minimum data rate keeps its default as the slow sender defence.
- **AC-9**: Type: the stored `mime_type` follows *MIME rules*: an exact signature from the table wins over the declared type; a container signature (ZIP, the ISO media `ftyp` box, OGG, Matroska) keeps a well formed declared type of a compatible family (so a `.docx` stays its Office type) and else takes the container's default; with no signature, the declared type when it is a well formed `type/subtype` (lowercase, parameters dropped), else `application/octet-stream`. When the bucket's `allowed_mime_types` is not empty, the stored type must match an entry (exactly, or `type/*` by its top level type), else `415` `storage.mime_type_not_allowed` with the stored type in the detail; nothing is written and no file is left on disk.
- **AC-10**: Names: a file `name` is NFC normalized and then must be 1 to 1,024 UTF-8 bytes with no control character (U+0000 to U+001F, U+007F to U+009F), no `\`, no leading or trailing `/`, no empty segment and no `.` or `..` segment; names need not be unique in a bucket. A name never reaches the file system: bytes live at `<RootPath>/projects/<project id>/<bucket id>/<xx>/<blob id>`, built only from typed IDs, and the blob store refuses any key that does not match its grammar or resolves outside `RootPath`. Tests upload names such as `../../etc/passwd`, `..\x`, `a/../../b`, `%2e%2e/x` and a name with a NUL and show each is refused or stored as plain text with no file outside the project's folder.
- **AC-11**: Download: `GET .../files/{file_id}/content` (`file.download`, `bucket_file.download`) streams the bytes with `200`, `Content-Type` the stored type, `Content-Length`, `Content-Disposition: attachment` with an ASCII `filename` (the name's last segment with every character outside printable ASCII and every `"`, `\`, `;` and `%` replaced by `_`, or `download` when that leaves nothing) and an RFC 5987 `filename*` (the last segment, UTF-8, percent encoded), `X-Content-Type-Options: nosniff`, `Content-Security-Policy: default-src 'none'; sandbox; frame-ancestors 'none'`, `Cache-Control: private, no-cache`, `ETag` (the quoted SHA-256 hex) and `Last-Modified`. It honours `Range` (`206`, `416`) and `If-None-Match` (`304`); the contract declares only the `200` and the operation description names the others. `HEAD` is not served. A row whose bytes are missing answers `503` `storage.unavailable` and logs an error. CORS exposes `Content-Disposition`, `ETag`, `Last-Modified`, `Content-Range` and `Accept-Ranges`, and allows the `Range` and `If-None-Match` request headers. These headers are set on every download, whatever the stored type, and a test shows an uploaded `text/html` and an `image/svg+xml` file come back as attachments under that CSP.
- **AC-12**: `GET .../files` (`file.list`, `bucket_file.list`, MCP tool `list_files` on the twin) pages a bucket's files ordered by `name` then `id`, with an optional `prefix` (a plain prefix of `name`, at most 1,024 UTF-8 bytes, matched literally as a range scan, so `%` and `_` are not wildcards). The order is bytewise (`name` has `COLLATE "C"`), and the list's cursor limit fits a 1,024 byte name. `GET .../files/{file_id}` (`file.get`, `bucket_file.get`) answers one file. A file answers `id` (`fil_`), `bucket`, `bucket_id`, `name`, `size`, `mime_type`, `sha256` (lowercase hex), `owner_id` (`usr_` or `null`), `metadata` (an object, `{}` when none), `created_at` and `updated_at`. An unknown or malformed file ID, or a file of another bucket, answers `404` `storage.file_not_found`.
- **AC-13**: `PATCH .../files/{file_id}` (`file.update`, `bucket_file.update`) changes any of `name`, `metadata` (replaces the whole object; `null` stores `{}`) and `owner_id` (`null` clears it) with the rules of AC-7 and AC-10, in a plain JSON body with `Optional<T>` fields, writes `storage.file.updated` (with `content_replaced: false`) and its audit row; a body that changes nothing writes nothing. `POST .../files/{file_id}/content` (`file.replace`, `bucket_file.replace`) takes a multipart body with only the `file` part (any other part answers `400` `storage.upload_invalid`), checks the bucket's size and type limits again, writes the new bytes under a new blob ID, updates `size`, `mime_type`, `sha256` and `updated_at` (keeping `id`, `name`, `metadata`, `owner_id`, `created_at`), writes `storage.file.updated` (with `content_replaced: true`) and its audit row, queues the old blob for deletion, and answers `200` with the file.
- **AC-14**: `DELETE .../files/{file_id}` (`file.delete`, `bucket_file.delete`) deletes the row, writes `storage.file.deleted` and its audit row, queues the blob for deletion and answers `204`. The bytes leave disk when `storage.delete_blobs` runs (at least once, after the commit); a crash between the commit and the job loses nothing, since the job is in the same transaction.
- **AC-15**: Consistency: the bucket is looked up in a short transaction before the bytes stream; bytes are written to `<RootPath>/tmp/`, flushed, and moved into place; then the metadata transaction calls `IProjectDirectory.HoldAsync` (a project being deleted answers `404` `project.not_found`) and locks the bucket row `FOR SHARE` (a bucket deleted meanwhile answers `404` `storage.bucket_not_found`). If that transaction fails, the bucket or the file is gone (the replace locks the file row `FOR UPDATE`), the new blob is deleted before answering. (Amended 2026-12-31: a commit that fails with no answer from Postgres, such as a broken connection, may have gone through, so there the new blob stays and the sweep removes it if no file row names it.) (Amended 2026-12-31: on the locked bucket row an upload and a replace also check the size and the type again, by the smaller of `max_file_size` and `Storage:MaxFileSize` and by `allowed_mime_types`, as the finish of a resumable upload does (spec 0045, AC-8): limits tightened while the body streamed answer `413` `storage.file_too_large` or `415` `storage.mime_type_not_allowed` and leave no bytes.) Replace and delete of one file serialize on its row lock. The daily `storage.sweep` job deletes, per project folder, blobs older than 1 hour that no file row names, temporary files older than 1 day, and the folders of projects that no longer exist, so a crash between the move and the commit leaves at most a day of orphans. Reads open blobs with delete sharing, so a delete never waits for a download.
- **AC-16**: Dry run: `Orvano-Dry-Run: true` on upload, replace, update and delete runs every check (an upload streams, counts and sniffs the bytes into a temporary file), answers what the real call would, records the file it would write or delete (`RecordFile` with the blob key relative to `RootPath`, or the bucket's prefix, never the name), deletes the temporary file, rolls the transaction back, and leaves the disk and the database as they were. `Idempotency-Key` works on every change; for upload and replace the request hash covers the method, path, query and `Content-Length` (spec 0006's rule for a streamed body), so a retry with the same key and size replays the first answer; an upload or replace that sends `Idempotency-Key` with no `Content-Length` answers `400` `storage.upload_invalid`. While an upload or replace streams, the idempotency middleware extends the key's claim lock (every third of `Api:Idempotency:ClaimLock`) for endpoints marked `.WithStreamedBody()`, so a retry during a long upload waits as `409` `idempotency.in_progress` instead of running beside it.
- **AC-17**: Events, each 2 or 3 parts, past tense, written after the change in its transaction, with an audit row built by `AuditDiff`: `bucket.created`, `bucket.updated`, `bucket.deleted` (no resource) and `storage.file.created`, `storage.file.updated`, `storage.file.deleted` (noun `bucket`, resource the bucket name, so topics read `storage.<bucket>.created`). Payloads are in *Events*. `contract/events.yaml` lists all six.
- **AC-18**: Cleanup: the `storage_projects` consumer on `project.deleted` queues `storage.forget_project`, which deletes the project's rows and its folder under `RootPath` (amended 2026-12-31: the rows in transactions of at most 10,000, files, then uploads, then buckets, and the folder last, so a stop at any point leaves only what the next run deletes); a file event's job and the sweep call `IProjectDirectory.HoldAsync` first and stop for a project being deleted.
- **AC-19**: Startup: `Storage:RootPath` (default `/var/lib/orvano/storage`, Compose `ORVANO_STORAGE_PATH`) must be an absolute path; at startup Orvano creates it and its `projects` and `tmp` folders (mode 700 on Unix) and writes and deletes a probe file, and stops naming the path when it cannot. Files are created with mode 600. Compose mounts a named volume there, and the backup in `deploy/README.md` names it.
- **AC-20**: The contract gains the 19 operations, the request and response schemas, a `multipart/form-data` request body (a `binary` `file` property plus string and object properties, the object ones with `encoding` `application/json`) and a binary success response (`200`, `application/octet-stream`, `format: binary`); `ContractCases` has one real call per operation; the integration contract check accepts a binary response of any content type and a multipart request without reading its body. `contract export --check` passes.
- **AC-21**: `Orvano.SdkGen` accepts those two shapes and writes them for both languages: TypeScript takes `Blob` for a binary part (a browser `File` is read from disk as it is sent) and builds `FormData`, and answers a binary response as `Blob`; Dart takes `OrvanoUpload` (from bytes, or from a byte stream with its length, plus a file name and content type), streams the multipart body itself (no new dependency), and answers `Uint8List`. A download through the SDKs holds the whole file in memory; the docs say so, and streaming downloads and ranges come with signed URLs (43), which hand a plain URL to the platform's own streaming. The transports gain a form body and a binary answer; the fixture contract reaches both shapes; `generate --check` passes. `orvano` (TypeScript and Dart) gains the `file` client service, `@orvano/management` the `bucket` and `bucket_file` services. Both SDKs' integration tests upload, list, download and delete a file with the test server's key.
- **AC-22**: The docs site gains `/docs/storage/buckets-files/` (what a bucket holds, the limits, the headers, what 43 adds) with one compiled TypeScript sample that uploads, lists and downloads with a server key; the sidebar test is updated.

## Decision

**Chosen option**: Option 1: a Storage module with its own `storage` schema for bucket and file metadata behind the project wall, an internal blob store interface with one local disk implementation keyed only by typed IDs, streamed single request uploads over `multipart/form-data`, one access check that already speaks the permission engine, twin route sets like the Rows API, and downloads that are always attachments under `nosniff` and a sandboxing CSP.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `dart-add-unit-test` (`dart-lang/skills`, `.claude/skills/dart-add-unit-test/`)

Calls made here (each with its runner up):
- **Metadata in a platform schema, not the tenant schema.** `storage.files` sits behind the project wall like every module table; access is decided in C# with `PermissionRules` (spec 0030, AC-12, proven equal to the policies). Files are not rows an app queries with filters, so RLS buys nothing a single checked `WHERE` cannot give, and 43 can add an `owner_id` filter for list in one place. Runner up: a `files` table in each project schema with compiled policies, which needs a migration per project for every storage schema change.
- **Bytes on local disk behind an internal `IBlobStore`** (`WriteAsync` from a stream, `OpenReadAsync` with ranges, `DeleteAsync`, `DeletePrefixAsync`, `ListAsync` for the sweep), so 45 adds S3 by config. Keys are `projects/<prj>/<bkt>/<xx>/<blob>` where `<xx>` is the blob ID's last two hex digits (256 folders per bucket so no folder grows huge); runner up: the file ID as the key, which makes replace overwrite in place and loses atomicity.
- **A new blob ID per write**: replace writes a new blob and deletes the old one after the commit, so a reader mid download keeps reading the old bytes and a failed replace leaves the file whole. Runner up: overwrite in place.
- **Streamed `multipart/form-data` for upload**, read with `MultipartReader`, the file part copied to a temporary file while counting bytes and hashing. It is what browsers (`FormData`), `curl -F` and Dart send, and carries name, metadata and owner in one request. Runner up: a raw body with the name in the query and metadata in a header, which needs JSON in a header.
- **The size limit is enforced twice**: by `Content-Length` before reading, and by counting while streaming (a chunked body has no length). The endpoint raises Kestrel's body limit to its own limit plus overhead, and carries `IRequestSizeLimitMetadata` so stage 9 does not buffer it. Runner up: rely on Kestrel's global limit, which is 30 MB and the same for every bucket.
- **The stored type is sniffed first, declared second.** A small signature table (*MIME rules*) wins over the declared type for exact formats, because the declared type is what an attacker controls; for containers (ZIP, ISO media, OGG, Matroska) a declared type of a compatible family is kept, since docx, xlsx, epub, jar and many video formats share them. Text formats are not sniffed (HTML and SVG detection is unreliable and the download headers neutralize them anyway). Runner up: refuse a declared type that disagrees with the sniff, which breaks aliases such as `image/jpg`.
- **Every download is an attachment with `nosniff` and `default-src 'none'; sandbox`**, for every type. Inline viewing (images in an `<img>` tag, video) waits for 43 and 46, which can relax it for safe types on public or signed URLs. Runner up: inline for images now, which needs an allow list and CORP decisions before permissions exist.
- **Access goes through `StorageAccess`, with every bucket's rules `PermissionRules.Empty` in this feature**: bypass callers may do everything, callers under rules see no bucket. 43 stores rules per bucket and changes only `StorageAccess.RulesOf`. The `client` routes carry `.AllowsGuests()` already, so their contract shape does not change in 43. Runner up: `server` routes only, which forces a second route set and an SDK break in 43.
- **The `public` flag is stored but grants nothing yet.** Serving public files to guests is one rule in the permission engine and belongs with signed URLs and the owner rule in 43, tested together. Runner up: let guests read public buckets now, which adds a second access path 43 must fold in.
- **Twin route sets like the Rows API** (`file.*` on `client`, `bucket_file.*` on `management`), so keys, users and guests use one set and the console, CLI and agents the other. Runner up: one set on `client` plus console calls through a key, which the console does not hold.
- **Bucket names are the route key and never change**, so the realtime channel `storage.{bucket}`, webhook topics and paths stay stable; buckets also carry a `bkt_` ID for references. Runner up: renames, which would move every topic.
- **File names are free text with a few rules, not unique, and never touch the disk.** A file is addressed by its `fil_` ID; the name is for people, `prefix` listing and the download's file name. Runner up: unique paths like S3 keys, which turns every upload into an upsert question.
- **Deleting a bucket deletes its files** in the same transaction (no per file events; `bucket.deleted` says how many). People expect the console's delete to work on a full bucket. Agents get no mark on it until the approval queue (feature 75) exists. Runner up: refuse a bucket that is not empty, which makes deleting a big bucket a loop of file deletes.
- **Blob deletion is a job** queued in the change's transaction (`storage.delete_blobs` with a list of keys or a prefix), never a file call inside the transaction. Runner up: delete after commit in the request, which loses the delete on a crash.
- **Events**: bucket events have two parts (`bucket.created`) so they never share a topic with file events; file events are `storage.file.<verb>` with the bucket name as the resource, matching the design spec's `storage.avatars.*` webhook pattern and the `storage.{bucket}` realtime channel. Runner up: `file.created` with no resource, which makes every subscriber filter by bucket.
- **SDK upload and download are generated**, not hand written: the generator learns the multipart and binary shapes. Resumable uploads (44) wrap the generated call with a hand written mode picker. Runner up: hand written methods now, which drift from the contract.
- **No CLI commands and no console page here.** `orvano storage ls|cp|rm` is feature 67 (full CLI command set) and the console is feature 48. Runner up: a bare CLI `storage` group now, which would ship before `orvano.json` knows buckets.
- **MCP tools: `create_bucket`, `list_buckets`, `list_files`**, matching the design spec's storage row; no tool moves bytes (an agent writes code that uploads, it does not upload files itself). Runner up: an `upload_file` tool with base64 content, which inflates the tool result cap.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

- `docs/design/spec.md`, Storage: the access path is `/v1/storage/{bucket}/files/{file_id}/content` (not `/v1/storage/{bucket}/{fileId}`); the events are `bucket.created|updated|deleted` and `storage.file.created|updated|deleted`.
- `AGENTS.md` (root): no new outbox exception. The sweep and the delete job remove bytes, not rows, and write no event; deleting rows in `storage.forget_project` follows `project.deleted` like every module's cleanup.
- `server/AGENTS.md`: a row for the Storage module, the `Storage:` settings line, and the rule that a file name never builds a path.
- `tools/AGENTS.md` and `tools/Orvano.SdkGen/README.md`: the two new shapes join "an operation has exactly one success answer" (binary `200`) and the request body rule (`multipart/form-data`).
- `deploy/`: the `orvano-storage` volume at `/var/lib/orvano/storage`, `ORVANO_STORAGE_PATH`, the Dockerfile restore layer and the folder owned by the app user; Caddy passes large bodies (no `request_body` limit below `Storage:MaxUploadSize`).

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Storage/` | New module: `StorageModule.cs`, `StorageOptions.cs`, `StorageErrors.cs`, `StorageMetrics.cs`, `Persistence/` (`StorageDbContext`, `InitialStorage`), `Buckets/` (aggregate, rules for names and types, endpoints, events), `Files/` (aggregate, name rules, `FileEndpoints` with the definition list mapped twice, `UploadReader`, `MimeSniffer`, `DownloadResult`, events), `Access/StorageAccess.cs`, `Blobs/` (`IBlobStore`, `BlobKey`, `LocalBlobStore`, `StorageRootCheck`), `Cleanup/` (`storage_projects` consumer, `storage.forget_project`, `storage.delete_blobs`, `storage.sweep`) |
| `server/src/Orvano.Wire/Ids/BucketId.cs`, `FileId.cs` | `bkt_` and `fil_` typed IDs |
| `server/src/Orvano.Infrastructure/Api/Contract/` | The multipart request and binary response shapes in the export and lint |
| `server/src/Orvano.Host/Program.cs`, `Orvano.Host.csproj`, `Orvano.slnx`, `server/src/Orvano.AppHost/AppHost.cs` | Wire the module; the AppHost sets `Storage__RootPath` to a git ignored `.orvano/storage` under the repo |
| `server/tests/...` | Integration tests per AC, `ContractCases`, unit tests for names, types, sniffing and keys, the architecture reference rule |
| `tools/Orvano.SdkGen/`, `tools/fixtures/sdk-contract/` | The two shapes in the reader, model, both targets and templates; the fixture |
| `sdks/ts/orvano/src/core/`, `sdks/dart/orvano/lib/src/client/` | Form bodies and binary answers in the transports; `OrvanoUpload` in Dart |
| `deploy/` | Compose volume and setting, the Dockerfile restore line, the README backup note |
| `.github/scripts/ci-changes.sh` | The new project's paths |
| `website/src/content/docs/docs/storage/buckets-files.mdx`, `website/samples/` | The page and its compiled sample |

### Data model

```
storage.buckets
  id                  uuid        PK (UUIDv7, shown as bkt_…)
  project_id          uuid        NOT NULL, project wall, indexed
  name                text        NOT NULL, ^[a-z0-9][a-z0-9_-]{0,62}$
  max_file_size       bigint      NOT NULL, > 0
  allowed_mime_types  text[]      NOT NULL DEFAULT '{}'
  public              boolean     NOT NULL DEFAULT false
  created_at          timestamptz NOT NULL
  updated_at          timestamptz NOT NULL
  UNIQUE (project_id, name)

storage.files
  id           uuid        PK (UUIDv7, shown as fil_…)
  project_id   uuid        NOT NULL, project wall
  bucket_id    uuid        NOT NULL REFERENCES storage.buckets(id) ON DELETE CASCADE
  name         text        NOT NULL COLLATE "C" (1 to 1,024 UTF-8 bytes)
  size         bigint      NOT NULL, >= 0
  mime_type    text        NOT NULL
  sha256       bytea       NOT NULL, 32 bytes
  owner_id     uuid        NULL (an app user's ID; no foreign key, users live in auth)
  metadata     jsonb       NOT NULL DEFAULT '{}' (an object)
  blob_id      uuid        NOT NULL UNIQUE (names the bytes)
  created_at   timestamptz NOT NULL
  updated_at   timestamptz NOT NULL
  INDEX (project_id, bucket_id, name, id)
```

Relationships: a project has many buckets (1:N), a bucket has many files (1:N, cascade on delete). `owner_id` references an app user by ID only (spec 0030's owner rule reads it in 43); a deleted user's files keep the ID, which then matches no one.

### Flows

**Upload** (both route sets, one handler):
1. Resolve the bucket by name in the project (`404` `storage.bucket_not_found`), then `StorageAccess.CanCreate(caller, bucket, owner)` (`404` the same under rules).
2. Compute the limit (AC-8), refuse an oversized `Content-Length`, raise the request's body size feature to the limit plus 64 KiB.
3. Read parts with `MultipartReader`; text parts into memory (16 KiB cap), the `file` part through `BlobWriter` into `<RootPath>/tmp/<random>`: count bytes (stop past the limit), hash with SHA-256, keep the first 512 bytes for the sniffer. Validate text fields after the body ends.
4. Decide the type (AC-9) and check the bucket's allow list.
5. Dry run: record the file, delete the temporary file. Else move it to its key (create folders, `File.Move` without overwrite).
6. Open the module transaction: insert the row, write `storage.file.created` and its audit row, commit through the outbox commit path. On any failure after step 5, delete the blob and rethrow.

**Replace**: as upload for the bytes; then in the transaction lock the row `FOR UPDATE` (gone: delete the new blob, `404`), update it, queue `storage.delete_blobs` with the old key, write `storage.file.updated`.

**Download**: resolve bucket and file, `CanRead`, open the blob (`OpenReadAsync`, seekable on local disk), set the headers of AC-11, answer with ASP.NET's file result (ranges, `ETag`, `If-None-Match`). A file whose bytes are missing on disk answers `404` `storage.file_not_found` and logs an error.

**Delete file / bucket**: lock, delete rows, queue the job, write the event and audit row, commit.

### API surface

All under `/v1`, `.RequiresProject()`, JSON bodies unless noted. `{bucket}` is the bucket name, `{file_id}` a `fil_` ID.

| Name | Method and path | Surface, access | Success |
|---|---|---|---|
| `bucket.list` | `GET /storage/buckets` | management, viewer, agents `storage.read`, MCP `list_buckets` | `200` `Page<Bucket>` |
| `bucket.create` | `POST /storage/buckets` | management, developer, agents `storage.write`, MCP `create_bucket` | `201` `Bucket` |
| `bucket.get` | `GET /storage/buckets/{bucket}` | management, viewer, agents `storage.read` | `200` `Bucket` |
| `bucket.update` | `PATCH /storage/buckets/{bucket}` | management, developer, agents `storage.write` | `200` `Bucket` |
| `bucket.delete` | `DELETE /storage/buckets/{bucket}` | management, developer, no agents | `204` |
| `file.list` / `bucket_file.list` | `GET /storage/{bucket}/files` / `GET /storage/buckets/{bucket}/files` | client guests + `storage.read` / management viewer, agents `storage.read`, MCP `list_files` | `200` `Page<StoredFile>` |
| `file.upload` / `bucket_file.upload` | `POST .../files` (`multipart/form-data`) | `storage.write` / developer, agents `storage.write` | `201` `StoredFile` |
| `file.get` / `bucket_file.get` | `GET .../files/{file_id}` | read | `200` `StoredFile` |
| `file.download` / `bucket_file.download` | `GET .../files/{file_id}/content` | read | `200` or `206` binary |
| `file.update` / `bucket_file.update` | `PATCH .../files/{file_id}` | write | `200` `StoredFile` |
| `file.replace` / `bucket_file.replace` | `POST .../files/{file_id}/content` (`multipart/form-data`) | write | `200` `StoredFile` |
| `file.delete` / `bucket_file.delete` | `DELETE .../files/{file_id}` | write | `204` |

The response type is `StoredFile` in the contract (not `File`, which collides with the TypeScript and Dart built ins). The bucket name `buckets` is reserved because `/storage/buckets/...` and `/storage/{bucket}/...` share a prefix (the literal route wins).

Errors: `storage.bucket_not_found` (404), `storage.bucket_exists` (409), `storage.bucket_limit_reached` (409), `storage.file_not_found` (404), `storage.file_too_large` (413), `storage.mime_type_not_allowed` (415), `storage.upload_invalid` (400), `storage.unavailable` (503, the disk failed: full, read only, gone), plus `request.validation_failed`, the project, access and CSRF codes.

### Events

| Type | Resource | Payload |
|---|---|---|
| `bucket.created`, `bucket.updated` | none | `bucket_id`, `name`, `max_file_size`, `allowed_mime_types`, `public` |
| `bucket.deleted` | none | `bucket_id`, `name`, `file_count` |
| `storage.file.created`, `storage.file.deleted` | bucket name | `file`: the file exactly as the API answers it (`id`, `bucket`, `bucket_id`, `name`, `size`, `mime_type`, `sha256`, `owner_id`, `metadata`, `created_at`, `updated_at`) |
| `storage.file.updated` | bucket name | `file` after the change, `content_replaced` (boolean) and `old_owner_id` (the owner before, so a subscriber sees a file leave its view) |

The envelope carries the project, actor and time (spec 0008). Realtime (49) filters `storage.{bucket}` subscribers by `owner_id` and the bucket's rules once 43 exists.

### MIME rules

- Declared type: the `file` part's `Content-Type`, lowercased, parameters dropped, accepted when it matches `^[a-z0-9][a-z0-9!#$&^_.+-]{0,126}/[a-z0-9][a-z0-9!#$&^_.+-]{0,126}$`.
- Sniffed type: from the first 512 bytes, by this table. An unrecognised start sniffs nothing. Weak signatures (BMP's `BM`, ICO, MP3 frame sync, text formats) are left out on purpose.

| Signature (hex or text) at offset | Kind | Type |
|---|---|---|
| `89 50 4E 47 0D 0A 1A 0A` at 0 | exact | `image/png` |
| `FF D8 FF` at 0 | exact | `image/jpeg` |
| `GIF87a` or `GIF89a` at 0 | exact | `image/gif` |
| `RIFF` at 0 and `WEBP` at 8 | exact | `image/webp` |
| `RIFF` at 0 and `WAVE` at 8 | exact | `audio/wav` |
| `RIFF` at 0 and `AVI ` at 8 | exact | `video/x-msvideo` |
| `II*\0` or `MM\0*` at 0 | exact | `image/tiff` |
| `%PDF-` at 0 | exact | `application/pdf` |
| `1F 8B 08` at 0 | exact | `application/gzip` |
| `37 7A BC AF 27 1C` at 0 | exact | `application/x-7z-compressed` |
| `Rar!` `1A 07` at 0 | exact | `application/vnd.rar` |
| `00 61 73 6D` at 0 | exact | `application/wasm` |
| `ID3` at 0 | exact | `audio/mpeg` |
| `fLaC` at 0 | exact | `audio/flac` |
| `PK 03 04` at 0 | container, keeps a declared `application/*` | `application/zip` |
| `ftyp` at 4, brand at 8 | container, keeps a declared `video/*`, `audio/*` or `image/*` | `avif` `image/avif`; `heic`, `heix`, `mif1` `image/heic`; `qt  ` `video/quicktime`; `M4A ` `audio/mp4`; else `video/mp4` |
| `OggS` at 0 | container, keeps a declared `audio/*`, `video/*` or `application/ogg` | `application/ogg` |
| `1A 45 DF A3` at 0 | container, keeps a declared `video/*` or `audio/*` | `video/webm` |
- Allow list entries: the same grammar, or `type/*`.

### Value sourcing

| Value | Source |
|---|---|
| project | `ITenantContext.ProjectId` (key's own project or `Orvano-Project`) |
| caller, bypass | `ICallerDatabase.Caller` (`PermissionCaller`), no tenant transaction opened |
| bucket rules | `StorageAccess.RulesOf(bucket)`, `PermissionRules.Empty` in this feature |
| bucket `max_file_size` default | the smaller of 50 MiB and `Storage:MaxFileSize` |
| request size limit | the smaller of the bucket's `max_file_size` and `Storage:MaxUploadSize` |
| file `name` | the `name` part, else the `file` part's `filename`; else `400` `required` |
| declared type | the `file` part's `Content-Type` |
| `mime_type` | the sniffer, else the declared type, else `application/octet-stream` |
| `size`, `sha256` | counted and hashed while streaming |
| `owner_id` | the `owner_id` part (bypass callers only in this feature), else `null` |
| `metadata` | the `metadata` part, else `{}` |
| `blob_id`, file and bucket IDs | UUIDv7 made by the handler |
| `created_at`, `updated_at`, event times | one clock read per change (`TimeProvider`) |
| download file name | the last `/` segment of `name` |
| `ETag` | the stored `sha256` |
| `Last-Modified` | `updated_at` |
| `file_count` on `bucket.deleted` | the count of rows the delete removed |

### Key invariants

- No path on disk is built from request text: keys come only from typed IDs, and `LocalBlobStore` checks the key grammar and that the full path stays under `RootPath`.
- A file row always names bytes that exist, except for the moments between a commit and its delete job (bytes the API no longer serves) and after disk loss (answered `404` and logged).
- Every change writes its event and audit row in its transaction; byte removal is always a job queued in that same transaction.
- Every download carries `attachment`, `nosniff` and the sandboxing CSP.
- No request buffers a whole upload in memory.

### Security model

- Access: only `StorageAccess` decides, from `PermissionCaller` and the bucket's rules; under rules every bucket is closed in this feature (fail closed). Members are gated by role marks (viewer reads, developer changes), CSRF on the console's changes, agents by scope and their issuer's live role.
- Uploaded content never runs on the Orvano origin (AC-11); types are sniffed so the stored type is not only the uploader's claim.
- Path traversal is impossible by construction (AC-10) and tested.
- Size limits stop disk exhaustion per request; the bucket count is capped. Total disk use is bounded only by the volume (quotas per plan are out of v1 scope).
- Files are created mode 600 and folders 700; the container runs as the non root app user who owns the volume.

### Configuration required

`Storage:` (`StorageOptions`, `ValidateOnStart`): `RootPath` (absolute, default `/var/lib/orvano/storage`, Compose `ORVANO_STORAGE_PATH`), `MaxUploadSize` (1 MiB to 5 GiB, default 100 MiB), `MaxFileSize` (1 MiB to 1 TiB, default 5 GiB), `MaxBucketsPerProject` (1 to 10,000, default 100). Test hosts use a fresh temporary folder per factory.

### Observability

Meter `Orvano.Storage`: `orvano.storage.uploads` (by outcome: `created`, `replaced`, `too_large`, `type_refused`, `invalid`, `failed`), `orvano.storage.upload.bytes` (histogram), `orvano.storage.downloads` (by status), `orvano.storage.blobs.deleted`, `orvano.storage.sweep.removed`. Logs: a missing blob on download (error), a failed blob delete (warning, the job retries), the sweep's counts (information).

### Docs site

`/docs/storage/buckets-files/`: buckets and their limits, uploading with a server key, listing, downloading, replacing, deleting, the download headers and why, and what permissions (43) will add. The sample compiles under `website/samples/`.

### Critical test scenarios

- Bucket create, read, list, update, delete, limits and name rules, the reserved name, the count cap, events and audit rows (AC-2 to AC-5, AC-17).
- Upload, get, list with prefix and paging, update, replace, delete through both route sets with a key and a member; an agent with and without `admin`; a user and a guest get `404` (AC-6, AC-7, AC-12 to AC-14).
- The size limit by `Content-Length`, by streaming with chunked encoding, exactly at the limit, and an empty file; nothing left on disk after each refusal (AC-8).
- Sniffing against a lying declared type, the allow list with exact and wildcard entries, `415` (AC-9).
- Path traversal names and the blob key guard (AC-10).
- Download headers for HTML, SVG and PNG, `Range`, `If-None-Match`, a Unicode file name (AC-11).
- Replace keeps the ID and changes the hash, the old blob is deleted by the job; replace racing delete; dry run leaves no trace; idempotent replay (AC-13 to AC-16).
- Project delete removes rows and folder; the sweep removes an orphan and a stale temporary file and keeps a live blob (AC-15, AC-18).
- Startup refuses a relative or unwritable root (AC-19).
- Contract cases for all 19 operations; SdkGen reader and target tests for both shapes; SDK unit and integration tests (AC-20, AC-21).

### Handed to later specs

- **43**: rules per bucket (set like table rules), `StorageAccess.RulesOf`, the owner rule with `owner_id` set to the caller on a user's upload, list filtered by owner in SQL, `public` buckets readable by anyone, signed expiring URLs, and inline serving for safe types where it makes sense.
- **44**: tus resumable uploads writing through the same `BlobWriter` checks and ending in the same insert; the SDKs pick the mode.
- **45**: an S3 `IBlobStore` chosen by `Storage:Backend`; the sweep's `ListAsync` and the delete job already go through the interface. Done: [spec 0047](../0047-s3-compatible-storage/index.md).
- **46**: transforms read through `IBlobStore` and cache under `RootPath/cache`.
- **47**: the `file` column stores a `fil_` ID; reading a row resolves a link through `file.get`.
- **48**: the console uses `@orvano/management`'s `bucket` and `bucket_file` services.
- **49**: realtime subscribes to `storage.file.*` by bucket name.

## Build plan

1. The thread: the module skeleton, IDs, options and root check, `InitialStorage`, `LocalBlobStore`, `bucket.create` and `bucket.get`, `file.upload` and `file.download` on both route sets with the headers, events and audit rows, the Host and AppHost wiring, the contract export with the two new shapes and their contract cases, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-6**, **AC-7**, **AC-11**, **AC-17**, **AC-19**, **AC-20**
2. Limits and rules: size by length and by stream, sniffing and the allow list, name rules and the traversal tests, the bucket cap and reserved name, satisfies **AC-8**, **AC-9**, **AC-10**
3. The rest of the surface: bucket list, update, delete; file list, get, update, replace, delete; the delete job, the sweep, the project cleanup, dry run and idempotency, satisfies **AC-4**, **AC-5**, **AC-12** to **AC-16**, **AC-18**
4. SDKs: SdkGen shapes, fixture, both transports, regenerated packages, unit and integration tests, MCP tool marks, satisfies **AC-20**, **AC-21**
5. Close: Compose volume and setting, Dockerfile, `ci-changes.sh`, docs page and sample, sidebar test, AGENTS rows, satisfies **AC-19**, **AC-22**

## Consequences

**Positive**:
- Storage works end to end on every surface that exists (API, SDKs, MCP), with the seams 43 to 49 need already in place.
- Uploaded files cannot run as pages or escape their folder, by construction.
- The SDK generator now handles file bodies, which functions and sites will reuse.

**Negative / tradeoffs**:
- Until 43, app users and guests cannot use storage at all; only servers, members and `admin` agents can.
- Downloads are always attachments, so an app cannot show an image straight from Orvano until 43 or 46.
- Local disk ties the bytes to one server; backups must include the volume (45 adds S3).
- A crash can leave orphan bytes for up to a day until the sweep.
- An idempotent upload replays on the same key and length even with different bytes (the streamed body is not hashed).

**Neutral**:
- The bucket count per project is capped at 100 by default.
- SDK downloads hold the whole file in memory until signed URLs (43).
- The idempotency middleware learns to keep a claim alive while a streamed body is read (`.WithStreamedBody()`), a small Infrastructure change.
- File names are not unique; two files can share a name.

## Follow-up

- [ ] Total disk use per project is bounded only by the volume (quotas per plan are out of scope for v1, `docs/scope/index.md`); surface disk use in the storage console (48).
- [x] `orvano storage ls|cp|rm` and buckets in `orvano.json`, with features 66 (config as code) and 67 (full CLI command set).
- [ ] Agent bucket delete through the approval queue (feature 75).
