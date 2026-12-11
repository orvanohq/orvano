# Verify: File column link · spec 0051 · written 2026-12-10

_Steps derived from spec 0051 acceptance criteria. `/check verify` runs these against the real app; `/test` locks the durable ones._

Set up once (recommended): start Postgres 17 in Docker and run `Orvano.Host` with a fresh database and a fresh `Storage__RootPath`, the pipeline on. Claim the instance, make a project with a web platform, and a server key with `database.*`, `storage.*` and `auth.*`. Make a bucket `private` with read, update and delete `["owner"]` and create `["users"]`, and a public bucket `public` with read `["any"]`. Make users A and B with a session each, and a PNG ready.

## Columns and migrations

- [x] Plan `create_table posts` with `add_column photo` (`file`, bucket `private`, `on_row_delete: "delete"`) and `cover` (`file`, bucket `public`) and rules read `["users"]`, create, update and delete `["owner"]` → applies; `schema.get` answers `bucket` and `on_row_delete` on both file columns and on no other column → AC-1
- [x] `add_column` of type `file` without `bucket` → `400` `request.validation_failed` entry `required`; `bucket: "Bad Name"` → `invalid_format`; `bucket` on a `text` column → `invalid` → AC-1
- [x] `add_column` with `bucket: "missing"` → `422` `db.migration_invalid` entry `bucket_not_found` on `operations[0].bucket`, on a dry run too → AC-2
- [x] `alter_column cover` to `bucket: "private"` → a `breaking` warning and no SQL statement; `alter_column cover on_row_delete: "delete"` → a `destructive` warning and `posts.cover` in `confirm`; the same value as stored → `no_change` → AC-2

## Writes and links

- [x] A uploads the PNG to `private`, creates a post with `photo` set to its `fil_` ID → `201`, and the row answers `photo` as `{id, url, expires_at}`; fetching `url` with no credential → `200` with the PNG → AC-3, AC-5
- [x] `expires_at` sits on a five minute mark between 60 and 65 minutes ahead; a second read within the same step answers the identical URL → AC-6
- [x] B reads A's post → `photo.url` and `photo.expires_at` are `null`, `photo.id` is the same; `cover` (a file in `public`) answers the plain public link with `expires_at: null` for both A and B → AC-5, AC-11
- [x] B writes A's private file ID, a made up `fil_` ID, a file of `public` into `photo`, and a file of another project → `422` `db.file_not_found` with the same body each time (request ID aside), and nothing is written → AC-4, AC-11
- [x] A plain UUID in `photo` → `400` `request.validation_failed` `invalid_value`; `filter=photo.gt.fil_…` → `400` → AC-3
- [x] A replaces the file → the old link answers `404` at `file.serve`; A deletes the file → the row still answers `photo.id` with `url: null` → AC-5, AC-11
- [x] A `transaction.run` step and a relation expansion (`comments?select=id,parent:post(photo)`) answer the same link object → AC-5
- [x] A realtime subscription to `db.posts` with `photo=eq.<fil_ ID>` receives the change; the event payload, the audit diff and the live event inspector show the `fil_` text, never a URL → AC-7

## Row delete

- [x] A deletes A's post → after the pipeline runs, A's photo is gone with `storage.file.deleted` and its audit row (actor `system`) → AC-9, AC-10, AC-12
- [x] A post of A holding B's file (written with the server key): A deletes the post → B's file stays; the key deleting the same kind of post → the file is deleted → AC-10, AC-12
- [x] A dry run delete, a refused delete and a delete inside a failing `transaction.run` → no `storage.delete_row_files` job in `core.jobs` → AC-9, AC-12
- [x] Updating `photo` to `null` or dropping the column deletes no file → AC-9

## Surfaces

- [x] `GET /v1/db/types?lang=ts` types `photo` as `OrvanoFileLink | null` in `row` and `string | null` in `insert`; `lang=dart` reads it with `RowJson.fileLinkOrNull` → AC-15, AC-16
- [x] Console, as a developer: the Rows tab shows the photo's ID with "Open" (opens the file in a new tab) and B's view shows "No link"; the row sheet takes a `fil_` ID and refuses other text; Add column offers the project's buckets and both row delete choices; Edit changes them through the review; both delete dialogs say the photo file is deleted too → AC-17
- [x] The docs page `/docs/storage/file-columns/` sits after "Transform images" and its sample runs against this server → AC-20

## Settings and failure

- [x] `Storage__RowLinks__Lifetime=00:00:30` → startup stops and names the setting; `Lifetime` plus `Step` above `Storage:SignedUrls:MaxLifetime` → startup stops naming both → AC-18
- [x] With Storage's link read failing, a row read still answers `200` with `url: null`, a warning names the project, bucket and error type only, and `orvano.storage.row_links` counts `failed` → AC-8, AC-19
