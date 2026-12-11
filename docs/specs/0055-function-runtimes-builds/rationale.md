# 0055. Function runtimes and builds: rationale

## Context

Feature 54 (spec 0053) built the wall: the executor can take a tar and a base image, run a build command in a hardened container, commit the result and run it later, with logs streamed back over one HTTP call. It has no idea what a Node, Dart or .NET function is, and nothing in `orvano` calls its build route yet. The design spec fixes what comes next: three runtimes (Node.js 22, Dart 3, .NET 10), each "a base image plus a tiny HTTP shim and starter template"; "the worker queues the build, the executor builds an image from the runtime base and stores it locally"; "build logs stream to the console". Feature 55 is that layer, and the scope marks it Beta, because it is the first feature where tenant code is built for real: npm `postinstall` hooks, MSBuild targets and Dart build hooks all run code the tenant wrote.

The forces: builds are slow (seconds to minutes) and must not hold an HTTP request open, so they queue; the worker and the API may be different processes later, so live logs cannot live only in one process's memory; the console, the CLI and AI agents (through the CLI and MCP) all need the same log, live and afterwards. The generated SDKs and the contract know JSON, paged lists and multipart uploads, and nothing about streaming responses. The executor references only `Orvano.Wire`, so anything both sides must agree on (the runtime list, the source path rules) goes there. Each runtime's HTTP stack treats proxies differently (Node's `fetch` ignored `HTTPS_PROXY` until `NODE_USE_ENV_PROXY` arrived in 22.21; Dart's `HttpClient` needs `findProxyFromEnvironment`; .NET reads the variables itself), and spec 0053 gives functions no route out except that proxy. Versions matter: a self hoster upgrades Orvano, and functions built last month must keep running on what they were built on.

Feature 56 (deployments and secrets) comes next, so the boundary matters: if builds and deployments are one record, 55 has to settle activation and retention now; if they are two, 55 must leave a build that 56 can activate.

## Options considered

### Option A: Upstream images as build bases, with the shim injected into the source

Allow `node:22-…`, `dart:3…` and `mcr.microsoft.com/dotnet/sdk:10.0…` directly as the executor's base images. `orvano` adds the shim and a generated build script to each uploaded tar before sending it, so every runtime detail lives in `orvano`'s code.

**Pros**:
- No Orvano images to build, publish or patch; self hosters pull only official images.
- A shim change ships with `orvano` itself, with no image rebuild.

**Cons**:
- The shim and the build script become part of the tenant's workspace, which the build (tenant code) can rewrite before they run; the logic is no more protected, only harder to read.
- Build commands become long shell strings assembled in C#, tested only through a real build.
- Image environment (such as `NODE_USE_ENV_PROXY=1`, `HOME=/tmp`) has to be passed per build, and spec 0053's run environment forbids most names, so runtime settings have nowhere clean to live.
- Upstream tags move; pinning by digest in `orvano`'s settings puts four digests in every self hoster's configuration.

### Option B: Orvano runtime images on digest pinned upstream bases (chosen)

Each runtime is an image Orvano builds from `deploy/orvano-runtime-<id>.Dockerfile`: the upstream image pinned by digest, plus `/opt/orvano/bin/build`, `/opt/orvano/bin/start` and the shim, published per release beside `orvano` and the executor with the same version. `orvano` sends the image reference and the two fixed commands; the scripts do the rest. Builds queue as jobs; log lines go into Postgres; readers long poll.

**Pros**:
- One script per runtime, beside its shim and template, tested by building the template on the real image.
- The pin is in the repo (the Dockerfile digest) and in each build record (the base image ID), with nothing for the operator to set.
- Runtime environment lives in the image's own `ENV`, which spec 0053's commit keeps.
- The release already builds and promotes images in a matrix; three more entries fit it.

