# 0049. Image transforms: rationale

The decision record behind [index.md](index.md). `/develop` reads the index; this file holds the why.

## Context

Apps that store photos and avatars almost never want to send the original bytes to a phone. They want a 200 pixel square avatar, a 1,200 pixel wide hero in WebP, a thumbnail grid. Today every Orvano download is the stored file, byte for byte, as an attachment (spec 0041, AC-11), so an app either stores several sizes itself or pushes multi megabyte originals to every screen. Feature 46 adds resizing and format conversion on the way out, with `?w=&h=&fit=&format=&q=` on the URL (`docs/design/spec.md`, "Image transforms").

The forces are mostly about safety. Image decoders are one of the most attacked surfaces on the internet: a few kilobytes of PNG or JPEG can declare a 100,000 by 100,000 pixel image (a decompression bomb, which asks the server to allocate tens of gigabytes), animated formats can carry thousands of frames, and native codecs have a long history of memory bugs on crafted input. Every input here is an untrusted upload. Resizing is also CPU heavy, and transform parameters multiply: an anonymous caller hitting a public bucket with every width from 1 to 4,096 could defeat any cache and burn every core. So the feature needs hard caps on input bytes, input pixels and output pixels, a bound on concurrent work, and a cache that cannot be filled forever.

The feature also has to fit what storage already promises. Access is decided by `StorageAccess` on the bucket's stored rules (spec 0043) and nothing may add a second path; signed links are an HMAC over the file's current blob and expiry and only `file.serve` serves them; bytes may live on disk or in S3 (spec 0047), and no store call runs inside an open transaction; the server is Apache 2.0 and ships as an Ubuntu chiseled container image (no shell, no package manager) for linux amd64 and arm64. Whatever library does the pixel work must be license compatible with that, run in that image on both processors, and let Orvano read an image's dimensions before it decodes a single pixel.

Not deciding leaves app developers to resize on the client (slow, wasteful on mobile data) or to store several copies (more uploads, more storage, more rules to keep in step). The storage console (48) also needs previews, which today must download whole originals.

## Options considered

### Option 1: SkiaSharp (Skia, native, MIT), header first decode, a local disk cache keyed by blob and transform

Use `SkiaSharp` 4.159.0 (MIT) with `SkiaSharp.NativeAssets.Linux.NoDependencies` (the Linux native library with no fontconfig or other system library beyond glibc). `SKCodec` reads the header (dimensions, format, orientation) without decoding pixels, so the pixel cap runs first; JPEG and WebP decode straight to a smaller scale (a cheap downscale inside the decoder); only frame 0 of an animation is decoded. Outputs are encoded to JPEG, PNG or WebP and cached on local disk under the blob's own folder, so a replace or delete invalidates by construction.

**Pros**:
- MIT licensed wrapper over Skia (BSD style), with no revenue or "open source only" condition, so it stays compatible for every self hoster and every fork of an Apache 2.0 server.
- The native package ships `linux-x64` and `linux-arm64` builds that need only glibc 2.27 or newer and libstdc++ (both already in the .NET chiseled image, since the runtime needs them); `dotnet publish -a <arch>` copies the right one with no `RUN` step.
- Skia is the decoder stack of Chrome and Android, fuzzed continuously; the codecs it bundles (libjpeg-turbo, libpng, libwebp, Wuffs for GIF) are the most exercised image parsers there are.
- Header first decoding and decoder side scaling keep memory to the decoded size, bounded by the input pixel cap.

**Cons**:
- Native code parses untrusted bytes; a codec memory bug is a server bug until SkiaSharp ships a fix (the libwebp heap overflow of 2023 reached SkiaSharp below 2.88.6). Orvano must track SkiaSharp advisories.
- About 12 MB of native library per processor in the image.
- No AVIF or HEIC output (and no HEIC input on Linux); no animated output.

### Option 2: ImageSharp (managed, Six Labors Split License)

A fully managed C# library: no native code, so no memory corruption from crafted input, and `Image.Identify` reads dimensions first, with an allocation limit on its memory allocator.

**Pros**:
- Memory safe: a decoder bug is an exception, not a heap overflow.
- No native files; runs anywhere .NET runs.
- Rich resize options and good documentation.

**Cons**:
- The Six Labors Split License grants Apache 2.0 terms only to some users (its license text ties them to a direct dependency of a for profit user under USD 1M of annual revenue, with other cases needing a paid commercial license, and the vendor points questions about transitive use to email). Orvano is Apache 2.0 and every self hoster, large or small, would inherit that question. That fails the "license compatible" requirement.
- Slower and heavier in memory than Skia or libvips for large images.
- It has had its own advisories too (out of bounds write fixed in 3.1.7, excessive allocation fixed in 3.1.4), so "managed" does not mean "no patching".

