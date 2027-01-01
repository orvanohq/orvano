# 0043. Storage permissions and signed URLs: bucket rules in the database's rule language, the owner rule on files, signed expiring links bound to one file's bytes, and plain links for public buckets

**Date**: 2026-12-10
**Status**: Accepted

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): `orvano storage sign <bucket>:<path>` signs a link over `bucket_file.sign_url`, with `--expires-in` and the transform flags as query parameters.

## Summary

This spec decides who may read and write files. Each bucket gets the same four rule lists a table has (who may `read`, `create`, `update` and `delete`, with `any`, `guests`, `users`, `owner`, `user:<id>` and `label:<label>`), checked by the same evaluator the database's row level security (RLS, the database filtering rows per caller) is proven equal to, so a user signed in to your app can upload, list and download exactly the files the rules allow and no others. For links you can put in an `<img>` tag or an email, a reader of a file can ask for a signed URL (a link with an expiry time and a keyed signature, so it cannot be changed or reused for another file), and a bucket marked public serves every file at a plain URL with no signature. For building, this means four rule columns on `storage.buckets`, rules on the bucket create and update endpoints, one access decision used by every file action, one new signing endpoint per route set, one anonymous URL endpoint with its own rate limit tier, and real rules flowing to the realtime `storage.{bucket}` channel.

## Requirements

**User stories**:
- As an app developer, I want to say "signed in users may upload, and only the owner may read, replace or delete a file" for my `avatars` bucket in the same words I use for tables, so that private files stay private without code on my server.
- As an app user, I want my private files to be invisible to every other user of the app, by the API, the SDKs, realtime and any link, so that I can trust the app with them.
- As an app developer, I want a link to one private file that works for a set time in any `<img>`, `<video>` or download, so that I can show a file without proxying its bytes through my server.
- As an app developer, I want a public bucket's files to load from a plain, stable URL, so that I can use them like any static asset.
- As a contributor building resumable uploads (44), S3 (45), image transforms (46), the file column (47), the storage console (48) and realtime resume (51), I want one access decision, one link format and one URL endpoint, so that each feature plugs in without a second access path.

