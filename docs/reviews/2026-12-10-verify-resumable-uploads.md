# Verify, resumable uploads (feature 44, spec 0045), 2026-12-10

**Branch**: `feat/resumable-uploads`
**Steps**: `docs/specs/0045-resumable-uploads/verify.md`
**Build approach**: Tracer Bullet. Run against the Compose stack the way a self hoster starts it (`tools/alpha-gate/local.sh up`: this checkout's images, Postgres 17, Caddy on `http://localhost`), with the TypeScript SDK from the workspace, plain `fetch` for the raw protocol, and `tus-js-client` 4.3.1 from a scratch folder.

## /check verify resumable uploads · PASS

**16 of 16 live checks met through Caddy, after two fixes; both SDK integration suites pass against the SDK test server (TypeScript 19 of 19, Dart 22 of 22), each with a forced resume.**

Live: a 60 MiB upload from the TypeScript server client with a real connection cut half way through its third chunk (the stored offset was 20 MiB: the 4 MiB that arrived were kept), resumed by the SDK and matching its SHA-256 on the file and on the download (AC-12, AC-19, AC-20); a signed in user's 12 MiB upload in auto mode (AC-20); the raw create, offsets, `409`, `412`, `415`, `413` with the upload kept (AC-1, AC-3, AC-7, AC-10); another user and the server key answered `404` on every touch of a user's upload (AC-6); limits and type sniffing across chunks (AC-4, AC-7); hostile IDs and traversal names (AC-15); cancel (AC-13); the CORS allow and expose lists for a registered web origin (AC-2, AC-19); and `tus-js-client` creating, aborting and resuming with `uploadUrl` to the right file, name and type (AC-1, AC-23).

Through the integration suites instead of the live host: expiry and the trim, the lease and `423`, a lapsed lease taken over, racing last chunks making one file and one event, a dropped connection keeping exactly what arrived, the caps, dry runs, the ignored `Idempotency-Key`, rules tightened between chunks, and project and bucket deletes (`ResumableUploadTests`, `ResumableUploadExpiryTests`, `ResumableUploadSecurityTests`, `StorageCleanupTests`).

### Found and fixed during verify

- **A guest's `HEAD` on an upload answered `500`.** The binding read the tenant's actor, which a guest does not have. A guest now has no creator, so every touch is `404`.
- **A chunk resent at a stale offset answered `413`** when it was longer than what the upload still missed, and every tus client treats `413` as final. The offset is now compared first, so it answers `409` and the client asks `HEAD`. AC-7 is amended.
