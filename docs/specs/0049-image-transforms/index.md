# 0049. Image transforms: SkiaSharp resizes and converts on `file.download` and `file.serve`, after `StorageAccess`, under hard pixel caps, with a local disk cache keyed by blob and transform

**Date**: 2026-12-10
**Status**: In Progress

## Summary

You can now ask Orvano for a resized or converted copy of a stored image by adding `?w=&h=&fit=&format=&q=` to a download or to a file link, for example `?w=200&h=200&format=webp` for a square WebP avatar. The storage rules decide first, exactly as for the original, so a transform never shows a file you could not download. Orvano reads each image's size from its header before decoding it and refuses anything over its pixel caps (this stops decompression bombs, tiny files that claim to be enormous images), runs only a few transforms at a time, and keeps results in a size capped cache on local disk, on both the disk and the S3 backend. Signed links cover the exact transform they were made for, and the image work runs on SkiaSharp, an MIT licensed library with native builds for amd64 and arm64.

## Requirements

**User stories**:
- As an app developer, I want a thumbnail or a WebP version of an uploaded photo from the same URL with a few query parameters, so that my app loads fast on phones without storing several sizes.
- As an app developer, I want to sign a link for one exact transform, so that a gallery can show thumbnails of private files without handing out the original.
- As an app user, I want a transform to show me only what I may already download, so that resizing never leaks someone else's private photo.
- As a self hoster, I want hard caps on image sizes, concurrent work and cache disk, so that one hostile upload or a burst of odd sizes cannot take the server down or fill the disk.
- As a contributor building the storage console (48), I want previews through signed transform links, so that the console never downloads whole originals.