**Cons**:
- Three more images per release, each on a multi gigabyte SDK base for Dart and .NET.
- A contributor must build the images locally before building functions.
- An upstream security fix needs an Orvano release (or the operator's own image and registry).

### Option C: Cloud Native Buildpacks

Use `pack` and the Paketo or Heroku builders, which detect the language and build an OCI image with layer caching.

**Pros**:
- Mature language detection, dependency caching and small run images.
- Many languages for later (Python is on the deferred list).

**Cons**:
- Buildpacks need either the Docker daemon socket or a privileged build container (the lifecycle restores and exports layers), which spec 0053's wall exists to forbid.
- The builders are large, pull their own buildpacks from the internet, and have no Dart support.
- Their proxy, cache and network behaviour would all need proving again against the wall.

### Logs: three ways to make them live

- **In process fan out with Server Sent Events**: lowest latency, but the log lives in one process's memory, a reader on another process or after a restart sees nothing, and the contract and SDK generator would need a streaming response kind.
- **Realtime channel**: reuses the socket, but every log line would become an event in `core.events`, flooding the log every consumer reads, and realtime delivery is for row and file changes under table rules.
- **Rows in Postgres read by long polling (chosen)**: one table, written in batches; a plain JSON `GET` that waits up to 25 seconds for new lines. Works in every SDK, the CLI, MCP and the console with no new protocol, survives restarts and serves later readers from the same rows. It costs a few writes per second per running build and up to one second of latency across processes (none on the same process).

### Source hand off: where an upload waits for its build

- **Postgres large objects or `bytea`**: transactional, but up to 256 MiB per build in the database and its backups.
- **The Storage module's blob store**: S3 support for free, but a cross module dependency on an internal of Storage, and a file that is not a tenant file showing up in Storage's sweep.
- **A volume of `orvano`'s own (chosen)**: one file per waiting build under a folder named by typed IDs, deleted when the build ends; single node v1 runs the API and the worker on one host.

## Rationale

Option B wins on the forces that matter for a Beta feature: the build logic is tested where it runs, the pin is in the repo and the build record rather than in operator settings, and nothing about the wall changes. Option A looks cheaper but moves runtime logic into string building in C#, gives runtime settings nowhere to live under spec 0053's environment rules, and still lets the build rewrite the injected script, so it buys nothing in safety. Option C would mean reopening the wall (privileged builds or the Docker socket), which spec 0053 settled against, and it has no Dart.

Keeping builds apart from deployments lets this feature finish cleanly: a build is source in, image and log out. Feature 56 then decides activation, limits, secrets and which builds are kept for rollback, and only has to add a "never trim a deployed build" rule here.

The Dart and .NET handler shapes were chosen for zero dependencies. A `dart:io` `HttpRequest` handler needs no package from pub.dev (so the starter builds with no registry at all, which also keeps the tests off the internet), and anyone who prefers `shelf` wraps their handler with `shelf_io.handleRequest` in one line. The .NET handler is a static method on a class named `Function` that the shim finds at start, so the user's project stays a plain class library with a framework reference and no Orvano package to publish or version. Node uses the web standard `Request` and `Response`, which Node 22 has built in.

No build cache in v1 is deliberate: a cache shared across builds is exactly the cross tenant channel this feature must prove absent, and a per function cache needs its own isolation proof. Builds are correct and isolated first; a cache follows once build times are measured (Follow-up).

## Evidence gathered for this spec

- Node 22: `NODE_USE_ENV_PROXY=1` (or `--use-env-proxy`) makes `fetch`, `node:http` and `node:https` honour `HTTP_PROXY`, `HTTPS_PROXY` and `NO_PROXY` from 22.21.0; TypeScript type stripping is on by default from 22.18.0. The newest 22.x at the time of writing is 22.24; Docker Hub's `node` tags lag by a few patch releases, and both `22-bookworm-slim` and `22-trixie-slim` exist.
- Dart: `HttpClient.findProxyFromEnvironment` reads `http_proxy`, `https_proxy` and `no_proxy` in both cases (lowercase wins). The newest Dart 3 seen on Docker Hub is 3.14.3. Hosted package archives are served from `pub.dev`; whether they redirect to `storage.googleapis.com` was not confirmed, which is why spec 0053's build allowlist keeps both.
- .NET: the plain `sdk:10.0` tag is Ubuntu 24.04 (noble); the newest SDK seen is 10.0.405. `HttpClient`'s default proxy reads `HTTP_PROXY`, `HTTPS_PROXY` and `NO_PROXY` on Linux; NuGet documents `http_proxy`. `dotnet msbuild -getProperty:<name>` is a documented MSBuild switch.
- Spec 0053's executor already pulls a missing base image through the socket proxy (`/images/create`), commits the build container with the base image's environment, and kills the build when its caller disconnects; the job and cancel design here relies on all three.

## Cross check (2026-12-11)

A read only review on another model (Sonnet) found sixteen items; all were applied before acceptance. The load bearing ones: the executor's `200` arrives only with its first body write, so acceptance became an explicit `started` line (AC-7, AC-16); every non succeeded end now queues an image removal, so an image committed by a try that lost a race is never orphaned (AC-7); the cancel's log line and the job's last batch commit under the build row lock, so no line appears after `done` (AC-8); the unpacked cap counts the rewritten tar's own bytes so it matches the executor's cap (AC-6); log text drops lone surrogates as well as NUL and is cut in UTF-8 bytes (AC-8); one running build per project and a distinct `queue_timeout` reason keep one tenant from starving the others and from blaming the executor (AC-7); the job holds the project only inside its short transactions, so deleting a project never waits on a build; the runtimes list moved to `/v1/function_runtimes` so no function name clashes with it; event payloads, audit diffs and the cascade exception are named (AC-14). The review also pointed out that the Dart and .NET shim copies live in `/workspace`, where the tenant's own build steps can rewrite them; Option A's con applies to them too, and the effect stays inside the tenant's own function (Security model).
