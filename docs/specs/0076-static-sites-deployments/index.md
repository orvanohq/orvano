# 0076. Static sites and deployments: a Sites module that keeps every upload as an immutable deployment of content addressed files, serves `<site>.sites.<domain>` from `orvano` through a host branch outside `/v1`, and moves production as a pointer

**Date**: 2026-12-14
**Status**: Accepted

## Summary

This spec lets you host a static site or a single page app (SPA) on Orvano. You make a site with a name, then upload its built folder as a zip or a gzipped tar (from the CLI with `orvano sites deploy`, or any HTTP client). Every upload becomes a deployment that never changes and is never thrown away; its files are stored once per site by their SHA-256 (a content hash), so a redeploy only stores what changed. The site's production address, `https://<site>.sites.<domain>`, shows whichever deployment the production pointer names, and every deployment also has its own preview address, `https://<deployment>--<site>.sites.<domain>`; promote and rollback only move the pointer, so they take effect at once. Environment variables are public values the page reads at run time from `/__orvano/env.js`, with one set for production and one for previews.

## Requirements

**User stories**:
- As an app developer, I want to deploy my built front end folder with one command and get a preview address, so that I can check a deploy before anyone sees it.
- As an app developer, I want to promote a deployment to production, and roll back to the one before, instantly, so that a bad release is undone in a second.
- As an app developer building an SPA, I want unknown routes to serve my `index.html`, so that client side routing works on reload and deep links.
- As an app developer, I want my page to read different settings (an API URL, a project ID) in production and in previews without rebuilding, so that one build serves both.
- As a self hoster, I want sites served from my own instance under a wildcard name, with uploads capped and checked like function sources, and with a hosted page unable to read or use the console's cookies, so that hosting tenant pages does not weaken the instance.
- As a contributor building features 82 to 85, I want sites, deployments, the host routing and the file store in one module with clear seams, so that SSR, custom domains, GitHub deploys and the console build on it.

