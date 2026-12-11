# 0052. Storage console: rationale

## Context

The console's Storage page is a stub. Storage itself is complete on the server: buckets with limits and rules (specs 0041, 0043), one request and tus resumable uploads (spec 0045), an S3 backend (spec 0047) and image transforms with signed transform links (spec 0049). Every one of these has a `management` twin the console may call. What is missing is the place where a person sees buckets and files, previews them, uploads by hand and edits settings and rules.

Three forces shape the console. First, the API is flat: `bucket_file.list` answers files by name with an optional prefix, while people think in folders. Deriving folders in the browser from a flat list breaks on real buckets: a folder holding ten thousand files hides every file that sorts after it until the person pages through all of them. Second, previews must not run a file as a page and must not download originals: downloads are attachments under a sandbox CSP (spec 0043), so images and media load through signed links, and thumbnails should be transforms (spec 0049). A signed link costs one API call per file, the user rate limit is 600 calls a minute, and the transform gate runs 2 transforms at a time with a short queue, so a naive gallery of 100 images either exhausts the rate limit or fills the gate with `503`s. Third, uploads in a browser must survive large files and flaky networks, with progress and cancel; the SDK already speaks tus for the management route (`withResumableBucketUpload`), but nothing in the console uses it.

The feature is Beta in spirit for its server change (a new read surface over files) and must keep the console's rules: WCAG AA in both themes, roles shown and enforced, static export, and every call through the SDK.

## Options considered

### Option 1: Console only, on the existing endpoints

Build the pages on `bucket_file.list` and per file `sign_url`. Folders are derived in the browser from each loaded page; each visible image signs its own thumbnail link.

**Pros**:
- No server, contract or SDK change.
- Smallest review surface for a Beta storage area.

**Cons**:
- Folders are wrong or unusable on large buckets: a big folder hides everything after it.
- One API call per thumbnail; a few pages of a gallery reach the 600 a minute user limit and then every console call fails with `429`.

### Option 2: Console plus one management browse endpoint with signed thumbnails (chosen)

Add `bucket_file.browse`: it lists one folder level (folders and files mixed by name) with index skips past each folder, and with `thumbnail=N` signs a fixed transform link for each image in the same answer. Everything else uses the existing endpoints and the SDK's tus client.

**Pros**:
- Correct folders on any bucket size, at most `limit + 1` index reads a page.
- One call per page of a gallery; thumbnails are transforms and expire.
- Management only, viewer, no agent mark, writes nothing: a small and checkable surface.

**Cons**:
- One endpoint only the console uses, with its own tests and contract entry.
- Links inside a list answer expire, so the console must notice stale pages.

### Option 3: A general batch sign endpoint and a delimiter on the list, on both route sets

Add `delimiter=/` to `file.list` and `bucket_file.list` (answering common prefixes like S3) and a `POST .../urls` batch signer on both surfaces, so apps get the same powers.

**Pros**:
- Apps' galleries and file pickers benefit too.
- Mirrors a familiar S3 shape.

**Cons**:
- Changes the shape of two existing list answers and adds a POST that changes nothing (an idempotency exception) on the `client` surface, where rules, guests and owner filtering apply: a much larger Beta surface, two SDKs and docs, for a need no app has raised yet.
- Two calls a page (list, then sign) instead of one.

## Rationale

Option 2 is the smallest change that makes the two hard parts correct. Folders need the server, because only the server can skip past a folder's files by index; doing it in the browser fails exactly on the buckets where a console matters most. Thumbnails need batching, because the user rate limit and the transform gate both punish one call per image; folding the signing into the browse answer batches it for free and keeps signing where every other link is signed, in the Storage module with `SignedLinks.Sign`.

Keeping the endpoint on the `management` surface for members, with no agent mark, means it inherits the bypass decision members already have on `bucket_file.list`: no new rules logic, no owner filtering, no guest case, and therefore a security review that is about isolation and silence only. Option 3's client twins would bring rules into folder names and batch signing, which is real Beta work for a need that has not appeared; it goes to the Deferred list instead. A smaller middle way, a `delimiter` and `thumbnail` on the management `bucket_file.list` only, was weighed too: it would avoid a new operation, but it would give one operation two answer shapes (flat files, or folders and files) on one surface and a different set of parameters from its `client` twin, which breaks the rule that the twins run one handler with one meaning. A separate operation keeps `list` the same on both surfaces.

On the console side, the Database area is the model (a frame, a panel, tabs per resource, a sheet per item), so the Storage area reads like the rest of the console. Uploads reuse `withResumableBucketUpload` rather than a second tus client, so the protocol stays tested in one place; the console adds only a queue (3 at a time), controls, and a `sessionStorage` map of tus addresses for resume after a reload. `sessionStorage` over `localStorage` keeps upload addresses tied to the tab, the same choice the SQL console made for its editor text. Thumbnail loading is limited to 2 at a time on the client to match the transform gate's 2 slots, because an `<img>` cannot see a `503` and retry by itself.

Smaller calls made here: list view by default (a table is denser and works for every type), 100 entries a page in the console (fewer Load more clicks; the endpoint's default stays 50), thumbnails of 320 pixels WebP at quality 75 (sharp at 2x for a 160 pixel tile, small on the wire), the SDK's 8 MiB tus chunks (a paused or failed chunk costs little to send again, and a few large files make few requests either way), and no "delete folder" action (a server job is the right tool; deferred).
