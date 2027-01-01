# 0052. Storage console: a bucket area like the Database area, a folder browse endpoint with signed thumbnails, and resumable drag and drop uploads

**Date**: 2026-12-10
**Status**: Accepted

## Summary

The console's Storage page becomes a working area for buckets and files. You see your buckets in a list, open one to browse its files by folder (a folder is just the part of a file name before a `/`), look at images through small signed thumbnail links, preview a file in a side sheet, and upload by dragging files or whole folders onto the page, with progress, cancel, pause and resume for large files (they go over tus, the resumable upload protocol from spec 0045). Each bucket has a Settings tab (size limit, allowed types, public flag, delete) and a Rules tab (who may read, create, update and delete files) that saves only the lists you changed. To make folders and thumbnails fast on big buckets, the server gains one read only endpoint for the console, `bucket_file.browse`, which lists one folder level at a time and signs each image's thumbnail link in the same answer, so a page of a gallery costs one API call instead of one per image.

## Requirements

**User stories**:
- As a developer, I want to see every bucket of my project with its limits and whether it is public, so that I know where my app keeps its files.
- As a developer, I want to browse a bucket folder by folder, with thumbnails of images, so that I can find a file without knowing its ID.
- As a developer, I want to drag files or a whole folder onto the page and watch them upload, and to cancel, pause or resume a large one, so that I can seed a bucket or fix a file by hand.
- As a developer, I want to change a bucket's size limit, file types, public flag and rules, and to delete a file or a bucket, with a clear warning before anything is lost or opened up.
- As a viewer, I want to browse, preview, download and share links to files without being able to change anything.
- As an operator, I want the console's gallery to stay inside the API's rate limits and the image transform caps, so that browsing a large bucket never slows the server down.

**Acceptance criteria**:

*Server: the browse endpoint*

- **AC-1**: `GET /v1/storage/buckets/{bucket}/browse` (`bucket_file.browse`, `management`, `.RequiresRole(ApiRole.Viewer)`, `.RequiresProject()`, no agent mark, no MCP tool, no scope mark, mapped only on the `management` surface, never on `client`) answers `200` `StorageEntryPage` (`data`, `next_cursor`: the platform's `Page<StorageEntry>`) or `404` `storage.bucket_not_found` for a bucket the project does not have. It writes nothing: no row, no event, no audit row, no touch, and sends `Cache-Control: no-store`.
- **AC-2**: Entries. With `prefix` P (optional, default empty) and L the part of P up to and including its last `/` (empty when P has none), the answer walks the bucket's file names that start with P in bytewise order (`name COLLATE "C"`, then `id`). A name with a `/` after P becomes one **folder** entry for the text up to and including that first `/` (its `path`, for example `a/photos/`), given once however many files sit under it; any other name is a **file** entry. Each entry is `kind` (`"folder"` or `"file"`), `name` (the `path` without L, and without the folder's trailing `/`), `path` (the folder's prefix, or the file's full name), `file` (the `StoredFile` exactly as `bucket_file.get` answers it, `null` for a folder), `thumbnail_url` and `thumbnail_expires_at` (AC-4, otherwise `null`). Folders and files are mixed in one order by `path`. P is checked like `bucket_file.list`'s `prefix` (at most 1,024 UTF-8 bytes, else `400` `request.validation_failed` field `prefix` `too_long`) and matched literally with `^@`, as the list does (`%` and `_` are plain characters). Because stored names have no empty segment and no leading or trailing `/` (spec 0041 AC-10), every entry's `name` is non empty and every folder `path` is a well formed prefix; a test plants the edge names (`a` beside `a/b`, a name starting `a/photos0`, a multibyte name right after a folder) and checks the entries. The same text may be both a file and a folder (`a` and `a/b` give the file `a` and the folder `a/`); they differ by `kind`.
- **AC-3**: Paging. The handler takes the platform's `PageRequest`: `limit` is 1 to 200 (default 50, else `400` `pagination.limit_invalid`) and `cursor` is the platform's opaque cursor whose fingerprint already binds the path (the bucket) and every other query parameter (`prefix`, `thumbnail`), so a cursor this endpoint did not issue, or one for another bucket, prefix or thumbnail size, answers `400` `pagination.cursor_invalid`. The walk and the file rows are read from one snapshot (amended 2026-12-31), so a file deleted meanwhile never shortens a page and ends the list. The cursor's keys are the next key `[name, id]` (`AfterKeys(2)`), and the endpoint carries `.WithCursorLimit(FileEndpoints.MaxCursorLength)` (8 KiB) so a 1,024 byte name at a page boundary still fits; a test pages across such a name. Each step reads one row by index (`project_id`, `bucket_id`, `name`, `id`) and a folder step jumps past every name under that folder (to the folder `path` with its last `/` replaced by `0`, the next text in bytewise order), so a page costs at most `limit + 1` index reads however many files a folder holds. A test fills one folder with 5,000 files beside 3 root files and shows the root page answers the folder and the 3 files in one page.
- **AC-4**: Thumbnails. With `thumbnail` N (optional integer, 16 to 512, else `400` `request.validation_failed` field `thumbnail` `out_of_range`; the box used is the smaller of N and `Storage:Transforms:MaxOutputDimension`), each file entry whose stored type can be transformed (`TransformPlan.SourceOf(mime_type)` is not null: `image/jpeg`, `image/png`, `image/webp` or `image/gif`, spec 0049 AC-5), whose size is at most `Storage:Transforms:MaxInputBytes`, on an instance with `Storage:Transforms:Enabled`, carries `thumbnail_url`: a `v2` signed link (spec 0049 AC-15) for `w=B&h=B&fit=cover&format=webp&q=75`, built by parsing those pairs with `TransformParams.Parse` and signing its `LinkText` and `QueryText` through the same code `sign_url` uses (never a hand written string), and `thumbnail_expires_at`. The expiry is now plus `Storage:SignedUrls:DefaultLifetime`, rounded down to a whole 5 minutes when that lifetime is 10 minutes or more (so browsing the same folder again within 5 minutes gives the same links and the browser revalidates instead of fetching), and not rounded below that. Every other entry, and every entry when `thumbnail` is left out, carries `null` for both. A test shows the link equals `bucket_file.sign_url`'s answer for the same file, parameters and expiry, `file.serve` serves it as WebP, and changing any parameter answers `404`. Signing counts in `orvano.storage.urls.signed` once per link.
- **AC-5**: Access (Beta). A viewer, developer and admin may browse; an account with no membership gets `403` `auth.forbidden`; a project of another organization `404` `project.not_found`; an end user token, an API key and an agent token are refused with the same status and code `sql_query.run` (management, no agent mark) answers them, which the test reads from that endpoint in the same run rather than assuming; no credential gets what every management endpoint answers with no caller. `RoleCoverageTests` sees exactly one role mark; no scope mark is needed (`ScopeCoverageTests` covers `client` and `server` only). A bucket and files of the same names in another project never show up, and a thumbnail link names the request's project. Browsing a bucket members may read through the bypass decision of spec 0043 AC-4, so rules never hide a file from it.
- **AC-6**: Contract and SDK. `contract/openapi.json` gains `bucket_file.browse`, `StorageEntry` and `StorageEntryPage`; `ContractCases` has one real call; `contract export --check` passes; the TypeScript `@orvano/management` package gains `bucketFile.browse(bucket, { prefix, cursor, limit, thumbnail }, { project })` after `generate`; `generate --check` passes. The client SDKs are unchanged (no client operation).