**Acceptance criteria**:
- **AC-1**: `file.download` and `bucket_file.download` (`GET .../{file_id}/content`) accept the query parameters `w`, `h`, `fit`, `format` and `q`. With at least one present, the answer is `200` with a newly encoded image of the stored file (its `Content-Type` is the output type) at the dimensions AC-3 computes. With none present, the answer is byte for byte what it is today (spec 0041 and 0043), and the transform code is not entered.
- **AC-2**: The parameters are checked before any database lookup and refused with `400` `validation_failed`, one field error per problem (`in: query`, the parameter's name, a code: `invalid`, `out_of_range`, `repeated`): `w` and `h` are 1 to 5 ASCII digits with no leading zero, from 1 to `Storage:Transforms:MaxOutputDimension` (default 4,096); `fit` is `cover` (default), `contain` or `fill`; `format` is `origin` (default), `jpeg`, `png` or `webp`; `q` is 1 to 100 with no leading zero (default 80). Keys and values are case sensitive (`W=1` is another key, ignored on `file.download`; `fit=Cover` is `invalid`). A key that is present counts as a transform even when its value is empty or the default: `?w=` answers `400` `invalid`, and `?format=origin` alone re encodes the image. Each appears at most once (`repeated`). Other query keys on `file.download` are ignored, as today.
- **AC-3**: The output size follows one rule set, in 64 bit integer and double arithmetic, and never enlarges. `W`×`H` is the source after its orientation (AC-4) is applied (orientations 5 to 8 swap the header's sides; the pixel product is the same). A missing `w` or `h` stands for `MaxOutputDimension`, and when either is missing `fit` is `contain` whatever was sent. The box is (`bw`, `bh`). `contain` scales by s = min(`bw`/`W`, `bh`/`H`, 1) to (round(`W`·s), round(`H`·s)). `cover` scales by s = max(`bw`/`W`, `bh`/`H`); when s > 1 the box becomes (round(`bw`/s), round(`bh`/s)) and s becomes 1; the crop is (min(`W`, round(box width/s)), min(`H`, round(box height/s))) at offset (floor((`W` − crop width)/2), floor((`H` − crop height)/2)), scaled to the box. `fill` stretches to (min(`bw`, `W`), min(`bh`, `H`)). Rounding is half away from zero, and every computed side is at least 1. So `?format=webp` alone keeps an image up to 4,096 pixels a side and shrinks a larger one to fit.
- **AC-4**: The pixel pipeline is fixed (any change to it bumps the engine version in the resolved text): decode frame 0 to 8 bit RGBA, premultiplied, converted to sRGB from any embedded ICC profile (CMYK, 16 bit and indexed inputs arrive as 8 bit RGBA); apply the orientation the decoder reports (`SKCodec.EncodedOrigin`, for whatever format reports one; top left when none); crop; downscale by halving with linear filtering while the remaining factor is above 2, then Mitchell cubic to the exact size; flatten on white for JPEG output; encode JPEG at quality `q` with 4:2:0 chroma, baseline; PNG at Skia's default compression; WebP always lossy at quality `q` (a lossless WebP source with `format=origin` becomes lossy WebP, and the docs say so). The output therefore carries no EXIF, XMP, ICC, text chunk or other metadata from the upload; an animated GIF or WebP gives its first frame. `format=origin` means JPEG for a JPEG, PNG for a PNG, WebP for a WebP and PNG for a GIF. `q` is ignored for PNG.
- **AC-5**: Only a stored file whose type is `image/jpeg`, `image/png`, `image/webp` or `image/gif`, and whose bytes the decoder reads as that same format, is transformed. Any other type (SVG, AVIF, HEIC, TIFF, BMP, PDF, anything else), a decoder that disagrees with the stored type, and any decode result other than `SKCodecResult.Success` (`IncompleteInput` included) answer `422` `storage.transform_unsupported`. The stored type is the sniffed one (spec 0041), never a request header. The transformer never asks for a frame count or any frame but the first (counting scans a whole animation); a GIF's size is its logical screen size.
- **AC-6**: `StorageAccess` decides first, exactly as for the untransformed download: the same lookup, the same `CanRead` on the bucket's stored rules and the file's owner, the same scope marks (`storage:read`) and role marks. Every refusal answers exactly what the untransformed download answers for that caller (`404` `storage.bucket_not_found` or `storage.file_not_found`, the same bodies), so a caller who may not read the file learns nothing from a transform: `422`, `503` `storage.transform_busy` and every cap check happen only after access allows the read. AC-2's `400` comes before the lookup and depends only on the query text.
- **AC-7**: The caps refuse before the costly step, each with `422` `storage.image_too_large`: the file's stored size over `Storage:Transforms:MaxInputBytes` (default 50 MiB) before any byte is read; the header's `W`·`H` over `MaxInputPixels` (default 25,000,000) before any pixel is decoded; the computed output's pixels over `MaxOutputPixels` (default 16,777,216) before decoding. A decompression bomb (a small JPEG, PNG, WebP or GIF whose header declares more pixels than the cap) answers `422` without the decoder allocating its pixels. The source is read into one buffer of exactly the row's size, reading at most one byte more; a store that answers a different length is `503` `storage.unavailable` (logged), never a bigger buffer. Peak memory per running transform is about 10 bytes per input pixel plus the input bytes (about 300 MB at the defaults), which the docs state with the advice to size `MaxConcurrent` by it. A Skia call cannot be cancelled, so there is no per transform timeout; the pixel caps bound the work.
- **AC-8**: At most `Storage:Transforms:MaxConcurrent` (default 2) transforms decode and encode at once in the process. When `MaxConcurrent` is 2 or more, transforms for a caller with no credential (a guest download, a plain `file.serve` link) may hold at most `MaxConcurrent` − 1 slots, so one slot stays for signed links and callers with a credential. At most 4 × `MaxConcurrent` transforms wait; one more answers `503` `storage.transform_busy` at once, and a wait longer than `QueueTimeout` (default 10 seconds) answers the same, both with `Retry-After: 5`. Identical requests in flight (the same cache key) share one transform owned by the gate, not by a request: it is dropped only while it is still waiting and every caller sharing it has gone away; once started it runs to the end so its result reaches the cache. A cache hit takes no slot. A `422` found after the source was read (a decode failure, a format disagreement) is remembered in memory for 5 minutes by blob and key (at most 10,000 entries), and a repeat answers the same `422` without a slot. Transformed requests count in the same rate limit tiers as untransformed ones (the API tiers for `download`, the `files` tier for `file.serve`).
- **AC-9**: Every result is encoded into a file under `<CachePath>/tmp/` (`CachePath` defaults to `<RootPath>/cache`), flushed, and then renamed into the cache at `<CachePath>/projects/<prj>/<bkt>/<xx>/<blob>/<key>.<ext>` (amended during `/develop`: the `projects/` level keeps `tmp/` out of the project folders' namespace), where the folder parts are the stored row's project, bucket and blob IDs (as in `BlobKey`, `xx` the blob's first two hex characters) and `<key>` is the lowercase hex SHA-256 of the resolved transform text (see *Feature design*). A rename that finds the result already there keeps the existing file and deletes the new one. When the result is not cached (the cache is off, free space is under the floor, the result is too big, the key was not admitted, or the rename fails), it is streamed from the temporary file, which is deleted after the last caller sharing it is done; no result is ever held whole in memory. No request text reaches a path: every part is a typed ID or a hash, checked against its grammar, and the full path is checked to resolve inside the cache folder. A hit streams the cached file without decoding; a hit whose file vanished or cannot be opened (a trim raced it) is a miss. A cached result is only ever served for the blob and transform it was made from, so one project's or file's result can never answer for another's. `RootPath/cache` sits beside `projects/` and `tmp/`, so the blob sweep, the store checks and the S3 backend never see it.
- **AC-10**: The cache holds at most `Storage:Transforms:CacheMaxBytes` (default 1 GiB; `0` turns the cache off, and results are still made through `tmp/`). An in memory index (path, size, last use) is built by a background scan at startup, which first deletes every `tmp/` file (one process owns the folder); until the scan ends, writes add to the total and no trim runs. Last use is updated in the index on every hit (and the file's write time is touched when it is more than an hour old, so order survives a restart). When a write takes the total over the cap, one trim at a time (single flight, under the index lock) deletes the least recently used results until the total is at most 90% of the cap. A result larger than an eighth of the cap is never cached. Admission: a miss from a caller with no credential is cached only when the same key was asked for at least once before in the last hour (a bounded in memory set of up to 100,000 recent keys), so a sweep of one off sizes cannot push out results people use; misses from signed links and callers with a credential are cached at once. When free space on the cache volume is below `CacheMinFreeBytes` (default 1 GiB), nothing new is cached. A cache folder that cannot be created or written at startup, and a write that fails (disk full, an I/O error), turn caching off for that result or until the next start, are logged at `Warning`, and never fail a request. When `<CachePath>/tmp/` itself cannot be written, the temporary file goes to `orvano-transforms` in the system temporary folder instead (amended during `/develop`: an unusable cache folder answered `503` without it).
- **AC-11**: A replaced file gets a new blob ID (spec 0041), so its old results are never served again. `storage.delete_blobs` also deletes each named blob's cache folder (and the whole bucket's cache folder for a bucket delete) and removes them from the index; `storage.forget_project` deletes the project's cache folder. A cache delete that fails is logged and never fails or retries the job. A transform that was running when its blob was deleted may write its result after the delete job; nothing can ever read it, and the daily sweep deletes cache blob folders no file row names that are older than an hour, cache folders of projects that no longer exist, and `tmp/` files older than an hour. Two Orvano processes sharing one `CachePath` are not supported (each keeps its own index), and the docs say so.
- **AC-12**: The cache is local on both backends (spec 0047). A miss reads the source through `IBlobStore.OpenReadAsync` after the lookup's transaction has closed, never inside one; bytes missing from the store answer `503` `storage.unavailable` as the untransformed download does. The transform test classes pass on both backends in CI.
- **AC-13**: A transformed answer keeps every download header: `Content-Disposition: attachment` with the file's name where the extension `Path.GetExtension` finds is replaced by the output's (`.jpg`, `.png`, `.webp`), or appended when there is none or the name is only an extension (`a.tar.gz` becomes `a.tar.webp`, `.jpg` becomes `.jpg.webp`), through the existing `FileNames.ContentDisposition` encoding; `X-Content-Type-Options: nosniff`; the sandbox `Content-Security-Policy`; the route's `Cache-Control` as today; `Last-Modified` the file's `updated_at`; and `ETag` `"<sha256>-<first 16 hex of key>"`. After access the checks run in this order: transforms on, stored type, stored size, then a matching `If-None-Match` answers `304` before any byte is read or transformed, then the remembered `422`s, then the cache, then the gate. `Range` answers `206` (or `416`) on the output.
- **AC-14**: `file.serve` accepts the same five parameters. A plain link (public bucket) takes any of them; a signed link takes them only as signed (AC-15). Its checks run in this order: a query key other than the five, `expires` and `signature`, a repeated key or an empty value answers `404` `storage.file_not_found` (as today; `expires` and `signature` come together or not at all); then a value outside AC-2's grammar answers `400` `validation_failed` (this reads only the query, so a plain link to a private bucket with a bad value answers `400`, which reveals nothing about the file, on purpose); then an expired link answers `403` `storage.url_expired` (as today); then the project, bucket and file lookup and the signature or public check answer `404`; then AC-13's order. `file.serve` keeps its own headers (`Cross-Origin-Resource-Policy`, `Referrer-Policy`) on transformed answers.
- **AC-15**: `file.sign_url` and `bucket_file.sign_url` accept the five parameters (checked as in AC-2). With none, the link and its signature are exactly today's (`v1` message), so every existing link keeps working and serves only the original. With at least one present (an explicit default included), the signature is over the `v2` message, which adds the link text built from the parsed and normalized values, and the returned URL carries the given parameters in the order `w`, `h`, `fit`, `format`, `q` before `expires` and `signature`. `file.serve` picks the version from the query: any of the five keys present means it verifies `v2` over the link text of the parsed values (never the raw query text), none means `v1`; so a `v1` signature with a parameter, or a `v2` signature without one, answers `404`. A `v2` link serves only its transform: adding, removing or changing a parameter answers `404`, except a spelling that normalizes to the same link text (a link signed with `q=80` also works without `q`, and `w=10&fit=cover` with `fit` left out). A `sign_url` with parameters for a file AC-5 refuses by type answers `422` `storage.transform_unsupported`; the byte and pixel caps are checked when the link is used.
- **AC-16**: The `Storage:Transforms` settings are checked at startup (`ValidateOnStart`), each error naming the setting: `Enabled` (default true); `MaxInputBytes` 1 MiB to 1 GiB; `MaxInputPixels` 1,000,000 to 268,435,456; `MaxOutputDimension` 16 to 16,384; `MaxOutputPixels` 65,536 to 268,435,456; `MaxConcurrent` 1 to 64; `QueueTimeout` whole seconds from 1 to 60; `CachePath` empty or an absolute path that is not `RootPath` itself and not inside `RootPath/projects` or `RootPath/tmp` (compared as full paths; links are not resolved, and the docs say not to point it through one); `CacheMaxBytes` 0 or 16 MiB to 10 TiB; `CacheMinFreeBytes` 0 to 1 TiB (default 1 GiB). There is no rule between the caps: a box over `MaxOutputPixels` is refused per request. With `Enabled: false`, any transform parameter on any of the three endpoints answers `422` `storage.transform_unsupported` saying transforms are off (after access, as AC-6), and untransformed requests are unchanged.
- **AC-17**: The error catalog gains `storage.transform_unsupported` (422), `storage.image_too_large` (422) and `storage.transform_busy` (503), each with a hint; the contract lists them on `download`, `sign_url` (only `transform_unsupported`) and `file.serve` on both surfaces where they can occur, and the contract, SDKs and catalogs are regenerated.
- **AC-18**: The `Orvano.Storage` meter adds `orvano.storage.transforms` (counter, tag `outcome`: `hit` (a cached result or a `304`), `made`, `refused` (every `422`, remembered ones included), `busy` (`503` `storage.transform_busy`), `failed` (`503` `storage.unavailable` and unexpected errors); a `400` is not counted), `orvano.storage.transform.duration` (histogram in seconds, for `made`) and `orvano.storage.transform.cache.bytes` (observable gauge from the index). Logs name file IDs and the outcome, never file names, query values or bytes.
- **AC-19**: The orvano image carries the Skia native library for each processor it is built for (`linux-x64` and `linux-arm64`), with no `RUN` step in the final stage, and the Compose smoke test (`deploy/smoke-test.sh`) uploads a small PNG and fetches it with `?w=1&format=webp` through Caddy, expecting `200` and `image/webp`.
- **AC-20**: The SDKs are regenerated (the five parameters on `download` and `signUrl` in TypeScript and Dart). `publicFileUrl` gains an optional transform (TypeScript `publicFileUrl(bucket, fileId, transform?)` with `{ width, height, fit, format, quality }`; Dart `publicFileUrl(bucket, fileId, {OrvanoImageTransform? transform})`) that appends the set parameters in the order of AC-15 and checks them as AC-2 does, throwing before building a bad URL. Each SDK has tests for it.
- **AC-21**: A docs page "Transform images" in the Storage group explains the parameters, the size rules, the formats, signed transform links, the caps and the cache settings, with a compiling TypeScript sample; the sidebar list in `website/tests/docs.spec.ts` names it.

## Decision

**Chosen option**: Option 1: SkiaSharp with header first decoding, behind `StorageAccess` on the existing download and link endpoints, with a local disk cache keyed by blob and normalized transform.

Add `SkiaSharp` 4.159.0 and `SkiaSharp.NativeAssets.Linux.NoDependencies` 4.159.0 (both MIT) to the Storage module, a `Transforms/` feature folder (parameters, geometry, the Skia transformer, the cache, the gate), and a transform branch in the download, `sign_url` and `file.serve` handlers after their access decision.

**Implementation skills**: `dotnet-webapi` (`.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`.claude/skills/testcontainers-dotnet/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, "Image transforms" ("`fit=cover\|contain`", "using ImageSharp or NetVips") | `fit` also takes `fill`; the library is SkiaSharp (rationale: license) |
| Spec 0043, AC-12 ("a query is either nothing or exactly `expires` and `signature`") | `file.serve` also takes the five transform keys (AC-14) |
| Spec 0043, `SignedLinks` message | A second message version, `v2`, for links with a transform (AC-15); `v1` unchanged |
| Spec 0043, "Downloads stay attachments; inline display waits for image transforms (46)" | Still attachments: `<img>` renders attachments, and nothing new renders as a page |
| Spec 0041, *Handed to later specs* row 46 ("cache under `RootPath/cache`") | Done, with `CachePath` to move it |
| Spec 0047, "Image transforms (46) cache on local disk either way" | Done (AC-12) |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `Directory.Packages.props` | `SkiaSharp` and `SkiaSharp.NativeAssets.Linux.NoDependencies` 4.159.0 (MIT), in a "Storage" group with a comment |
| `server/src/Modules/Orvano.Modules.Storage/Orvano.Modules.Storage.csproj` | The two package references |
| `Transforms/TransformRequest.cs` | Parses and checks the five parameters (AC-2), the link text (for signatures) and the resolved text (for cache keys) |
| `Transforms/TransformGeometry.cs` | The AC-3 size rules, pure functions |
| `Transforms/ImageTransformer.cs` | Skia: header read, the type agreement and pixel caps, scaled decode of frame 0, orientation, crop and resize, encode (AC-4, AC-5, AC-7) |
| `Transforms/TransformCache.cs` | Paths, temporary files and rename, the in memory index and its startup scan, hits, admission, the free space floor, the trim, folder deletes (AC-9 to AC-11) |
| `Transforms/TransformGate.cs` | The slots (with the share for callers with no credential), the bounded queue, the in flight sharing and the remembered `422`s (AC-8) |
| `Transforms/ImageTransforms.cs` | The one entry the three handlers call after access: unsupported checks, `If-None-Match`, cache lookup, gate, read source, transform, cache write, the result with headers (AC-1, AC-12, AC-13) |
| `Files/FileEndpoints.cs`, `Files/FileLinks.cs` | Download, `sign_url` and serve take the parameters and branch to `ImageTransforms` after access |
| `Files/SignedLinks.cs` | `Sign` and `Verify` take an optional transform text and build the `v2` message |
| `Cleanup/StorageCleanup.cs` | Cache deletes in `DeleteBlobsJob` and `ForgetProjectJob`; the sweep's cache pass |
| `StorageOptions.cs` | `TransformOptions` and their validation |
| `StorageErrors.cs`, `StorageMetrics.cs`, `StorageModule.cs` | Three errors, three meters, the services and the startup scan |
| `server/tests/Orvano.UnitTests/` | Parameters, geometry, link texts, options, cache paths |
| `server/tests/Orvano.IntegrationTests/ImageTransformTests.cs`, `ImageTransformSecurityTests.cs` | The behaviour, access, links, caps, bombs and cache tests (in the storage classes the S3 CI job runs) |
| `contract/`, `sdks/` | Regenerated; `publicFileUrl` transforms in both SDKs, with tests |
| `deploy/smoke-test.sh` | The transform check (AC-19) |
| `website/src/content/docs/docs/storage/transforms.mdx`, `website/astro.config.mjs`, `website/tests/docs.spec.ts` | The page and its sidebar entry |

### Data model

No database change, no event, no audit row: a transform is a read. The only new state is the cache on local disk:

```
<CachePath>/                         default <RootPath>/cache, mode 700 on Unix
  tmp/<uuid>.part                    results being written (deleted by the sweep after an hour)
  projects/<prj_…>/<bkt_…>/<xx>/<blob uuid>/  one folder per source blob (the BlobKey layout)
    <64 hex>.<jpg|png|webp>          one result per resolved transform, mode 600 on Unix
```

**Transform texts** (both ASCII, built only from checked values):

- **Link text** (signed in `v2` links, no row needed): `w=<w or 0>;h=<h or 0>;fit=<cover|contain|fill>;format=<origin|jpeg|png|webp>;q=<1..100>` with the defaults filled in. Two queries that normalize to the same link text are the same transform.
- **Resolved text** (hashed for the cache key, needs the row and the settings): `t1;w=<bw>;h=<bh>;fit=<fit, contain when w or h was missing>;format=<jpeg|png|webp, origin resolved by the stored type>;q=<q, or 0 for png>`, where `bw` and `bh` are AC-3's box (a missing side is the current `MaxOutputDimension`, so changing that setting changes the key). `t1` is the engine version: bump it when the output of the same input changes (a SkiaSharp upgrade that changes encoding, any AC-4 pipeline change), so old results are never served as new.

**`v2` signed message**: `v2\n<project>\n<bucket>\n<file>\n<blob N>\n<expires>\n<link text>` under the same purpose `storage.signed_url`; `v1` stays `v1\n<project>\n<bucket>\n<file>\n<blob N>\n<expires>`.

### Flows

**Transformed download** (`file.download`, `bucket_file.download`): parse the five parameters (AC-2, `400` before anything) → the existing lookup in its transaction, closed → the existing `CanRead` (AC-6) → `ImageTransforms.SendAsync`: transforms off or stored type not one of the four → `422` → stored size over the cap → `422` → resolved text, key, ETag → `If-None-Match` matches → `304` → a remembered `422` → `422` → cache hit → stream the cached file (index last use, touch when older than an hour) → else the gate: join an identical transform in flight, or queue (full queue or `QueueTimeout` → `503` busy; a caller with no credential waits for its own share of slots) → open the source (`503` unavailable when missing) → read exactly the row's size into one buffer (a different length → `503`) → `SKCodec` header: format agrees (else `422` unsupported), `W`·`H` within the input cap (else `422`), compute AC-3's output, within the output caps (else `422`) → decode frame 0 at the smallest decoder scale not below the needed size → AC-4's pipeline → encode into `tmp/<uuid>.part` → admit and rename into the cache, or keep the temporary file for this response → release the slot → stream with AC-13's headers → delete the temporary file when it was not admitted and every sharing caller is done. A `422` after the read is remembered.

**`sign_url`**: parse the parameters (`400`) → the existing lookup and `CanRead` → with parameters: transforms off or type not one of the four → `422` → sign `v2` over the link text, else `v1` as today → the URL.

**`file.serve`**: check the query keys (AC-14, `404` for unknown or repeated keys, `400` for a bad value) → the existing expiry and lookup → a signed link verifies `v1` with no transform or `v2` with the link text; a plain link needs a public bucket → `ImageTransforms.SendAsync` with the serve route's `Cache-Control`, then its CORP and referrer headers.

**Deletes and sweep**: `DeleteBlobsJob` after the blob deletes: `TransformCache.DeleteBlobAsync` for each blob ID, or `DeleteBucketAsync` for a whole bucket; `ForgetProjectJob`: `DeleteProjectAsync`. The sweep, per cache project folder: when the project is gone, delete it; otherwise list blob folders older than an hour and delete those no row of `storage.files` names (one query per project, as the blob sweep does); then delete `tmp/` files older than an hour.

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `file.download` `/v1/storage/{bucket}/files/{file_id}/content` | GET | `w`, `h` (int, opt), `fit`, `format` (enum, opt), `q` (int, opt) | image bytes, `ETag`, `Content-Type` | caller or guest, `storage:read`, rules | 400 `validation_failed`, 404, 422 `storage.transform_unsupported`, 422 `storage.image_too_large`, 503 `storage.transform_busy`, 503 `storage.unavailable` |
| `bucket_file.download` `/v1/storage/buckets/{bucket}/files/{file_id}/content` | GET | as above | as above | viewer, agents by `storage:read` | as above |
| `file.sign_url` / `bucket_file.sign_url` `.../{file_id}/url` | GET | `expires_in`, the five parameters | `url`, `expires_at` | as today | 400, 404, 422 `storage.transform_unsupported` |
| `file.serve` `/v1/storage/files/{project_id}/{bucket}/{file_id}` | GET | the five parameters, `expires`, `signature` | image bytes | anonymous, `files` tier | 400, 403 `storage.url_expired`, 404, 422 both, 503 both |

No new endpoint, no MCP tool change. The parameters carry `[Description]` text in the contract.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Any transform | `w`, `h`, `fit`, `format`, `q` | query parameters (defaults: none, none, `cover`, `origin`, 80) |
| Any transform | the caller's right to read | `StorageAccess.CanRead` on the stored bucket rules and the file's `owner_id` (spec 0043) |
| Any transform | the source type | `storage.files.mime_type` (sniffed at upload), confirmed by the decoder's detected format |
| Any transform | the source size before reading | `storage.files.size` |
| Any transform | `W`, `H`, orientation | the image header through `SKCodec` |
| Cache path | project, bucket, blob | the stored row (`project_id`, `bucket_id`, `blob_id`), never the URL |
| Cache path | key | SHA-256 of the resolved text |
| Output | type and extension | the resolved format (`image/jpeg` `.jpg`, `image/png` `.png`, `image/webp` `.webp`) |
| Output | `Content-Disposition` name | `storage.files.name` with its last extension replaced |
| Output | `ETag` | `storage.files.sha256` and the key |
| Output | `Last-Modified` | `storage.files.updated_at` |
| Output | `Cache-Control` | the route, as today (`private, no-cache`; `public, no-cache` for plain links) |
| `sign_url` | link transform | the normalized link text of the request's parameters |
| `file.serve` | the expected signature | the stored rows, `expires`, and the link text of the request's parameters |
| Busy answer | `Retry-After` | fixed 5 seconds |
| Caps, gate, cache | limits | `Storage:Transforms:*` |

### Key invariants

- No transform runs, and no transform error is answered, before `StorageAccess` allowed the read for this caller; the only earlier answer is AC-2's `400`, which reads nothing.
- A cache path is built only from the stored row's typed IDs and a hash; a result is only served for the blob it was made from.
- No byte reaches the decoder unless the stored type is one of the four, the stored size is within `MaxInputBytes`; no pixel is decoded unless the header's pixels are within `MaxInputPixels` and the output within the output caps.
- At most `MaxConcurrent` transforms decode or encode at once, and callers with no credential never hold the last slot (when there are two or more).
- No transform result is ever held whole in memory; every result goes through a file in `<CachePath>/tmp/`.
- No store call and no transform runs inside an open database transaction.
- A signed link serves exactly the transform (or the original) it was signed for.

### Security model

Readers: whoever may download the original (spec 0043), and only them; a public bucket's plain link lets anyone transform its files, bounded by the caps, the gate and the `files` rate tier. Writers: none, a transform changes nothing in the database. Agents reach `bucket_file.download` and `sign_url` by `storage:read` as today. Outputs strip upload metadata (a privacy gain over the original). The cache is local, mode 700 folders and 600 files, under the same owner as the blob folder; it holds copies of readable images and is deleted with its blobs, buckets and projects. Native decoder risk is bounded by type and size gates before decoding; SkiaSharp is pinned, and the restore advisory check fails the build on a new advisory.

### Configuration required

`Storage:Transforms` (Compose passes two, at their defaults; the defaults suit a small instance):

| Setting | Default | Range | Purpose |
|---|---|---|---|
| `Enabled` | `true` | bool | Turns transforms off (AC-16) |
| `MaxInputBytes` | 52,428,800 (50 MiB) | 1 MiB to 1 GiB | Largest source file |
| `MaxInputPixels` | 25,000,000 | 1,000,000 to 268,435,456 | Largest source image (`W`·`H`); peak memory is about 10 bytes per pixel per running transform |
| `MaxOutputDimension` | 4,096 | 16 to 16,384 | Largest `w` or `h` |
| `MaxOutputPixels` | 16,777,216 | 65,536 to 268,435,456 | Largest output |
| `MaxConcurrent` | 2 | 1 to 64 | Transforms at once |
| `QueueTimeout` | `00:00:10` | 1 to 60 whole seconds | Wait for a slot |
| `CachePath` | empty (`<RootPath>/cache`) | absolute, not `RootPath`, not in `projects/` or `tmp/` | Cache folder |
| `CacheMaxBytes` | 1,073,741,824 (1 GiB) | 0, or 16 MiB to 10 TiB | Cache size cap |
| `CacheMinFreeBytes` | 1,073,741,824 (1 GiB) | 0 to 1 TiB | Nothing new is cached below this free space on the cache volume |

Compose: `ORVANO_STORAGE_TRANSFORMS_CACHE_MAX_BYTES` and `ORVANO_STORAGE_TRANSFORMS_MAX_CONCURRENT` pass through, defaulting to `1073741824` and `2` (amended during `/develop`: an empty value would not bind as a number).

### Critical test scenarios

- Happy path: upload a 1,200×800 JPEG, download `?w=300&format=webp` on both surfaces, get a 300×200 WebP; `cover`, `contain`, `fill`, one side only, no enlargement, orientation 6 rotates, EXIF gone, GIF first frame, PNG alpha to JPEG on white, verifies **AC-1**, **AC-3**, **AC-4**
- Validation: each bad value, a repeated key, an empty value, over `MaxOutputDimension`, all `400` before lookup (a missing bucket still answers `400`), verifies **AC-2**
- Access: a user who may not read another user's private image gets the same `404` with and without parameters, also with parameters that would be invalid for the type (`422` never shows), on both surfaces, by API key without `storage:read`, and by agent token, verifies **AC-6**
- Unsupported: SVG, AVIF, a text file renamed `.png`, a PNG stored as `image/jpeg` by a forged sniff (planted row), truncated JPEG, all `422`, verifies **AC-5**
- Bombs: a 2 KB PNG declaring 100,000×100,000, a JPEG declaring 65,000×65,000, a GIF with thousands of frames, a GIF with a huge logical screen and a tiny frame, an animated WebP over the pixel cap, a file over `MaxInputBytes`, a store that answers more bytes than the row says; each `422` (or a first frame, or `503`) quickly and with bounded memory, verifies **AC-5**, **AC-7**
- Odd inputs: a 16 bit PNG, an Adam7 interlaced PNG, a PNG with large text and ICC chunks, a progressive JPEG, a CMYK JPEG, a JPEG with a broken EXIF orientation, a WebP with an ICC profile: each transforms or answers `422`, never `500`, and the output has no metadata, verifies **AC-4**, **AC-5**
- Order: a bad value on a missing bucket is `400`; on `file.serve` an unknown key beats a bad value beats an expired link beats a missing file; a matching `If-None-Match` beats the cache, verifies **AC-13**, **AC-14**
- Busy: `MaxConcurrent: 1`, `QueueTimeout: 1s`, a slow transform holding the slot, a second distinct one gets `503` with `Retry-After`; a full queue answers at once; with `MaxConcurrent: 2` two guest misses never take both slots; ten identical concurrent requests make one transform; a corrupt image's `422` is remembered, verifies **AC-8**
- Cache: a second request is a hit (no decode, the meter says `hit`); two projects with the same bucket name, file name and bytes never share a result; the paths on disk contain only IDs and hashes; a replace serves the new image at once; delete and bucket delete and project delete empty the cache folders; the trim keeps the total under the cap and keeps the most recently used; a guest's first miss is not cached and its second is; `CacheMaxBytes: 0` leaves nothing behind; a restart deletes `tmp/` and rebuilds the total; an unwritable cache folder still serves, verifies **AC-9**, **AC-10**, **AC-11**
- Links: a signed thumbnail link serves only its transform (`404` when any parameter changes, is added or removed); an old `v1` link refuses parameters; a public plain link takes any transform; unknown query keys `404`, bad values `400`, verifies **AC-14**, **AC-15**
- Headers: disposition name, CSP, nosniff, ETag and `304`, `Range`, verifies **AC-13**
- S3: the transform classes on the S3 backend; a source missing from the store answers `503`, verifies **AC-12**
- Settings: every range and the `CachePath` rules; `Enabled: false`, verifies **AC-16**

## Build plan

1. The thread: package references and the Dockerfile check (restore with both processors), `TransformRequest` and `TransformGeometry` with unit tests, `ImageTransformer` (header, caps, decode, resize, encode) and `ImageTransforms` without the cache or gate, the download branch on both surfaces after access, the three errors, `TransformOptions`, one integration test end to end, satisfies **AC-1** to **AC-7**, **AC-16**, **AC-17**
2. The cache and the gate: `TransformCache` (paths, write, hit, total, trim), `TransformGate`, headers and `304`, deletes in the jobs and the sweep, satisfies **AC-8** to **AC-11**, **AC-13**
3. Links: `SignedLinks` `v2`, `sign_url` parameters, `file.serve` query rules and the branch, satisfies **AC-14**, **AC-15**
4. Safety and backends: the security and bomb tests, the S3 run, meters and logs, satisfies **AC-6** to **AC-8**, **AC-12**, **AC-18**
5. Surfaces and close: contract export, SDK regeneration and `publicFileUrl` transforms with tests, the smoke test, the docs page and sidebar test, pinned lists, satisfies **AC-17**, **AC-19** to **AC-21**

## Consequences

**Positive**:
- Apps get thumbnails and WebP from the same URLs, and the console (48) gets previews without whole downloads.
- Transformed outputs carry no upload metadata.
- Invalidation is by construction (the blob ID is in the path), so correctness never waits on a delete job.

**Negative / tradeoffs**:
- A native decoder parses untrusted bytes in the Orvano process; a Skia codec bug is an Orvano bug until patched.
- The image grows by about 12 MB per processor.
- No AVIF output and no animated output in this version; `format` has no `auto` (content negotiation by `Accept`).
- Each Orvano process keeps its own cache; a cold cache after a restart or on a second instance redoes work.
- A public bucket lets anyone spend transform capacity, up to their share of the gate; a flood of distinct sizes makes other callers with no credential wait (`503` busy) but cannot take the last slot, exceed the caps or push used results out of the cache. The rate limit counts a miss like a hit.
- Peak memory per running transform is large (about 300 MB at the defaults), and a Skia call cannot be cancelled.
- The cache shares the storage volume by default; the free space floor keeps it from filling the disk, and the docs suggest a separate volume for heavy use.

**Neutral**:
- The `files` rate tier and the API tiers are unchanged; operators who expose public image buckets may want to lower `Api:RateLimits:FileUrls`.
- The resolved text's `t1` must be bumped when output changes for the same input.

## Follow-up

- [ ] `format=auto` (WebP or later AVIF by `Accept`, with `Vary: Accept`), raised when an SDK or the console asks for it.
- [ ] AVIF output, when SkiaSharp ships an encoder or another MIT or Apache library fits.
- [ ] Named presets per bucket (only allowed sizes for public buckets), if public bucket abuse shows up.
- [ ] A weighted rate limit for transform misses (a miss costs more tokens than a hit), and a pixel weighted gate instead of a slot count, if memory or CPU pressure shows up in practice.
- [ ] Storage console (48): previews through `bucket_file.sign_url` with `w`, `h` and `format=webp`.
