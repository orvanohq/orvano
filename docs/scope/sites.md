# Scope: Sites

Hosting for static sites and Next.js apps, with previews and custom domains. Part of the [Orvano scope](index.md). Builds and runs reuse the sandbox (feature 54) and the GitHub App (feature 60) in [Functions](functions.md).

## M8 (Phase 3: Launch)

### 81. Static sites & deployments · in-progress · Beta
The thinnest hosting thread: deploy a static site and move the production pointer.
**Done when:** a static site or SPA (with an optional fallback route) deploys from the CLI or a zip upload and is served at its `*.sites.<domain>` address; every deploy is immutable and kept; production is a pointer, so promote and rollback are instant; environment variables can differ between production and preview.
**From spec 0071:** when sites write to the tenant log stream as `service` `sites`, add `sites` to `logServices` (and its label to `serviceLabels`) in `console/src/logs/filters.ts`; the Logs page then searches and follows it with no other change.
Spec [0076](../specs/0076-static-sites-deployments/index.md) · code `server/src/Modules/Orvano.Modules.Sites/`
- [x] Design it (spec): `/architect static sites & deployments`
- [ ] Build it: `/develop static sites & deployments`
  - [x] Thread: IDs, the Sites module and schema with `find_route`, `site.create` and `get`, the upload through `SiteArchive` and `SiteFiles`, the host branch and a plain file serve
  - [ ] Pointers: promote, rollback, deployment list and get, preview addresses, the route cache
  - [ ] Serving rules: path mapping, fallback, `404.html`, redirects, ETags and ranges, headers, the `site_requests` tier
  - [ ] Env: validation, update, `env.js` and `env.json`
  - [ ] Limits and cleanup: list, update, delete, caps, quota, the file lock, the jobs and the consumer
  - [ ] Isolation: the startup check, cookie, CSRF and branch tests
  - [ ] Edges: the TLS ask endpoint, Compose and Caddy, the smoke test, `orvano sites deploy`
  - [ ] Contract and docs: export, SDK and CLI generation, `ContractCases`, pinned lists, the docs page and sample
- [ ] Verify it: `/check verify static sites & deployments`
- [ ] Test it: `/test static sites & deployments`

### 82. Next.js SSR sites · needs a decision
Server rendered Next.js apps, run in a container on the executor.
**Done when:** a Next.js app builds in the sandbox and runs from its standalone output in a container on the executor, with the same limits and isolation as functions.
- [ ] Design it (spec): `/architect next.js ssr sites`

### 83. Custom domains & HTTPS · needs a decision
Your own domain on a site or function, with certificates issued for you.
**Done when:** a custom domain added to a site or function gets a certificate on demand, and only for domains registered in Orvano (checked through the `ask` endpoint); the wildcard preview domain gets its certificate through a DNS challenge; hosted sites cannot read or set console cookies.
- [ ] Design it (spec): `/architect custom domains & https`

### 84. GitHub deploys & preview URLs · needs a decision
Deploy on push, and give every branch and pull request its own address.
**Done when:** a linked repo deploys on push; every branch and pull request deploy gets its own preview URL, posted back to the pull request as a comment.
**From spec 0066:** reuse the instance's GitHub App: a site link table and an `IGitHubPushTarget` in the Sites module (pushes already fan out to every target); pull request comments need the App to ask for added permissions, which existing installations must accept.
- [ ] Design it (spec): `/architect github deploys & preview urls`

### 85. Sites console & agent tools · needs a decision
The console pages for sites, plus the CLI commands and MCP tools that waited for this milestone.
**Done when:** the console covers deployments, preview links, build logs, domains, environment variables, promote and rollback; `orvano sites deploy|list|promote|rollback` and the MCP tools `deploy_site` and `get_deployment_status` work.
- [ ] Design it (spec): `/architect sites console & agent tools`

## Deferred
- **Edge cache and CDN**: sites served from an edge network
- **Image optimization**: resized images for sites
- **More SSR frameworks**: Astro, SvelteKit, Nuxt