**Acceptance criteria**:
- **AC-1** (the module): a new module `Orvano.Modules.Sites` (schema `sites`, an EF Core `SitesDbContext` for the baseline `InitialSites` and raw Npgsql through `SitesSql` for every statement, `AddSitesModule` and `MapSitesEndpoints`, wired by the Host after Functions and GitHub) owns sites, deployments, their files on disk, the host branch and the TLS ask endpoint. Its settings live under `Sites:` (`SitesOptions`, `ValidateOnStart`, exit 1 naming the setting; see *Configuration required*). The `.csproj` joins `Orvano.slnx` and `deploy/orvano.Dockerfile`'s restore list; `ReferenceRules` treats it as any module; the `Orvano.Sites` meter joins `OrvanoMeters`. Two new IDs live in `Orvano.Wire/Ids/`: `SiteId` (`sit_`) and `SiteDeploymentId` (`sdp_`), each 26 lowercase Crockford characters after the prefix like every Orvano ID.
- **AC-2** (create a site): `POST /v1/sites` (`site.create`, developer, `.RequiresProject()`) takes `name` (required, `^[a-z0-9](?:[a-z0-9-]{0,28}[a-z0-9])?$` with no `--`, else `400` `request.validation_failed`), `env_production` and `env_preview` (optional maps, AC-9). A reserved name (`admin`, `api`, `app`, `assets`, `cdn`, `console`, `docs`, `ftp`, `localhost`, `mail`, `mcp`, `orvano`, `sites`, `smtp`, `static`, `status`, `www`) answers `422` `site.name_reserved`. The name is unique across the whole instance, since it is the host name: a name any project holds answers `409` `site.name_taken` (the unique index decides, so two racing creates cannot both win). A project already holding `Sites:MaxPerProject` (20) sites answers `409` `site.limit_reached` (counted under the project's advisory lock `orvano.sites.count:<project>`). It answers `201` `Site` with `Location` `/v1/sites/<name>` and writes `site.created`. A dry run checks everything and writes nothing.
- **AC-3** (read, list, update and delete): `GET /v1/sites` (`site.list`, viewer) pages the project's sites by name, then ID. `GET /v1/sites/{site}` (`site.get`, viewer) answers one by name, or `404` `site.not_found` (also for another project's site). `PATCH /v1/sites/{site}` (`site.update`, developer) takes `env_production` and/or `env_preview` (each replaces that environment's whole map; AC-9), writes `site.updated` only when something changed, and answers `200` `Site`. `DELETE /v1/sites/{site}` (`site.delete`, developer) deletes the site, every deployment and every file row in one transaction under the site's row lock, writes `site.deleted`, enqueues `sites.delete_files` (AC-12), empties this process's route cache entries for the site (AC-10) and answers `204`; the name is free at once (a later site of any project may take it; the docs say so). The delete is one transaction even for a large site (cascades bounded by AC-4's caps). An update that changes env empties the site's route cache entries too. A dry run of update or delete answers what it would and changes nothing. A site's name never changes (a new name is a new site). Every `Site` answer holds `id`, `name`, `url` (the production address, AC-6, or null when `Sites:BaseUrl` is empty), `production_deployment_id` and `previous_production_deployment_id` (each or null), `env_production`, `env_preview`, `created_at` and `updated_at`.
- **AC-4** (upload a deployment): `POST /v1/sites/{site}/deployments` (`site_deployment.create`, developer) takes a `multipart/form-data` body with exactly one file part named `archive` (a zip or a gzipped tar; its first bytes decide, never a declared type), marked `.WithStreamedBody(Sites:Uploads:MaxUploadMb + 1 MiB)` like `function_build.create`, and two query parameters: `fallback` (optional, a path in the archive after the top folder strip, such as `index.html` or `200.html`) and `promote` (optional, default false). In order, before a byte of the body: the site exists (`404` `site.not_found`); the site holds fewer than `Sites:Deployments:MaxPerSite` (1,000) deployments (`409` `site_deployment.limit_reached`); the process has a free upload slot of `Sites:Uploads:MaxConcurrent` (4) and the project one of `Sites:Uploads:MaxConcurrentPerProject` (2) (`429` `site_deployment.upload_busy` with `Retry-After: 5`); no other upload of this site is running, held by the session advisory lock `pg_try_advisory_lock(hashtextextended('orvano.sites.files:' || <site ID>, 0))` on one pooled connection of its own for the whole upload and released with `pg_advisory_unlock` in a `finally` (a broken connection is dropped from the pool, which releases it) (`409` `site_deployment.upload_busy`; a hash collision between two sites only serializes them); a request with `Idempotency-Key` carries `Content-Length` (`422` `site_deployment.archive_invalid`). Then the archive is read by `SiteArchive` (AC-5) and each file stored (AC-7), under a deadline of `Sites:Uploads:Timeout` (10 minutes; Kestrel's minimum data rate applies too). The stored byte quota is checked while storing: the project's stored bytes are read before the body, and a new blob that would pass `MaxStoredMbPerProject` stops the upload at once with `409` `site.storage_limit_reached`. Then one transaction, in the one lock order every writer of the module keeps (the site file lock, then `IProjectDirectory.HoldAsync`, then the site row `FOR UPDATE`, then the project lock `orvano.sites.quota:<project>`): the site still exists (`404`), the deployment cap again, `fallback` names a file of the deployment (else `422` `site_deployment.fallback_not_found`), the project's stored bytes (the sum of `sites.blobs.size`, indexed by project) plus this deployment's new blobs within `Sites:Uploads:MaxStoredMbPerProject` (5,120 MiB) and the project's file rows (the sum of `deployments.file_count`) plus this deployment's within `Sites:Uploads:MaxFileRowsPerProject` (2,000,000) (else `409` `site.storage_limit_reached` naming the limit), then the `deployments`, `deployment_files` and new `blobs` rows, `site_deployment.created`, and with `promote=true` the pointer move and `site.promoted` (AC-8). It answers `201` `SiteDeployment` with `Location` `/v1/sites/<name>/deployments/<id>`. When anything after the first stored file fails, the upload deletes the blobs it wrote fresh (those no `sites.blobs` row of the site named when it started; while it holds the site file lock no other writer can name them) before it releases the lock. (Amended 2026-12-31: a commit that fails with no answer from Postgres may have gone through, so there the blobs stay and `sites.sweep` removes those no row names; the same holds for the source tar of a Next.js upload, a push deploy and a function build.) `Idempotency-Key` works as for every streamed body (`.WithStreamedBody`: the key covers `Content-Length`, a retry while the first runs gets the idempotency claim's answer). A dry run holds the same slot and lock, reads and checks the whole archive, hashes every file, writes no file and no row, records the site's blob folder with `RecordFile(path, "create")`, and answers the deployment it would make under a fresh ID that is never stored.
- **AC-5** (archive checks): `SiteArchive` reads the upload as a stream with `SourcePackage`'s rules and the shared `SourcePaths` and `ZipDirectory` (moved from Functions to `Orvano.Infrastructure/Archives/` for both): the format by the first bytes; a zip is copied to a private scratch file under `<RootPath>/tmp/` (mode 600, deleted on every exit) and its central directory must match its entries, with only stored and deflate methods and no encryption; a tar is read through gzip. Every entry passes `SourcePaths.Clean` (no absolute path, no `..`, `.` or empty segment, no backslash or control character, at most 1,024 bytes) and `SourcePaths`' file and folder rules (no path twice, no path both a file and a folder). Only regular files and folders are kept: a symbolic link, hard link, device, FIFO or sparse entry, and a zip entry marked as a link, is refused. `__MACOSX/` and `.DS_Store` entries are dropped first; then, when the root holds no file and exactly one folder, that folder becomes the root (a zipped `dist/` folder works, a macOS zip included). A path under `__orvano/` (after the strip) is refused (the prefix is Orvano's, AC-9). Paths are kept as sent: case sensitive, no Unicode normalization (`A.html` and `a.html` are two files). A gzipped tar may hold several gzip members; any non zero byte after the tar's end is refused. Every inflated byte counts, headers included, so long name and PAX records count too; one entry's may hold at most 1 MiB, and a zip whose directory holds more entries than the cap or than it says is refused before its entries are loaded, as in spec 0055, AC-6 (amended 2026-12-31). The upload counts against `Sites:Uploads:MaxUploadMb` (100), the inflated bytes of all files against `Sites:Uploads:MaxSiteMb` (512) and the entries against `Sites:Uploads:MaxFiles` (20,000), each as it is read, never from declared sizes, so a zip or gzip bomb stops at the cap. An archive with no file is refused. A broken rule answers `422` `site_deployment.archive_invalid` naming the rule; a cap answers `413` `site_deployment.archive_too_large` naming the setting. No path from the archive ever names a file on disk.
- **AC-6** (addresses and the host branch): with `Sites:BaseUrl` set (an origin, such as `https://sites.example.com`), a request whose `Host` (its port and a trailing dot ignored, compared without case; ASCII only; only the `Host` header, never `X-Forwarded-Host`) is exactly one label below the base URL's host, that label matching a site name or a preview label, is a site request. The label `<name>` is the production address; the label `<id>--<name>`, where `<id>` is a `SiteDeploymentId` without its `sdp_` prefix, is that deployment's preview address. Every other host is untouched. A site request is answered only by the Sites host branch, which `UseOrvanoApi` adds right after stage 1 (forwarded headers) through a new registration, `AddApiHostBranch`: the branch runs stages 2 to 4 (request ID, exception handler, status problems) and then the Sites server, and nothing else of the pipeline. So no `/v1`, `/console`, `/mcp`, `/fn`, `/oauth`, `/github` or health route is reachable on a site host, no credential or cookie is read there, and nothing there sets a cookie. Startup refuses a `Sites:BaseUrl` whose host equals the host of `Api:PublicUrl`, or under which the public URL's host lies (the console would be routed as a site). The branch sets `TenantContextHolder`'s request ID and client address (stage 2) and nothing else of the tenant context. A `500` in the branch answers stage 3's problem; the Sites server always sets a content type, so stage 4 never rewrites its answers; the `429` of the shared gate is its problem+json with `Retry-After` and the `RateLimit-*` headers. `Site.url` is `<scheme>://<name>.<host>[:<port>]` and `SiteDeployment.url` `<scheme>://<id>--<name>.<host>[:<port>]`, from `Sites:BaseUrl`; both are null when it is empty, and an empty base URL serves no site request (the branch is not added).
- **AC-7** (files on disk): each file of a deployment is stored once per site, by its SHA-256, at `<RootPath>/projects/<project>/sites/<site>/blobs/<first two hex>/<sha256 hex>` (folders mode 700, files mode 600), written to `<RootPath>/tmp/` while it is hashed and counted, then moved into place; only `SiteFiles` builds these paths, and only from typed IDs and a checked hex digest. A blob the site's `sites.blobs` rows already name is not written again; any other blob is written fresh (a move over a leftover file), so a stored blob is only ever named by a committed row or a running upload holding the site's lock. Deployments are never changed or deleted one by one: a deployment's file list (`sites.deployment_files`: path, digest, size) is written once with it.
  > Amended 2026-12-31 (AC-6): `Sites:BaseUrl` may also carry its scheme's default port and a trailing dot on its host; both are dropped.
- **AC-8** (promote and roll back): `POST /v1/sites/{site}/deployments/{deployment}/promote` (`site_deployment.promote`, developer) sets the site's `production_deployment_id` to that deployment (one of this site's, else `404` `site_deployment.not_found`) and its `previous_production_deployment_id` to the one it replaces, under the site's row lock, writes `site.promoted` (payload: site, deployment, previous deployment) and answers `200` `Site`; promoting the current production deployment changes nothing and writes no event; promoting any other (the previous one included) sets previous to the one it replaces. A composite foreign key `(id, production_deployment_id)` and `(id, previous_production_deployment_id)` to `deployments (site_id, id)` makes a pointer to another site's deployment impossible. A dry run answers the `Site` it would make. `POST /v1/sites/{site}/rollback` (`site.rollback`, developer) swaps the two pointers and writes `site.rolled_back`; with no previous deployment it answers `409` `site.no_previous_deployment`. `promote=true` on an upload is a promote in the upload's transaction. Each change empties this process's route cache entries for the site (AC-10), so the next request serves the new deployment; another process sees it within `Sites:Serve:RouteCacheSeconds` (5). `GET /v1/sites/{site}/deployments` (`site_deployment.list`, viewer) pages the site's deployments newest first; `GET /v1/sites/{site}/deployments/{deployment}` (`site_deployment.get`, viewer) answers one. A `SiteDeployment` holds `id`, `site_id`, `site` (the name), `url` (the preview address), `production` (whether it is the production deployment now), `archive_format` (`zip` or `tar_gz`), `file_count`, `total_bytes`, `fallback` (or null), `created_by` (`type` and `id`, as the audit log names actors) and `created_at`.
- **AC-9** (environment variables): `env_production` and `env_preview` are maps of names (`^[A-Z][A-Z0-9_]{0,63}$`, not starting with `ORVANO_`) to string values (at most 4 KiB each, at most `Sites:Env:MaxVars` (100) names and `Sites:Env:MaxBytes` (32 KiB) of names and values together per environment); a broken rule answers `422` `site.env_invalid` naming the rule and the name, never the value. Amended 2027-01-01: a value holds no null character (`\u0000`), which no environment and no `jsonb` can hold; that is a broken rule too. Values are JSON strings only (another JSON type answers `400` `request.validation_failed`). They are public by design (the docs say never to put a secret there), so no event payload or audit diff carries a value, only names. A site request for `/__orvano/env.js` answers `200` `text/javascript; charset=utf-8` `window.__ORVANO_ENV__ = Object.freeze(<json>);`, and `/__orvano/env.json` answers `200` `application/json; charset=utf-8` `<json>`, where `<json>` is the map of the environment of the address the request came in on (the production address `env_production`, a preview address `env_preview`) plus `ORVANO_ENVIRONMENT` (`production` or `preview`), names in ordinal order, written with the default encoder, which escapes `<`, `>` and `&`, so the text cannot close a `<script>`. Both carry `Cache-Control: no-cache` and a strong `ETag` of the text's SHA-256, honour `If-None-Match`, and answer `HEAD`; any other `/__orvano/` path answers `404`, never the fallback. The environment depends on the address, not the deployment, so a deployment previewed before its promote reads `env_preview` and the same deployment in production reads `env_production`, with no rebuild. An env change reaches pages within the route cache's lifetime.
- **AC-10** (serving): the Sites server answers `GET` and `HEAD` (any other method `405` with `Allow: GET, HEAD`). It finds the route (project, site, deployment, fallback, environment and its env text) through the security definer function `sites.find_route(name, deployment)`, cached per host label in memory for `Sites:Serve:RouteCacheSeconds` (5), misses included, at most `Sites:Serve:RouteCacheEntries` (10,000) entries. An unknown site, an unknown or foreign deployment, and a production address with no production deployment answer `404`. The request path (already percent decoded, `%2F` kept, compared ordinally with no normalization) maps to a file of the deployment, read from the deployment's file list (cached per deployment in memory, at most `Sites:Serve:ManifestCacheFiles` (100,000) paths across deployments, least recently used first out, since a deployment never changes): a path `SourcePaths.Clean` refuses answers `404`; `/` or a path ending in `/` serves that folder's `index.html`; otherwise the exact file, then, when `<path>/index.html` exists, a `308` whose `Location` is only the request's own path plus `/` and its query, encoded through `PathString` (never built from `Host`), then `<path>.html`. A miss whose last segment has no `.` serves the deployment's `fallback` file with `200` when it has one (an SPA); any other miss serves the deployment's root `404.html` with status `404` when it exists, else a short plain text `404`. A blob missing on disk (a delete racing the read) answers `404` and drops the route from the cache; an open file is read to its end. A file answer carries `Content-Type` from its extension through `FileExtensionContentTypeProvider` plus `.mjs` `text/javascript`, `.wasm` `application/wasm`, `.webmanifest` `application/manifest+json`, `.map` `application/json`, `.avif` `image/avif`, `.woff2` `font/woff2` (`; charset=utf-8` on `text/*`, JavaScript, JSON, XML, SVG and the manifest; `application/octet-stream` when unknown), `ETag` (the file's SHA-256 in quotes), `Cache-Control: public, max-age=0, must-revalidate`, honours `If-None-Match` (`304`) and single ranges (`206`, `416`). Every site answer carries `X-Content-Type-Options: nosniff` and `Referrer-Policy: strict-origin-when-cross-origin`; a preview answer also `X-Robots-Tag: noindex`. No answer sets a cookie, a CSP or CORS headers of Orvano's (the page's own `<meta>` CSP still applies).
- **AC-11** (rate limit): each site request (and each TLS ask, AC-13) counts per client address through the shared `IRateLimitGate` in a new tier, `site_requests` (`Api:RateLimits:SiteRequests`, 3,000 a minute), apart from the anonymous budget, marked by a `SiteRequestRateLimit` feature as `/fn` marks its guests. A refused request answers `429` with `Retry-After`. `Api:RateLimits:Enabled=false` turns it off with the rest. The API endpoints of this spec use the ordinary tiers.
- **AC-12** (cleanup): the `sites_projects` consumer (on `project.deleted`) enqueues `sites.forget_project`, which deletes the project's rows in `sites` and its folder `<RootPath>/projects/<project>`. `sites.delete_files` (after a site delete) waits up to 30 seconds for the site's file lock (AC-4), then deletes the site's folder; a lock it cannot get retries later. The daily `sites.sweep` (`47 4 * * *` UTC) deletes, under each site's file lock taken without waiting (a busy site is skipped until the next day), blob files no `sites.blobs` row of their site names and older than one day; folders of sites or projects that no longer exist, older than one day; and `tmp/` files older than one day. `sites.delete_files` and the sweep delete only folders, so a project being deleted does not stop them; `sites.delete_files` gives up after 20 tries with a warning naming the site ID only. Until `sites.forget_project` runs (seconds after `project.deleted`), a deleted project's sites still answer.
- **AC-13** (the TLS ask endpoint): `GET /sites/tls/ask?domain=<host>` (outside `/v1` and the contract, mapped from `MapSitesEndpoints` on the root, no credential) answers `200` when `<host>` is a site address (AC-6) whose route exists: a production address with a production deployment, or a deployment's preview address when `Sites:Tls:AskPreviews` is true or the sites host is `localhost` or under `.localhost` (Caddy's own authority, no public issuer); else `404`. Previews are off by default because every preview host would take its own Let's Encrypt certificate (about 50 a week per registered domain) until feature 83's DNS-01 wildcard: the docs tell you to install a wildcard certificate yourself or turn the setting on knowing the limit. It reads only the route cache and `find_route` (misses cached), takes no rate limit (Caddy calls it from one address, so a per address limit would let anyone stop issuance), and answers plain text. Caddy's public `{$ORVANO_DOMAIN}` block answers `404` on `/sites/tls/ask`, so only Caddy reaches it, on the internal network. Caddy's `on_demand_tls` asks it before issuing a certificate for a name under the sites domain (AC-14), so certificates are issued only for real sites. Feature 83 widens it to custom domains.
- **AC-14** (Compose and Caddy): `deploy/compose.yaml` passes `Sites__BaseUrl` (`https://${ORVANO_SITES_DOMAIN:-sites.${ORVANO_DOMAIN:-localhost}}`) and `Sites__RootPath` (`${ORVANO_SITES_PATH:-/var/lib/orvano/sites}`) to `orvano`, mounts a new volume `orvano-sites` there, and passes `ORVANO_SITES_DOMAIN` (same default) to Caddy. `deploy/Caddyfile` gains the global `on_demand_tls { ask http://orvano:8080/sites/tls/ask }` (accepted by the pinned `caddy:2.11`), `respond /sites/tls/ask 404` in the console block, and a site block `*.{$ORVANO_SITES_DOMAIN:sites.localhost}` with `tls { on_demand }`, `encode zstd gzip`, `reverse_proxy orvano:8080` (Caddy keeps the `Host`) and JSON logs (which hold the site request URIs, as the console block's do). The ask's own request reaches orvano with `Host` `orvano:8080`, not a site host. `deploy/dev/compose.dev.yaml` sets `Sites__BaseUrl` to `http://sites.localhost:${ORVANO_DEV_PORT}` (the dev Caddyfile already passes `*.localhost` to orvano). `.env.example` documents `ORVANO_SITES_DOMAIN` and the wildcard DNS record. The smoke test deploys a two file SPA through the API and reads its production address, a deep link through the fallback, and `env.js` through Caddy with `curl -k --resolve <name>.sites.localhost:443:127.0.0.1` (Caddy's local authority is untrusted by curl).
- **AC-15** (CLI): `orvano sites deploy [<dir>] --site <name> [--prod] [--fallback <file> | --spa] [--json] [--dry-run]` (hand written, `Commands/Sites/`) zips the folder (default `.`) in ordinal path order with the fixed time 1980-01-01 and optimal compression, every regular file but `.git/`, `.orvano/`, `node_modules/` and `.DS_Store` (no `.gitignore` reading: point it at the build output), skipping links with a warning; the server's caps decide size (`413` comes back as the usual error); uploads it to `site_deployment.create` (`--spa` is `--fallback index.html`, `--prod` is `promote=true`) and prints the deployment ID, its preview URL and, with `--prod`, the production URL; `--dry-run` sends `Orvano-Dry-Run` and prints what would be made. The project is the linked or `--project` one, as for every command. Every other operation of this spec is a generated command: `orvano sites create|list|get|update|delete|rollback` and `orvano sites deployments list|get|promote` (`cli/commands.yaml` groups `site` and `site_deployment`; `site.delete` asks for confirmation). Feature 85 owns the rest of the `orvano sites` set.
- **AC-16** (contract, SDKs and docs): the ten operations are in `contract/` with their errors and the six events; every operation has its `ContractCases` call; the SDKs and CLI tables are regenerated. A docs section *Sites* holds *Static sites and deployments* (`website/src/content/docs/docs/sites/static-sites.mdx`: deploy, addresses, promote and rollback, the SPA fallback, env vars, limits, isolation and what is not yet there) with a compiling sample `website/samples/typescript/deploy-site.ts`, and the self hosting page gains the wildcard DNS record and `ORVANO_SITES_DOMAIN`.
- **AC-17** (isolation): the console's session cookie and every other cookie Orvano sets carry the `__Host-` prefix (host only, no `Domain`, so a page on the sites domain can neither read nor set or shadow them); an architecture test pins that every cookie name Orvano appends starts with `__Host-`. A session caller's unsafe request whose `Origin` is a site address is refused `403` `auth.csrf_failed` by the existing check (a page on `*.sites.<domain>` is same site, not same origin, so `SameSite` alone does not stop it); an integration test pins it, and pins that a `management` read from a site origin gets no CORS headers. A project may still register a site address as a `web` platform to call its own `client` API; that is its choice. The cookie test scans both `Cookies.Append` and raw `Set-Cookie` writes. No site request reaches an endpoint, reads `Cookie` or `Authorization`, or answers `Set-Cookie`.

## Decision

**Chosen option**: Option A: a `Sites` module in `orvano` that stores each deployment as a file list over per site content addressed blobs on local disk, serves site hosts from a host branch outside the `/v1` pipeline with an in memory route and manifest cache, and puts env vars in a reserved `/__orvano/env.js` chosen by the address.

Serving static files needs a database lookup and a disk read and nothing a container adds, so `orvano` serves them itself; immutability plus content addressing makes caches trivially safe and promote a one row change.

**Implementation skills**: `dotnet-webapi` (`.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`.claude/skills/testcontainers-dotnet/`) · `caddy-reverse-proxy` (`.claude/skills/caddy-reverse-proxy/`, for the wildcard block and on demand TLS) · `docker-compose-patterns` (`.claude/skills/docker-compose-patterns/`) · `dotnet-aot-compat` (`.claude/skills/dotnet-aot-compat/`, for the CLI)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Deployables and Sites | `orvano` serves static site files (not the executor; the executor still runs Next.js SSR, feature 82). A preview address is `<deployment>--<site>.sites.<domain>`, one label, so the one wildcard certificate `*.sites.<domain>` (feature 83, DNS-01) covers every preview; the design's `<deploy>.<site>` needed a certificate per site |
| Spec 0001 | A twelfth module, `Orvano.Modules.Sites`, schema `sites` |
| Spec 0055 | `ZipDirectory` moves to `Orvano.Infrastructure/Archives/` (it throws `InvalidDataException`; `SourcePackage` maps it to its own refusal with the same message) |
| Spec 0006 | `UseOrvanoApi` gains host branches (`AddApiHostBranch`) after stage 1, each running stages 2 to 4 and its own handler; `Api:RateLimits:SiteRequests` and the `site_requests` tier |
| Root `AGENTS.md` | The host branch and `GET /sites/tls/ask` join the routes outside `/v1`; the Sites rule line |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Sites/` | `Sites/` (the five site endpoints and `site.rollback`, `SiteStore`, `SiteNames`, `SiteEnv`), `Deployments/` (`site_deployment.create`, `list`, `get`, `promote`; `SiteArchive`, `DeploymentStore`, `UploadGate`), `Files/` (`SiteFiles`, the one path builder and blob writer; `SiteFileLock`), `Serving/` (`SiteHost` (the host parse), `SiteServer` (the branch), `RouteCache`, `ManifestCache`, `SiteResponses`, `TlsAskEndpoint`), `Cleanup/` (`sites_projects`, `sites.forget_project`, `sites.delete_files`, `sites.sweep`), `SitesOptions`, `SitesErrors`, `SitesEvents`, `SitesJobs`, `SitesMetrics`, `Persistence/` (`SitesDbContext`, `SitesSql`, `InitialSites`) |
| `server/src/Orvano.Wire/Sites/`, `Orvano.Wire/Ids/` | `Site`, `SiteDeployment`, `CreateSiteRequest`, `UpdateSiteRequest`, `SiteActor`, event payloads; `SiteId`, `SiteDeploymentId` |
| `server/src/Orvano.Infrastructure/` | `Archives/ZipDirectory`; `Api/HostBranches` (`AddApiHostBranch`); the `site_requests` tier and `SiteRequestRateLimit` |
| `server/src/Modules/Orvano.Modules.Functions/Builds/SourcePackage.cs` | Uses the moved `ZipDirectory` |
| `server/src/Orvano.Host/`, `Orvano.slnx`, `deploy/orvano.Dockerfile`, `server/src/Orvano.AppHost/` | Wire the module; the restore list; the AppHost's `Sites__BaseUrl` (`http://sites.localhost:<orvano port>`) and `Sites__RootPath` (`.orvano/sites`) |
| `deploy/` | AC-14 |
| `cli/` | AC-15 |
| `contract/`, `sdks/`, `website/` | AC-16 |
| `server/tests/` | Unit (`SiteArchive`, `SiteHost`, path mapping, env text, names), integration (`Sites*Tests`), architecture (`FindRouteAllowListTests`, `HostOnlyCookieTests`, `SiteFilesAllowListTests`) |

### Data model

Schema `sites` (new, every table behind the project wall with an index on `project_id`; baseline `InitialSites`; the deployments' full index on `project_id` came with the migration `DeploymentsProjectIndex`, 2026-12-31):

| Table | Column | Type | Rules |
|---|---|---|---|
| `sites` | `id` | `uuid` | PK |
| | `project_id` | `uuid` | required |
| | `name` | `text` | required, unique across all projects (index `ux_sites_name`), AC-2 pattern (a check) |
| | `production_deployment_id`, `previous_production_deployment_id` | `uuid` | null; composite foreign keys `(id, <pointer>)` to `deployments (site_id, id)` (hand written in the migration; a site delete removes the site and its deployments in one statement, which the end of statement check accepts) |
| | `env_production`, `env_preview` | `jsonb` | required, default `{}`, a JSON object of strings |
| | `created_at`, `updated_at` | `timestamptz` | required |
| `deployments` | `id` | `uuid` | PK |
| | `project_id` | `uuid` | required |
| | `site_id` | `uuid` | required, FK `sites.id` on delete cascade |
| | `archive_format` | `text` | required, check `zip` or `tar_gz` |
| | `file_count` | `integer` | required, at least 1 |
| | `total_bytes` | `bigint` | required |
| | `fallback` | `text` | null, a path of the deployment |
| | `actor_type`, `actor_id` | `text` | required, who uploaded |
| | `created_at` | `timestamptz` | required; index `(site_id, created_at desc, id desc)`; unique `(site_id, id)` for the pointers' composite keys |
| `deployment_files` | `deployment_id` | `uuid` | FK `deployments.id` on delete cascade; PK `(deployment_id, path)` |
| | `project_id` | `uuid` | required |
| | `path` | `text` | required, a checked path |
| | `sha256` | `bytea` | required, 32 bytes (a check) |
| | `size` | `bigint` | required |
| `blobs` | `site_id` | `uuid` | FK `sites.id` on delete cascade; PK `(site_id, sha256)` |
| | `project_id` | `uuid` | required |
| | `sha256` | `bytea` | required, 32 bytes |
| | `size` | `bigint` | required |
| | `created_at` | `timestamptz` | required |

`sites.find_route(p_name text, p_deployment uuid)` is `LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog`, owned by the owner login, every name schema qualified: it answers at most one row (`project_id`, `site_id`, `deployment_id`, `fallback`, `env`) for the site named `p_name` and either its production deployment (`p_deployment` null, `env_production`) or `p_deployment` when it is a deployment of that site (`env_preview`). `REVOKE ALL ... FROM PUBLIC`; the app login may execute it (passed to `AddOrvanoDbContext`); only `Serving/` and `Persistence/` may name it (`FindRouteAllowListTests`). Everything else reads under the wall with the project set.

### State transitions

A site: absent → live (create) → absent (delete; its files go with `sites.delete_files`). A deployment: made once (upload commit), never changed, gone only with its site or project. The production pointer: null → deployment (promote, upload with `promote`) → another (promote) ⇄ the previous (rollback).

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/sites` | POST | `name`, `env_production`, `env_preview` | `201` `Site` | developer | `site.name_reserved`, `site.name_taken`, `site.limit_reached`, `site.env_invalid` |
| `/v1/sites` | GET | paging | `Page<Site>` | viewer | |
| `/v1/sites/{site}` | GET | name | `Site` | viewer | `site.not_found` |
| `/v1/sites/{site}` | PATCH | `env_production`, `env_preview` | `Site` | developer | `site.not_found`, `site.env_invalid` |
| `/v1/sites/{site}` | DELETE | name | `204` | developer | `site.not_found` |
| `/v1/sites/{site}/rollback` | POST | name | `Site` | developer | `site.not_found`, `site.no_previous_deployment` |
| `/v1/sites/{site}/deployments` | POST | multipart `archive`, `fallback`, `promote` | `201` `SiteDeployment` | developer | `site.not_found`, `site_deployment.archive_invalid`, `site_deployment.archive_too_large`, `site_deployment.fallback_not_found`, `site_deployment.limit_reached`, `site_deployment.upload_busy`, `site.storage_limit_reached` |
| `/v1/sites/{site}/deployments` | GET | paging | `Page<SiteDeployment>` | viewer | `site.not_found` |
| `/v1/sites/{site}/deployments/{deployment}` | GET | ID | `SiteDeployment` | viewer | `site.not_found`, `site_deployment.not_found` |
| `/v1/sites/{site}/deployments/{deployment}/promote` | POST | ID | `Site` | developer | `site.not_found`, `site_deployment.not_found` |
| host `*.<sites host>` | GET, HEAD | path | the file | none | plain `404`, `405`, `429` |
| `/sites/tls/ask` | GET | `domain` | `200` or `404` | none | `429` |

All `/v1` operations are `management`, `.RequiresProject()`, carry their role mark and no agent mark (agents and their MCP tools come with feature 85, and `site.delete` then needs a `site_delete` approval kind); every change takes `Idempotency-Key` and `Orvano-Dry-Run`; changes need `Orvano-Csrf` from a session (`auth.csrf_failed`). A deployment ID in a path that does not parse answers `400` `id.invalid` or `id.wrong_type` as everywhere.

### Value sourcing

| Value | Source |
|---|---|
| A site's project | `ITenantContext.ProjectId` (`Orvano-Project`) |
| The site in a path | `name` within the project (`SiteStore.FindAsync`) |
| Upload format | the archive's first bytes |
| A file's digest and size | counted while it is read (`SiteArchive`), never declared |
| The deployment's actor | `ITenantContext.Actor` |
| `url` values | `Sites:BaseUrl` plus the name and the deployment ID (AC-6) |
| A site request's route | the `Host` label → `sites.find_route` |
| Which env map | the address kind (production or preview), AC-9 |
| Stored bytes for the quota | `SUM(size)` of the project's `sites.blobs` rows |
| A preview label | `SiteDeploymentId.ToString()` without `sdp_` |

### Key invariants

- A deployment's rows and its blobs never change after its commit; a blob on disk is named by a committed `sites.blobs` row or by the running upload that holds the site's file lock.
- `production_deployment_id` and `previous_production_deployment_id` name deployments of the same site, changed only under the site row lock.
- On a site host nothing but the Sites server answers, and it reads no credential and sets no cookie.
- No path from a request or an archive names a file on disk; `SiteFiles` builds every path from typed IDs and a 64 character lowercase hex digest.
- Every change writes its event and audit row (`AuditDiff`, env as names only) in its transaction. Named exceptions to the outbox rule (root `AGENTS.md`): `sites.forget_project`'s row deletes, and the files on disk (written by uploads, deleted by `sites.delete_files`, the sweep and a failed upload), covered by `site.deleted` and `project.deleted`.
- The events are not deliverable to webhooks, triggers or realtime (not on `DeliverableEvents`); the inspector shows them as any event.

### Security model

- **Origin separation**: tenant pages live on their own host under `Sites:BaseUrl`, which may not share a host with `Api:PublicUrl` (AC-6). The console's cookies are `__Host-` (AC-17), so a site page cannot read, set or shadow them; the CSRF check refuses a site origin; nothing on a site host reaches an API route. The docs recommend a sites domain on a separate registrable domain for full cookie isolation of apps' own cookies.
- **No Orvano CSP on pages**: a tenant site runs its own scripts, so Orvano adds no `Content-Security-Policy` (a page sets its own). `nosniff` and the referrer policy apply; Storage's download rules (attachment, sandbox CSP) are unchanged and separate.
- **Archive safety**: AC-5's checks, shared with functions; caps counted on real bytes; scratch files private and deleted.
- **Disk**: per site folders, files 600 and folders 700, project and stored byte caps, sweeps under the same lock uploads hold.
- **Name takeover**: a deleted site's name is free at once; a later site of any project may take it and its address. The docs say so.
- **Abuse**: per address rate limit on serving and the ask endpoint; certificates only for live sites through the ask endpoint (Let's Encrypt limits stay a concern for many previews until feature 83's DNS-01 wildcard).

### Configuration required

| Setting | Default | Rules |
|---|---|---|
| `Sites:BaseUrl` | empty (Compose: `https://${ORVANO_SITES_DOMAIN}`) | empty, or an origin: `https`, or `http` only for a loopback or `.localhost` host; no path, query or user info; a host of at least two labels; AC-6's disjointness from `Api:PublicUrl` |
| `Sites:RootPath` | `/var/lib/orvano/sites` | absolute; startup makes it with `projects/` and `tmp/` and stops when a probe file cannot be written |
| `Sites:MaxPerProject` | 20 | 1 to 1,000 |
| `Sites:Deployments:MaxPerSite` | 1,000 | 1 to 100,000 |
| `Sites:Uploads:MaxUploadMb` | 100 | 1 to 5,120 |
| `Sites:Uploads:MaxSiteMb` | 512 | 1 to 10,240 |
| `Sites:Uploads:MaxFiles` | 20,000 | 1 to 100,000 |
| `Sites:Uploads:MaxStoredMbPerProject` | 5,120 | at least `MaxSiteMb`, at most 1,048,576 |
| `Sites:Uploads:MaxConcurrent` | 4 | 1 to 64 |
| `Sites:Uploads:MaxConcurrentPerProject` | 2 | 1 to `MaxConcurrent` |
| `Sites:Uploads:MaxFileRowsPerProject` | 2,000,000 | at least `MaxFiles`, at most 100,000,000 |
| `Sites:Uploads:Timeout` | 10 minutes | 1 to 60 minutes |
| `Sites:Tls:AskPreviews` | false | |
| `Sites:Env:MaxVars` | 100 | 1 to 1,000 |
| `Sites:Env:MaxBytes` | 32,768 | 1,024 to 262,144 |
| `Sites:Serve:RouteCacheSeconds` | 5 | 0 to 60 |
| `Sites:Serve:RouteCacheEntries` | 10,000 | 100 to 1,000,000 |
| `Sites:Serve:ManifestCacheFiles` | 100,000 | at least `MaxFiles`, at most 10,000,000 |
| `Api:RateLimits:SiteRequests` | 3,000 | 1 to 1,000,000 per window |

Test hosts use a fresh `Sites:RootPath` per factory (`OrvanoAppFactory.SitesRoot`) and `Sites:BaseUrl` `http://sites.test.localhost`; the AppHost passes the absolute path of `.orvano/sites` at the repo root (git ignored). `tmp/` and the blobs share `RootPath`, so a move into place is a rename on one file system.

### Observability

Meter `Orvano.Sites`: `orvano.sites.requests` (counter; `environment`, `status_class`), `orvano.sites.deployments` (counter; `result`: `created`, `refused`, `too_large`, `failed`), `orvano.sites.upload.bytes` (histogram of stored new bytes), `orvano.sites.route_cache.misses` (counter). Server logs at `Information` name the project, site and deployment IDs of an upload and a promote, never a path from a request or an archive. The tenant log stream gets nothing new here: API calls already appear as `api` entries, and a static file hit is an access log the stream's shares are not sized for; feature 82's SSR output is where `sites` joins `TenantLogService` and the console's `logServices`.

### Critical test scenarios

- Upload an SPA zip with `fallback=index.html&promote=true`, then read `/`, `/assets/app.js`, a deep link `/users/7` (the fallback), `/missing.js` (`404`) and `/docs` (`308` to `/docs/`) on the production host (AC-4, AC-10).
- Two deployments: the preview address of each serves its own files; promote the second, then rollback, and production follows each at once on this process (AC-6, AC-8).
- Env: production and preview maps differ, `env.js` answers by address, a value with `</script>` is escaped, an `ORVANO_` name is refused (AC-9).
- Archive refusals: a link, a `..` path, a `__orvano/` path, a duplicate path, an encrypted entry, a zip bomb past `MaxSiteMb`, too many entries, an empty archive, not an archive (AC-5).
- Dedupe: a redeploy of the same folder writes no new blob; the quota counts unique bytes (AC-7, AC-4).
- A second concurrent upload of one site answers `409` `upload_busy` (AC-4).
- On a site host, `/v1/projects`, `/console/`, `/healthz` and `/mcp` answer the site's own `404`, and no answer sets a cookie (AC-6, AC-17); a session `POST` with `Origin` of a site address answers `403` `auth.csrf_failed` (AC-17).
- Name: reserved, taken by another project, racing creates (AC-2).
- Delete a site: its routes `404` at once on this process, its folder is gone after `sites.delete_files`; project delete removes everything (AC-3, AC-12).
- The ask endpoint answers for a live production address and a preview, not for an unknown or empty site (AC-13).
- The startup check refuses a `Sites:BaseUrl` sharing a host with `Api:PublicUrl` (AC-6).

## Build plan

Tracer bullet first, then thicken:

1. **Thread** (AC-1, AC-2, AC-4, AC-6, AC-7, AC-10): IDs, module, schema and `find_route`, `site.create` and `get`, upload with `SiteArchive` and `SiteFiles`, `ZipDirectory` move, the host branch and a plain file serve; one integration test that uploads and reads `/` on the production host.
2. **Pointers** (AC-8): promote, rollback, list and get deployments, preview addresses, route cache with invalidation.
3. **Serving rules** (AC-10, AC-11): path mapping, fallback, `404.html`, redirects, ETags and ranges, headers, manifest cache, the `site_requests` tier.
4. **Env** (AC-9): validation, update, `env.js` and `env.json`.
5. **Limits and cleanup** (AC-3, AC-4, AC-12): list, update, delete, caps, quota, the file lock, the jobs and the consumer.
6. **Isolation** (AC-6, AC-17): startup check, cookie test, CSRF test, branch tests.
7. **Edges** (AC-13, AC-14, AC-15): ask endpoint, Compose and Caddy, smoke test, CLI.
8. **Contract and docs** (AC-16): export, SDK and CLI generation, `ContractCases`, pinned lists, docs page and sample.

## Consequences

- `orvano` now serves tenant content from its own process; a flood of site traffic shares its CPU with the API (the per address limit and the caches bound it; an edge cache is a later feature).
- Files live on local disk only: a self hoster on the S3 storage backend still needs the sites volume, and several `orvano` processes would need a shared volume. An S3 backend for site blobs is a follow up.
- Deployments are kept for ever within `MaxPerSite` and the stored byte quota; a site that reaches either must be deleted until pruning exists.
- The preview address shape differs from the design document's; features 83 and 84 build on the one label form.

## Follow-up

- Feature 82: `sites` in `TenantLogService` and the console's `logServices` (spec 0071's note), build time env from `env_production` and `env_preview`.
- Feature 83: custom domains on the ask endpoint; the DNS-01 wildcard certificate for `*.sites.<domain>`.
- Feature 84: branch and pull request previews reuse the one label form (`<branch>--<site>` needs its own collision rule).
- Feature 85: agent marks, the `sites.read` and `sites.write` scopes, the MCP tools, the `site_delete` approval kind, the console, and pruning of old preview deployments.
- An S3 backend for site blobs, and a shared route cache for several `orvano` processes (with Valkey).
- `site.*` events as deliverable webhook and trigger events, after their payloads pass spec 0057's review table.

## Amendments

- 2026-12-14, during the build: a second upload of a site while its file lock is held answers `429` `site_deployment.upload_busy` with `Retry-After: 5`, the same as a full slot, not `409` (AC-4): both mean "try again shortly", and one status keeps the retry rule in the CLI and SDKs simple.
- 2026-12-14, during the build: an upload that passes `Sites:Uploads:Timeout` answers `422` `site_deployment.archive_invalid` naming the setting (AC-4 named no answer).
- 2026-12-14, during the build: the TLS ask endpoint takes no rate limit, as AC-13 says; AC-11's "and each TLS ask" is dropped (Caddy calls it from one address).
- 2026-12-14, during the build: only `SiteDeployment` lives in `Orvano.Wire/Sites/` (its `created_by` is the shared `EventActor`) and the event payloads in `Orvano.Wire/Events/SiteEvents.cs`; `Site`, `CreateSiteRequest` and `UpdateSiteRequest` are module internal, and the two env maps are `SiteEnvVars`, exported as free form string maps (`[FreeFormObject]`). There is no `SiteActor`.
- 2026-12-14, during the build: `sites.deployments.actor_id` is a `uuid`, null for the `system` actor (the data model said `text`, required).
- 2026-12-14, during the build: the Sites host branch is always registered through `AddApiHostBranch`; with `Sites:BaseUrl` empty its matcher answers false for every request, which has the effect AC-6 asks for ("the branch is not added") without a second wiring path.
- 2026-12-14, during the build: a pax global extended header (`git archive` writes one) is skipped, since it describes no file; every other tar entry type but a file or folder is still refused (AC-5).
- 2026-12-14, during the build: the smoke test reads the site through Caddy with `curl --cacert <Caddy's root> --connect-to <name>.sites.localhost:443:127.0.0.1:<port>`, like its other Caddy checks, instead of `-k --resolve` (AC-14): it checks the certificate Caddy issued on demand too.
- 2026-12-14, during the build: the docs sample `deploy-site.ts` calls the API with `fetch` and a CLI login token (`orl_`), since `@orvano/management` is never published and a `management` operation takes no API key.
- 2026-12-14, during verify: AppleDouble entries, any entry whose last segment starts with `._`, are dropped with `__MACOSX/` and `.DS_Store` (AC-5). macOS `tar -czf` writes one beside every file and folder, `._out` at the root included, which published junk files and blocked the top folder strip, so `/` answered `404`.
