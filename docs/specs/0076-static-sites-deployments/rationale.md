# 0076. Static sites and deployments: rationale

## Context

Feature 81 opens M8 (Sites). The design document locks the shape: static sites and SPAs with an optional fallback route, deploys from the CLI or a zip upload, immutable deployments kept for ever, production as a pointer, and env vars that differ between production and preview. Features 82 (Next.js SSR), 83 (custom domains and HTTPS), 84 (GitHub deploys and previews) and 85 (console and agent tools) build on whatever this spec settles, so the module boundary, the storage layout, the address shape and the routing seam matter more than the size of feature 81 itself.

Three forces shape it. First, a hosted site is tenant content served from our own host names, so it must never reach the console's cookies or the API on the same origin. Second, an upload is an archive from outside, so it gets the same unpacking rules as a function's source (spec 0053 and 0055). Third, the design document has two small contradictions this spec has to resolve: it names the executor as the server of static files, and it gives previews a two label address (`<deploy>.<site>.sites.<domain>`) while promising one wildcard certificate for `*.sites.<domain>`, which cannot cover two labels.

The run was autonomous (the parent session asked for the decisions to be made, cross checked and accepted without a round of questions), so each choice below is a recommendation with its runner up, made against `docs/design/spec.md` and the existing modules.

## Options considered

### Option A: serve from `orvano`, content addressed blobs per site, env through a reserved script (chosen)

`orvano` answers site hosts from a branch outside `/v1`; uploads unpack into per site blobs named by SHA-256 with a file list per deployment; the production pointer lives on the site row; env vars are served at `/__orvano/env.js` by address.

### Option B: serve from the executor

The executor gets a file server and a copy of the deployments. It has no database access (spec 0001 lets it reference only Wire and ServiceDefaults), so it would need a second lookup API or a pushed copy of every route, and a second copy of the files. Nothing in a static file serve needs a container's isolation: the content is data, never code we run. Runner up only because the design document names it; feature 82 still runs SSR on the executor.

### Option C: keep each upload as its archive and serve from inside it

Simple to write (one file per deployment) and trivially immutable, but every request seeks into a zip, a redeploy stores every byte again, and a gzipped tar cannot be read at random. Rejected for disk use and serve cost.

### Option D: store files through the Storage module's blob store (local or S3)

Would give S3 for free, but the Storage module's store is internal to it, keyed by buckets and files, and a module may not reach another's internals; making it a shared contract is a larger change than this feature. Rejected for now; an S3 backend for site blobs is a follow up.

### Address shape

`<deployment>--<site>` (one label) against the design's `<deploy>.<site>` (two labels). One label keeps every preview under the one wildcard certificate feature 83 will issue by DNS-01 and needs one DNS record. Site names may not contain `--`, so the split is unambiguous. Chosen; the design document is amended.

### Env vars

Options: build time only (nothing to build in feature 81), rewriting placeholders in served HTML (changes a deployment's bytes per request and breaks hashes and caching), or a reserved runtime file chosen by address (chosen). The values are public by nature (a browser reads them), so they are stored in plain text and documented as public; the audit diff keeps names only, so a value pasted by mistake does not live for ever in the append only log. Feature 82 and 84 can also pass the same maps to builds.

### Tenant log

Writing one entry per file hit was weighed and rejected for feature 81: a page load is dozens of hits, the stream's per minute shares are sized for API calls and function output, and access logs would crowd out the entries people search for. The API calls of this spec already log as `api`. SSR output in feature 82 is where `sites` joins the stream.

### Agents

Agent marks, scopes and MCP tools for sites are feature 85's (`deploy_site`, `get_deployment_status`), and a site delete by an agent needs a new approval kind; adding them now would also mean the scope list, MCP counts and approval targets twice. Feature 81 is people and the CLI login only.

## Rationale

Option A reuses what the codebase already trusts: `SourcePaths` and `ZipDirectory` for archives, the project wall and a security definer lookup like `functions.find_github_links`, the shared rate limiter like `/fn`, the outbox and audit in one transaction. Immutability is what makes it fast and simple: a deployment's file list never changes, so it is cached without invalidation; only the route (which deployment a host means) changes, and that is one row, cached for seconds and emptied on this process at each change. Content addressing per site keeps redeploys cheap while keeping projects and sites apart on disk (no cross project dedupe, so no cross project timing signal and a project delete is one folder). The per site file lock turns every race between uploads, deletes and the sweep into a simple rule: whoever holds the lock owns the site's blob folder.

The host branch keeps tenant traffic out of the API pipeline entirely, which is easier to reason about than a route with host constraints (where `/v1` routes would still match on a site host).

## References

None (`REFERENCES_LEVEL` none). Project sources: `docs/design/spec.md` (Sites, Deployables, Repositories and domains), specs 0006, 0012, 0041, 0047, 0053, 0055, 0060, 0062, 0065 and 0066.
