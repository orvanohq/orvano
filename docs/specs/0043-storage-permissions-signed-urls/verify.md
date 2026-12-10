# Verify: Storage permissions and signed URLs · spec 0043 · updated 2026-12-10 (run against the SDK test server)

_Steps derived from spec 0043 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): run the AppHost (or Postgres plus the host with `Storage__RootPath` pointing at an empty folder), sign in as an admin, create a project with a `web` platform, turn on email and password sign in, and create a server API key `$K` with `auth.read`, `auth.write`, `storage.read` and `storage.write`. Sign up two users, A and B, and keep their access tokens `$A` and `$B`. Keep a `psql` open on the same database. `$P` is the project ID and `$O` the server's address.

## Bucket rules

- [x] As the admin, `POST /v1/storage/buckets` with `{"name":"private","rules":{"read":["owner"],"create":["users"],"update":["owner"],"delete":["owner"]}}` → `201`, `rules` holds the four lists in the order read, create, update, delete → AC-1
- [x] `PATCH /v1/storage/buckets/private` with `{"rules":{"read":["label:staff","owner"]}}` → `200`, `read` is `["owner","label:staff"]` and the other three lists are unchanged; one `bucket.updated` audit row whose diff names `rules`; the same body again → `200` and no new row → AC-2, AC-17
- [x] `{"rules":{"read":["users","users"]}}` → `400` field `rules.read[1]` `duplicate`; `{"rules":{"read":[]}}` while `update` holds `owner` → `400` field `rules.update` `needs_read`; `{"rules":{"list":["users"]}}` → `400` `request.unknown_field` → AC-2
- [x] An agent token with `storage.write` but not `admin`: `POST /v1/storage/buckets` with `public` or `rules` → `403` `agent.approval_required` (also with `Orvano-Dry-Run: true`); `PATCH` with `{"max_file_size":2048}` → `200` → AC-3

## Isolation (A and B)

- [x] A uploads with `$A` to `private` → `201`, `owner_id` is A; B uploads → B's ID → AC-6
- [x] `GET /v1/storage/private/files` with `$A` lists only A's file, with `$B` only B's → AC-8
- [x] With `$B`: `GET`, `GET /content`, `GET /url`, `PATCH`, `POST /content` and `DELETE` on A's file → each `404` `storage.file_not_found` → AC-5, AC-9
- [x] With `$B`: upload with `owner_id` A → `403` `storage.permission_denied`; `PATCH` B's own file with `owner_id` A → `403` → AC-6, AC-7
- [x] With no credential and `Orvano-Project: $P`: list, get and download in `private` → `404` `storage.bucket_not_found` → AC-4
- [x] With the TypeScript SDK signed in as B, `orvano.file.get("private", aId)` throws `storage.file_not_found` → AC-9
- [x] An agent with `storage.read` and no `admin`: `list_files` on `private` → `404` `storage.bucket_not_found`; the key lists both files → AC-4

## Signed links

- [x] With `$A`, `GET /v1/storage/private/files/<a>/url?expires_in=120` → `200`, `Cache-Control: no-store`, `url` is `$O/v1/storage/files/$P/private/<a>?expires=…&signature=…` (43 characters) → AC-10, AC-11
- [x] `curl -D - "<url>"` with no headers → `200`, the bytes, `Content-Disposition: attachment…`, `nosniff`, the sandbox CSP, `Cache-Control: private, no-cache`, `Referrer-Policy: no-referrer`, `Cross-Origin-Resource-Policy: cross-origin` → AC-12, AC-13
- [x] The same URL with B's file ID, another bucket, another project, `expires` plus one, one changed signature character, or `&utm_source=x` → `404` `storage.file_not_found` each → AC-11, AC-12
- [x] Wait past the expiry → `403` `storage.url_expired` → AC-12
- [x] `expires_in=0`, `604801` → `400` `out_of_range`; `expires_in=1.5` → `400` `request.invalid` → AC-10
- [x] Replace A's file with the key, then fetch the old link → `404`; a fresh link works; rename the file → the fresh link still works; delete the file → `404` → AC-14
- [x] Grep the host's logs for the signature → nothing → Observability

## Public buckets

- [x] Create `avatars` with `"public":true` and `rules.read ["owner"]`, `create ["users"]`; A uploads; `curl $O/v1/storage/files/$P/avatars/<id>` → `200`, `Cache-Control: public, no-cache` → AC-9
- [x] B lists `avatars` → empty; B gets or signs A's avatar → `404` → AC-9
- [x] A plain link to a file in `private` → `404`; `PATCH avatars {"public":false}` → the plain link `404`s at once, a signed link still works → AC-9, AC-12
- [x] An HTML file served by plain and by signed link → attachment with the sandbox CSP → AC-13
- [x] 1,201 plain fetches from one address in a minute → the last answers `429` with `RateLimit-Limit: 1200`; `GET /v1/storage/avatars/files` from the same address still has its own budget → AC-15

## Realtime

- [x] A and B subscribe to `storage.private`; a guest gets `realtime.channel_not_found` → AC-16
- [x] A uploads → only A gets `storage.file.created`; the key moves the file to B → A gets `storage.file.left`, B gets `storage.file.updated` → AC-16
- [x] `PATCH private {"rules":{"read":[]}}` → both subscriptions end with `unsubscribed` `realtime.channel_gone` → AC-16

## Surfaces

- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` and `dotnet run --project tools/Orvano.SdkGen -- generate --check` pass; `file.serve` carries `x-orvano-url: true` and no SDK method → AC-19
- [x] `publicFileUrl("avatars", id)` in TypeScript and Dart equals the plain link above → AC-19
- [x] The MCP `create_bucket`, `list_buckets` and `list_files` descriptions mention rules, `public` and the `admin` need → AC-20
- [x] `/docs/storage/permissions/` shows both samples and sits after Buckets and files in the sidebar → AC-21
