# Scope: Sites

Hosting for static sites and Next.js apps, with previews and custom domains. Part of the [Orvano scope](index.md). Builds and runs reuse the sandbox (feature 54) and the GitHub App (feature 60) in [Functions](functions.md).

## M8 (Phase 3: Launch)

### 81. Static sites & deployments · done · Beta
The thinnest hosting thread: deploy a static site and move the production pointer.
**Done when:** a static site or SPA (with an optional fallback route) deploys from the CLI or a zip upload and is served at its `*.sites.<domain>` address; every deploy is immutable and kept; production is a pointer, so promote and rollback are instant; environment variables can differ between production and preview.
**From spec 0071:** when sites write to the tenant log stream as `service` `sites`, add `sites` to `logServices` (and its label to `serviceLabels`) in `console/src/logs/filters.ts`; the Logs page then searches and follows it with no other change.
Spec [0076](../specs/0076-static-sites-deployments/index.md) · code `server/src/Modules/Orvano.Modules.Sites/`
- [x] Design it (spec): `/architect static sites & deployments`
- [x] Build it: `/develop static sites & deployments`
  - [x] Thread: IDs, the Sites module and schema with `find_route`, `site.create` and `get`, the upload through `SiteArchive` and `SiteFiles`, the host branch and a plain file serve
  - [x] Pointers: promote, rollback, deployment list and get, preview addresses, the route cache
  - [x] Serving rules: path mapping, fallback, `404.html`, redirects, ETags and ranges, headers, the `site_requests` tier
  - [x] Env: validation, update, `env.js` and `env.json`
  - [x] Limits and cleanup: list, update, delete, caps, quota, the file lock, the jobs and the consumer
  - [x] Isolation: the startup check, cookie, CSRF and branch tests
  - [x] Edges: the TLS ask endpoint, Compose and Caddy, the smoke test, `orvano sites deploy`
  - [x] Contract and docs: export, SDK and CLI generation, `ContractCases`, pinned lists, the docs page and sample
- [x] Verify it: `/check verify static sites & deployments`
- [x] Test it: `/test static sites & deployments`

### 82. Next.js SSR sites · done · Beta
Server rendered Next.js apps, run in a container on the executor.
**Done when:** a Next.js app builds in the sandbox and runs from its standalone output in a container on the executor, with the same limits and isolation as functions.
Spec [0082](../specs/0082-nextjs-ssr-sites/index.md) · code `server/src/Modules/Orvano.Modules.Sites/`, `server/src/Orvano.Executor/`, `runtimes/node22/`
- [x] Design it (spec): `/architect next.js ssr sites`
- [x] Build it: `/develop next.js ssr sites`
  - [x] Thread: the shared executor client, the Next build scripts and fixture, the executor's streaming site route and shared instances, the Sites schema, source upload, build job and SSR forward (AC-1 to AC-4, AC-8 to AC-11)
  - [x] API: promote rule and `promote_on_ready`, the build log endpoint, image retention and cleanup, events and audit (AC-5 to AC-7, AC-15)
  - [x] Serving and secrets: every header, cookie, body and timeout rule, `IRunSecrets`, the drain on change (AC-8, AC-10, AC-11)
  - [x] Logs and proof: the executor log buffer and pump into `service=sites`, the executor suites for limits, isolation and font hosts (AC-12 to AC-14)
  - [x] Surfaces: contract, SDKs, CLI `sites deploy` for Next.js, Caddy, smoke test, docs (AC-16, AC-17)
- [x] Verify it: `/check verify next.js ssr sites`
- [x] Test it: `/test next.js ssr sites`

### 83. Custom domains & HTTPS · done · Beta
Your own domain on a site or function, with certificates issued for you.
**Done when:** a custom domain added to a site or function gets a certificate on demand, and only for domains registered in Orvano (checked through the `ask` endpoint); the wildcard preview domain gets its certificate through a DNS challenge; hosted sites cannot read or set console cookies.
Spec [0083](../specs/0083-custom-domains-https/index.md) · code `server/src/Modules/Orvano.Modules.Sites/Domains/`
- [x] Design it (spec): `/architect custom domains & https`
- [x] Build it: `/develop custom domains & https`
  - [x] Thread: `DomainId`, `sites.domains` and `domain_routes`, `DomainNames`, create and verify, `DomainRoutes`, the `domains` branch and `SiteServer.ServeAsync(context, label)` (AC-1 to AC-3, AC-5, AC-8, AC-9)
  - [x] Guard and operations: `DomainDns` on DnsClient with its allow list, list, get, update, delete, events and audit, the site delete detach (AC-4, AC-7, AC-12, AC-17)
  - [x] Checks: cooldown, `sites.domains.check`, recheck and grace, the transfer (AC-5, AC-6)
  - [x] Functions and the ask: `IFunctionDirectory`, the `function_domains` branch, `sites.detach_function`, the widened ask endpoint, isolation tests (AC-9 to AC-12, AC-16)
  - [x] Caddy and close out: the `orvano-caddy` image, Caddyfile, Compose, release and CI, smoke test, contract, SDKs, CLI, docs (AC-13 to AC-15, AC-18)
