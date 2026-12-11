# Scope: Storage

Buckets and files with the same permission language as the database. Part of the [Orvano scope](index.md).

## M4 (Phase 2: Core services)

### 42. Buckets & files · done
The thinnest storage thread: make a bucket, put a file in it, get it back.
**Done when:** a bucket carries a name, a max file size, allowed MIME types and a public or private flag; files can be uploaded in one request, downloaded, listed, replaced and deleted; metadata (owner, size, MIME, `SHA-256`, custom JSON) lives in Postgres and bytes on local disk; uploaded files are served as downloads with a strict CSP so they cannot run as pages.
Spec [0041](../specs/0041-buckets-files/index.md) · code `server/src/Modules/Orvano.Modules.Storage/`
- [x] Design it (spec): `/architect buckets & files`
- [x] Build it: `/develop buckets & files`
  - [x] The thread: the Storage module, bucket create and get, upload and download on both route sets with the headers, events, contract shapes (AC-1 to AC-3, AC-6, AC-7, AC-11, AC-17, AC-19, AC-20)
  - [x] Limits and rules: size, sniffing and allow lists, names and path traversal (AC-8 to AC-10)
  - [x] The rest of the surface: bucket list, update, delete; file list, get, update, replace, delete; jobs, sweep, cleanup, dry run, idempotency (AC-4, AC-5, AC-12 to AC-16, AC-18)
  - [x] SDKs and MCP: generator shapes, transports, regenerated packages, tools (AC-20, AC-21)
  - [x] Close: Compose, Dockerfile, docs page and sample (AC-19, AC-22)
- [x] Verify it: `/check verify buckets & files`
- [x] Test it: `/test buckets & files` (path traversal, limits and headers, asked for by the parent session)

### 43. Storage permissions & signed URLs · done · Beta
Who may read and write files. A gap here leaks private files, so it gets the stricter tier.
**Done when:** bucket rules and the owner rule use the same permission engine as the database; private files need a valid session or a signed URL that expires; public buckets serve plain URLs; tests prove one user cannot read another user's private file.
Spec [0043](../specs/0043-storage-permissions-signed-urls/index.md) · code `server/src/Modules/Orvano.Modules.Storage/`
- [x] Design it (spec): `/architect storage permissions & signed urls`
- [x] Build it: `/develop storage permissions & signed urls`
  - [x] The thread: rule columns, bucket rules on create and update, the read path under rules with list filtering (AC-1, AC-2, AC-4, AC-5, AC-8, AC-17, AC-18)
  - [x] Writes under rules: upload owner, update, replace, delete, the agent refusal, the isolation suite (AC-3, AC-6, AC-7, AC-9)
  - [x] Links: signing, `file.serve`, headers, the `files` rate tier (AC-10 to AC-15)
  - [x] Realtime: stored read rules and `storage.file.left` (AC-16)
  - [x] Surfaces: contract, SDKs, MCP descriptions, docs page and samples (AC-19 to AC-21)
- [x] Verify it: `/check verify storage permissions & signed urls` ([report](../reviews/2026-12-10-verify-storage-permissions.md))
- [x] Test it: `/test storage permissions & signed urls` (isolation by API, SDK and signed link; expiry, forgery and voiding; public links; scopes; headers; realtime agreement)

### 44. Resumable uploads · done · Beta
Large files upload in chunks and survive a dropped connection. A gap here leaks or corrupts files, so it gets the stricter tier.
**Done when:** files above about 10 MB upload in chunks over the tus protocol; the SDKs pick the mode on their own and resume after a dropped connection.
Spec [0045](../specs/0045-resumable-uploads/index.md) · code `server/src/Modules/Orvano.Modules.Storage/Uploads/`
- [x] Design it (spec): `/architect resumable uploads`
- [x] Build it: `/develop resumable uploads`
  - [x] The thread: `storage.uploads`, `UploadKey` and the blob store methods, `.Tus()`, create, append, head, get and the finish on both route sets, the contract and its checker (AC-1 to AC-3, AC-6, AC-8, AC-9, AC-15, AC-17)
  - [x] Checks and safety: access and limits on every chunk, the lease, dropped connections, caps (AC-4, AC-5, AC-7, AC-11, AC-12, AC-14)
  - [x] The rest of the server: cancel, expiry and trim, sweep, cascades, dry runs, CORS, meters (AC-10, AC-13, AC-16, AC-18, AC-19)
  - [x] SDKs: TypeScript, Dart and Flutter mode choice and resume, tests (AC-20 to AC-22)
  - [x] Close: docs page and samples, Compose verify through Caddy (AC-19, AC-23)
- [x] Verify it: `/check verify resumable uploads` ([report](../reviews/2026-12-10-verify-resumable-uploads.md))
- [x] Test it: `/test resumable uploads` (isolation across keys, users, agents and projects; offsets and the lease; limits across chunks; trim; dropped connections; path traversal)

### 45. S3 compatible storage · done
A second place to keep the bytes, for people who do not want them on the server's disk.
**Done when:** an instance can store bytes in any S3 compatible store instead of local disk through config alone, with the same behavior.
Spec [0047](../specs/0047-s3-compatible-storage/index.md) · code `server/src/Modules/Orvano.Modules.Storage/Blobs/`
- [x] Design it (spec): `/architect s3 compatible storage`
- [x] Build it: `/develop s3 compatible storage`
  - [x] The thread: settings, `S3BlobStore` commit, read and delete, the store choice, the test S3 server, one round trip (AC-1, AC-2, AC-4, AC-7)
  - [x] Same bytes and resumable: checksums, multipart, the finish's send before its transaction (AC-5, AC-6)
  - [x] Deletes, sweep and startup safety: prefix deletes, stale multipart aborts, probe, marker and sample check (AC-3, AC-8 to AC-12, AC-14)
  - [x] Both backends and close: the storage suite on S3 in CI, Compose, the docs page (AC-4, AC-13)
