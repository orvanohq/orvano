# Verify: Buckets and files · spec 0041 · updated 2026-12-09 (run against the SDK test server)

_Steps derived from spec 0041 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): run the AppHost (or Postgres plus the host with `Storage__RootPath` pointing at an empty folder you can list), claim the instance or sign in as an admin, create a project, and create a server API key with `storage.read` and `storage.write`. Keep a `psql` open on the same database and a shell on the storage folder. In the commands below, `$K` is the key, `$P` the project ID and `$O` the server's address.

## Startup and the module

- [x] `\dt storage.*` → `buckets` and `files`; `SELECT relrowsecurity FROM pg_class WHERE relname IN ('buckets','files')` → both `t`; `storage.__EFMigrationsHistory` holds only `InitialStorage` → AC-1
- [x] The storage folder holds `projects/` and `tmp/`, mode `700` → AC-19
- [x] Stop the host, set `Storage__RootPath=relative/path`, start → it stops at once naming `Storage:RootPath`; point it at a read only folder → it stops naming the path → AC-19

## Buckets

- [x] As the admin, `POST /v1/storage/buckets` with `{"name":"photos","max_file_size":1048576,"allowed_mime_types":["image/png","image/*","image/png"]}` → `201`, `Location`, `id` starts `bkt_`, `allowed_mime_types` is `["image/*","image/png"]`, `public` is `false` → AC-2
- [x] The same name again → `409` `storage.bucket_exists`; the name `buckets` or `Photos` → `400` `request.validation_failed` → AC-2
- [x] `GET /v1/storage/buckets` and `/v1/storage/buckets/photos` → the list by name and the bucket; `/v1/storage/buckets/nope` → `404` `storage.bucket_not_found` → AC-3
- [x] `PATCH /v1/storage/buckets/photos` with `{"public":true}` → `200`, one `bucket.updated` audit row; the same body again → `200` and no new row → AC-4
- [ ] As a viewer, `POST /v1/storage/buckets` → `403` `auth.role_required`; reads work → AC-2, AC-3

## Upload and download

- [x] `curl -H "Authorization: Bearer $K" -F "file=@cat.png;type=image/png" -F name=pets/cat.png -F 'metadata={"a":1}' $O/v1/storage/photos/files` → `201`, `fil_` ID, `size`, `mime_type` `image/png`, `sha256` equal to `shasum -a 256 cat.png` → AC-7
- [x] The storage folder now holds `projects/<prj>/<bkt>/<xx>/<32 hex>` mode `600`, and nothing named `cat.png` anywhere → AC-10
- [x] `curl -D - $O/v1/storage/photos/files/<id>/content -H "Authorization: Bearer $K" -o out.png` → `200`, `Content-Disposition: attachment; filename="cat.png"; filename*=UTF-8''cat.png`, `X-Content-Type-Options: nosniff`, `Content-Security-Policy: default-src 'none'; sandbox; frame-ancestors 'none'`, `Cache-Control: private, no-cache`, `ETag` the quoted hash; `out.png` equals `cat.png` → AC-11
- [x] Upload `page.html` holding a `<script>` (to a bucket with no allow list) and open its download URL in a browser with the key added by an extension or a proxy → it saves as a file and never renders → AC-11
- [x] `Range: bytes=0-9` → `206` with 10 bytes; `Range: bytes=999999-` → `416`; `If-None-Match` with the ETag → `304` → AC-11
- [x] Upload a name `résumé "final";%.pdf` → the download's `filename` is ASCII with `_` for each unsafe character and `filename*` holds the full name percent encoded → AC-11

## Limits

- [x] Upload a 1 MiB file plus one byte to `photos` → `413` `storage.file_too_large` naming the limit, `Connection: close`; nothing new under `tmp/` or `projects/` → AC-8
- [x] The same with `curl -H "Transfer-Encoding: chunked"` → `413` → AC-8
- [x] Exactly 1 MiB, and an empty file (to a bucket with no allow list) → `201` → AC-8
- [x] A PDF declared `image/png` → `415` `storage.mime_type_not_allowed` naming `application/pdf`; a PNG declared `text/plain` → stored as `image/png` → AC-9
- [x] Names `../../etc/passwd`, `a/./b`, `a\b`, `/a` → `400` `request.validation_failed`; `%2e%2e/x` and `...` → stored as plain text names; still nothing outside the project's folder → AC-10
- [x] A JSON body, raw bytes with no content type, a form with no `file` part and a form with an extra part → `400` `storage.upload_invalid` → AC-7

## The rest of the surface

- [x] `GET /v1/storage/photos/files?prefix=pets/&limit=1` → one file and a `next_cursor`; the next page → the rest, ordered by name → AC-12
- [x] `PATCH .../files/<id>` with `{"name":"pets/kitten.png","owner_id":"usr_..."}` → `200`, `storage.file.updated` with `content_replaced: false` → AC-13
- [x] `POST .../files/<id>/content` with a new PNG → `200`, same `id`, new `sha256`; after the job runs the old blob file is gone → AC-13, AC-14
- [x] `DELETE .../files/<id>` → `204`; the blob is gone after the job runs; a later `GET` → `404` `storage.file_not_found` → AC-14
- [x] Upload with `Orvano-Dry-Run: true` → the answer's `effects.files[0]` is `{path, change: "create"}`; no row, no blob, nothing in `tmp/` → AC-16
- [x] Upload twice with one `Idempotency-Key` → the second answers `Idempotency-Replayed: true` with the same ID; one row → AC-16
- [x] `DELETE /v1/storage/buckets/photos` → `204`, one `bucket.deleted` with `file_count`; the bucket's folder is gone after the job → AC-5
- [ ] Delete the project → its rows and its `projects/<prj>` folder are gone after the jobs → AC-18

## Access and events

- [ ] Through the console twins `/v1/storage/buckets/photos/files` with the session → the same answers; a viewer cannot upload (`403`) → AC-6
- [x] An app user's access token, and a guest with only `Orvano-Project`, on `GET /v1/storage/photos/files` → `404` `storage.bucket_not_found` → AC-6
- [x] An agent token with `storage.read` but not `admin` → `list_buckets` on `/mcp` lists `photos`, `list_files` answers `404`; with `admin` and `storage.read` it lists the files → AC-6
- [x] `GET /v1/audit_events?target_type=file` → one row per file change, with the event's action and time → AC-17
- [x] `contract/events.yaml` lists the six storage events; `contract export --check` and `generate --check` print "current" → AC-17, AC-20, AC-21

## SDKs and docs

- [x] `dart test -P integration` and `pnpm --filter orvano test:integration` against `tools/Orvano.SdkTestServer` → the upload, list, download and delete tests pass → AC-21
- [x] `/docs/storage/buckets-files/` shows the page under a Storage group with the `upload-file.ts` sample → AC-22

## Notes from the 2026-12-09 run

- Three steps were not driven by hand: a viewer's `403` (no viewer member on the test server), the project delete cleanup, and the console twins through a browser session (they ran with a CLI token, which is the same admin on the same endpoints). Each is covered by a real host integration test that passed in the same session: `StorageFileTests` (access), `StorageCleanupTests` (project delete) and the 19 `ContractCaseTests` storage cases.
- The HTML download step ran with `curl`: the `attachment` disposition, `nosniff` and the sandbox CSP were on the answer.
- CORS exposes the download headers only when the request names its project with `Orvano-Project`, as every app request does; without it the CORS stage cannot know the project's origins.
