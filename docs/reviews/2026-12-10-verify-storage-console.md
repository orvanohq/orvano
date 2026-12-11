# Verify, storage console (feature 48, spec 0052), 2026-12-10

**Branch**: `feat/storage-console`
**Steps**: `docs/specs/0052-storage-console/verify.md`
**Build approach**: Tracer Bullet. Run against the Release host (`Orvano.Host` on `http://localhost:5252`, Postgres 17 in Docker, disk storage, the built `console/out` served at `/console`), with plain `fetch` for the API and Playwright driving Chromium for the console, signed in as an admin, a developer and a viewer. Three more host starts covered the settings that need a restart: `Storage__SignedUrls__DefaultLifetime=00:01:00`, `Storage__SignedUrls__MaxLifetime=1.00:00:00` and `Storage__Transforms__Enabled=false`.

## /check verify storage console · PASS

**Every step in `verify.md` met, after three fixes. 26 of 26 API checks and 49 of 49 console checks pass live; the console suite (599 tests, the storage axe suite in light and dark included), the browse integration and unit tests (5 and 5), the docs suite (78) and the contract and SDK checks pass.**

### The browse endpoint (AC-1 to AC-6)

- `no-store`, bytewise order (the file `a` and the folder `a/` both listed, a multibyte name after a folder), and each file equal to `bucket_file.get`. Ten browses left `core.events` and `core.audit_events` unchanged.
- A 1,025 byte prefix answers `too_long`; `%` and `_` match literally. A cursor reused with another prefix, thumbnail or bucket is refused; `limit` 0 and 201 too.
- A folder of 5,000 files beside 3 root files comes back as one page of 4 entries in 33 ms; a page inside the folder has 200.
- Thumbnail links are served as WebP 200; a changed parameter answers `404`; a zip gets `null`; the expiry is rounded to 5 minutes, so a second browse gives the same link; thumbnail 15 and 513 are refused.
- An API key and an agent token get `403` `auth.forbidden`, the same as `sql_query.run`; no credential gets `401` on both; another project's bucket never shows. The user token case is covered by `StorageBrowseTests`.
- `contract export --check` and `generate --check` pass.

### The console (AC-7 to AC-23)

- **Buckets**: both empty states, Load more to 55, the landing row "albums Private 10 MiB image/*", name checks before sending, and the duplicate name message.
- **Browser**: breadcrumb, filter kept in the address, each empty state, Grid kept after a reload, the selection cleared on a folder change. With 300 PNGs at most 2 thumbnails load at once, 13 on the first screen and 26 after a scroll. With 1 minute links, waiting 40 seconds and scrolling read the folder once and loaded the new links.
- **Sheet and links**: the preview's sign parameters, focus back on the row, text shown as text, the zip and "File not found" states. With transforms off the preview falls back to the original after the `422`. Download signs for 60 seconds; a 7 day link on a 1 day instance says "This instance's longest link is shorter. Pick a shorter time."; with no clipboard the link shows read only and selected; a public link downloads with no session.
- **Uploads**: a 1,001 file drop is refused with no request; a duplicate is stored twice with one notice; a folder drop keeps its paths. A 30 MiB file goes in 8, 8, 8 and 6 MiB chunks, each with `Orvano-Csrf`, at most 3 at once; Pause, Resume and Cancel behave; a reload asks "Leave site?" and offers the resume ("Resumed at 53%", no new create); a bucket deleted under a waiting upload fails it with the server's `404`. Sign out and a `401` both empty the tray and open sign in; signing in again and dropping the file resumed it at 26% with no new create.
- **Settings, rules and deletes**: Save stays off until a change and sends only what changed; Public on asks first, off shows the note; the server's `out_of_range` shows under Max file size. Rules send only the changed lists, refuse Update with nobody on Read in the Database tab's words, and ask before opening Read to anyone; a guest then reads through the client route. Edit sends only the changed fields; Replace swaps the bytes and voids the old signed link. One file and bulk deletes ask in the spec's words; the bulk delete went in order, stopped at a dropped connection, counted a file already deleted as deleted and named what was and was not deleted. Delete bucket waits for the typed name.
- **Roles and accessibility**: a viewer sees no change control anywhere and a drop says "Uploading needs the developer role."; the server answers a viewer's change with `403` `auth.role_required`. Demoting the developer with the sheet open, then Delete, reads the session again and the controls go ("Your role is now viewer"). Upload is reachable by Tab with the 2px brand ring and opens the file chooser on Enter; the live region says "k.txt uploaded." and "12 of 12 uploaded."; nothing animates with reduced motion.
- **Docs**: `/docs/storage/console/` is built; the compiled `storage-browse.ts` sample, run in the console's own page, printed one folder level.

### Found and fixed during verify

- **A `401` sent the console into a session read loop.** `SessionGate` invalidated the session query on a `401`, which keeps the old session when the read fails, so the gate stayed signed in and each page mounted read the session again: 119 reads in 8 seconds, until the rate limit answered `429` and the page showed "Can't reach Orvano". This happened on every page, not only Storage (Members to Projects showed the same). The gate now resets the query, so sign in opens after one read. `tests/auth.spec.ts` has a test that fails without the fix.
- **Bucket settings did not stay saved on screen.** The form was keyed by the bucket's `updated_at`, so a save remounted it and "Settings saved." disappeared. It is now keyed by the bucket and reset to the saved values; the mocked test now answers with a new `updated_at`.
- **A type error in the storage axe suite** (a thumbnail passed as a string) failed `pnpm build`; Playwright does not typecheck, so the tests had passed.

### Amended

- **AC-15**: a `401` mid upload signs the console out, so the queue ends as with Sign out, and the kept tus address resumes the file when it is dropped again after signing in. The spec had said the file stays Failed with "Sign in again, then drop the file to resume.", which a sign out cannot show.

### Not covered live

- The Database Permissions tab after the move to the shared rules editor (covered by `tests/database-permissions.spec.ts`).
- A real LAN address over plain `http`: simulated with a page that has no `navigator.clipboard`.
- The "stopped when the page closed" notice counts only uploads a reload stopped, not ones a sign out ended; the resume itself works either way.
