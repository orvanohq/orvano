# 0082. Next.js SSR sites: rationale

## Context

Feature 82 is the second strand of M8 (Sites). The design document settles the what: "Next.js with SSR, run from its standalone output in a container on the same executor as functions". Spec 0076 built static sites in `orvano` with immutable deployments, production as a pointer and a host branch that answers site hosts; spec 0053 built the wall (hardened containers, per project networks, egress through a proxy, Docker through a filtered socket proxy); spec 0055 built function builds on runtime images; spec 0060 sealed project secrets; spec 0065 built the tenant log stream. This spec joins them for a server that must answer many requests, stream its answers and stay up between them.

Four forces shape it. First, the wall: tenant code runs only in containers the executor creates from `SandboxPolicy`, and any widening needs a spec and a test. Second, the request path: a Next page load fetches HTML and many assets in parallel, React streams HTML in chunks, and server actions post bodies; spec 0053's invocation route buffers base64 bodies of at most 6 MiB and serves one request per container, which fits a function call and not a web server. Third, immutability: what a preview showed must be what production serves after a promote, so the build output is fixed per deployment. Fourth, the parallel feature 83 (custom domains) edits the same module and host branch, so the seam must be explicit.

The run was autonomous: the parent session asked for every decision to be made, cross checked and accepted without a round of questions, and the design document leaves none of these to the product owner. Each choice below is a recommendation with its runner up.

## Options considered

### Option A: build on the node22 runtime image, run in shareable run containers through a streaming route (chosen)

The upload is source; the build sandbox runs a Next build script that keeps only the standalone output in `/workspace/.orvano/app`, committed as the deployment's image like a function build. Requests go `orvano` → a new streaming executor route → a run container that serves many requests at once. Everything about the container is the run container of spec 0053.

### Option B: reuse the invocation route as it is

One request per container, buffered bodies, 6 MiB caps. No executor change, but a page with twenty assets would start up to `concurrency` containers per page load, streaming would be lost, and an upload or a large page would fail at 6 MiB. Rejected as unusable for a web server.

### Option C: a new kind of container (`site`) with its own policy

Its own name prefix, labels and canonical body. It would let site containers differ (a larger `/tmp`, a writable `.next`), but it widens the wall: new socket proxy patterns, a second canonical body to keep proven, and new isolation suites. Nothing a Next server needs requires it once the build links `.next/cache` to `/tmp`. Rejected; runner up if a later framework needs a writable app folder.

### Option D: build on `orvano` with the user's own Dockerfile

Flexible, but a Dockerfile from a request is a base image and commands from a request, which spec 0055 forbids, and BuildKit is outside the socket proxy's routes. Rejected.

## Design questions and the answers taken

Each was answered by the recommendation (autonomous run); the runner up is named.

