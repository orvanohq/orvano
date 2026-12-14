# Verify: Static sites and deployments · spec 0076

These steps run a real `orvano` from this checkout against Postgres 17, with no Compose: `dotnet server/src/Orvano.Host/bin/Debug/net10.0/Orvano.Host.dll` with `ASPNETCORE_URLS=http://127.0.0.1:7600`, `Api__PublicUrl=http://localhost:7600`, `Sites__BaseUrl=http://sites.localhost:7600`, `Sites__RootPath` a fresh folder, a master key, and `Executor__BaseUrl` pointing nowhere (no function runs). Claim the instance through `/v1/setup/claim`, approve a CLI login with the session and exchange it for an `orl_` token, then run the CLI with `ORVANO_URL`, `ORVANO_TOKEN` and `ORVANO_PROJECT`. `*.localhost` resolves to loopback in a browser; with `curl`, add `--resolve <name>.sites.localhost:7600:127.0.0.1`.

The SPA used: `dist/index.html` (loads `/assets/style.css`, `/__orvano/env.js` and `/assets/app.js`), `dist/assets/app.js` (history routing for `/products/<n>`, prints `window.__ORVANO_ENV__`), `dist/assets/style.css`, plus `dist/node_modules/junk/x.js` and `dist/.DS_Store`.

## Commands

- [x] `orvano sites create --name shop --env-production '{"API_URL":"https://api.example.com"}' --env-preview '{"API_URL":"https://staging.example.com"}'` → the site with `url` `http://shop.sites.localhost:7600` and both maps → AC-2, AC-9
- [x] `orvano sites deploy dist --site shop --spa --dry-run` → "would make a deployment of shop from 3 files", nothing stored → AC-4, AC-15
- [x] `orvano sites deploy dist --site shop --spa --prod` → `Deployed sdp_…: 3 files.` with the preview and production addresses; `node_modules/` and `.DS_Store` are not in it → AC-4, AC-15
- [x] Production `/`, the deep link `/products/7` and `/v1/projects` → `200` `index.html` (the fallback); `/assets/app.js` → `200` `text/javascript; charset=utf-8`; `/missing.js` → `404` plain text → AC-6, AC-10
- [x] In the browser: `http://shop.sites.localhost:7600/products/7` renders "Product 7", the CSS applies, the page reads `production https://api.example.com`, `document.cookie` is empty, no console error; clicking a link routes on the client → AC-9, AC-10, AC-17
- [x] A preview answer carries `X-Robots-Tag: noindex`, `ETag`, `Cache-Control: public, max-age=0, must-revalidate` and `nosniff`, and its `env.js` holds `env_preview` → AC-9, AC-10
- [x] Deploy v2 without `--prod`: its preview address renders v2 with `preview https://staging.example.com`, production still renders v1 → AC-6, AC-8
- [x] `orvano sites deployments promote shop <v2>` → production renders v2 on the next load; `orvano sites rollback shop` → v1 again; `--dry-run` changes nothing; `orvano sites deployments list shop` shows both, v1 `production` → AC-8, AC-15
- [x] Four blobs on disk for two deployments that share two files; files mode 600, folders 700 → AC-7
- [x] `GET /sites/tls/ask?domain=` the production host and a preview host (a `.localhost` base) → `200`; an unknown site or another host → `404` → AC-13
- [x] `orvano sites update shop --env-production …` → `env.json` on production answers the new map at once → AC-9
- [x] A `.tar.gz` made by macOS `tar -czf site.tar.gz out` (it holds `._out`, `out/._index.html` and the like) uploaded over HTTP with `promote=true` → `tar_gz`, 2 files, `/` serves `out/index.html`, a miss serves `out/404.html` with `404`. Before the fix it held 5 files and `/` answered `404` (amendment of 2026-12-14) → AC-5, AC-10
- [x] The same upload twice with one `Idempotency-Key` → one deployment; the second answer carries `Idempotency-Replayed: true` → AC-4
- [x] `orvano sites delete docs-two --yes` → its address answers `404` at once and its folder is gone after `sites.delete_files` → AC-3, AC-12
- [x] Restart `orvano`: production still serves (routes come from the database) → AC-10
- [x] Through Compose and Caddy (`deploy/smoke-test.sh`, with a `DOCKER_CONFIG` that has no `credsStore`): a site deployed with `promote` serves its page, a deep link and `env.js` on `https://smoke.sites.localhost`, and `/sites/tls/ask` answers `404` from outside → AC-14

## Covered by tests, not by hand

- No production yet answers `404`; `/docs` answers `308` to `/docs/`; `404.html`; conditional and range requests; `405`; the `site_requests` tier: `SiteServingTests` → AC-10, AC-11
- Promote, rollback, events, audit rows, a foreign deployment, dry run promote: `SitePointerTests` → AC-8
- Env escaping, the rules, names only in events and audit diffs: `SiteEnvTests` → AC-9
- Names, caps, archive refusals (`..`, `__orvano/`, not an archive, too many files) over HTTP, dedupe, the quota, the file lock, delete and project delete: `SiteLimitsTests` → AC-2 to AC-5, AC-7, AC-12
- Every archive rule (links, encryption, duplicates, bombs, caps, AppleDouble files): `SiteArchiveTests` (unit) → AC-5
- No API, console, MCP or health route on a site host, no cookie, CSRF from a site origin, the ask, the startup check: `SiteIsolationTests` → AC-6, AC-13, AC-17
- `__Host-` on every cookie, `find_route` and disk allow lists: `HostOnlyCookieTests`, `FindRouteAllowListTests`, `SiteFilesAllowListTests` → AC-7, AC-17