- [x] Verify it: `/check verify s3 compatible storage`
- [x] Test it: `/test s3 compatible storage` (the storage suite on both backends, isolation and traversal on S3)

### 46. Image transforms · done · Beta
Resize and convert images on the way out. A gap here leaks private images or lets one upload take the server down, so it gets the stricter tier.
**Done when:** `?w=&h=&fit=&format=&q=` returns a transformed image; results are cached on disk under a size cap; output dimensions are limited to stop abuse.
Spec [0049](../specs/0049-image-transforms/index.md) · code `server/src/Modules/Orvano.Modules.Storage/Transforms/`
- [x] Design it (spec): `/architect image transforms`
- [x] Build it: `/develop image transforms`
  - [x] The thread: SkiaSharp, parameters, geometry, the transformer and the download branch on both surfaces after access, errors and settings (AC-1 to AC-7, AC-16, AC-17)
  - [x] The cache and the gate: temporary files, the index, admission, trim, deletes and sweep, headers and `304` (AC-8 to AC-11, AC-13)
  - [x] Links: `v2` signatures, `sign_url` parameters, `file.serve` query rules (AC-14, AC-15)
  - [x] Safety and backends: security and bomb tests, the S3 run, meters (AC-6 to AC-8, AC-12, AC-18)
  - [x] Surfaces and close: contract, SDKs and `publicFileUrl`, smoke test, docs page (AC-17, AC-19 to AC-21)
- [x] Verify it: `/check verify image transforms`
- [x] Test it: `/test image transforms` (access before transform, bombs and caps, cache poisoning across projects and files, signed transform links, abuse limits)

### 47. File column link · done · Beta
Wires the database's `file` column type to storage. A gap here hands out links to files a caller may not read, or deletes files a caller may not delete, so it gets the stricter tier.
**Done when:** a `file` column references a stored file; reading the row returns a usable link to it; deleting a row can optionally delete its files.
Spec [0051](../specs/0051-file-column-link/index.md) · code `server/src/Modules/Orvano.Modules.Storage/References/`, `server/src/Modules/Orvano.Modules.Database/Rows/RowLinks.cs`
- [x] Design it (spec): `/architect file column link`
- [x] Build it: `/develop file column link`
  - [x] The thread: `IFileReferences`, `bucket` and `on_row_delete` with the bucket check, `fil_` values, the write check, links on every answer, settings (AC-1 to AC-7, AC-13, AC-14, AC-18)
  - [x] Links everywhere and failure: transaction steps, expansions, realtime filters, the fallback, meters (AC-5, AC-7, AC-8, AC-19)
  - [x] Row delete: the queue, the `storage.delete_row_files` job, failure halfway (AC-9, AC-10, AC-12)
  - [x] Isolation suite over HTTP (AC-11)
  - [x] Surfaces and close: typed models, SDKs, MCP descriptions, console, docs page (AC-15 to AC-17, AC-20)
- [x] Verify it: `/check verify file column link` ([report](../reviews/2026-12-10-verify-file-column-link.md))
- [x] Test it: `/test file column link` (links never reach a file the caller cannot read, nor another bucket's or project's; deletes under rules and failure halfway; cascades, drops and a bucket made again)

### 48. Storage console · in-progress · Beta
The console pages for buckets and files.
**Done when:** the console lists buckets, browses files with previews, uploads by drag and drop, and edits bucket settings and rules.
Inherits from feature 43 (spec 0043): the rules editor sends `rules` on `bucket.update` with only the changed lists, and previews load through `bucket_file.sign_url` links, since downloads are attachments. Signing many files in one call, for a gallery, is answered by `thumbnail` on the new management `bucket_file.browse` (spec 0052).
Spec [0052](../specs/0052-storage-console/index.md) · code `console/src/storage/`, `server/src/Modules/Orvano.Modules.Storage/Files/FileBrowse.cs`
- [x] Design it (spec): `/architect storage console`
- [x] Build it: `/develop storage console`
  - [x] The thread: `bucket_file.browse` with folders and paging, contract and SDK; the Storage frame, Buckets panel, landing and the Files tab listing one level (AC-1 to AC-3, AC-6, AC-7, AC-9)
  - [x] Server hardening and previews: thumbnails, access, isolation and silence tests; list and grid, the thumbnail loader, the file sheet, download and links (AC-4, AC-5, AC-10 to AC-13)
  - [x] Uploads: the resumable services, queue, drop zone and folder walk, tray, cancel, pause, resume and reload resume (AC-14 to AC-17)
  - [x] Changes: New bucket, Settings, the shared rules editor and Rules tab, file edit, replace and deletes (AC-8, AC-13, AC-18 to AC-20)
  - [x] Roles, accessibility and docs: viewer views, axe in both themes, the docs page (AC-21 to AC-23)
- [x] Verify it: `/check verify storage console` ([report](../reviews/2026-12-10-verify-storage-console.md))
- [ ] Test it: `/test storage console` (roles in the UI and the server, upload failure and resume, large lists, empty and error states, axe)

## Deferred
- **Folders and batch signed links for apps**: client twins of `bucket_file.browse` (folder listing and thumbnail links under rules), from spec 0052
- **Delete a folder**: every file under a prefix in one server job, from spec 0052
- **CDN**: files served from an edge network
- **Antivirus scanning**: check uploads for malware
- **File versioning**: keep older copies of a file
- **Customer managed keys**: encryption keys the user controls
