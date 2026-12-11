# Verify: Storage console · spec 0052 · updated 2026-12-10

_Steps derived from spec 0052 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): start Postgres and the host with `Console:RootPath` pointing at a fresh `console/out` (or run the AppHost), sign in to the console as an admin, and create a project with a server key that has `storage.write`. Invite a developer and a viewer and sign in as each in another browser profile when a step asks. Keep a few test files ready: a small PNG, a 30 MiB file, a text file, a zip, and a folder holding two levels of files.

## The browse endpoint

- [ ] `GET /v1/storage/buckets/photos/browse` as the viewer on a bucket with `a`, `a/b`, `a/photos/x.png`, `a/photos0` and a multibyte name after a folder → `200`, entries in bytewise order, the file `a` and the folder `a/` both present, `Cache-Control: no-store` → AC-1, AC-2
- [ ] The same call for a bucket the project does not have → `404` `storage.bucket_not_found`; with an API key, a user token and an agent token → the same status and code `sql_query.run` answers them → AC-1, AC-5
- [ ] Browse writes nothing: count `core.events`, `core.audit_events` and the idempotency rows before and after ten browses → unchanged → AC-1
- [ ] `prefix` of 1,025 bytes → `400` field `prefix` `too_long`; `%` and `_` in a prefix match literally → AC-2
- [ ] `limit=2`, then the `next_cursor` with another `prefix` or `thumbnail` → `400` `pagination.cursor_invalid`; `limit=0` or `201` → `pagination.limit_invalid` → AC-3
- [ ] A folder with 5,000 files beside 3 root files → the root page answers the folder and the 3 files in one page → AC-3
- [ ] `thumbnail=320` → each PNG, JPEG, WebP and GIF entry has a `thumbnail_url` that `file.serve` answers as WebP; changing any parameter in it → `404`; a zip has `null`; `thumbnail=15` or `513` → `400` `out_of_range` → AC-4
- [ ] Browse the same folder twice within 5 minutes → the same thumbnail links (expiry rounded down to 5 minutes) → AC-4
- [ ] A bucket and file of the same name in another project never show up; a thumbnail link names the request's project → AC-5
- [ ] `contract export --check` and `generate --check` pass; `@orvano/management` has `bucketFile.browse` → AC-6

## Buckets

- [ ] As the admin with no bucket → the empty state explains buckets and offers **New bucket**; as the viewer → a note and no button → AC-7
- [ ] **New bucket** `photos`, 10 MiB, `image/*` → it opens on its Files tab; the landing table shows Private, "10 MiB" and `image/*`; a second `photos` → "This project already has a bucket with this name." under the name → AC-8
- [ ] A name `Photos` or `buckets` → refused under the field before sending → AC-8
- [ ] Create 55 buckets with the key → the panel shows 50 and **Load more** → AC-7

## The file browser

- [ ] Upload the folder → folders show first by `path`, the breadcrumb links each level, opening a folder sets `prefix` and clears the filter → AC-9
- [ ] Type a name start in **Filter** → after a short pause only matching entries; the filter stays in the address after a reload → AC-9
- [ ] Open `?bucket=photos&prefix=nothing/here/` → "This folder is empty. Files you upload here create it."; a filter with no match and an empty bucket each show their own state → AC-10
- [ ] Switch to **Grid**, reload → still Grid; select files in List, then open another folder → the selection is gone → AC-10
- [ ] Upload 300 PNGs, open the folder, watch the network tab → at most 2 thumbnail requests at a time, only for rows near the screen → AC-11
- [ ] Set `Storage__SignedUrls__DefaultLifetime=00:01:00`, open a folder and wait 40 seconds, then scroll → the folder is read again once and the new links load → AC-11

## File sheet and links

- [ ] Open a PNG → a preview from a signed link with `w=1600&h=1600&fit=contain&format=webp&q=85`, the details, metadata as JSON, Copy file ID and Copy file name; Escape → focus back on the row → AC-12
- [ ] With transforms off (`Storage__Transforms__Enabled=false`) → the PNG preview falls back to the original → AC-12
- [ ] Open a text file holding `<b>bold</b>` → shown as text, not bold; open the zip → "No preview for this file type" and **Download**; open `?file=fil_…` of another bucket → "File not found" → AC-12
- [ ] **Download** → a 60 second link and an attachment download; **Copy link** for 7 days on an instance with `Storage__SignedUrls__MaxLifetime=1.00:00:00` → "This instance's longest link is shorter. Pick a shorter time." → AC-13
- [ ] In a public bucket → **Copy public link** copies the address without a query, and it downloads with no session → AC-13
- [ ] Open the console over plain `http` on a LAN address and choose **Copy link** → the link shows selected in a read only field → AC-13

