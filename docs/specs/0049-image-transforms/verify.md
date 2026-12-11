# Verify: Image transforms · spec 0049 · updated 2026-12-10 (run against the alpha gate stack: this checkout's image behind Caddy)

_Steps derived from spec 0049 acceptance criteria. `/check verify` runs these against the real app; `/test` locks the durable ones._

Set up once (recommended): start Postgres 17 in Docker and run the Release build of `Orvano.Host` with `ASPNETCORE_ENVIRONMENT=Production`, a fresh database, a fresh `Storage__RootPath`, and the `Storage__*` variables as `deploy/compose.yaml` passes them (`Storage__Transforms__CacheMaxBytes=1073741824`, `Storage__Transforms__MaxConcurrent=2`). Claim the instance, make a project, a bucket `photos` with rules read owner, create users, update owner, delete owner, a public bucket `avatars` with read any, and a server key with `auth.*` and `storage.*`. Make users A and B with a session each. Have a 1,200 × 800 JPEG with an EXIF orientation 6 tag and a camera comment, a transparent PNG, a 3 frame GIF and a text file ready. Run the local backend first, then the steps marked (S3) again with `Storage__Backend=s3` against a Versity gateway.

## Transforms on both surfaces

- [x] A uploads the JPEG to `photos`; `GET .../content?w=300&format=webp` as A answers `200 image/webp`, 300 × 450 (upright after the rotation), with neither the EXIF block nor the JPEG comment in the bytes → AC-1, AC-3, AC-4
- [x] The same file through `bucket_file.download` as the console member → the same bytes → AC-1
- [x] `?w=300&h=300`, `&fit=contain`, `&fit=fill`, `?w=4000` → 300 × 300, 200 × 300, 300 × 300, 800 × 1200 (never larger than the source) → AC-3
- [x] The PNG as `?format=jpeg` → white where it was transparent; the GIF → its first frame as PNG → AC-4
- [x] Without parameters the download is byte for byte the upload → AC-1
- [x] Headers: `Content-Disposition: attachment; filename="photo.webp"`, `nosniff`, the sandbox CSP, `ETag` with a `-` part; `If-None-Match` with it → `304`; `Range: bytes=0-9` → `206` → AC-13

## Refusals

- [x] `?w=0`, `?w=`, `?fit=Cover`, `?w=1&w=2`, `?w=4097` → `400` `request.validation_failed` with one field error each, also on a bucket that does not exist → AC-2
- [x] The text file with `?w=10` → `422` `storage.transform_unsupported` → AC-5
- [x] A 2 KB PNG whose header declares 100,000 × 100,000 → `422` `storage.image_too_large` in well under a second → AC-7
- [x] B asks for A's image with and without `?w=10` on both surfaces, and with `?w=0` → the same `404` body each time (request ID aside); a guest likewise → AC-6

## Links

- [x] A signs `?w=200&h=200&format=webp` → the returned URL carries the parameters before `expires` and `signature`; fetching it with no credential → `200 image/webp` 200 × 200 → AC-15
- [x] Changing `w`, dropping `format` or adding `q=50` to that URL → `404`; an unknown key → `404`; a bad value → `400` → AC-14, AC-15
- [x] A link signed without parameters, fetched with `?w=10` added → `404` → AC-15
- [x] `publicFileUrl` style plain link to a file in `avatars` with `?w=64&format=webp` → `200 image/webp` → AC-14

## Cache and cleanup

- [x] A second identical request is a hit (no new cache file, the same bytes); the files under `<RootPath>/cache/projects/` hold only IDs and hex names → AC-9, AC-18
- [x] A replaces the image → the same URL serves the new picture at once → AC-11
- [x] A deletes the file → its cache folder is gone after the pipeline runs `storage.delete_blobs`; deleting the bucket and then the project empties their folders → AC-11
- [x] Ten concurrent identical misses → one cache result and ten identical bodies → AC-8
- [x] A guest's first miss on a public link is not cached and its second is → AC-10
- [ ] (S3) The transform requests above answer the same on the S3 backend, and the cache stays on local disk → AC-12 (not run live: both transform classes passed with `ORVANO_TEST_STORAGE=s3`, 17 of 17, and CI runs them on S3)

## Settings and the image

- [x] `Storage__Transforms__MaxConcurrent=0` and `Storage__Transforms__CachePath=<RootPath>/projects/x` each refuse startup with an error naming the setting → AC-16
- [x] `Storage__Transforms__Enabled=false` → `?w=10` answers `422`, plain downloads unchanged → AC-16
- [x] `deploy/smoke-test.sh` passes, including the `?w=1&format=webp` step through Caddy on the built image → AC-19

## Covered by the integration tests instead of by hand

- Every size rule, the resolved and link texts, the query parser, the cache trim, restart and admission: `TransformUnitTests`, `SignedLinkUnitTests` → AC-2, AC-3, AC-10, AC-15
- Both surfaces, headers, `304` and `Range`, the cache, sharing, the deletes, guest admission, an unusable cache folder, signed links, the serve query order and the meters: `ImageTransformTests` (12 tests, trait `Storage=blobs`, also run on S3) → AC-1, AC-8 to AC-15, AC-18
- Access, unsupported and damaged inputs, the four bomb formats, the caps, a store answering other bytes, the gate's share, queue and timeout, `Enabled: false`: `ImageTransformSecurityTests` (6 tests, also run on S3) → AC-5 to AC-8, AC-12, AC-16
- The `publicFileUrl` transform in each SDK: `public-file-url.test.ts`, `public_file_url_test.dart` → AC-20
- The docs page and sidebar: `website/tests/docs.spec.ts` → AC-21
