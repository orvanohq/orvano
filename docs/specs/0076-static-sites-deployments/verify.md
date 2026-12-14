# 0076. Verify steps

Run these against a real Orvano (the AppHost, or `orvano dev up`), with a signed in CLI (`orvano login`) and a linked project. `<port>` is orvano's HTTP port; site hosts are `*.sites.localhost`, which resolve to 127.0.0.1.

1. Build a small SPA folder: `index.html` (loads `/__orvano/env.js` and `/assets/app.js`, shows `window.__ORVANO_ENV__.API_URL`), `assets/app.js`, `docs/index.html`, `404.html`.
2. `orvano sites create --name verify-spa` (or `site.create`), then `orvano sites update verify-spa --data '{"env_production":{"API_URL":"https://prod.example"},"env_preview":{"API_URL":"https://preview.example"}}'`.
3. `orvano sites deploy ./spa --site verify-spa --spa`: note the deployment ID and preview URL. Open the preview URL: the page loads, `env.js` shows the preview value and `ORVANO_ENVIRONMENT` `preview`.
4. Open `http://verify-spa.sites.localhost:<port>/`: `404` (no production yet).
5. `orvano sites deployments promote verify-spa <id>`: the production address serves at once; `env.js` shows the production value.
6. Deep link `/users/7` serves `index.html` with `200`; `/missing.js` serves `404.html` with `404`; `/docs` answers `308` to `/docs/`.
7. Change `index.html`, deploy again with `--prod`: production shows the new page; the first deployment's preview URL still shows the old one.
8. `orvano sites rollback verify-spa`: production shows the first page at once; rollback again swaps back.
9. On the site host, `/v1/projects`, `/console/` and `/healthz` answer the site's `404`; no response has `Set-Cookie`.
10. `curl 'http://localhost:<port>/sites/tls/ask?domain=verify-spa.sites.localhost'` answers `200`; an unknown name `404`.
11. Upload a zip holding a symbolic link, and one with `../x`: each `422` `site_deployment.archive_invalid`.
12. `orvano sites delete verify-spa --yes`: the addresses answer `404` and the site's folder under the sites root is gone after the job runs.
