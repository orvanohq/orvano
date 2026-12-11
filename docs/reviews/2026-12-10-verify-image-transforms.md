# Verify, image transforms (feature 46, spec 0049), 2026-12-10

**Branch**: `feat/image-transforms`
**Steps**: `docs/specs/0049-image-transforms/verify.md`
**Build approach**: Tracer Bullet. Run against the Compose stack the way a self hoster starts it (`tools/alpha-gate/local.sh up`: this checkout's arm64 image, Postgres 17, Caddy on `http://localhost`), driven with `curl`. A scratch SkiaSharp program made the inputs and read every output's format, size, metadata and pixels.

## /check verify image transforms · PASS

**44 of 44 live checks met through Caddy, plus the settings checks on one off containers of the same image, and the Compose smoke test.**

Live: a 1,200 × 800 JPEG with EXIF orientation 6 and a comment came back as a 300 × 450 WebP with no EXIF and no comment, on the client route and, byte for byte, on the management twin (AC-1, AC-4); `cover`, `contain`, `fill` and no enlargement (AC-3); a transparent PNG as JPEG on white and a GIF's first frame (AC-4); the original bytes without parameters (AC-1); the attachment name `photo.webp`, `nosniff`, the sandbox CSP, the two part `ETag`, `304` and a `206` that matches the first ten bytes of the copy (AC-13); six bad values with their field codes, also on a missing bucket (AC-2); a text file and a 99 byte PNG declaring 100,000 × 100,000 refused in 81 ms (AC-5, AC-7); another user and a guest got the same `404` body with and without a transform, for an image and a text file, and when signing (AC-6); a signed thumbnail link served only its own transform, refusing a changed, dropped, added or unknown parameter with `404` and a bad value with `400`, and an old style link refused parameters (AC-14, AC-15); a public link took any transform, and a guest's miss was cached only on its second ask (AC-10, AC-14); the cache held only ID and hash paths, a second request added nothing, ten concurrent misses made one result, a replace served the new image at once, and deleting a file, a bucket and a project emptied their cache folders through the running pipeline (AC-8, AC-9, AC-11).

Settings, on one off containers of the same image against the same database: `MaxConcurrent=0` and a `CachePath` inside `projects/` were refused with messages naming the setting; `Enabled=false` answered `422` "Image transforms are turned off on this instance (Storage:Transforms:Enabled)" after access (a missing file stayed `404`), and the plain download was unchanged (AC-16).

Through the integration suites instead of the live host: the S3 backend (both transform classes, 17 of 17, with `ORVANO_TEST_STORAGE=s3`), the meters, the gate's share, queue and timeout, damaged inputs, the other bomb formats and the store answering other bytes (AC-7, AC-8, AC-12, AC-18). The full integration suite passed after one pinned list was updated (below).

### Found during verify

- **Fixed:** `StorageLimitTests` pinned the storage root's folders as `projects` and `tmp`; the cache folder (AC-9) now sits beside them. The expectation now lists all three.
- **Not from this feature, raised as a follow up:** in the container, a startup failure (any setting the validators refuse, such as `Audit:QueryTimeout` too) prints its error and then spins at about 100% CPU and never exits. The process runs as PID 1 with no `init`, so its abort after an unhandled exception never ends it. The restart policy never kicks in, and `docker compose up` shows an unhealthy container instead of a stopped one with a clear error. `deploy/README.md` says such a container "stops at once".

### For /check review

- `MapStorageEndpoints` reads `IOptions<StorageOptions>.Value` while mapping, so a bad storage setting surfaces as an unhandled exception from `Program.cs` before the host's own `ValidateOnStart` runs. The message is right; the path is just earlier than other modules'.
