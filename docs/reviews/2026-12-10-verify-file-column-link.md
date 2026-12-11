# Verify, file column link (feature 47, spec 0051), 2026-12-10

**Branch**: `feat/file-column-link`
**Steps**: `docs/specs/0051-file-column-link/verify.md`
**Build approach**: Tracer Bullet. Run against a Release build of `Orvano.Host` with the pipeline on, a fresh Postgres 17 in Docker and a fresh storage folder, driven through the public API (a session for the console calls, a server key, two signed in users), a WebSocket for realtime, the docs sample with Node 26, and the console export in a browser.

## /check verify file column link · PASS

**All 21 steps met live, after one fix.**

Columns and migrations: a `file` column needs a valid `bucket` (`required`, `invalid_format`, `invalid` on a text column) and an existing one (`bucket_not_found`, on a dry run too); `schema.get` answers `bucket` and `on_row_delete` on file columns only; a bucket change warns `breaking` with no SQL, `on_row_delete: delete` warns `destructive` and lands in `confirm`, the same value is `no_change` (AC-1, AC-2).

Writes and links: a row answers `{id, url, expires_at}`, the link serves the PNG with no credential, `expires_at` sits on a five minute mark 60 to 65 minutes ahead and a second read answers the same URL (AC-3, AC-5, AC-6). User B reading A's row gets the ID with `url: null`; a public bucket answers the plain link with no expiry for both (AC-5, AC-11). B writing A's private file, a made up ID, a file of the wrong bucket and a file of another project all answer `422` `db.file_not_found` with bodies that differ only in the request ID and the echoed ID B sent, and nothing is written (AC-4, AC-11). A plain UUID is `invalid_value`, `photo.gt` is refused (AC-3). A replace voids the old link (`404`), a deleted file leaves the ID with `url: null` (AC-5). A `transaction.run` step, a relation expansion and an idempotent replay answer the same link object (AC-5). A realtime subscription with `photo=eq.<fil_ ID>` gets only the matching row; `core.events` payloads and the inspector show `fil_` text and no link, and audit diffs name columns only (AC-7).

Row delete: A's delete removes A's photo through the job, with `storage.file.deleted` and its audit row as `system`; a row of A holding B's file keeps B's file when A deletes it and removes it when the key does; a dry run, a refused delete and a failing transaction delete no file; setting `photo` to `null` and dropping a column delete no file (AC-9, AC-10, AC-12).

Surfaces: `schema.types` types the column as `OrvanoFileLink | null` in rows and `string | null` in inserts, and Dart reads it with `RowJson.fileLinkOrNull` (AC-15, AC-16). The console shows the ID with "Open" (a signed link, new tab, `noopener noreferrer`) or "No link", the row sheet refuses text that is not a file ID, Add column lists the project's buckets and both delete choices and its review line says "in bucket public, on row delete delete the file", and the row sheet's delete dialog says the file is deleted too (AC-17). The docs sample `file-column.ts` ran against this server: it printed the link and caught `db.file_not_found` (AC-20; the sidebar order is pinned by the docs Playwright suite).

Settings and failure: a 30 second `Storage:RowLinks:Lifetime`, and a `Lifetime` plus `Step` above `Storage:SignedUrls:MaxLifetime`, stop startup with a message naming the settings (AC-18). With `SELECT` on `storage.files` revoked from the app login, a row read answers `200` with `url: null` and a warning naming the project, bucket and error type only (AC-8, AC-19; the `failed` count is pinned by `FileColumnIsolationTests`).

### Found and fixed during verify

- **The write check answered `403` `db.permission_denied` when Storage could not answer.** It failed closed as AC-8 asks, but Storage's own `PostgresException` reached the rows error map, which read the revoked grant as the table's rules refusing the caller. `FileReferences.FindReadableAsync` now logs a warning and throws `FileCheckFailedException`, so the write answers `500` `internal.error` and changes nothing; `FileColumnIsolationTests` pins the status and code.