### Option 3: NetVips (libvips, LGPL native)

The libvips streaming image library through the MIT `NetVips` wrapper and the `NetVips.Native` binaries (linux x64 and arm64).

**Pros**:
- The fastest and most memory frugal option: it streams through an image in tiles, so a large resize needs little memory.
- AVIF and HEIC support where the build includes them; `vips_block_untrusted_set` turns off loaders flagged as untrusted.
- Widely used for exactly this job (it is what the `sharp` Node library runs on).

**Cons**:
- libvips is LGPL 2.1 or later: compatible when linked dynamically, but it adds a copyleft notice and a "user may replace the library" duty to every image Orvano ships.
- A much larger native surface: libvips loads glib, and its bundle carries many more format loaders (TIFF, SVG through librsvg, PDF, HEIF) than Orvano accepts, each a parser of untrusted bytes; blocking untrusted loaders helps but the code still ships.
- Heavier to keep patched, and the native package set changes more often.

### Option 4: A sidecar image proxy (imgproxy or thumbor) next to Orvano

Run a separate image service in Compose that fetches the original through a signed internal URL and resizes it.

**Pros**:
- A purpose built, battle tested service with its own limits and caching.
- Keeps native decoders out of the Orvano process.

**Cons**:
- A second service to deploy, configure, secure and update, against the design's "one process" shape (spec 0001) and the self hoster's small Compose file.
- Access, signing and the cache would live across two processes: a second access path the storage rules forbid, or an internal trust link that can be misused.
- imgproxy's useful features (AVIF, presets) sit partly behind its commercial edition.

## Rationale

The library choice turns on the three hard requirements the parent session set: a compatible license, both processors in the chiseled image, and safety against decompression bombs. ImageSharp is the most comfortable on safety (managed code), but its Split License makes Apache 2.0 terms conditional on who the user is, and Orvano cannot promise every self hoster or fork that they qualify; a license that may require a paid commercial license is not compatible with an Apache 2.0 server that people deploy at companies of any size. That rules it out regardless of its technical merits. NetVips and SkiaSharp are both native and both handle bombs by reading the header first; NetVips is faster but brings LGPL obligations and a much larger set of loaders than the four formats Orvano will accept. SkiaSharp carries an MIT license with no conditions, needs only glibc and libstdc++, which the .NET chiseled image already holds, and bundles the most fuzzed decoders in existence. Its native risk is real and is handled the way Orvano handles every dependency: pin a patched version, and let the restore advisory check fail the build when a new advisory lands.

Native risk is further cut by never letting a byte reach a decoder that does not need to: the stored type (already sniffed from the first bytes at upload, spec 0041) must be one of JPEG, PNG, WebP or GIF, the decoder's own detected format must agree, the input byte cap runs on the row's size before any byte is read, and the pixel cap runs on the header before any pixel is decoded. Animated inputs give their first frame. Every output is re encoded from pixels, so no metadata (EXIF location, XMP, comments) from the upload survives, which also closes a privacy leak the original download still has by design.

The cache key and its location are chosen so that correctness never depends on invalidation. Each output lives under the folder of the exact blob it was made from (`<project>/<bucket>/<blob>`), and a replace gives the file a new blob ID (spec 0041), so a stale output is unreachable the instant the row changes; the delete jobs and the sweep only reclaim disk. Because the folder comes from typed IDs read from the stored row after `StorageAccess` allowed the read, and the file name is a hash of the normalized transform, no request text ever reaches a path and one project's output can never be served for another's file. The cache stays on local disk on both backends because it is a disposable copy: putting it in S3 would add a store round trip to every hit and make eviction a listing problem. Signed links cover the transform (a second message version) because a link is a capability to one thing: a gallery thumbnail link should not become a free resize service for whoever finds it, and the original's link should not grow new variants that fill the cache. Public links accept any transform, since anyone may already fetch the original, and their cost is bounded by the caps, the concurrency limit and the `files` rate tier.

## References

**Project sources**:
- `AGENTS.md` rules on storage access (spec 0043), signed links, the S3 backend (spec 0047), "no store call inside an open transaction", `ValidateOnStart`
- Spec 0041 (blob IDs change on every write, sniffed types, the sweep, `RootPath/cache` named for feature 46), spec 0043 (`StorageAccess`, `SignedLinks`, `file.serve`, the `files` rate tier), spec 0047 (cache stays local)
- `deploy/orvano.Dockerfile` (chiseled final stage, no `RUN`, cross publish per processor)

**Practices & standards**:
- Decompression bomb defence: read dimensions from the header and refuse before allocating
- Capability URLs: a signed link grants exactly one resource and one variant
- Content addressed caching: put the version in the key instead of invalidating