**Acceptance criteria**:
- **AC-1**: `storage.buckets` gains four columns `rules_read`, `rules_create`, `rules_update`, `rules_delete` (`text[] NOT NULL DEFAULT '{}'`), and `storage.files` gains the index `(bucket_id, owner_id, name, id)`. The one baseline `InitialStorage` is regenerated with its hand written SQL (project walls) carried across. A bucket made before this feature, or made without `rules`, has four empty lists: closed to every caller under rules, exactly as in spec 0041.
- **AC-2**: `POST /v1/storage/buckets` and `PATCH /v1/storage/buckets/{bucket}` take an optional `rules` object (`BucketRulesChange`: `read`, `create`, `update`, `delete`, each an optional nullable array of principal strings). On create a left out or `null` list is empty; on update it keeps that action's current list and `[]` empties it (spec 0030's `set_rules` merge). Every list is checked and normalized exactly as spec 0030, AC-2 does (shape, `duplicate`, at most 50, stored order), with each failure a field of `400` `request.validation_failed` named `rules.read[1]` and so on; final rules whose `update` or `delete` is not empty while `read` is empty answer the field error `needs_read` on `rules.update` or `rules.delete`. Every bucket answer (`Bucket`) carries `rules` (`BucketRules`, all four lists, `[]` when empty). An unknown key inside `rules` (`rules.list`) answers the field error `unknown_field`, as every body does. `rules: {}` (all four left out) changes nothing. An update that changes rules and nothing else writes `bucket.updated` with its audit row; one that leaves the normalized rules equal writes nothing. `Bucket.rules` is always the normalized stored text.
- **AC-3**: An agent token without the `admin` scope may not open a bucket: a `bucket.create` whose final rules are not all empty or whose `public` is `true`, or a `bucket.update` whose body carries `rules` or `public` at all (presence, whatever the value and the stored row, so the answer never depends on state), answers `403` `agent.approval_required` and writes nothing (a dry run is refused the same way). "Without `admin`" is an agent caller that does not bypass (`PermissionCaller.Kind` agent and not `Bypass`). An agent with `admin`, a project member (developer or admin) and nothing else may set them; server keys never reach these `management` endpoints. Other bucket fields keep spec 0041's agent rules.
- **AC-4**: `StorageAccess.RulesOf(bucket)` answers the bucket's stored rules, parsed with `PermissionRules.Parse` (a list that no longer parses throws, so the request fails closed with `500` and an error log). Every file action decides access only through `StorageAccess`, with `ICallerDatabase.Caller` (spec 0030): bypass callers (server keys, project members on the `management` twins, agents with `admin`) may do everything; every other caller is checked with `PermissionRules` and the file's `owner_id`.
- **AC-5**: Closed and refused: a bucket whose rules can never match the caller for any owner (`PermissionRules.IsClosedTo`, the check the Rows API already uses, moved into `Orvano.Infrastructure` and shared) answers `404` `storage.bucket_not_found` to every file action, as a missing bucket does. Otherwise: a file the caller may not read answers `404` `storage.file_not_found` to get, download, sign, update, replace and delete alike (its existence never shows); a file the caller may read but not change answers `403` `storage.permission_denied` to update, replace or delete; a list or an upload the rules can never allow the caller (`PermissionRules.CanEver`) answers `403` `storage.permission_denied` before a byte of the body is read.
- **AC-6**: Upload under rules: a user's file is owned by that user; an `owner_id` part naming the caller is accepted and one naming anyone else answers `403` `storage.permission_denied`. A guest's or an agent's (without `admin`) file has no owner, and an `owner_id` part from them answers the same `403`. The check runs with the final owner after the parts are read, and the earlier check (AC-5) runs with the caller as owner before the body is read. Bypass callers keep spec 0041's rule (the `owner_id` part, else none). A malformed `owner_id` part still answers spec 0041's `400` first; a well formed one naming another answers `403`. A guest's upload records the actor `anonymous`, as a guest's row write does (spec 0032; the tenant actor a guest already has on `client` routes). Because the body streams between two transactions, the metadata transaction checks again on the bucket row it locks `FOR SHARE`: it reads that row's rules (and from 2026-12-31 its size and type limits, spec 0041 AC-15) and runs `CanCreate` with the final owner again; a replace also locks the file row and runs `CanUpdate(caller, owner, owner)` again. Rules tightened during a long upload therefore refuse it (`403` or `404` as AC-5 says), and the staged blob is deleted.
- **AC-7**: Changes under rules follow the evaluator exactly: `file.update` needs `CanUpdate(caller, old owner, new owner)` (so a caller under rules can never move a file's owner: an `owner_id` change by one answers `403` `storage.permission_denied`), `file.replace` needs `CanUpdate(caller, owner, owner)`, `file.delete` needs `CanDelete(caller, owner)`. Update and delete also need read (spec 0030, AC-5).
- **AC-8**: List under rules returns exactly the files the caller may read, filtered in SQL, never in memory after a page is cut: when a principal other than `owner` in `read` matches the caller, every file; else when `read` holds `owner` and the caller is a user, only `owner_id = <caller>` (also when `read` holds `label:` or `user:` principals that do not match); else `403` (AC-5). Files with no owner show only through a matching principal other than `owner`. The new index is built on `name COLLATE "C"`, the list's order, so the owner filtered list uses it. Paging, ordering, `prefix` and the cursor are unchanged. A test runs at least 500 generated cases (random read lists, a guest, an agent and users with and without labels, files with and without owners) and shows the listed set equals the files `CanRead` allows, every time.
- **AC-9**: Isolation, end to end over HTTP with real access tokens, through both the REST API and the TypeScript SDK: in one project, users A and B and a bucket `private` with `read`, `update` and `delete` `owner` and `create` `users`. B lists none of A's files, gets, downloads and signs none (`404`), updates, replaces and deletes none (`404`), uploads none owned by A (`403`), and cannot move its own file to A (`403`); A sees exactly its own files. A guest gets `404` `storage.bucket_not_found` for every file action on that bucket. A's token with another project's `Orvano-Project` answers `403` `project.mismatch`. A public bucket with `read: ["owner"]` serves A's file to anyone by plain URL (public ignores the owner rule, AC-14) while B still cannot list, get or sign it. The same suite runs a bucket with `read: ["users"]` (B reads A's file but cannot change it: `403`) and one with `read: ["label:staff"]` (a label grant opens it on the next request and its removal closes it again).
- **AC-10**: `GET /v1/storage/{bucket}/files/{file_id}/url` (`file.sign_url`, `client`, `.AllowsGuests()`, scope `storage.read`) and its twin `GET /v1/storage/buckets/{bucket}/files/{file_id}/url` (`bucket_file.sign_url`, `management`, viewer, `.AllowsAgents(storage.read)`) answer `200` `SignedFileUrl` `{ "url": "...", "expires_at": "..." }` with `Cache-Control: no-store`, for any caller that may read the file (AC-5's `404`s otherwise). `expires_in` (query, integer seconds) is optional, default `Storage:SignedUrls:DefaultLifetime` (1 hour), from 1 to `Storage:SignedUrls:MaxLifetime` (default 7 days) as whole seconds: text that is not an integer (`abc`, `1.5`) fails the platform's query binding and answers `400` `request.invalid` (the same answer every typed query parameter gives), and an integer outside the range answers `400` `request.validation_failed` field `expires_in` `out_of_range`. The 1 second floor is on purpose (a short lived link for one fetch); only the configured default has a 1 minute floor. The link is built for the request's project (`ICallerDatabase.Project`, a guest's and a member's alike) on `Api:PublicUrl`, which is an origin, and the API is served on that origin under `/v1`. It writes nothing (no event, no audit row): signing is a read, the scope list already says `storage.read` makes signed links.
- **AC-11**: A signed URL is `<Api:PublicUrl>/v1/storage/files/<project id>/<bucket>/<file id>?expires=<unix seconds>&signature=<sig>`, where `expires` is now plus `expires_in` (whole seconds, rounded down) and `sig` is the unpadded base64url of `IKeyedHash.Compute("storage.signed_url", UTF-8 of "v1\n<project id>\n<bucket name>\n<file id>\n<blob id as 32 lowercase hex digits>\n<expires>")`. Every field of the message comes from the stored rows (the canonical ID text, the stored bucket name), never from path text. `sig` is exactly 43 base64url characters; anything else is refused before any compare, and the check decodes it and compares the 32 bytes with `CryptographicOperations.FixedTimeEquals`. It names one file's current bytes: replacing the file's content or deleting it voids every link made before, and so does rotating the master key (spec 0021's keyed hash).
- **AC-12**: `GET /v1/storage/files/{project_id}/{bucket}/{file_id}` (`file.serve`, `client`, `.AllowAnonymous()`, no scope mark; `{project_id}` carries a route constraint `^prj_`, so a bucket named `files` keeps every spec 0041 route) never reads a credential, a cookie or `Orvano-Project` (every identify stage already skips an `.AllowAnonymous()` endpoint and the session stage reads no cookie on an anonymous `GET`; a test sends a garbage bearer token and cookie and gets the link's answer); the project is the path's. It is the named exception to "an endpoint that acts in a project carries `.RequiresProject()`": it carries no project mark, the tenant context keeps no project, the handler asks `IProjectDirectory.FindAsync` (a deleted project answers `404` at once, before its cleanup runs) and opens its own walled read transaction through `StorageSql` with `UseProjectAsync`, as `BucketReadRules` does, never through `ICallerDatabase`. With no query it serves the file only when the bucket is `public`. With `expires` and `signature` (both, each once, non empty, and no other parameter: a link with a `utm_` tail appended is refused) it serves the file only when the signature matches (fixed time compare) for that project, bucket name, file, the file's current blob and that `expires`, whatever the bucket's flag. `expires` must be 1 to 11 digits with no leading zero. Every refusal (a malformed ID, query or signature, an unknown project, bucket or file, a file of another bucket, a private bucket with no signature, a wrong signature, an `expires` more than `Storage:SignedUrls:MaxLifetime` plus 1 minute ahead) answers `404` `storage.file_not_found` with the same body, except an `expires` at or before now, which answers `403` `storage.url_expired` before any lookup. A query that carries either parameter is always checked as a signed link, so a bad signature on a public bucket is `404` too, never a plain answer. `304` and `206` come only after the signature or the public check.
- **AC-13**: `file.serve` answers like spec 0041's download (`200`, `206`, `304`, `416`; `Content-Type`, `Content-Length`, `ETag`, `Last-Modified`, `503` `storage.unavailable` when bytes are missing) with every header of `DownloadHeaders` (`Content-Disposition: attachment`, `X-Content-Type-Options: nosniff`, `Content-Security-Policy: default-src 'none'; sandbox; frame-ancestors 'none'`), plus `Cross-Origin-Resource-Policy: cross-origin` (so a page on any origin may embed it) and `Referrer-Policy: no-referrer`; `Cache-Control` is `public, no-cache` on a plain URL and `private, no-cache` on a signed one. CORS follows the `client` surface (the project's registered `web` platforms, spec 0012); `<img>`, `<video>` and a download link need none. Only `GET` is answered (the API conventions allow no `HEAD`). A test shows an HTML and an SVG file served by both kinds of URL still come back as attachments under that CSP.
- **AC-14**: `public` grants only plain URLs: it changes no rule, so listing, metadata, the REST download, signing and realtime follow the bucket's rules alone (a public bucket with empty rules serves every file by plain URL and lists nothing to a guest). Turning `public` off stops plain URLs at the next request; signed URLs keep working until they expire.
- **AC-15**: `file.serve` counts in its own rate limit partition `files:<client address>` at a new tier `files` (`Api:RateLimits:FileUrls`, default 1,200 per window), chosen by a new endpoint mark `.UsesFileRateLimit()`, so a page of images does not spend the address's anonymous API budget and API calls do not spend the page's. `RateLimitMiddleware.Partition` reads the mark from the matched endpoint before the caller tiers, so the `RateLimit-*` headers show the `files` limit. Every request counts, a `206` range request included. Forwarding (spec 0026) never applies: it needs `.RequiresProject()`, so the partition is always the real address.
- **AC-16**: Realtime agrees with REST: `IBucketReadRules` answers each bucket's stored `read` list (not touched by `public`); a `bucket.updated` reloads the project's rules at its place in the log (already so), ending subscriptions whose bucket is now closed to their caller; and an owner move (a `storage.file.updated` whose `old_owner_id` differs from `file.owner_id`) sends `storage.file.left` with `{file_id, bucket, bucket_id}` to each subscription that could read the file under its old owner and cannot under its new one, and to no one else, as `db.row.left` does (spec 0042, AC-8). `storage.file.left` goes in place of the `storage.file.updated` to those subscribers, as `db.row.left` does; a subscriber that gains read through the move gets the `storage.file.updated`. A closed bucket has no matching `read`, so the `read` list alone cannot disagree with `IsClosedTo`. A test shows, for the same callers and files, that a subscriber gets a file event exactly when the read rule allows the file at that event's place in the log (for `created` and `updated` that is when `file.get` answers `200` right after; `deleted` uses the file as it was).
- **AC-17**: Events and audit: `bucket.created` and `bucket.updated` payloads gain `rules` (all four lists); the audit diff of a bucket gains the field `rules` (built by `AuditDiff`). No new event type, no new outbox exception: signing and serving change nothing.
- **AC-18**: Errors: `storage.permission_denied` (`403`) and `storage.url_expired` (`403`) join the catalog, each with a description and a hint; the file operations list `storage.permission_denied` and the bucket changes list `agent.approval_required`.
- **AC-19**: Contract and SDKs: the contract gains `file.sign_url`, `bucket_file.sign_url`, `file.serve` (marked `x-orvano-url: true` by a new endpoint mark `.ServedByUrl()`), `BucketRules`, `BucketRulesChange`, `SignedFileUrl` and `rules` on the bucket bodies; `ContractCases` has one real call per new operation; `contract export --check` passes. `Orvano.SdkGen` skips an `x-orvano-url` operation (no SDK method downloads through it) the way it skips `x-orvano-websocket`; regenerated, `orvano` (TypeScript and Dart) gains `file.signUrl` and a hand written `publicFileUrl(bucket, fileId)` on the client (built from the client's `url` and `project`, no request), and `@orvano/management` gains `bucket_file.signUrl` and the rule types; `generate --check` passes. Both SDKs' integration tests sign a URL and fetch it with no credential.
- **AC-20**: MCP: the descriptions of `create_bucket`, `list_buckets` and `list_files` say what rules and `public` mean now and that an agent without `admin` may not set them; no new tool (an agent gives people links through code it writes, not through a tool that hands out capabilities).
- **AC-21**: The docs site gains `/docs/storage/permissions/` after Buckets and files (bucket rules and their principals, the owner rule on upload and change, list filtering, what `public` does and does not do, signed URLs, their lifetime and how to void one, the `404` and `403` answers, realtime, the master key rotation note) with two compiled TypeScript samples: `set-bucket-rules.ts` (a console session sets an owner only bucket) and `signed-url.ts` (a signed in user uploads a file, signs a link and fetches it with plain `fetch`); `/docs/storage/buckets-files/` drops its "what 43 adds" note; the sidebar test is updated.

## Decision

**Chosen option**: Option 1: rules stored on the bucket row and changed through the bucket endpoints, checked in C# by the shared evaluator through `StorageAccess` (with list filtering pushed into SQL), signed URLs as an HMAC under the instance's keyed hash bound to the file's current blob, and one anonymous URL endpoint that serves both plain and signed links.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dart-add-unit-test` (`dart-lang/skills`, `.claude/skills/dart-add-unit-test/`)

Calls made here (each with its runner up):
- **Rules live on the bucket and change through `bucket.create` and `bucket.update`**, with `set_rules`' merge semantics and validation. Buckets have no migration system and no schema document; a rules change is one row update with its event, audit row and dry run. Runner up: a storage migration plan like `set_rules`, which builds a planner for four lists.
- **Four `text[]` columns, not one `jsonb`**: EF Core maps them as is (like `allowed_mime_types`), and a list that fails to parse still fails closed. Runner up: `jsonb`, which needs a converter and a shape check.
- **Agents without `admin` may not open a bucket** (`rules` or `public`), the same line spec 0033 draws for `set_rules`. Runner up: let them, which lets an agent under rules publish files it cannot read.
- **Access in C#, list filtered in SQL.** Spec 0041 already keeps file rows in a platform table and decides with the evaluator; the owner rule becomes one `owner_id = @uid` condition chosen from the rules, so a page is never cut before filtering. Runner up: file rows in each project schema under compiled policies (rejected in spec 0041).
- **`IsClosedTo` and `CanEver` move into `PermissionRules`**, and the Rows API's `TableAccess` calls them: one closed check for tables and buckets. Runner up: a copy in `StorageAccess`.
- **Owner on upload is the user, always**, under rules. A user can neither upload for another user nor upload an unowned file; an app that wants shared files uses a rule that does not name `owner`. Runner up: accept `owner_id` null from users, which lets `create: ["users"]` with `read: ["owner"]` make files nobody can read.
- **`404` hides, `403` refuses**: unreadable files and closed buckets look missing; a readable file that may not change, or a list or upload the rules never allow, is `403` `storage.permission_denied`, mirroring `db.permission_denied`. Runner up: `404` for everything, which leaves a user puzzled by a file they can see but not delete.
- **`public` means plain URLs, not `read: any`.** A public avatars bucket should not let anyone list every user's avatars with their owner IDs and metadata; file IDs are UUIDv7 with 74 random bits, so a plain URL is unguessable. Runner up: `public` adds `any` to read, which turns every public bucket into a public listing.
- **Signed URLs are an HMAC, not a stored token**: `IKeyedHash` under the purpose `storage.signed_url` (spec 0021), so nothing is written, a database dump cannot mint links, and a master key rotation voids them all. Runner up: a random token stored per link, which needs a table, a trim and a write per sign.
- **The signature covers the blob**, so replacing or deleting a file voids its links: a link shares one version of a file. Runner up: bind to the file ID only, which keeps a shared link pointing at whatever the owner uploads next.
- **Signing is a `GET`** (`.../url?expires_in=`): it writes nothing, needs read only, and stays clear of idempotency storage (which would keep the link for a day) and CSRF. Runner up: `POST` with a body, which stores the answer under its idempotency key.
- **One anonymous URL endpoint for both kinds** under `/v1/storage/files/{project_id}/...`: a browser sends no header in an `<img>` tag, so the project rides in the path, and the endpoint never reads credentials, so a link means the same thing everywhere. Runner up: `?project=` on the existing download route, which mixes cookie and bearer handling into a link.
- **Uniform `404` for every refusal but expiry**: nothing about a project, bucket or file can be probed through the link endpoint; an expired link says so, since its expiry is in the link. Runner up: `403` for a bad signature, which tells a prober the file exists.
- **Still an attachment under the sandbox CSP** on both URLs; `<img>` and `<video>` render attachments anyway, and nothing renders as a page on the Orvano origin. `Cross-Origin-Resource-Policy: cross-origin` lets other origins embed under COEP. Runner up: inline for image types (spec 0041 allowed it), left to image transforms (46).
- **A rate limit tier for links** (`files`, 1,200 a minute per address), so pages full of images work behind one NAT. Runner up: the anonymous tier (120), which breaks a gallery.
- **No new MCP tool and no CLI or console work**: the CLI storage commands are feature 67 and the storage console (with a rules editor) is feature 48; both call the endpoints built here.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Permissions | Bucket rules change through the bucket endpoints, not `set_rules`, which stays for tables |
| `docs/design/spec.md`, Storage, Access | The URL form is `/v1/storage/files/{project_id}/{bucket}/{file_id}` (plain for public buckets, `?expires=&signature=` for signed links); `public` grants plain URLs only |
| Spec 0041, AC-6, *Handed to later specs* row 43, and the `public` notes | Done: rules per bucket, `public` grants plain URLs, signed URLs; the inline serving idea is left to 46 |
| Spec 0042, AC-14, *Storage channel* and handed row 43 | Done: `IBucketReadRules` carries the stored read rules (not `public`), `bucket.updated` is the rules change event, and `storage.file.left` is added |
| Spec 0030, *Projects and files* | `PermissionRules.IsClosedTo` and `CanEver` (moved from the Rows API's `TableAccess`) |
| Spec 0006, rate limits | A fourth tier `files` and the mark `.UsesFileRateLimit()` |
| Root `AGENTS.md` and `server/AGENTS.md` | The Storage row (rules, signing, `file.serve`), `Storage:SignedUrls:`, `Api:RateLimits:FileUrls`, `.ServedByUrl()` and `.UsesFileRateLimit()`. For `/sync` |
| `tools/AGENTS.md` | SdkGen skips `x-orvano-url` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Infrastructure/Permissions/PermissionRules.cs` | `IsClosedTo(caller)`, `CanEver(caller, action)`; `PrincipalLists` (check and normalize four optional lists into field errors, shared shape rules) |
| `server/src/Modules/Orvano.Modules.Database/Rows/TableAccess.cs` | Delegates to the moved methods |
| `server/src/Orvano.Infrastructure/Api/RateLimiting/`, `Api/ApiOptions.cs` | The `files` tier, `Api:RateLimits:FileUrls`, `.UsesFileRateLimit()` |
| `server/src/Orvano.Infrastructure/Api/Contract/` | `.ServedByUrl()` and `x-orvano-url` |
| `server/src/Modules/Orvano.Modules.Storage/` | `Buckets/` (rules on the record, bodies, events, the agent check), `Access/StorageAccess.cs` (stored rules, `ReadScope`), `Access/BucketReadRules.cs`, `Files/` (the checks of AC-5 to AC-8 in every handler, `SignUrl` and `ServeEndpoint`), `Links/` (`SignedLink`: build and verify), `StorageOptions` (`SignedUrls`), `StorageErrors`, `StorageMetrics`, `Persistence/` (regenerated `InitialStorage`) |
| `server/src/Modules/Orvano.Modules.Realtime/Dispatch/EventDelivery.cs` | `storage.file.left` |
| `server/tests/` | Integration tests per AC (`StoragePermissionTests`, `StorageIsolationTests`, `SignedUrlTests`, `StorageRealtimeRulesTests`), the list equivalence test, `ContractCases`, unit tests for link building and verifying and the list scope, re pinned counts |
| `tools/Orvano.SdkGen/` | Skip `x-orvano-url` |
| `sdks/` | Regenerated; `publicFileUrl` in the TypeScript and Dart clients; integration tests |
| `website/src/content/docs/docs/storage/permissions.mdx`, `website/samples/typescript/set-bucket-rules.ts`, `signed-url.ts`, `website/astro.config.mjs`, `website/tests/` | The page, its samples, the sidebar |

### Data model

```
storage.buckets (adds)
  rules_read    text[] NOT NULL DEFAULT '{}'
  rules_create  text[] NOT NULL DEFAULT '{}'
  rules_update  text[] NOT NULL DEFAULT '{}'
  rules_delete  text[] NOT NULL DEFAULT '{}'

storage.files (adds)
  INDEX (bucket_id, owner_id, name, id)
```

Each list is normalized (spec 0030 order, no repeats, at most 50). Nothing else stores rules. No table stores links.

### API surface

All under `/v1`. Changed: `bucket.create`, `bucket.update` (body gains `rules`), every bucket answer (gains `rules`), every file action (the checks of AC-5 to AC-8).

| Name | Method and path | Surface, access | Success |
|---|---|---|---|
| `file.sign_url` | `GET /storage/{bucket}/files/{file_id}/url?expires_in=` | client, guests, `storage.read` | `200` `SignedFileUrl` |
| `bucket_file.sign_url` | `GET /storage/buckets/{bucket}/files/{file_id}/url?expires_in=` | management, viewer, agents `storage.read` | `200` `SignedFileUrl` |
| `file.serve` | `GET /storage/files/{project_id}/{bucket}/{file_id}[?expires=&signature=]` | client, anonymous, `files` rate tier, `x-orvano-url` | `200`/`206` binary |

Errors: `storage.permission_denied` (403), `storage.url_expired` (403), plus spec 0041's codes, `agent.approval_required` on bucket changes, `request.validation_failed`.

### Flows

**Any file action** (both route sets): open the storage transaction (`StorageSql.BeginAsync`), find the bucket, `RulesOf`; closed to the caller: `404` bucket. Then per action:
- list: `ReadScope(caller, rules)` is `All`, `Own(uid)` or `None` (`403`); the query adds `AND (@own::uuid IS NULL OR owner_id = @own)`.
- upload: `CanEver(create)` else `403` before reading; after the parts, the owner (user: self, others: none, bypass: the part), `CanCreate(caller, owner)` else `403`.
- get, download, sign: find the file; `CanRead(caller, owner)` else `404` file.
- update, replace, delete: find (and lock for update and delete); `CanRead` else `404` file; `CanUpdate` or `CanDelete` else `403`. Replace checks before streaming and again on the locked row.

**Sign**: as get, then `expires = floor(now) + expires_in`, `SignedLink.Build(project, bucket.Name, file.Id, file.BlobId, expires)`, answer `{url, expires_at}`.

**Serve**: parse the path and query (else `404`); signed and `expires < now`: `403` expired; signed and too far ahead: `404`; open a storage transaction on the path's project, find bucket and file (else `404`); plain: bucket not public `404`; signed: `SignedLink.Verify` (fixed time) else `404`; open the blob, set `DownloadHeaders` plus CORP, Referrer and the cache header, stream with ranges.

### Value sourcing

| Value | Source |
|---|---|
| bucket rules | `storage.buckets.rules_*`, set by `bucket.create` and `bucket.update` |
| caller, bypass, labels | `ICallerDatabase.Caller` (spec 0030; labels read with the session) |
| file owner on upload | the caller for a user; none for a guest or agent; the `owner_id` part for bypass callers |
| list filter | `ReadScope` from the read list and the caller |
| `expires_in` default and cap | `Storage:SignedUrls:DefaultLifetime`, `Storage:SignedUrls:MaxLifetime` |
| `expires` | `TimeProvider` now, in whole unix seconds, plus `expires_in` |
| `expires_at` | `expires` as a date and time (UTC) |
| URL origin | `PublicUrl.Origin` (`Api:PublicUrl`), never the request's host |
| signature key | `IKeyedHash` purpose `storage.signed_url` (derived from the current master key) |
| signed fields | project ID, bucket name, file ID (`fil_` text), the file's `blob_id`, `expires` |
| serve project | the path's `{project_id}` |
| serve cache header | plain: `public, no-cache`; signed: `private, no-cache` |
| `storage.file.left` | `old_owner_id` and `file.owner_id` from `storage.file.updated` |

### Key invariants

- No file row, and no file byte through the API, reaches a caller under rules unless `PermissionRules.CanRead(caller, owner_id)` holds, by every route: REST, SDKs (which call REST), signing and realtime. A signed link is checked once, when it is made; after that it is a bearer capability for one file version until `expires`, and it outlives later rule changes, label removals, owner moves, renames, the signer's sign out and the expiry or revocation of the signer's token. Only a replace, a delete, a master key rotation or `expires` ends it. Plain URLs reach only public buckets.
- A list page is filtered before it is cut.
- Under rules a file is created owned by its user creator or by no one, and its owner never changes.
- The URL endpoint reads no credential and answers every refusal but expiry with one `404`.
- Every served byte carries `attachment`, `nosniff` and the sandbox CSP.

### Security model

- Rules: the same principals and evaluator as tables (spec 0030), proven equal to RLS by its equivalence test; storage adds the list equivalence test (AC-8). Empty rules close a bucket (fail closed); a stored list that no longer parses fails the request.
- Agents: without `admin` they match like guests and cannot open a bucket (AC-3); their issuer's live role caps them (spec 0033).
- Links: an HMAC over every field that names the file, its version and its expiry, keyed from the master key per purpose; nothing in the database can mint one. A link is a bearer capability: anyone holding it reads that file version until it expires. Voiding early: replace or delete the file, or rotate the master key (voids all). Lifetime capped at `Storage:SignedUrls:MaxLifetime`.
- Probing: the link endpoint gives the same `404` for every refusal and has its own rate limit per address.
- Content: unchanged from spec 0041, nothing renders as a page on the Orvano origin.

### Configuration required

- `Storage:SignedUrls:DefaultLifetime` (1 minute to `MaxLifetime`, default 1 hour) and `Storage:SignedUrls:MaxLifetime` (1 minute to 30 days, default 7 days), checked at startup.
- `Api:RateLimits:FileUrls` (1 to 1,000,000, default 1,200 per `Api:RateLimits:Window`).

### Observability

Meter `Orvano.Storage` adds `orvano.storage.urls.signed` (counter) and `orvano.storage.urls.served` (counter, tags `kind` `plain` or `signed`, and `status`). Refusals are not counted on their own meter: the request metrics already carry the route and the status. Logs: a stored rule list that fails to parse (error, bucket ID only). Never a signature, a URL with its query, or a file name. Redaction points: the ASP.NET Core request logs stay at `Warning` (`appsettings.json`), the OpenTelemetry ASP.NET Core instrumentation keeps its default query value redaction for `url.query`, and a problem's `instance` is the path without the query. A test reads every log line a signed fetch writes and finds no signature.

### Critical test scenarios

- Bucket rules: set on create and update, merge semantics, validation failures and `needs_read`, normalized answers, events and audit rows, unchanged rules write nothing, verifies **AC-1**, **AC-2**, **AC-17**
- Agents: without `admin` refused for rules and `public` (create, update, dry run); with `admin` allowed, verifies **AC-3**
- Each action under rules answers `404`, `403` or success as AC-5 to AC-7 say, for a user, a guest and an agent without `admin`; bypass callers unchanged, verifies **AC-4** to **AC-7**
- The list equivalence test and owner filtering with paging and prefix, verifies **AC-8**
- The isolation suite over HTTP and the TypeScript SDK, verifies **AC-9**
- Signing: lifetime default and bounds, a key with and without `storage.read`, an agent by scope, unreadable file `404`, verifies **AC-10**
- Links: plain on public, none on private; a signed link works, expires (`403`), and fails with a changed file ID, bucket, project, `expires` or signature (`404`), after a replace or delete (`404`), after a master key rotation (`404`); credentials sent with a link are ignored; a bucket named `files` keeps its routes, verifies **AC-11**, **AC-12**, **AC-14**
- Headers on both URL kinds for HTML, SVG and PNG; ranges and `304`, verifies **AC-13**
- Rate limit partition and tier, verifies **AC-15**
- Races: rules tightened while an upload or a replace streams its body refuse it at the locked recheck, and the staged blob is gone, verifies **AC-6**, **AC-7**
- An agent without `admin` cannot sign a link to a file it cannot read; a garbage bearer token and cookie sent with a link change nothing; no log line of a signed fetch holds the signature; a deleted project's links answer `404` before its cleanup, verifies **AC-10**, **AC-12**
- Realtime: events delivered exactly when `file.get` answers `200`; rules change ends subscriptions; owner move sends `storage.file.left`, verifies **AC-16**
- Contract cases, SDK unit and integration tests, docs build, verifies **AC-18** to **AC-21**

## Build plan

1. The thread: the rule columns and regenerated `InitialStorage`, `PermissionRules.IsClosedTo` and `CanEver` moved and shared, `PrincipalLists`, `rules` on bucket create, update and answers with events and audit rows, `StorageAccess.RulesOf` on stored rules, and the read path under rules (list filtering, get, download) with the isolation thread for read, satisfies **AC-1**, **AC-2**, **AC-4**, **AC-5**, **AC-8**, **AC-17**, **AC-18**
2. Writes under rules: upload owner, update, replace and delete checks, the agent refusal, the full isolation suite, satisfies **AC-3**, **AC-6**, **AC-7**, **AC-9**
3. Links: `SignedLink`, `file.sign_url` and its twin, `file.serve` with its route constraint, headers, the `files` rate tier and `.ServedByUrl()`, satisfies **AC-10** to **AC-15**
4. Realtime: stored read rules through `IBucketReadRules`, `storage.file.left`, the agreement test, satisfies **AC-16**
5. Surfaces: contract export and cases, SdkGen skip, regenerated SDKs, `publicFileUrl`, SDK tests, MCP descriptions, docs page and samples, satisfies **AC-19**, **AC-20**, **AC-21**

## Consequences

**Positive**:
- App users and guests can use storage with the same rules as tables; private files are provably private.
- Links work in any tag or email with no proxy, and need no table.
- One closed check and one evaluator for tables and buckets.

**Negative / tradeoffs**:
- A leaked signed link reads its file version until it expires; voiding one early means replacing or deleting the file, or rotating the master key (which voids all).
- A master key rotation voids every outstanding link.
- Rules changes on buckets have no plan or `exposes` warning, unlike tables; the docs and the console (48) carry the warning.

**Neutral**:
- `public` buckets still list nothing to guests unless their rules allow it.
- Downloads stay attachments; inline display waits for image transforms (46).

## Follow-up

- [ ] The storage console's rules editor and previews through `bucket_file.sign_url` (feature 48).
- [x] `orvano storage` commands, including signing a link (feature 67).
- [ ] Signing many files in one call, for galleries (no feature yet; raise with 48 if the console needs it).
- [ ] `HEAD` on `file.serve` for CDNs and link previews: the API conventions allow only `GET`, `POST`, `PATCH` and `DELETE` today (no feature yet).