*Console: buckets*

- **AC-7**: `/console/project/storage/` (`StorageFrame`, like the Database area) shows a **Buckets** panel on the left (every bucket by name, the open one marked, "Load more" past 50, **New bucket** for developers and admins) and, with no `?bucket=`, a landing table of buckets (name, Public or Private as text and icon, max file size in readable units, allowed types or "Any type", updated) whose names link to the bucket. Loading, error (with **Retry**), and empty states are distinct; the empty state explains buckets and offers **New bucket** to developers and admins and a note to viewers.
- **AC-8**: **New bucket** opens a dialog: name (checked as the server does: `^[a-z0-9][a-z0-9_-]{0,62}$`, not `buckets`), max file size (a number and a unit KiB, MiB or GiB, default 50 MiB), allowed types (an entry list of `type/subtype` or `type/*`, lowercase, at most 100, empty means any type) and **Public** (unchecked, with the sentence "Anyone with a link can download every file."). The size is sent as the number times 1,024, 1,024² or 1,024³ (a whole number of at least 1 byte; the instance's own maximum, `Storage:MaxFileSize`, is not visible to the console, so its `400` shows under the field). It calls `bucket.create` without `rules` and says so: "App users and guests get no access until you add rules." `409` `storage.bucket_exists` shows under the name, field errors for `max_file_size` and `allowed_mime_types` under their fields, and `storage.bucket_limit_reached` and other problems in the dialog's alert. On success the dialog closes and the new bucket's Files tab opens.

*Console: the file browser*

- **AC-9**: `/console/project/storage/?bucket=<name>` shows the bucket's tabs **Files**, **Rules** and **Settings** (`storageTabs` in `src/shell/nav.ts`; Rules at `rules/?bucket=`, Settings at `settings/?bucket=`). Files reads `prefix` from the address and shows a breadcrumb (the bucket, then each folder of the prefix, each a link) and the entries of `bucket_file.browse` with `limit=100` and `thumbnail=320`, folders and files in the server's order, with **Load more** while `next_cursor` is set. A folder opens by setting `prefix` to its `path` and clearing `filter`. A **Filter** box narrows the current folder by name start (it browses with `prefix` = current folder + the typed text, 300 ms after typing stops; the text is kept in the address as `filter`, may hold `/`, and the query key holds bucket, prefix and filter, so an older answer never replaces a newer filter's). A bucket the project does not have shows "Bucket not found" with a link to the bucket list; a `prefix` that is not a well formed folder (one or more segments each followed by `/`, no empty, `.` or `..` segment, no control character or `\`, at most 1,024 bytes; or empty) is dropped from the address with a notice, never repaired. Entries are keyed `kind:path`, and a file and a folder of the same text show their own icon and the words "Folder" or the file's size.
- **AC-10**: Views. **List** (the default) is a table with a caption and columns: a select checkbox (developers and admins only, files only, never folders; a header box selects every loaded file and says "N loaded files selected"; the selection is kept across Load more and cleared when the folder, filter or bucket changes; the grid has no selection), preview (thumbnail, else a type icon), name, size, type, updated, and a row menu. **Grid** shows tiles with the thumbnail or a type icon and the name. The choice is kept per browser in `localStorage` (`orvano.console.storage.view`). Each folder row and tile is a link; each file row and tile opens the file sheet (`?file=fil_…`). An empty bucket, an empty folder (a folder only in the address, no file yet: "This folder is empty. Files you upload here create it.") and a filter with no match each have their own state; a browse failure shows the error with **Retry** and keeps entries already shown.
- **AC-11**: Thumbnails load lazily and politely through `<img>` (a link on `Api:PublicUrl` may be another origin than the console; `file.serve` sends `Cross-Origin-Resource-Policy: cross-origin` and the console sets no CSP, so `<img>` works where `fetch` would need CORS): a thumbnail starts loading only when its row or tile comes within one screen of the viewport, at most 2 load at once across the page (the default `Storage:Transforms:MaxConcurrent`; the console does not know the instance's value and uses 2), and a thumbnail that fails to load (an `<img>` cannot tell a busy `503` from a lasting refusal) is tried once more after 5 seconds; after that, or when `thumbnail_url` is `null`, the type icon shows. Before a thumbnail starts, a link whose `thumbnail_expires_at` is less than 30 seconds away makes the loader refetch the folder's query once (at most once a minute per folder) and use the entry's new link, found by `kind:path`; a link still expired after that shows the icon. The console never downloads an original to make a thumbnail.
- **AC-12**: The file sheet (`?file=`, opened from a row, a tile or the address; a file the bucket does not have shows "File not found") shows a preview, then the details (name, ID, size in bytes and readable units, type, SHA-256, owner or "No owner", created, updated, metadata as formatted JSON) with copy buttons for the ID and name. Previews by stored type: JPEG, PNG, WebP and GIF through a `bucket_file.sign_url` link with `w=1600&h=1600&fit=contain&format=webp&q=85`; when that sign is refused (`400` because the instance's `MaxOutputDimension` is smaller, or `422` `storage.transform_unsupported` because transforms are off) or the transformed image fails to load (for example `422` `storage.image_too_large` at serve time), a file of at most 20 MiB falls back to a plain signed link of the original in `<img>`, and a larger one shows "The preview could not load". SVG, video (`video/*`) and audio (`audio/*`) load through a plain `bucket_file.sign_url` link in `<img>`, `<video controls>` and `<audio controls>`. `text/*`, `application/json`, `application/xml` and `application/x-ndjson` up to 1 MiB load through `bucket_file.download` (the session) and show as text decoded as UTF-8 (whatever charset the type names) in a scrolling `<pre>`, never as HTML, first 200,000 characters. Anything else, or a larger text file, says "No preview for this file type" and offers **Download**. Every preview link lasts 1 hour (`expires_in=3600`).
- **AC-13**: File actions for every role: **Download** (busy while it signs a 60 second link, then follows it; the server answers an attachment; a failed sign shows its problem), **Copy link** (a signed link for 1 hour, 1 day or 7 days, picked from a menu; `400` `out_of_range` says the instance's longest link is shorter) and, in a public bucket, **Copy public link** (the signed link's address without its query). Copying uses `CopyButton`; where the clipboard is not available (plain `http` outside localhost) the link shows in a read only, selected text field to copy by hand. For developers and admins also: **Edit** (name, owner ID or none, metadata as JSON checked to be an object of at most 8 KiB; saves through `bucket_file.update` with only the changed fields), **Replace** (pick one file; one `bucket_file.replace` request, so it is capped by the instance's one request limit, `Storage:MaxUploadSize`, 100 MiB by default; a `413` `storage.file_too_large` shows its detail and "To store a larger file, upload it as a new file."; the sheet's preview and the list refresh) and **Delete** (AC-19).

*Console: uploads*

- **AC-14**: Developers and admins upload with an **Upload** button (a file picker for several files) or by dragging files or folders onto the Files tab, which outlines itself and says "Drop to upload to <bucket>/<prefix>" while something is dragged over it. Each file is stored as the current prefix plus its name; a dropped folder keeps its relative paths, walked with `webkitGetAsEntry` and `readEntries` called until it answers an empty batch. The whole drop is counted before any upload starts: more than 1,000 files refuses the drop with a message and queues nothing. Every file is uploaded as it is (dotfiles and empty files too); a name the server refuses (spec 0041 AC-10, such as one over 1,024 bytes) fails on its own in the tray with the server's detail. Names are not unique, so dropping a file again stores a second file of the same name, and the tray says so once per drop when a dropped name already shows in the folder. Viewers see no Upload button and a drop does nothing but say "Uploading needs the developer role." A file larger than the bucket's `max_file_size` fails at once in the tray with the limit in words, and sends nothing; the instance's own caps are invisible to the console, so their `413` `storage.file_too_large` shows as Failed with the server's detail.
- **AC-15**: Each file goes through `withResumableBucketUpload` (spec 0045, AC-20) on the console's own transport settings, so `Orvano-Csrf` rides on every tus request (the tus sender passes each request to the console credential with its method): files above 10 MiB go over tus in the SDK's default 8 MiB chunks with progress after each chunk, smaller ones in one request. The tus sender the console builds is wrapped so every `OrvanoApiError` it raises also runs `noticeFailure` (a `401` signs the console out, a `403` reads the session again), as calls through the console transport do; a `401` in the middle of an upload signs the console out, which ends the queue as signing out does, but keeps the upload's tus address (AC-17), so dropping the same file on the same folder after signing in again resumes it ("Resumed at N%"; amended by verify, see `verify.md`). At most 3 files upload at once; the rest wait in order. The upload queue is a module level store, and the upload tray is mounted in the project layout (`src/app/(console)/project/layout.tsx`), so uploads and the tray stay while the person moves between project pages, and each item names its project and bucket. The tray (fixed at the bottom right, collapsible to a one line summary) lists each file with its name, destination, size, a progress bar (`role="progressbar"` with the percent, indeterminate for a one request upload) and its state as text: Waiting, Uploading, Paused, Failed (with the problem's detail), Cancelled or Done, and **Clear finished**. Signing out aborts every upload and empties the queue. A bucket deleted under a waiting or running upload makes it Failed with the server's `404`. Completed uploads refresh the folder they landed in at most once every 5 seconds while uploads land, and once more when the queue drains; only a folder query that is on screen refetches. Reloading or closing the tab while an upload runs asks the browser's "Leave site?" question (`beforeunload`); moving inside the console does not stop uploads.
- **AC-16**: **Cancel** on a waiting, uploading, paused or failed file stops it: the request is aborted and, for a tus upload with an address, the console sends `DELETE` on that address through its own tus sender (`createTusSender`, `operation: "bucket_upload.cancel"`, the project; the generated services have no tus methods), forgets the saved address and shows Cancelled; a failed `DELETE` is ignored, since the server expires the upload anyway. **Pause** (tus uploads only) aborts the chunk in flight (what the server already stored stays) and keeps the address; **Resume** continues from the offset the server reports (`HEAD`), and when that first `HEAD` answers `423` `storage.upload_busy` (the aborted chunk still holding the lease) it waits 1, 2 and 4 seconds and asks again before it gives up. A tus upload whose retries ran out (the SDK's waits, spec 0045) shows Failed with **Retry**, which resumes the same way. A one request upload that fails shows **Retry**, which sends it again. A create refused by the per caller or per project cap (`storage.upload_limit_reached`) shows Failed with the server's detail; cancelling paused or failed uploads frees their places.
- **AC-17**: Resume after a reload. Each tus upload's address is kept in `sessionStorage` (`orvano.console.uploads`) under the project, bucket, destination name, size and last modified time of the file, written when the upload is created and removed when it finishes, is cancelled, or the server answers `404` for it; entries older than 30 days (the longest `Storage:Uploads:MaxLifetime` allows) are dropped when the store loads. After a reload the tray says "N uploads stopped when the page closed. Drop the same files on the same folder to continue." Dropping the same file on the same destination in that tab continues from the stored offset and says "Resumed at N%" when the first progress the SDK reports is above 0; an address the server no longer knows starts the upload again from the first byte (the SDK's rule) with no message.

*Console: settings, rules and deletes*

- **AC-18**: The **Settings** tab shows the name (fixed, with "A bucket's name never changes."), max file size, allowed types and **Public**. **Save** sends `bucket.update` with only the fields that changed and is disabled while nothing changed. Turning **Public** on asks first ("Make <bucket> public? Anyone with a plain link can download every file in it, now and later."); turning it off says plain links stop working. Field errors from the server show under their fields. Viewers see the values read only.
- **AC-19**: Deletes always confirm. One file: "Delete <name>? Signed links to it stop working. This cannot be undone." Several selected files: "Delete N files?" listing up to 10 names and "and M more"; they are deleted one at a time in order, with progress, and a failure stops the run and says which files were deleted and which were not. A bucket (Settings, **Delete bucket**): the person types the bucket's name to enable **Delete**, which says every file in it is deleted; afterwards the bucket list opens. A file deleted by someone else meanwhile (`404`) counts as deleted.
- **AC-20**: The **Rules** tab shows the four lists (Read, Create, Update, Delete) with the same principal editor as the Database Permissions tab (the four keywords as checkboxes, then user and label entries; extracted into one shared component both tabs use), where "owner" reads "The file's owner". **Save** sends `bucket.update` with `rules` holding only the changed lists (spec 0043), checks the same limits first (at most 50 per list; Update or Delete with nobody on Read refused with the Database tab's words), shows server field errors under their list, and is disabled while nothing changed. A rules change that opens files to `any` or `guests` asks first: "Let anyone, signed in or not, <action> files in <bucket>?" Viewers see the lists read only.

*Console: roles and accessibility*

- **AC-21**: Roles. Reads (buckets, browse, file sheet, previews, download, copy link) are for every role; changes (new bucket, upload, edit, replace, delete, settings, rules) only show for developers and admins (`hasRole(useRole(), "developer")`). A change refused with `403` `auth.role_required` shows the problem and the transport reads the session again (spec 0011), which hides the controls.
- **AC-22**: Accessibility (WCAG AA, both themes). Every control is labelled and reachable by keyboard with a visible focus ring; dragging has the Upload button as its keyboard equal; the drop outline and every state show as text, not color alone; one polite live region announces each upload that ends (Done, Failed, Cancelled) while a drop holds at most 10 files, and for a larger drop a summary ("120 of 300 uploaded, 2 failed") at most every 5 seconds, never each chunk; progress bars carry their percent; thumbnails are decorative (`alt=""`) beside the file's name; the tray and the sheet keep focus order and return focus to the control that opened them; nothing animates under reduced motion. Playwright axe scans pass in light and dark with reduced motion for: the empty landing, the landing with buckets, the list and grid views, the file sheet (image and text), the upload tray with uploading, failed and done files, Settings, Rules, the delete dialogs, and the viewer's views.
- **AC-23**: Docs. The docs site gains `/docs/storage/console/` (the Storage area: buckets, browsing folders, thumbnails and their limits, uploads and resuming, settings, rules, deletes, who may do what, and `bucket_file.browse` for scripts) with a compiled TypeScript sample `storage-browse.ts` that walks one folder level with `fetch` from the console's own address, and the sidebar test (`website/tests/docs.spec.ts`) lists the page.

## Decision

**Chosen option**: Option 2: a bucket area built on the existing management endpoints, plus one read only `bucket_file.browse` endpoint that lists a folder level by index skips and signs each image's thumbnail in the same answer.

The console reuses `bucket.*`, `bucket_file.*` and the SDK's resumable bucket upload as they are, adds `bucket_file.browse` to the Storage module (management only, viewer, writes nothing), and builds `src/storage/` in the console like `src/database/`: a frame with a Buckets panel, three tabs per bucket, a file sheet, a module level upload queue and a tray.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/scope/storage.md`, feature 48 and the note from spec 0043 | Signing many files at once is answered by `thumbnail` on `bucket_file.browse` (management only); a client batch sign for apps' galleries is not built and goes to the scope's Deferred list |
| Spec 0041 AC-12 (`prefix` listing) | Unchanged; folders come from the new browse endpoint, and `bucket_file.list` and `file.list` keep their flat answer |
| `console/AGENTS.md` | Gains `src/storage/` (written by `/sync`) |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Storage/Files/FileBrowse.cs` | `bucket_file.browse`: the handler, `StorageEntry`, its cursor and the walk query |
| `server/src/Modules/Orvano.Modules.Storage/Files/FileEndpoints.cs` | `MapManagement` maps browse beside the twins |
| `server/tests/...Storage...` | `FileBrowseTests` (order, folders, paging, skips, thumbnails, access, isolation, silence) |
| `contract/openapi.json`, `sdks/ts/management/src/generated/` | Regenerated |
| `console/src/storage/` | `storage-frame.tsx`, `bucket-panel.tsx`, `buckets.ts` (queries and changes), `landing.tsx`, `new-bucket-dialog.tsx`, `files/` (`files-tab.tsx`, `browse.ts`, `breadcrumb.tsx`, `entry-table.tsx`, `entry-grid.tsx`, `thumbnail.tsx` with the loader, `file-sheet.tsx`, `preview.tsx`, `edit-file-dialog.tsx`, `delete-files.ts`, `prefix.ts`), `uploads/` (`queue.ts` the store, `resume.ts` the `sessionStorage` entries, `drop.ts` the folder walk, `upload-tray.tsx` mounted in the project layout, `drop-zone.tsx`), `settings-tab.tsx`, `rules-tab.tsx`, `sizes.ts` (byte units) |
| `console/src/components/rules/` | The principal list editor moved out of `src/database/permissions-tab.tsx`, used by both tabs |
| `console/src/app/(console)/project/storage/` | `page.tsx`, `layout.tsx`, `rules/page.tsx`, `settings/page.tsx` |
| `console/src/app/(console)/project/layout.tsx` | Mounts the upload tray |
| `console/src/shell/nav.ts` | `storageTabs` |
| `console/src/lib/api/transport.ts` | Exports its transport options and `uploads`, the services from `withResumableBucketUpload`, and the wrapped tus sender (each error through `noticeFailure`) for uploads and cancels |
| `console/tests/storage*.spec.ts`, `console/tests/fixtures.ts` | Mocks for buckets, browse, tus and sign links; the suites |
| `website/src/content/docs/docs/storage/console.mdx`, `website/samples/storage-browse.ts` | Docs page and sample |

### Data model

No schema change. The browse endpoint reads `storage.buckets` and `storage.files` through the existing index `ix_files_project_id_bucket_id_name_id` (`name` is `COLLATE "C"`). The console keeps two things in the browser only:

| Where | Key | Value | Life |
|---|---|---|---|
| `localStorage` | `orvano.console.storage.view` | `"list"` or `"grid"` | Until changed |
| `sessionStorage` | `orvano.console.uploads` | an array of `{ project, bucket, name, size, last_modified, url, saved_at }` | The tab; each entry until its upload finishes, is cancelled, `404`s or is 24 hours old |

### Browse walk

One recursive query (`WITH RECURSIVE`) per page, inside the usual `StorageSql.BeginAsync` read transaction:

1. Start key: the cursor's `(name, id)`, else `(P, 00000000-0000-0000-0000-000000000000)`.
2. Step: the recursive term is a `CROSS JOIN LATERAL (SELECT name, id FROM storage.files WHERE project_id = $p AND bucket_id = $b AND (name, id) > (k_name, k_id) ORDER BY name, id LIMIT 1)` on the previous row's next key (a recursive reference may not sit inside a plain subquery). `name` has `COLLATE "C"`, so the row comparison and the order are bytewise; the key parameters are cast `::text COLLATE "C"` as the list does.
3. Stop when there is no row, the row's name does not start with P (`name ^@ P`; names with P are contiguous in bytewise order), or `limit + 1` entries are found.
4. In characters throughout (`char_length`, `substr`, `strpos`, `left`): if `strpos(substr(name, char_length(P) + 1), '/') > 0`, the entry is the folder `path = left(name, char_length(P) + that position)` and the next key is `(left(path, -1) || '0', zero uuid)`; otherwise it is the file and the next key is `(name, id)`.
5. File entries are joined to their rows in the same query; the page is cut with `PageRequest.ToPage`, whose keys are the last kept entry's next key `[name, id]`; the platform's fingerprint binds the cursor to the bucket, `prefix` and `thumbnail`. A page of 200 files with 8 KiB of metadata each is about 1.6 MB; the console asks for 100.

### API surface

| Operation | Method and path | Inputs | Output | Auth | Key errors |
|---|---|---|---|---|---|
| `bucket_file.browse` (new) | `GET /v1/storage/buckets/{bucket}/browse` | `prefix` (opt), `cursor` (opt), `limit` (opt, 1 to 200), `thumbnail` (opt, 16 to 512) | `200` `StorageEntryPage` | management, viewer, project, no agents | `404` `storage.bucket_not_found`, `400` `request.validation_failed`, `400` `pagination.cursor_invalid`, `400` `pagination.limit_invalid` |
| `bucket.list`, `bucket.get`, `bucket.create`, `bucket.update`, `bucket.delete` | existing | | | viewer reads, developer changes | existing |
| `bucket_file.get`, `update`, `replace`, `delete`, `download`, `sign_url` | existing | `download` with no transform for text; `sign_url` with `expires_in` and the preview transform | | viewer reads, developer changes | existing |
| `bucket_file.upload` through `withResumableBucketUpload`, `bucket_upload.get`, tus create, append, head and cancel | existing | `resumable: "auto"`, the default 8 MiB chunk, `onProgress`, `onUploadCreated`, `uploadUrl`, `signal` | | developer | existing |

`StorageEntry`: `kind` (`"folder"` \| `"file"`), `name` (string), `path` (string), `file` (`StoredFile` \| null), `thumbnail_url` (string \| null), `thumbnail_expires_at` (date time \| null).

### Value sourcing

| Action | Value | Source |
|---|---|---|
| browse | folder or file, `name`, `path` | derived from `storage.files.name` and `prefix` (*Browse walk*) |
| browse | `file` | `storage.files` row, `StoredFile.From` |
| browse | `thumbnail_url` | `SignedLinks.Sign` with the request's project, the bucket name, file ID, blob ID, expiry and the fixed transform text; origin `Api:PublicUrl` (spec 0043) |
| browse | `thumbnail_expires_at` | now plus `Storage:SignedUrls:DefaultLifetime`, rounded down to 5 minutes when that lifetime is at least 10 minutes |
| browse | thumbnail box | the smaller of `thumbnail` and `Storage:Transforms:MaxOutputDimension` |
| browse | which files get a thumbnail | `mime_type`, `size`, `Storage:Transforms:Enabled` and `MaxInputBytes` (spec 0049) |
| landing and panel | buckets | `bucket.list` pages |
| landing | readable sizes | `max_file_size` through `sizes.ts` (1024 based, "50 MiB") |
| Files tab | current folder | `prefix` in the address, checked by `prefix.ts` |
| Files tab | filter | `filter` in the address, sent as `prefix` + `filter` |
| Files tab | view | `localStorage` `orvano.console.storage.view` |
| thumbnails | whether a link is stale | the entry's own `thumbnail_expires_at` against the browser clock, 30 seconds early |
| file sheet | preview link | `bucket_file.sign_url` with the AC-12 parameters, `expires_in` 3,600 |
| file sheet | text preview | `bucket_file.download` Blob, `text()`, cut at 200,000 characters |
| Copy public link | plain URL | the signed link's origin and path, without the query |
| upload | destination name | the current `prefix` + the file's name, or + its relative path for a dropped folder |
| upload | early size refusal | the bucket's `max_file_size` from `bucket.get` |
| upload | progress | the SDK's `onProgress` (`sent`, `total`) |
| upload | tus address | the SDK's `onUploadCreated`, kept in the queue item and `sessionStorage` |
| upload | cancel target | the tus address from `onUploadCreated`, sent `DELETE` through the console's tus sender |
| upload | "Resumed at N%" | the first `onProgress` `sent` above 0 |
| upload tray after a reload | stopped uploads | the entries in `sessionStorage` |
| resume after reload | stored address | `sessionStorage` key (project, bucket, name, size, `lastModified`) |
| Settings | changed fields | the form's values against `bucket.get` |
| Rules | changed lists | each list against `bucket.get`'s `rules`, compared after `normalize` |
| roles | what shows | `useRole()` (spec 0011) |

### Key invariants

- Browse writes nothing and is reachable only by project members through a session or CLI login (`management`, no agent mark).
- Every thumbnail is a transform link: the console never loads an original image into the grid.
- At most 2 thumbnails load at once per page, and at most 3 uploads run at once per tab.
- Every tus request the console sends, a cancel included, goes through the wrapped sender, so a refused credential reaches `noticeFailure`.
- A save sends only what changed: Settings only changed fields, Rules only changed lists, Edit only changed fields.
- Nothing is deleted, made public or opened to `any` or `guests` without a confirmation that names the bucket.
- Every tus request carries `Orvano-Csrf` (the console's credential sees the call's method).

### Security model

Project members only. Reads are viewer, changes developer (spec 0011), checked by the server on every call. The new browse endpoint is a members' operator view: it uses the bypass decision members already have on `bucket_file.list` (spec 0043 AC-4), carries no agent mark, so an agent token, an API key and an end user token cannot call it, and it signs links only for the request's project. Signed links in the console are made by the person viewing them (they could make the same with **Copy link**); thumbnail links expire with the default lifetime and serve only their transform. Previews never render a file as a page: images, video and audio load as media from attachments served under the sandbox CSP, and text shows as text in `<pre>`. Upload resume addresses are kept in `sessionStorage` (the tab), never in `localStorage`, and a tus address only works for the account that created it (spec 0045).

### Configuration required

None. The console reads limits from the API; the browse endpoint reads `Storage:Transforms:*` and `Storage:SignedUrls:*` (specs 0043, 0049).

### Observability

Browse adds no metric of its own; its thumbnail links count in `orvano.storage.urls.signed`, and the existing request logs and `RateLimit-*` headers cover it. Logs never hold a prefix, a file name or a link.

### Console design

The look comes from `docs/design/design-system/` and the TableEditor mockup's panel and table (`docs/design/mockups/TableEditor.html`): the Buckets panel matches the Tables panel, the tabs match the Database tabs, the file table matches the rows grid's density. Thumbnails are square with `object-fit: cover` on `bg-surface-subtle`. Type icons come from `lucide-react` (image, film, music, file text, file code, file archive, file). The tray uses `shadow-popover` on `bg-surface`. No new colours.

### Critical test scenarios

- Happy path: create a bucket, upload a 25 MiB file by drag and drop over mocked tus, see it in its folder with a thumbnail, open the sheet, copy a link, delete it, verifies **AC-8**, **AC-9**, **AC-11**, **AC-13**, **AC-14**, **AC-15**, **AC-19**
- Folders: browse a bucket with nested folders on real Postgres, page across a folder boundary, skip 5,000 files in one folder, verifies **AC-2**, **AC-3**
- Thumbnails: thumbnail links serve their transform through `file.serve` and refuse a changed parameter; non images and large images get none, verifies **AC-4**
- Upload failure and resume: a chunk fails, the SDK resumes from `HEAD`; retries run out, Retry resumes; Pause and Resume; Cancel terminates; a reload with a stored address resumes, and a `404` starts over, verifies **AC-15**, **AC-16**, **AC-17**
- Large lists: a folder of 1,000 entries loads 100 at a time with Load more, and only visible thumbnails load, 2 at a time, verifies **AC-9**, **AC-11**
- Auth/permission: a viewer sees no change control in any tab; the server refuses a viewer's change with `403`; an API key, user token and agent token get `403` from browse, another project `404`, verifies **AC-5**, **AC-21**
- Empty and error states: no buckets, empty bucket, empty folder, no filter match, bucket not found, file not found, browse error with Retry, verifies **AC-7**, **AC-9**, **AC-10**, **AC-12**
- Rules: a change sends only the changed lists; `any` asks first; `needs_read` refuses, verifies **AC-20**
- Accessibility: axe in light and dark with reduced motion over every view in AC-22, verifies **AC-22**

## Build plan

Tracer Bullet: one thin thread from the new endpoint to a browsing console first, then thicken.

1. The thread: `bucket_file.browse` with folders, paging and the cursor (no thumbnails yet), contract and SDK regeneration; `storageTabs`, `StorageFrame`, the Buckets panel and landing, and the Files tab listing one level with breadcrumbs, Load more and the empty, error and not found states, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-6**, **AC-7**, **AC-9**
2. Server hardening: thumbnails on browse, access and isolation tests, silence, the 5,000 file skip test, satisfies **AC-4**, **AC-5**, **AC-3**
3. Views and previews: list and grid, the thumbnail loader, the file sheet with previews, download, copy links, satisfies **AC-10**, **AC-11**, **AC-12**, **AC-13**
4. Uploads: the transport's resumable services, the queue store, the Upload button, drop zone and folder walk, the tray, progress, cancel, pause, resume, retry, reload resume, satisfies **AC-14**, **AC-15**, **AC-16**, **AC-17**
5. Changes: New bucket, Settings with the public confirmation and bucket delete, the shared rules editor and the Rules tab, file edit, replace, single and bulk delete, satisfies **AC-8**, **AC-13**, **AC-18**, **AC-19**, **AC-20**
6. Roles and accessibility: viewer views, `403` handling, live region, focus return, axe suites in both themes with reduced motion, satisfies **AC-21**, **AC-22**
7. Close: docs page and sample, sidebar test, satisfies **AC-23**

## Consequences

**Positive**:
- A whole gallery page costs one API call and at most 2 transforms at a time, so browsing a large bucket stays inside the user rate limit (600 a minute) and the transform gate.
- Folders work on buckets of any size: a page is at most 201 index reads however many files sit under a folder.
- Uploads reuse the SDK's tus client that the SDK tests already cover; the console adds a queue, not a protocol.
- One principal editor serves table and bucket rules, so both read and behave alike.

**Negative / tradeoffs**:
- One more endpoint that only the console uses; apps that want folders or a batch of signed links still list flat and sign one file at a time (deferred).
- Thumbnail links in an answer expire; a tab left open over an hour refetches the folder before loading more thumbnails, and on an instance with a very short default link lifetime thumbnails fall back to icons.
- An `<img>` cannot see why a thumbnail failed, so a busy transform gate and a lasting refusal both get one retry and then the icon.
- Resume after reload needs the person to drop the same file again (a browser cannot reopen a file by itself), and only in the same tab (`sessionStorage`).
- Deleting many files is one request per file; a folder of thousands is slow to clear from the console, and there is no "delete folder" action.
- A bucket delete of a very large bucket is one long transaction (spec 0041 AC-5, unchanged).

**Neutral**:
- `ContractCatalogTests`' error count does not change (no new code); `RoleCoverageTests`, SdkGen `ReaderTests` management counts and the contract gain one operation.
- The rules editor moves to `src/components/rules/`; the Database Permissions tab imports it from there.

## Follow-up

- [ ] Scope: add "Batch signed links and folder listing for apps (client twins of `bucket_file.browse`)" to the Storage scope's Deferred list.
- [ ] Scope: add "Delete a folder (every file under a prefix) as one server job" to the Storage scope's Deferred list.
