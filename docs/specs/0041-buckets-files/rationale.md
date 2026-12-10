# 0041. Buckets and files: rationale

## Context

Feature 42 is the first storage feature of M4 (`docs/scope/storage.md`). The design spec locks storage for v1: buckets with a name, a size limit, allowed types, a public flag and rules; files with metadata in Postgres and bytes on local disk or S3; single request uploads for small files and tus above about 10 MB; bucket rules and the owner rule in the database's permission language; signed URLs; basic image transforms; a `file` column; and a console file browser. It also requires that uploaded files are served as downloads with a strict CSP so they cannot read dashboard cookies.

This feature is the thinnest thread through that: buckets, one request uploads, downloads, list, replace and delete, with the seams the next seven features need. Feature 49 (realtime) runs in parallel and consumes these events for its `storage.{bucket}` channel.

What earlier specs settle: one module per bounded context with its own schema and baseline migration (0001, 0005); the `/v1` conventions, idempotency and dry run (0006), with stage 9 already skipping endpoints that carry their own request size limit; the contract pipeline and its strict SDK generator (0007, 0015), which today accepts only JSON bodies and answers; the outbox and job queue (0008); roles (0011), projects and `project.deleted` cleanup (0012), scopes including `storage.read` and `storage.write` (0013); audit rows (0014); the permission engine's `PermissionCaller` and evaluator, usable without opening a tenant transaction (0030); twin route sets (0032); agent tokens and `.AllowsAgents` (0033); MCP tools as `.McpTool` marks (0035).

The engineer delegated every decision in this run (design to merge without questions), so each choice below is the recommended pick with its runner up.

## Options considered

### Option 1: A Storage module with platform tables, an internal blob store, streamed multipart uploads and one access check (chosen)

Metadata in `storage.buckets` and `storage.files` behind the project wall; bytes through `IBlobStore` with a local disk implementation keyed by typed IDs; uploads read with `MultipartReader` into a temporary file while counting and hashing; `StorageAccess` decides with the permission engine's evaluator and empty rules until 43; twin route sets; attachments under `nosniff` and a sandboxing CSP.

**Pros**: fits every module rule as is; no per project migration for storage schema changes; the evaluator is already proven equal to the RLS policies; S3, tus and rules plug in at named seams; nothing buffers a file in memory.
**Cons**: list filtering by owner (43) is code, not a policy; the SDK generator must learn two shapes; two route sets double the contract entries.

### Option 2: File metadata as a table in each project's schema, under compiled RLS policies

A `orvano_files` table created in every project schema, queried through `ICallerDatabase`, with bucket rules compiled into policies like table rules.

**Pros**: rules enforced by Postgres itself, the same as rows; list by owner is free.
**Cons**: every storage schema change becomes a migration across all project schemas (the startup repair would have to manage it); the bucket table would also need to live there or be joined across schemas; the provisioner and the SQL console's read policy grow; 43 still needs bucket level rules stored somewhere. More moving parts for a table apps never query directly.

### Option 3: Raw body uploads with metadata in headers

`POST` with the file as the body, its type as `Content-Type`, the name in the query and metadata as base64 JSON in a header.

**Pros**: no multipart parsing; trivially streamed; the SDK sends a `Blob` or bytes as is.
**Cons**: JSON in a header has size limits along proxies and is awkward to document; browsers' `FormData` and `curl -F` do not fit; the name and owner end up spread across query and headers. Multipart is the common shape for one request uploads.

### Option 4: Hand written SDK methods for upload and download

Keep the generator JSON only and mark the file operations as skipped, adding `upload` and `download` by hand to the TypeScript and Dart cores.

**Pros**: no generator change now.
**Cons**: two hand written copies drift from the contract; the generator needs a skip flag anyway; functions and sites will need file bodies too.

## Rationale

