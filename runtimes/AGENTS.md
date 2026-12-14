# Function runtimes

## Overview

What goes into each function runtime image (spec 0055): one folder per runtime ID in `FunctionRuntimes` (`node22`, `dart3`, `dotnet10`). The Dockerfiles in `deploy/orvano-runtime-<id>.Dockerfile` copy `bin/` and `shim/` into `/opt/orvano/`; `template/` is the starter the CLI writes and the docs show.

## Key files

| Path | Owns |
|---|---|
| `<id>/bin/build` | The build, run by the executor in `/workspace` as uid 10001: install, the function's own build, then a check that the handler loads. Each step prints `orvano: <step>` and stops naming the step when it fails |
| `<id>/bin/start` | Starts the shim, which listens on `$PORT`, answers `GET /_orvano/ready` and passes every other request to the handler (spec 0053's in container contract) |
| `node22/bin/build-nextjs`, `node22/bin/start-nextjs`, `node22/shim/next-ready.cjs` | A Next.js site (spec 0082): the build installs with the lockfile's package manager, runs the app's build, keeps only the standalone output with `.next/static` and `public/` and removes the source; the start runs Next's `server.js` on `$PORT` with `next-ready.cjs` answering `GET /_orvano/ready` |
| `<id>/shim/` | The shim: a handler that throws gets `500 {"error":"function_failed"}`, its error goes to stderr only |
| `<id>/template/` | The starter: `orvano functions create` writes it (embedded through `cli/Orvano.Cli/Commands/Functions/Templates.cs`), the docs' `<Starter>` component and the executor runtime suite all read it |

## Conventions

- A build gets no secret and no environment of ours: a script sets only its own tool variables (caches, telemetry and noise off) and keeps every cache under `/workspace/.orvano/cache`, removed on exit, so no cache reaches the image.
- Keep the toolchain quiet about the sandbox: turn a warning off at its source (the Node image's `NODE_OPTIONS`, `DOTNET_SKIP_WORKLOAD_INTEGRITY_CHECK`), since every line lands in the user's build log. `FunctionRuntimeTests` fails on the known ones.
- A change here rebuilds the images: `deploy/build-runtimes.sh [registry]`, or remove the `orvano-test/orvano-runtime-*` images before the executor suites (`FunctionRuntimeImages.EnsureAsync` builds missing ones). CI maps `runtimes/*` to the .NET, image and release jobs (`.github/scripts/ci-changes.sh`).
- A new runtime needs its entry in `FunctionRuntimes`, a Dockerfile pinned by tag and digest, these three folders, a check function under `server/tests/Orvano.Executor.Tests/Runtimes/<id>/` and a docs page.

## Related specs

- [0055 Function runtimes and builds](../docs/specs/0055-function-runtimes-builds/index.md)
- [0053 Function sandbox and executor](../docs/specs/0053-function-sandbox-executor/index.md)
- [0082 Next.js SSR sites](../docs/specs/0082-nextjs-ssr-sites/index.md): `build-nextjs`, `start-nextjs` and `next-ready.cjs`

_Drafted by /sync from the introducing change, worth a quick human pass._