## Uploads

- [ ] As the developer drop a 3 file folder → the outline says "Drop to upload to photos/…", the files keep their paths, the tray shows each Done and the folder refreshes → AC-14
- [ ] Drop 1,001 files → refused with a message, nothing queued → AC-14
- [ ] Drop the same file twice → a second file of that name, and the tray says so once → AC-14
- [ ] Upload the 30 MiB file → tus requests of 8 MiB each with `Orvano-Csrf`, progress after each chunk; drop six files → three run at once → AC-15
- [ ] Sign out during an upload → every upload stops and the tray empties; with a 401 mid upload → "Sign in again, then drop the file to resume." → AC-15
- [ ] Delete the bucket with the key while an upload waits → that upload fails with the server's `404` → AC-15
- [ ] Move to Database during an upload → it keeps going; reload → the browser asks "Leave site?" → AC-15
- [ ] **Pause** the 30 MiB upload, then **Resume** → it continues from the server's offset; **Cancel** another → `DELETE` on its address and Cancelled → AC-16
- [ ] Reload during a tus upload → "1 upload stopped when the page closed…"; drop the same file on the same folder → "Resumed at N%" → AC-17

## Settings, rules and deletes

- [ ] **Settings**: change only the size → the request holds only `max_file_size`; turn **Public** on → "Make photos public?…" first; turn it off → the note about plain links → AC-18
- [ ] **Rules**: add "The file's owner" to Create → the request holds only `rules.create`; add Anyone to Read → "Let anyone, signed in or not, read files in photos?" first; Update with nobody on Read → refused in the Database tab's words → AC-20
- [ ] The Database Permissions tab still edits a table's rules as before → AC-20
- [ ] Delete one file from its sheet → "Delete <name>? Signed links to it stop working. This cannot be undone."; a signed link copied before → `404` after → AC-19
- [ ] Select 12 files, make one fail (stop the store, or delete one with the key first) → up to 10 names and "and 2 more", deleted one at a time, a stop at the failure naming deleted and not deleted, a `404` counted as deleted → AC-19
- [ ] **Delete bucket** → Delete stays off until you type `photos`; afterwards the bucket list opens → AC-19

## Roles and accessibility

- [ ] As the viewer → no New bucket, Upload, selection, Edit, Replace, Delete, Save or Delete bucket anywhere; a drop says "Uploading needs the developer role." → AC-21
- [ ] Demote the developer while their sheet is open, then **Delete** → the problem shows, the session is read again and the change controls disappear → AC-21
- [ ] Keyboard only: reach every control with a visible focus ring; **Upload** works with Enter; the tray's live region says "name uploaded." for a small drop and "N of M uploaded" for a drop over 10 files → AC-22
- [ ] With reduced motion on → nothing animates → AC-22

## Docs

- [ ] `/docs/storage/console/` shows every section and the `storage-browse.ts` sample; run the sample in the console's page → one folder level prints → AC-23

## Commands

- [ ] `dotnet test --solution Orvano.slnx --filter "FullyQualifiedName~StorageBrowse"` → passes → AC-1 to AC-5
- [ ] `pnpm --filter @orvano/console test:e2e -- tests/storage` → the storage suites pass, the axe suite in light and dark included → AC-7 to AC-22
- [ ] `pnpm --filter @orvano/website test:e2e` → the sidebar lists "Storage in the console" → AC-23

## Acceptance-criteria coverage

- AC-1 to AC-6: The browse endpoint and Commands
- AC-7, AC-8: Buckets
- AC-9 to AC-11: The file browser
- AC-12, AC-13: File sheet and links
- AC-14 to AC-17: Uploads
- AC-18 to AC-20: Settings, rules and deletes
- AC-21, AC-22: Roles and accessibility
- AC-23: Docs

## Notes from the build

- Copy link signs on demand, so it uses its own clipboard step with the read only field fallback instead of `CopyButton`; the ID and name still use `CopyButton` (AC-13).
- When a `403` reads the session again and the role dropped, the change dialog closes with its controls; the role change notice is what the person sees (AC-21).