- [x] Verify it: `/check verify custom domains & https`
- [x] Test it: `/test custom domains & https`

### 84. GitHub deploys & preview URLs · done · Beta
Deploy on push, and give every branch and pull request its own address.
**Done when:** a linked repo deploys on push; every branch and pull request deploy gets its own preview URL, posted back to the pull request as a comment.
**From spec 0066:** reuse the instance's GitHub App: a site link table and an `IGitHubPushTarget` in the Sites module (pushes already fan out to every target); pull request comments need the App to ask for added permissions, which existing installations must accept.
Spec [0087](../specs/0087-github-deploys-preview-urls/index.md) · code `server/src/Modules/Orvano.Modules.Sites/GitHub/`, `server/src/Modules/Orvano.Modules.GitHub/`
- [x] Design it (spec): `/architect github deploys & preview urls`
- [x] Build it: `/develop github deploys & preview urls`
  - [x] Thread: `GitLinkRules`, the schema (links, aliases, deployment git fields), link set and get, `SitePushTarget`, `sites.deploy_push` for a static site, alias labels and serving (AC-1, AC-2, AC-5 to AC-8, AC-15)
  - [x] Deploy job in full: order and races, failures as deployments, the Next.js path and the alias step at ready, deploy now, link delete, alias list (AC-3, AC-6, AC-14, AC-16)
  - [x] GitHub side and pull requests: branch deletion and `pull_request` routing, the manifest and installations, comments, `sites.pull_request`, `sites.branch_deleted`, `sites.pr_comment` (AC-4, AC-9 to AC-12)
  - [x] Retention and close out: `sites.prune_previews`, events and audit, contract, SDKs, CLI, leak scan, docs, console notice, smoke step (AC-13, AC-17 to AC-21)
- [x] Verify it: `/check verify github deploys & preview urls`
- [x] Test it: `/test github deploys & preview urls`

### 85. Sites console & agent tools · in-progress · Beta
The console pages for sites, plus the CLI commands and MCP tools that waited for this milestone.
**Done when:** the console covers deployments, preview links, build logs, domains, environment variables, promote and rollback; `orvano sites deploy|list|promote|rollback` and the MCP tools `deploy_site` and `get_deployment_status` work.
**From spec 0084:** point the Overview's failing domains issue (`console/src/overview/health.ts`, today a docs link) at the console domains page.
Spec [0090](../specs/0090-sites-console-agent-tools/index.md) · code `console/src/sites/`, `server/src/Modules/Orvano.Modules.Sites/`
- [x] Design it (spec): `/architect sites console & agent tools`
- [ ] Build it: `/develop sites console & agent tools`
  - [ ] Agent thread: the inline deploy `site.deploy` on the shared upload core, agent marks and the ten MCP tools with the Next.js admin rule, env values withheld (AC-15, AC-16, AC-19)
  - [ ] Site delete approval: `SiteDeletion`, the `site_delete` kind, `site.request_delete` (AC-17)
  - [ ] Contract, SDKs, CLI (`orvano sites promote`) and pinned lists (AC-20, AC-21)
  - [ ] Console: the Sites area, deploy, deployments, promote and roll back, build log, previews, environment, GitHub, settings, the Domains page, the Overview link and the palette (AC-1 to AC-14, AC-18)
  - [ ] Close out: tests, axe, docs, the skill (AC-22, AC-23)
- [ ] Verify it: `/check verify sites console & agent tools`
- [ ] Test it: `/test sites console & agent tools`

## Deferred
- **Agent tools for domains and GitHub links**: MCP tools for custom domains (with a `domain_delete` approval) and a site's GitHub link and aliases (spec 0090 follow up)
- **Edge cache and CDN**: sites served from an edge network
- **Image optimization**: resized images for sites
- **More SSR frameworks**: Astro, SvelteKit, Nuxt