Option 1 keeps storage inside the rules every module already follows, and puts the work where it pays twice: the generator learns file bodies once; the access check already speaks the permission engine, so 43 changes one function and adds stored rules instead of reshaping endpoints. Option 2's safety comes from Postgres enforcing rules, but the evaluator is already proven against the policies by a 2,000 case equivalence test, and files are addressed by ID or prefix, not arbitrary filters, so the gain does not cover the cost of a table in every project schema. Option 3 is simpler to parse but worse for the people calling it. Option 4 saves a day now and costs it back every time the contract changes.

Security choices follow the design spec's isolation rule: downloads are attachments with `nosniff` and `default-src 'none'; sandbox` for every type, so even if a browser opened one, it could not run script or reach the origin's cookies. Paths are built from typed IDs only, so traversal is impossible rather than filtered, and the blob store checks the resolved path as a second wall.

## Evidence: shapes in the code today

- `JsonBodyMiddleware` (stage 9) skips endpoints with `IRequestSizeLimitMetadata`, and `IdempotencyMiddleware.RequestHashOf` falls back to `Content-Length` when the body was not buffered: a streamed endpoint is already anticipated.
- `ICallerDatabase.Caller` resolves the `PermissionCaller` without opening a transaction, and `PermissionRules.Empty` with `CanRead` and friends answers `true` for bypass callers and `false` for everyone else.
- `ApiScopes` already lists `storage.read` ("List and download files, make signed links") and `storage.write` ("Upload, replace and delete files").
- `EventTopic.Of("storage.file.created", "avatars")` is `storage.avatars.created`, the topic shape the design spec's webhook example `storage.avatars.*` expects.
- The SDK reader refuses any request body but `application/json` and any success answer but JSON, `202` or `204` (`ContractReader`), so the two shapes are new.

## Cross check

An independent read on another model (2026-12-09) confirmed the code claims (stage 9 skips endpoints with a size limit, the idempotency hash falls back to `Content-Length`, `ICallerDatabase.Caller` opens no transaction, `EventTopic` and the resource grammar fit bucket names, the SDK reader is JSON only) and raised these, all applied:

- The sniff table is now explicit (signatures, offsets, types), with weak signatures dropped, and container formats keep a compatible declared type (a docx would otherwise become `application/zip` and fail an Office allow list).
- Names are measured in UTF-8 bytes (1,024), `name` sorts with `COLLATE "C"` and `prefix` is a range scan; the btree row limit can no longer be hit.
- Multipart limits are concrete (4 parts, 32 KiB of text, 70 character boundary, 16 headers and 16 KiB per part), unknown parts and extra parts on replace are refused, the overhead allowance matches them.
- `PATCH` bodies follow spec 0006 (`Optional<T>`); `metadata: null` stores `{}`; metadata is measured as sent; `owner_id` is checked for shape only.
- `RecordFile` records blob keys, never names; `Location` follows the route set called; a missing blob answers `503` `storage.unavailable`.
- An idempotent upload with no `Content-Length` is refused (the hash would cover nothing), and the claim lock is kept alive while a long body streams, so a retry cannot run beside the first upload.
- `Content-Disposition`'s ASCII fallback replaces `"`, `\`, `;`, `%` and non ASCII; the CSP keeps `frame-ancestors 'none'`; CORS exposes the download headers and allows `Range` and `If-None-Match`.
- The effective request limit is the smallest of the bucket's limit and both instance limits, and the `413` names which; it closes the connection.
- The insert transaction holds the project and locks the bucket `FOR SHARE`, so an upload racing a bucket or project delete answers `404` and deletes its blob; bucket creates take a per project lock before counting.
- The sweep also removes folders of projects that no longer exist; reads open blobs with delete sharing.
- SDK downloads hold the file in memory until signed URLs; Dart uploads can stream from a byte stream.
- Known limits recorded: one long transaction to delete a bucket with millions of files; the contract declares only the download's `200`.

## References

None (the engineer delegated decisions; sources are the repo's own specs named above).