1. **How is SSR told apart from static?** A site `framework` (`static` or `nextjs`), with each deployment recording its own `kind`. Runner up: detecting Next.js from the archive. Rejected because a misdetected upload either serves source files publicly or tries to build a static folder; an explicit setting on the site cannot surprise, and `kind` per deployment keeps promote and rollback exact across a change of framework. The CLI warns when the folder and the framework disagree.
2. **Which base image?** The existing `orvano-runtime-node22` (Node 22.21 or later meets Next 16's Node 20.9 floor), with two more scripts and a preload shim. Runner up: a new `orvano-runtime-nextjs` image. Rejected: a new image to pin, publish, scan and allow in `BaseImages`, for three small files; the base image still comes only from `FunctionRuntimes`.
3. **`output: 'standalone'`**: required and checked after the build. Next has no supported switch to force it (the private `__NEXT_PRIVATE_STANDALONE_CONFIG` is runtime only), and rewriting a user's `next.config` (JS, MJS or TS) is fragile. The build fails with a message naming the setting; the CLI warns before uploading.
4. **Static assets and `public/`**: copied into the standalone folder and served by the Next server in the container (Next sets immutable cache headers on `/_next/static`). Runner up: extracting them to blobs served by `orvano`. Deferred: it needs a way to read files out of the built image (a new Docker route or a second build output) and two serving paths per deployment; it is the first follow up.
5. **Build cache**: none, as for functions (spec 0055 chose no shared cache for isolation). A per site cache is a follow up once build times are measured.
6. **Readiness**: the executor's contract is `GET /_orvano/ready`. A Next server answers that path with its own `404`, so a preload script (`--require`) answers it on Next's own server before Next sees it. Runner up: a TCP readiness check in the executor, a change to the in container contract for one runtime. The `/_orvano/` prefix is then never forwarded.
7. **Read only root**: kept. The build links `.next/cache` to `/tmp/next-cache`; Next's ISR writes into `.next/server` fail and Next keeps the page in memory (checked during verify; documented as per instance).
8. **One request per container, or many?** Many: a container counts its requests in flight up to `requests_per_instance` (32) and a new one starts only when all are full, up to `instances` (3). Runner up: one per container with a larger pool. Rejected for memory (a Next server is 100 to 200 MiB) and for parallel asset loads.
9. **Scale to zero and warm instances**: idle instances stop after `SiteIdleTimeout` (15 minutes, longer than functions' 5 because a site's cold start is seen by a person). No minimum warm count in v1 (a follow up with per site limits). No prewarm on promote: the first request after a promote is a cold start, measured in verify.
10. **Timeouts**: a head timeout (30 s) and a whole answer cap (300 s). A head timeout cancels only that request, since others share the container; the executor then probes readiness once and removes an instance whose event loop is stuck. Runner up: a periodic liveness probe on every busy instance, more traffic for the same signal.
11. **Streaming between `orvano` and the executor**: a head line of JSON then raw body bytes in one HTTP answer. Runner up: passing the app's status and headers as the executor's own answer, which mixes the executor's problems and Kestrel's headers with the app's and needs a header prefix scheme; a framed head keeps several `Set-Cookie` apart and makes executor errors unambiguous. The request spec travels in one base64url JSON header so the tenant's headers never mix with the executor's `Authorization`.
12. **Headers**: `Cookie` and `Authorization` pass on unread (a site's own auth needs them; Orvano's cookies never reach a site host). Forwarding headers from the client are replaced by Orvano's own, so an app cannot be fooled about the client address. `Set-Cookie` for another domain or with an Orvano name is dropped (defense in depth; a page's script can still write cookies, which spec 0076 already accepts).
13. **Env vars and secrets**: now. The site's env maps reach the server as process env (they stay public, still served at `env.js`), and the project's secrets reach it too through a new `IRunSecrets` answered by the Functions module with the same read and open as `FunctionInvoker`. Runner up: wait for feature 85. Rejected because an SSR app without a secret cannot call any API safely, and the only place to put a key would be the public env map; the project's secrets are already the tenant's keys for its server code, so giving them to its SSR server adds no new trust. Per site secrets, if needed, are feature 85's. Builds still get none, so `NEXT_PUBLIC_*` values must come from the source or from `env.js` at run time (the docs say so).
14. **Logs**: container output goes to the tenant log stream (service `sites`) through a drain route on the executor and a pump on `orvano`. Runner up: return lines with each answer, as functions do; impossible to attribute with many requests per container, and lines printed between requests would wait. Build logs stay in their own table (durable, contiguous, long polled), like functions', because the stream drops entries under its limits.
15. **Image retention**: newest 10 ready SSR deployments per site plus both pointers; older ones become `expired` (row and log kept). Runner up: keep every image like every static deployment. Rejected: an image is tens to hundreds of MiB, and 1,000 deployments per site would fill the host.
16. **Fonts at build time**: `create-next-app` uses `next/font/google`, which downloads fonts during `next build`; with spec 0053's build allowlist that build fails. Adding the two Google font hosts to the default build allowlist is the smallest widening that makes the default template build; an operator can remove them. Runner up: document the failure and leave the allowlist. Rejected because the verify step and most first time users start from `create-next-app`.
17. **The executor client's home**: it moves from the Functions module to `Orvano.Infrastructure/Executor/`, since two modules now call the executor and a module may not reference another. Runner up: a second client in the Sites module binding the same `Executor:` section, which would duplicate the token handling and the options validation.
18. **Coordination with feature 83**: 83 owns which host names a site (custom domains) and certificates; 82 owns everything after a site address is resolved. `SiteServer` splits into a resolver (host to `SiteLabel`) and `ServeAsync(context, label)`; 83 adds its resolver in front. `find_route` gains answer columns only; a lookup by domain is 83's own function. Recorded in the shared notes (`feature-82-nextjs-ssr.md`).

## Cross check

A read only review on another model (Sonnet) found 17 completeness gaps and 14 soundness points; every recommended fix was applied (autonomous run): route cache staleness and an `image_not_found` retry, image deletes cutting their instances, the lock order and "later" for `promote_on_ready`, a site delete cancelling its builds, actors of the build events, a lost image answering `502`, shared caps and no queue, the raw path and its `414`, header passing rules, `HEAD`, `204` and `304` bodies, cross process limit checks, the CLI's `--prod` and exit codes, the console's one change, the API URL kept equal to functions', secrets living per instance with a drain on change and a lifetime cap, header injection rules on the executor hop, reserved env names (`NODE_OPTIONS`, `LD_PRELOAD` and more), a per address concurrency cap with Kestrel's data rates, full duplex forwarding, a test that a key sent to a site host is never read, the cookie filter as defence in depth, and the literal `Allow` list. Not taken: a startup check of the sites domain against the Public Suffix List (spec 0076's docs advice stands), and per site memory shares (a follow up with per site limits).

## Rationale

Option A keeps the wall exactly where spec 0053 proved it: a site instance is a run container, created by the same policy and checked against the same canonical body, on the same per project network, with the same egress. What is new sits outside the wall (a streaming route between two Orvano processes, an in flight count in the pool) or inside the tenant's own image (a build script and a preload shim). That is why the only widening is the two font hosts, which the default Next template needs, and why AC-13 can prove isolation with the probes the function suites already use.

Immutability comes for free from building once per deployment into an image named by the deployment ID: previews and production run the same bytes, promote and rollback stay pointer moves, and retention removes images without touching rows. Secrets and env reach only the running server at request time, never a build, so a rollback never brings an old secret back and a build log never shows one.

## References

None (autonomous run; the facts on Next.js standalone output were checked against the Next.js documentation for `output: 'standalone'`, self hosting and the version 16 upgrade guide).
