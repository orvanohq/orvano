# Verify, storage permissions and signed URLs (feature 43, spec 0043), 2026-12-10

**Branch**: `feat/storage-permissions`, from commit `4acad64`
**Steps**: `docs/specs/0043-storage-permissions-signed-urls/verify.md`
**Build approach**: Tracer Bullet. Run against a real Orvano started by `tools/Orvano.SdkTestServer` (real host, Postgres 17, the storage folder on disk), with the CLI token as the console caller, the server key making users, and plain HTTP from a script with no SDK.

## /check verify storage permissions and signed URLs · PASS

**27 of 27 live checks met, both SDK integration suites pass against the same server (TypeScript 18 of 18, Dart 21 of 21), and the docs sample `signed-url.ts` runs end to end** (a signed in user uploads to an owner only bucket, signs a link and fetches it with plain `fetch`: `200`).

Live: rules on create and merge (AC-1, AC-2), the duplicate and unknown field refusals, user A and user B isolation for get, download, sign, change and delete (`404` each) and upload as someone else (`403`), the guest's `404` (AC-4 to AC-9), the owner filtered list (AC-8), signing with `no-store` on the public origin (AC-10), a signed fetch with no credential and its headers (AC-12, AC-13), four forged links (`404`), a past expiry (`403` `storage.url_expired`), `expires_in=0` (`400`), replace voiding a link (AC-14), a public plain link with `public, no-cache` that still lists nothing for B, and a plain link to a private bucket (`404`) (AC-9).

Through the integration suites instead of the live host: the agent refusal (AC-3), rules tightened mid upload, the 500 case list equivalence, the `files` rate tier (AC-15), log redaction, the deleted project, and the realtime agreement with `storage.file.left` and `realtime.channel_gone` (AC-16). All in `StoragePermissionsTests`, `StorageLinkTests` and `RealtimeStoragePermissionsTests`, which pass against real Postgres.

### Found and fixed during build and verify

- **A guest's upload answered `500`.** The outbox read the caller's actor, which a guest does not have. File writes now record the actor `anonymous` and the guest's organization, as the Rows API does.
- **A signature with a stray character or with non zero spare bits answered `500`.** `Base64Url.TryDecodeFromChars` throws on both. `SignedLinks.Verify` now uses the status form of the decoder; unit and integration cases pin `+`, a space and the spare bits twin as `404`.
- **The audit diff refused the bucket's rules** (a nested object); it now passes them as a `JsonNode`.
- **A guest could subscribe to an owner only bucket's channel** while REST answered `404`. A bucket subscription now needs a read rule that can match the caller.
