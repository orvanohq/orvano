# 0055. Function runtimes and builds: three Orvano runtime images on pinned upstream bases, a queued build job that streams logs into Postgres, and long polled build logs

**Date**: 2026-12-11
**Status**: Accepted

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): `function.deleted` gains an optional `approval_id`, set when a person's approval of an agent's `function.request_delete` ran it; an agent asks with `function.request_delete` and never deletes a function itself.

## Summary

This spec adds the three function runtimes (Node.js 22, Dart 3 and .NET 10) and the path that turns uploaded source into a runnable image. Each runtime is a small Orvano image (`orvano-runtime-node22`, `-dart3`, `-dotnet10`) on an official upstream image pinned by digest, holding a tiny HTTP shim (the program that listens on the sandbox port and calls your handler) and a build script; each has a starter template with no third party dependency. You create a function, upload a zip or gzipped tar of its folder, and a background job hands it to the executor from spec 0053, which builds and stores the image; the log lines land in Postgres as they arrive and anyone can follow them live by long polling (asking again and waiting up to 25 seconds for new lines). Deployments, secrets and calling a function stay with features 56 and 57: a build here makes an image and records it, nothing serves traffic yet.

## Requirements

**User stories**:
- As an app developer, I want to start a function from a working template in Node.js, Dart or C#, so that I write only my handler.
- As an app developer, I want to upload my function's folder and watch its build log live from the CLI (and later the console), so that I see at once why a build failed.
- As an app developer, I want my function to keep the runtime version it was built on, so that an Orvano upgrade never changes a function I did not rebuild.
- As a self hoster, I want build scripts my users write (an npm `postinstall`, an MSBuild target, a build script that floods the log) to stay inside the sandbox and inside their limits, so that one tenant's build cannot see another's files, my secrets or my server.
- As an AI agent with an agent token, I want to create functions, start builds through the CLI and read their logs, so that I can build a backend without a human in the console.
- As a contributor building deployments (56), triggers (57, 58) and the console (61), I want one build record with an image, a status and a log, so that each of those features starts from a finished build.

**Acceptance criteria**:
- **AC-1** (runtime catalog): `Orvano.Wire/Functions/FunctionRuntimes` is the one list of runtimes, shared by `orvano`, the executor and the CLI: `node22` (Node.js 22, language `javascript`), `dart3` (Dart 3, `dart`), `dotnet10` (.NET 10, `csharp`). Each entry names its image `orvano-runtime-<id>`, its build command `["/opt/orvano/bin/build"]` and its start command `["/opt/orvano/bin/start"]`. A runtime's image reference is `<registry>/orvano-runtime-<id>:<version>`: `<registry>` is `Functions:Runtimes:Registry` on `orvano` and `Executor:Builds:RuntimeRegistry` on the executor (both default `ghcr.io/orvanohq`, Compose `ORVANO_RUNTIME_REGISTRY` for both; one or more lowercase path components matching the socket proxy's reference pattern, no port, no tag), and `<version>` is the running binary's release version (`AssemblyInformationalVersion` up to any `+`), so a release's `orvano`, executor and runtime images carry one version (in a contributor checkout that is the repo's `<Version>`, such as `0.3.0-dev`). The executor's `Builds:BaseImages`, when empty (the new default), allows exactly the three runtime references; when set it replaces them. `GET /v1/function_runtimes` lists the catalog with each runtime's `id`, `name`, `language`, `version` (the upstream major, such as `22`, from `FunctionRuntimes`; the Dockerfile test of AC-2 checks the pinned `FROM` against it, so the two cannot drift) and `image` (the exact reference this `orvano` builds with).
- **AC-2** (runtime images): `deploy/orvano-runtime-<id>.Dockerfile` (build context the repo root, like the two existing images) builds each runtime image `FROM` an official upstream image named by tag and `@sha256:` digest: `node:22.<minor>.<patch>-trixie-slim` with minor at least 21, `dart:3.<minor>.<patch>` and `mcr.microsoft.com/dotnet/sdk:10.0.<patch>-noble`. It copies `runtimes/<id>/bin/` to `/opt/orvano/bin/` (mode 755) and `runtimes/<id>/shim/` to `/opt/orvano/shim/` (read only to uid 10001), sets `HOME=/tmp` and only the run time variables in AC-3 (`NODE_USE_ENV_PROXY=1`, `DOTNET_CLI_TELEMETRY_OPTOUT=1`, `DOTNET_NOLOGO=1`; build only variables such as cache folders are set by the build script, never in the image, so the run image does not point at a deleted folder), labels `org.opencontainers.image.version`, `org.opencontainers.image.source` and `dev.orvano.runtime=<id>`, and declares no `VOLUME`, `ENTRYPOINT` or `USER` (the sandbox forces uid 10001 and the commands). Each builds for `linux/amd64` and `linux/arm64`. A unit test reads the three Dockerfiles and fails on a `FROM` without a digest or with the wrong major.
- **AC-3** (shims and the in container contract): every runtime implements spec 0053's in container contract: it listens on `0.0.0.0:$PORT`, answers `GET /_orvano/ready` with `200` once the handler is loaded, sends outbound HTTP through `HTTP_PROXY`/`HTTPS_PROXY`, runs as uid 10001 with only `/tmp` writable, and passes every other request (method, path, query, headers, body) to the handler. A handler that throws, or returns no answer, gets `500` with the body `{"error":"function_failed"}` and its error on stderr; the shim never writes a request body, a header value or the error to stdout. Per runtime:
  - `node22`: the handler is the default export of the entry module, `(request: Request) => Response | Promise<Response>` (web standard `Request` and `Response`). The entry is `package.json` `main` when set, else the first of `index.js`, `index.mjs`, `index.cjs`, `index.ts` at the folder root; `.ts` runs through Node's built in type stripping. The build runs `npm ci` when `package-lock.json` exists, else `npm install` when `package.json` exists (both `--no-audit --no-fund`), then `npm run build` when `scripts.build` exists, then `npm prune --omit=dev`, then `node /opt/orvano/shim/check.mjs`, which imports the entry and fails the build unless the default export is a function. The script sets `npm_config_cache=/workspace/.orvano/cache/npm`. `NODE_USE_ENV_PROXY=1` is set in the image, so both `fetch` and `node:http`/`node:https` use the proxy.
  - `dart3`: `pubspec.yaml` at the root names the package; `lib/main.dart` defines a top level `FutureOr<void> handle(HttpRequest request)` (`dart:io`), which answers on `request.response`; a handler that returns without closing the response has it closed by the shim. The build sets `PUB_CACHE=/workspace/.orvano/cache/pub`, runs `dart pub get`, writes `.orvano/server.dart` (the shim, importing `package:<name>/main.dart`) and runs `dart compile exe .orvano/server.dart -o .orvano/server`; the start command runs that binary. The shim sets `HttpOverrides.global` so every `HttpClient` (and `package:http` on top of it) finds its proxy from the environment.
  - `dotnet10`: the root holds exactly one `*.csproj`, a class library for `net10.0`; the assembly holds exactly one public static class named `Function` (any namespace) with `public static Task<IResult> HandleAsync(HttpContext context)`. The build copies `/opt/orvano/shim/` to `.orvano/shim/`, reads the project's `AssemblyName` with `dotnet msbuild -getProperty:AssemblyName`, runs `dotnet publish .orvano/shim/OrvanoShim.csproj -c Release -o .orvano/out` with the function project referenced and its assembly name recorded, then `dotnet .orvano/out/OrvanoShim.dll --check`, which loads the handler and fails the build with a message naming the rule broken. The start command runs `dotnet /workspace/.orvano/out/OrvanoShim.dll`. The build script sets `DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1`, `NUGET_PACKAGES=/workspace/.orvano/cache/nuget`, `DOTNET_CLI_HOME=/tmp` and `MSBUILDDISABLENODEREUSE=1`, and passes `--disable-build-servers`, so no build process outlives the script. .NET's `HttpClient` reads the proxy variables itself.
  - Every build script prints its steps as plain lines starting `orvano: `, stops at the first failing step with a non zero exit code and a line naming the step, and removes `/workspace/.orvano/cache`, `.orvano/shim/obj` and every temporary folder it made before it exits, so no package cache reaches the image. The shim copies a build writes into `/workspace` (Dart's `.orvano/server.dart`, .NET's `.orvano/shim/`) can be rewritten by the tenant's own build steps that run before or after them (an MSBuild target, a build hook); that changes only the tenant's own function, which the run sandbox contains, so the contract above holds for builds that do not tamper with their own shim.
- **AC-4** (starter templates): `runtimes/<id>/template/` holds each runtime's starter (Node: `package.json` and `index.js`; Dart: `pubspec.yaml` and `lib/main.dart`; .NET: `Function.csproj` and `Function.cs`), each answering any request with `200` and `{"message":"Hello from Orvano","method":...,"path":...}`. Each template has no third party dependency and builds with `Executor:Egress:BuildHosts` empty. The CLI embeds the three templates; the docs page shows them. A test builds each template on its runtime image through the real executor and calls it twice (one cold start, one warm reuse).
- **AC-5** (functions): `POST /v1/functions` (`name`, `runtime`) creates a function: `name` matches `^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$` and is unique in the project (the unique index decides; a violation answers `409` `function.name_taken`), `runtime` is a catalog ID (else `400` `request.validation_failed`), and a project holds at most `Functions:MaxPerProject` (default 100, counted under the advisory lock `orvano.functions:<project>`, else `409` `function.limit_reached`). `GET /v1/functions` lists them (paged, by name), `GET /v1/functions/{function}` reads one (`404` `function.not_found`), `PATCH /v1/functions/{function}` changes only `runtime` (the next build uses it; built images keep theirs; the same runtime changes nothing, writes no event and answers the function), and `DELETE /v1/functions/{function}` removes the function, its builds (active ones too: their job stops when it finds its row gone, and the executor kills the build when the job's call ends), their logs and source files, and queues the removal of every build's image. A function is named in paths by its name, which never changes. Each answer is `Function`: `id` (`fnc_`), `name`, `runtime`, `created_at`, `updated_at` and `latest_build` (`id`, `status`, `created_at` of the newest build by `created_at` then `id`, read with the function; null when it has none).
- **AC-6** (start a build): `POST /v1/functions/{function}/builds` takes `multipart/form-data` with exactly one part, the file part `source` (any other part, or a second one, answers `422` `function_build.source_invalid`; part headers at most 16 KiB), read as a stream (`.WithStreamedBody(MaxUploadMb + 1 MiB)`, which also sets the route's request size limit). As for every streamed change, an `Idempotency-Key` covers the method, path and `Content-Length` (a request without `Content-Length` and with a key is refused, spec 0041's rule), and a replay answers the stored `201` build. The project's active count is checked first (`Functions:Builds:MaxActivePerProject`, default 5, queued plus building, under the advisory lock `orvano.function_builds:<project>`, else `409` `function_build.limit_reached` before the body is read) and again under the same lock in the inserting transaction. The format is found from the first bytes, never from the declared type: a zip (`PK\x03\x04`, or `PK\x05\x06` for an empty one) or a gzip stream (`\x1f\x8b`) holding a tar; anything else answers `422` `function_build.source_invalid`. The part may be at most `Functions:Builds:MaxUploadMb` (default 100) as sent. A zip is first written to a temporary file under `<SourcePath>/tmp/` (mode 600, deleted on every exit, success or not) because zip needs to seek; a gzip tar is read straight through. Unpacking counts the bytes actually inflated (never a declared length) and the rewritten tar's own bytes, headers and padding included, against `Functions:Builds:MaxSourceMb` (default 256, which must not exceed the executor's `Builds:MaxSourceMb`; an executor `413` fails the build `source_too_large` with a `system` line naming both settings), else `413` `function_build.source_too_large`. Orvano checks every entry by spec 0053's source rules through the shared `SourcePaths` (no absolute path, `..`, `.` or empty segment, no `\`, NUL or control character in a name, no path over 1,024 bytes, no path twice, no path that is both a file and a folder, no entry under an earlier symbolic link, no hard link, device, FIFO, socket or sparse entry, a symbolic link only when relative and inside the folder, at most `Functions:Builds:MaxSourceEntries` (50,000) entries); a zip entry that is encrypted, uses a method other than stored or deflate, or is marked as a symbolic link is refused; One entry's metadata (its PAX records, or its GNU long name or long link) may hold at most 1 MiB, refused from its header before it is read, and a zip whose directory holds more entries than the cap or than it says is refused before its entries are loaded (amended 2026-12-31); data after a tar's end blocks is read and counted and refused unless it is all zero; each refusal answers `422` `function_build.source_invalid` naming the rule. `__MACOSX/` and `.DS_Store` entries are dropped. When the root then holds no file and exactly one folder, that folder becomes the root. Orvano writes the result as a fresh plain tar (paths relative to the function folder, modes kept with setuid, setgid and sticky cleared and at most `0755`, no owners, PAX records and extended attributes dropped) to `<Functions:SourcePath>/projects/<project id>/<build id>.tar` (files mode 600, folders 700), records its size and SHA-256, inserts the build `queued` with the function's current runtime and the runtime's exact image reference, enqueues `functions.run_build`, writes `function_build.created` and its audit row, and answers `201` with the build. A dry run reads and checks the whole archive, keeps nothing, enqueues nothing and answers the build it would make, with a fresh `id` and the time of the request as `created_at` (neither stored).
- **AC-7** (the build job): `functions.run_build` (at most 2 at once per process, 100 attempts, a try timeout of 45 minutes) reads its build in a short transaction that first calls `IProjectDirectory.HoldAsync` (each of the job's transactions holds the project only while it runs, never across the build, so deleting a project never waits on a build); a build already `succeeded`, `failed` or `canceled` (or gone) ends the job. A project may have at most one build `building` at a time (checked under `orvano.function_builds:<project>`), so one project cannot hold every executor slot; a second build of the same project waits `queued`. A `queued` build is sent to the executor with `project_id`, `build_id` (the ID text), `base_image` (the recorded reference), the runtime's commands and the limits `Functions:Builds:MemoryMb` (2048), `Functions:Builds:Cpus` (1) and `Functions:Builds:Timeout` (10 minutes). The executor accepts a build by sending its first line, `{"type":"started"}`, right after the build container starts (AC-16); only then does the build become `building` with `started_at` and `function_build.started`. Time spent pulling a base image comes before that line and counts against neither the build timeout nor the queue (the try timeout covers it). Before acceptance: `sandbox.busy`, `sandbox.docker_unavailable`, `sandbox.runtime_unavailable`, `sandbox.docker_too_old`, `sandbox.base_image_unavailable`, an unreachable executor and the per project running cap retry after 20 seconds with the build still `queued`; `sandbox.build_exists` retries after 20 seconds (the executor removes a dead try's container when that call ends) and, from the third time, first deletes any image for the build. Once a waiting build has waited `Functions:Builds:QueueTimeout` (30 minutes) since it was created, or the job reaches its last attempt, it fails with `queue_timeout` when the executor was reachable but busy, else `executor_unavailable`. `sandbox.source_invalid` fails it with `source_invalid`, `sandbox.source_too_large` with `source_too_large`, `sandbox.base_image_not_allowed` with `runtime_unavailable`, `sandbox.limit_out_of_range` with `internal` and a `system` line naming the setting, any other problem with `internal`, and a missing source file with `source_missing`. The executor's result maps to `succeeded` (with `image_id` and `base_image_id`) or `failed` with its `reason` (`exit_code` with `exit_code`, `timeout`, `out_of_memory`, `disk_limit`, `start_failed`; any other reason is `internal`). A job try that finds its build already `building` (an earlier try died after acceptance) fails it with `interrupted`; a try stopped by shutdown does the same at once, within 5 seconds. Every status write takes the build row lock and is conditional on the status it leaves, so a cancel or delete wins. Every final state other than `succeeded` (failed, canceled, interrupted, trimmed, deleted with its function or project) enqueues `functions.delete_images` for the build, to run no sooner than 30 seconds later, so an image committed by a try that lost a race is still removed (the executor's image delete answers `204` when there is nothing). The source file is deleted once the build is final. The job never sends the executor anything but the build spec and the stored tar.
- **AC-8** (live logs): the job keeps every log line the executor sends, in order, in `functions.build_logs` (`seq` from 1), written in batches at least every 250 milliseconds or 500 lines; each batch takes the build row lock, inserts only while the build is still active, advances `log_lines` and `log_bytes`, and commits before the job wakes waiting readers in its process. A batch the database refuses stores nothing, and its lines go out with the next batch (amended 2026-12-31). The job's last batch and the build's final status commit in one transaction, and the cancel endpoint writes its `build canceled` line in the cancel's own transaction under the same lock, so no line ever appears after a reader saw `done`. A stored line keeps its stream (`stdout`, `stderr`, `system`) and its text, with each NUL and each lone UTF-16 surrogate replaced by U+FFFD, then cut to at most 16,384 UTF-8 bytes on a character boundary; nothing else changes (control characters and terminal colour codes stay: the console escapes them). `log_bytes` counts each stored line's UTF-8 bytes plus one. When the next line would pass `Functions:Builds:MaxLogBytes` (default 5 MiB, the executor's own default) the job stores one `system` line `log truncated`, sets `log_truncated` and keeps no more; when the executor's own `log truncated` line arrives first, the job stores it as that one line and sets `log_truncated` the same way. Orvano adds its own `system` lines for what only it knows: `build canceled`, `build interrupted`, `queue timeout`, `executor unavailable`, and the setting named by a refusal. `GET /v1/functions/{function}/builds/{build}/logs` takes `after` (a `seq`, default 0), `limit` (1 to 1,000, default 500) and `wait` (0 to 25 seconds, default 0) and answers `BuildLogPage`: `lines` (`seq`, `stream`, `text`, `at`; at most `limit` lines and, past the first line, at most 1 MiB of text), `next_after` (the last `seq` returned, or `after` when none), `done` (true when the build is final and no line lies past `next_after`, read in one snapshot) and `truncated`. With `wait` above 0, a request that finds no line past `after` on an active build waits, holding no connection or transaction, until a batch arrives (an in process signal per build, its entry removed when its last waiter leaves, with a database check every second because a later version may run the job on another process) or the wait ends, then answers what it has. At most `Functions:Builds:MaxLogWaitersPerProject` (default 20) requests of one project wait at once; past that a request answers at once as if `wait` were 0. A line the executor sends is readable within 1 second on the same process.
- **AC-9** (builds: read, cancel, delete): `GET /v1/functions/{function}/builds` lists the function's builds newest first (paged by `created_at` then `id`); `GET .../builds/{build}` reads one (`404` `function_build.not_found`, also for a build of another function). `Build` carries `id` (`bld_`), `function` (the name), `runtime`, `base_image`, `base_image_id`, `status` (`queued`, `building`, `succeeded`, `failed`, `canceled`), `failure` (`reason`, `exit_code`, or null), `source_bytes`, `source_sha256`, `log_lines`, `log_truncated`, `created_at`, `started_at`, `finished_at` and `duration_ms` (`finished_at` minus `started_at` when both are set, else null). `POST .../builds/{build}/cancel` turns a `queued` or `building` build `canceled` with `function_build.canceled` at once, and the job stops the executor call within 1 second (the executor kills and removes the build container when its caller goes); a final build answers `409` `function_build.finished`. A dry run of a cancel or a delete answers what it would do and changes, stops and enqueues nothing. `DELETE .../builds/{build}` removes a final build, its log and source, queues its image's removal (spared only for a `succeeded` build's image while feature 56 keeps it deployed) and writes `function_build.deleted`; an active build answers `409` `function_build.active`.
- **AC-10** (limits): every build runs inside spec 0053's build sandbox with the limits of AC-7 (memory, CPU share, timeout), its pids limit, `/tmp` size, disk limit (`Executor:Builds:MaxDiskMb`) and log cap; a build past one of them fails with `out_of_memory`, `timeout` or `disk_limit`, a fork bomb stops at the pids limit, and the next build of any project still runs. `Functions:Builds:Timeout` and `MemoryMb` may not exceed the executor's `Builds:MaxTimeout` and `Builds:MaxMemoryMb` defaults (30 minutes, 4096); a higher value fails startup naming the setting, and a lower executor maximum fails each build with `internal` and a `system` line naming the setting.
- **AC-11** (isolation and secrets): a build gets no secret: the build spec carries no environment, so the build container's variables are exactly spec 0053's build set plus the runtime image's own, and the committed image's configuration carries nothing else. No build log, committed image (configuration, labels, history or files outside `/workspace`) or stored source holds the executor token, the master key, a database password, an API key or any `orvano` setting; a test plants each where a hostile build would look (`env`, `/proc/*/environ`, the network, the image's own files) and searches the log and the image. No build log line or source byte reaches `orvano`'s or the executor's own logs. There is no build cache shared across builds: each build starts from the clean runtime image, its package caches live under `/workspace/.orvano/cache` or `/tmp` and never reach the image, and a build of project B finds no file, cache, image or container of project A's earlier build (tests). A build's base image comes only from the runtime catalog, never from a request, so no project can build on another's image.
- **AC-12** (version pinning): a function keeps its `runtime` until a `PATCH` changes it. Each build records its `runtime`, the exact `base_image` reference and the executor's `base_image_id` (the `sha256:` ID of the base it actually used, a new field on spec 0053's result line). An Orvano upgrade changes the reference only for builds made after it; an image already built is never rebuilt or changed. A built function reports the pinned major: Node `process.version` starts `v22.` (and is 22.21 or later), Dart `Platform.version` starts `3.`, .NET `Environment.Version.Major` is 10 (tests).
- **AC-13** (cleanup and retention): when a build succeeds, the function's succeeded builds past the newest `Functions:Builds:KeepSucceeded` (default 10) are deleted with their logs, and their images queued for removal (feature 56 will spare deployed builds). The daily `functions.builds.trim` deletes failed and canceled builds older than `Functions:Builds:KeepFinished` (default 30 days), fails with `interrupted` (and `function_build.failed`, and its image's removal) any build still active `Timeout` plus `QueueTimeout` plus 1 hour after it was created, and removes source files with no active build older than 1 day. `functions.delete_images` removes images through `IExecutorClient.DeleteImageAsync` (204 when already gone) and retries while the executor is away. When `project.deleted` arrives, the `functions_projects` consumer enqueues `functions.forget_project`, which deletes the project's functions, builds and logs, removes `<SourcePath>/projects/<project id>/` and calls `ForgetProjectAsync`, so the executor removes every container, image and network of the project.
- **AC-14** (events, audit and named exceptions): events (each with its audit row in the same transaction, same `action` and `occurred_at`): `function.created`, `function.updated`, `function.deleted` (resource `function`; payload `function_id`, `name`, `runtime`, and on delete `builds_deleted` and `builds_active`, the counts it removed; the audit `diff` is the function's `name` and `runtime` before and after, through `AuditDiff`), `function_build.created`, `function_build.started`, `function_build.succeeded`, `function_build.failed`, `function_build.canceled` and `function_build.deleted` (resource `function_build`; payload `build_id`, `function_id`, `function` (the name), `runtime`, `base_image`, `status`, and when final `failure_reason`, `exit_code` and `duration_ms`; never `image_id`, the source or a log line; the audit `diff` is `status` before and after). Writes that carry no event, added to the root `AGENTS.md` list: the build log lines (`functions.build_logs`, written by the build job and the cancel, deleted with their build) with the build's log counters, the source files on disk, the builds and logs removed with their function (covered by `function.deleted`) or project (covered by `project.deleted`), and the trims (`KeepSucceeded`, `KeepFinished`, orphan sources); the job's image removals change no row.
- **AC-15** (surfaces): every endpoint is on the `management` surface with `.RequiresProject()` (the runtimes list too, so the image it names is the one this project's builds use): reads `.RequiresRole(Viewer)` and changes `.RequiresRole(Developer)`. Agents: `.AllowsAgents(FunctionsRead)` on the runtimes list, the function and build reads and the log read; `.AllowsAgents(FunctionsWrite)` on function create and update, build create and cancel; no agent mark on the two deletes. MCP tools: `list_function_runtimes`, `list_functions`, `create_function`, `list_function_builds`, `get_function_build_logs`. The contract and the generated SDKs (the management targets) are regenerated. The CLI gains `orvano functions create <name> --runtime <id> [--dir <path>] [--no-template]` (writes the starter into an empty or new folder, default `./<name>`, after the server call succeeds), `functions list`, `functions delete <name>`, `functions build <name> [--dir <path>] [--no-wait]` (zips the folder without `.git`, `.orvano` and the runtime's own outputs: `node_modules` for `node22`, `.dart_tool` and `build` for `dart3`, `bin` and `obj` for `dotnet10`; skips symbolic links with a warning; uploads; follows the log to the end; exit `0` when it succeeded, `1` when it failed or was canceled; with `--no-wait` exit `0` once the build is queued and print its ID) and `functions builds list <name>`, `functions builds logs <name> <build> [--follow]` and `functions builds cancel <name> <build>`, each following spec 0031's rules (`--json`, `--dry-run`, exit classes). An agent token works for every command but `delete`.
- **AC-16** (executor changes): the build stream's first line is now `{"type":"started"}`, written and flushed right after the build container starts (before any log line), so the caller knows the build was accepted; a build that fails to start sends no `started` line, only its result. Spec 0053's build result line gains `base_image_id`. `IExecutorClient.BuildAsync` gains an `onStarted` callback and keeps reading with no overall timeout (`ResponseHeadersRead`, the client's `Timeout` infinite). A failed pull of a missing base image answers `503` `sandbox.base_image_unavailable` (retryable) instead of an error, and logs the reference. `Builds:BaseImages` defaults as in AC-1 through the new `Builds:RuntimeRegistry`. Nothing else in the wall changes: no new Docker route, no new container field, no new egress host (`BuildHosts` keeps spec 0053's registries; a dependency fetched from elsewhere, such as GitHub release downloads of native addons, fails unless the operator adds its host, and the slim and SDK bases carry no C compiler; the docs page says so).
- **AC-17** (deploy, AppHost, release): Compose gains the volume `orvano-functions` on `orvano` at `/var/lib/orvano/functions` (made in `deploy/orvano.Dockerfile` owned by uid 1654, mode 700) and passes `ORVANO_RUNTIME_REGISTRY` to `orvano` and the executor and `ORVANO_FUNCTIONS_PATH` to `orvano`; `.env.example` lists both commented out. `deploy/build-runtimes.sh [registry]` builds the three images locally with the repo's version tag. The AppHost sets the registry `orvano-dev` and `Functions:SourcePath` to `.orvano/functions` at the repo root. The Compose smoke test builds the `node22` image with the version tag, creates a function through Caddy with the smoke test's console session (cookie, `Orvano-Csrf`, `Origin`), uploads the Node template as a zip, follows its log to `succeeded`, and deletes the function. The release workflow builds, pushes and promotes `orvano-runtime-node22`, `-dart3` and `-dotnet10` with the same version and platforms as the other two images.
- **AC-18** (observability): the meter `Orvano.Functions` has `orvano.functions.builds` (counter, tags `runtime`, `status` and `reason` when failed), `orvano.functions.build.duration` (histogram, ms, tags `runtime`, `status`) and `orvano.functions.build.queue_wait` (histogram, ms, from created to accepted). Logs name the project, function and build IDs, the runtime, the status and the reason; never a log line's text, a source path inside the archive, or a byte of the source.
- **AC-19** (docs): the docs site gains `/docs/functions/runtimes-and-builds/` (the three runtimes and their handler contracts with each starter as a sample the tests build, the build steps per runtime, the CLI commands, live logs, the limits and every failure reason, version pinning, what a build may reach), linked in the sidebar; the sidebar test is updated; `/docs/start/function-sandbox/` names the runtime images as the default `BaseImages`; `/docs/cli/reference/` lists the new commands.

## Decision

**Chosen option**: Option B: Orvano runtime images on digest pinned upstream bases, with the shim and build script inside the image, a queued build job that stores log lines in Postgres, and long polled logs.

Each runtime is an image Orvano builds and publishes per release from `runtimes/` and `deploy/`, so the build logic lives in one script per runtime beside the code that tests it; `orvano` stores the uploaded source on its own volume, the job hands it to the executor's existing build route, and every log line lands in a table that any process can read and wait on.

**Implementation skills**: `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `dotnet-aot-compat` (`dotnet/skills`, `.claude/skills/dotnet-aot-compat/`, for the CLI)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0053, AC-5 | The build stream starts with a `started` line once the container starts; the build result line gains `base_image_id`; a failed base image pull answers `503` `sandbox.base_image_unavailable`; `Builds:BaseImages` defaults to the three runtime images through `Builds:RuntimeRegistry` instead of empty |
| Spec 0053, Follow-up | The feature 55 item is done here (runtime images, the proxy per runtime, `BaseImages`, the build queue and live logs); `project.deleted` calling `ForgetProjectAsync` moves here from feature 56, since builds make images now |
| Spec 0002, Compose | `orvano` gains the volume `orvano-functions` |
| Spec 0029, release | Three more images in the build, push and promote steps |
| `docs/design/spec.md`, Functions | Unchanged in intent; this spec names the handler contracts and the image names. Builds are kept apart from deployments: feature 56 makes a deployment from a succeeded build |

### Scope boundary with feature 56

A build turns source into an image and records it; nothing calls it yet. Feature 56 adds deployments (a succeeded build made active, with limits and secrets), `orvano functions deploy` (which reuses this spec's upload and log follow code), the zip upload in the console (61) and the rule that a deployed build is never trimmed. Feature 57 calls the image. Until then, the tests call built images through `IExecutorClient.InvokeAsync`.

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `runtimes/node22/`, `runtimes/dart3/`, `runtimes/dotnet10/` | `bin/build`, `bin/start` (POSIX `sh`), `shim/` (Node: `server.mjs`, `check.mjs`; Dart: `server.dart.template`; .NET: `OrvanoShim.csproj`, `Program.cs`), `template/` |
| `deploy/orvano-runtime-<id>.Dockerfile`, `deploy/build-runtimes.sh` | The three images and the local build script |
| `server/src/Orvano.Wire/Functions/` | `FunctionRuntimes` (the catalog), the public wire types (`Function`, `Build`, `BuildLogPage` and friends), `FunctionsJsonContext` entries for the CLI |
| `server/src/Orvano.Wire/Ids/` | `FunctionId` (`fnc`), `BuildId` (`bld`) |
| `server/src/Orvano.Wire/Sandbox/` | `SandboxBuildLine.BaseImageId`, `SandboxErrors.BaseImageUnavailable`, `SourcePaths` (the path rules shared by both source checkers) |
| `server/src/Orvano.Executor/` | `ExecutorSettings` (`Builds:RuntimeRegistry`, the `BaseImages` default), `BuildRunner` (`base_image_id`, the pull refusal), `SourceArchive` (uses `SourcePaths`) |
| `server/src/Modules/Orvano.Modules.Functions/` | `Persistence/` (`FunctionsDbContext`, the `functions` schema, `InitialFunctions`), `Functions/` (endpoints, `FunctionName`, `FunctionStore`), `Runtimes/` (the list endpoint, `RuntimeImages`), `Builds/` (endpoints, `SourcePackage` (sniff, check, unpack, rewrite), `SourceFiles` (the folder), `BuildStore`, `BuildJob`, `BuildLogWriter`, `BuildLogSignals`, `BuildLogReader`, `BuildFailure`), `Cleanup/` (`functions_projects`, `functions.forget_project`, `functions.delete_images`, `functions.builds.trim`), `FunctionsOptions`, `FunctionsErrors`, `FunctionsEvents`, `FunctionsMetrics` |
| `server/src/Orvano.Host/`, `server/src/Orvano.AppHost/` | Wiring; the AppHost registry and source path |
| `cli/Orvano.Cli/Commands/Functions/` | The commands of AC-15, `SourceZip` (the packer), the embedded templates |
| `server/tests/Orvano.UnitTests/Functions/` | `SourcePackage`, `FunctionName`, `FunctionRuntimes`, the Dockerfile pins, settings validation, failure mapping, log line cleaning |
| `server/tests/Orvano.IntegrationTests/Functions/` | The API, job, logs, cancel, delete, cleanup, events and audit against Postgres with `FakeExecutor` (a scripted `IExecutorClient`) |
| `server/tests/Orvano.Executor.Tests/` | `Runtimes/` (each template built and called on its real runtime image, versions, proxies through each runtime's HTTP stack), `HostileBuildTests` (AC-10, AC-11), `BuildCacheIsolationTests`, `BuildSecretsTests` |
| `deploy/`, `.github/workflows/release.yml`, `.github/scripts/ci-changes.sh`, `contract/`, SDKs, `website/` | AC-17, AC-19, the regenerated contract and SDKs |

### Data model

Schema `functions` (one `DbContext`, baseline `InitialFunctions`, each table behind the project wall with an index on `project_id`):

| Table | Column | Type | Rules |
|---|---|---|---|
| `functions` | `id` | `uuid` | PK (`fnc_`) |
| | `project_id` | `uuid` | required |
| | `name` | `text` | required; unique with `project_id`; check `^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$` |
| | `runtime` | `text` | required; check in (`node22`, `dart3`, `dotnet10`) |
| | `created_at`, `updated_at` | `timestamptz` | required |
| `builds` | `id` | `uuid` | PK (`bld_`) |
| | `project_id` | `uuid` | required |
| | `function_id` | `uuid` | required, FK `functions.id` on delete cascade |
| | `runtime` | `text` | required, the function's runtime when the build was made |
| | `base_image` | `text` | required, the exact reference |
| | `base_image_id` | `text` | null until the executor answers |
| | `image_id` | `text` | null; set on success (internal, never answered) |
| | `status` | `text` | required; check in (`queued`, `building`, `succeeded`, `failed`, `canceled`) |
| | `failure_reason` | `text` | null; required exactly when `failed`; check in the reasons of AC-7 and AC-13 |
| | `exit_code` | `bigint` | null; only with reason `exit_code` |
| | `source_format` | `text` | required, `zip` or `tar_gz` |
| | `source_bytes`, `source_sha256` | `bigint`, `text` | required, of the stored tar |
| | `log_lines`, `log_bytes` | `integer`, `bigint` | required, default 0 |
| | `log_truncated` | `boolean` | required, default false |
| | `created_at` | `timestamptz` | required |
| | `started_at`, `finished_at` | `timestamptz` | null; `finished_at` set exactly when final |
| `build_logs` | `build_id` | `uuid` | PK part, FK `builds.id` on delete cascade |
| | `seq` | `integer` | PK part, from 1 |
| | `project_id` | `uuid` | required |
| | `stream` | `smallint` | 1 stdout, 2 stderr, 3 system |
| | `text` | `text` | required, at most 16,384 UTF-8 bytes, no NUL |
| | `at` | `timestamptz` | required, when orvano received it |

Indexes: `builds (function_id, created_at desc, id desc)`; `builds (project_id) where status in ('queued','building')` for the active cap; `builds (status, created_at)` for the trim. Failure reasons: `exit_code`, `timeout`, `out_of_memory`, `disk_limit`, `start_failed`, `source_invalid`, `source_too_large`, `source_missing`, `runtime_unavailable`, `queue_timeout`, `executor_unavailable`, `interrupted`, `internal`.

### State transitions

A build: `queued` → `building` (the executor accepted) → `succeeded` | `failed`; `queued` → `failed` (queue timeout, source missing, source refused by the executor, interrupted by the trim) | `canceled`; `building` → `canceled` (the cancel endpoint). `succeeded`, `failed` and `canceled` are final; only a final build may be deleted. The job moves `queued` → `building` → final; the cancel endpoint moves an active build to `canceled`; the trim moves a stale active build to `failed`. Every move is a conditional update on the expected status, so the first writer wins.

### API surface

All on `management`, all with `.RequiresProject()`; the function path segment is its name.

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/function_runtimes` | GET | none | `RuntimeList` (`items`) | viewer; agent `functions.read` | none |
| `/v1/functions` | POST | `name`, `runtime` | `201` `Function` | developer; agent `functions.write` | `400`, `409` `function.name_taken`, `function.limit_reached` |
| `/v1/functions` | GET | `PageRequest` | `Page<Function>` | viewer; agent read | none |
| `/v1/functions/{function}` | GET | name | `Function` | viewer; agent read | `404` `function.not_found` |
| `/v1/functions/{function}` | PATCH | `runtime` | `Function` | developer; agent write | `400`, `404` |
| `/v1/functions/{function}` | DELETE | name | `204` | developer | `404` |
| `/v1/functions/{function}/builds` | POST | multipart `source` | `201` `Build` | developer; agent write | `404`, `409` `function_build.limit_reached`, `413` `function_build.source_too_large`, `422` `function_build.source_invalid` |
| `/v1/functions/{function}/builds` | GET | `PageRequest` | `Page<Build>` | viewer; agent read | `404` |
| `/v1/functions/{function}/builds/{build}` | GET | IDs | `Build` | viewer; agent read | `404` `function.not_found`, `function_build.not_found` |
| `/v1/functions/{function}/builds/{build}/logs` | GET | `after`, `limit`, `wait` | `BuildLogPage` | viewer; agent read | `404` |
| `/v1/functions/{function}/builds/{build}/cancel` | POST | IDs | `Build` | developer; agent write | `404`, `409` `function_build.finished` |
| `/v1/functions/{function}/builds/{build}` | DELETE | IDs | `204` | developer | `404`, `409` `function_build.active` |

Operation names: `function_runtime.list`, `function.create`, `function.list`, `function.get`, `function.update`, `function.delete`, `function_build.create`, `function_build.list`, `function_build.get`, `function_build.logs`, `function_build.cancel`, `function_build.delete`. Every change supports `Idempotency-Key` and `Orvano-Dry-Run` (a dry run of a build cancel or delete answers what it would do and stops nothing). Lists use `PageRequest`: functions ordered by `name` then `id`, builds by `created_at` descending then `id` descending. The log read is the only long poll; it holds no transaction while it waits.

### Value sourcing

| Action | Value produced / displayed | Source |
|---|---|---|
| Any | Project | `ITenantContext` (from `Orvano-Project` or the agent token) |
| Create function | `id`, `created_at` | A new `FunctionId`; the clock read once for the row, event and audit row |
| Create function | Name and runtime rules | `FunctionName` regex; `FunctionRuntimes` IDs |
| Read function | `latest_build` | The newest `builds` row of the function by `created_at`, `id` (a lateral join in the same query); null when none |
| Create function | Uniqueness, cap | The unique index on (`project_id`, `name`); the count under `orvano.functions:<project>` |
| List functions, builds | Order and cursor | `name`, `id`; `created_at` desc, `id` desc (keyset on those) |
| List runtimes | `image` | `RuntimeImages.Reference(id)`: `Functions:Runtimes:Registry`, `orvano-runtime-<id>`, the binary's version |
| List runtimes | `version`, `name`, `language` | `FunctionRuntimes` |
| Start build | Format | The first bytes of the part |
| Start build | `source_bytes`, `source_sha256` | Counted and hashed while the tar is written |
| Start build | `runtime`, `base_image` | The function's `runtime` now; `RuntimeImages.Reference(runtime)` now |
| Start build | Active count | `count(*)` of the project's `queued` and `building` builds, under the project's advisory lock `orvano.function_builds:<project>` |
| Build job | Commands | `FunctionRuntimes` entry of the build's recorded `runtime` |
| Build job | Limits | `Functions:Builds:MemoryMb`, `Cpus`, `Timeout` |
| Build job | Accepted | The executor's `started` line |
| Build job | Running cap | The project's `building` count under `orvano.function_builds:<project>` |
| Build job | `queue_timeout` or `executor_unavailable` | Whether the last refusal before the timeout was `sandbox.busy` or the running cap (busy) or anything else |
| Build job | `started_at` | The clock when the executor's `started` line arrived |
| Build job | `image_id`, `base_image_id`, `status`, `reason`, `exit_code` | The executor's result line |
| Build job | `finished_at` | The clock when the result line arrived (or the failure was decided) |
| Build job | Queue timeout | `created_at` plus `Functions:Builds:QueueTimeout` against the clock |
| Logs | `seq` | The job's counter, the build's `log_lines` plus one, under the build row lock of its batch |
| Logs | `at` | The clock when the batch was written |
| Logs | `done` | The build's `status` is final and `seq > next_after` finds nothing, read in one snapshot |
| Logs | Waiting slots | An in memory count per project against `MaxLogWaitersPerProject` |
| Dry run build | `id`, `created_at` | A fresh `BuildId` and the request's clock, not stored |
| Build | `duration_ms` | `finished_at` minus `started_at` at read time, null unless both are set |
| Cancel | The job's stop | The job reads its build's status each batch and at least every second |
| Trim | Stale active cutoff | `created_at` plus `Timeout` plus `QueueTimeout` plus 1 hour |
| CLI build | Excluded folders | The function's `runtime` from `function.get` |
| CLI create | Template files | The embedded `runtimes/<id>/template/` |

### Key invariants

- A build's base image is always the catalog reference recorded at create time; no request field names an image.
- A build never receives an environment variable from `orvano`; the build spec has no env field, and nothing adds one.
- Only the build job moves a build to `building`, and only after the executor accepted it; every status write is conditional on the status it leaves.
- A build is `succeeded` only with an `image_id`; a deleted build or function always queues its image's removal.
- Log lines of a build are contiguous from 1 and never change once written; `log_bytes` never passes `MaxLogBytes` plus the one truncation line.
- Source files live only under `<SourcePath>/projects/<project id>/`, named by the build ID alone; no path from the archive ever names a file on `orvano`'s disk (the archive is read as a stream and written as a new tar).
- Every endpoint reads and writes only rows of the caller's project (the wall and the project ID in every query); a build is found only through its function.

### Security model

- Who: members by role (viewer reads, developer changes and deletes); agent tokens by scope, never deletes; no key, user or guest reaches any of it (management surface).
- Untrusted input: the archive (sniffed, size counted before and after unpacking, every entry checked, written as a fresh tar, decompression bounded so a zip or gzip bomb stops at `MaxSourceMb`), the build's own output (log lines are data: stored as text, never parsed, never logged by `orvano`, never a Docker or SQL input; a line that looks like a result line is just text inside the executor's JSON), and the built image (only the executor runs it).
- Tenant separation: per project rows behind the wall, per project source folders, per project images and networks in the executor (spec 0053), no shared build cache, base images only from the catalog.
- Secrets: the build container gets none (AC-11). Feature 56 gives secrets to runs, never to builds; changing that needs a spec.
- Residual: a build may rewrite the shim copy it made in `/workspace` (Dart, .NET), changing only its own function. A build's own dependencies run with build egress (the package registries); a malicious package can do anything the project's own build may do, inside the sandbox. A runtime image is pulled from the registry the operator names; a hostile registry is a hostile runtime. The executor's residual risks of spec 0053 stand.

### Configuration required

`orvano` (`Functions:`, `FunctionsOptions`, `ValidateOnStart`, exit 1 naming the setting):

| Setting | Default | Purpose |
|---|---|---|
| `SourcePath` (`ORVANO_FUNCTIONS_PATH`) | `/var/lib/orvano/functions` | Absolute folder for uploaded sources between upload and build; startup makes `projects/` and `tmp/` and stops when a probe file cannot be written |
| `MaxPerProject` | `100` | Functions per project, 1 to 10,000 |
| `Runtimes:Registry` (`ORVANO_RUNTIME_REGISTRY`) | `ghcr.io/orvanohq` | Where the runtime images come from |
| `Builds:MaxUploadMb`, `Builds:MaxSourceMb`, `Builds:MaxSourceEntries` | `100`, `256`, `50000` | Upload and unpacked caps (1 to 1,024, 1 to 4,096 and at least `MaxUploadMb`, 1 to 1,000,000); `MaxSourceMb` must not exceed the executor's `Builds:MaxSourceMb` (the docs say so; the executor's `413` names it) |
| `Builds:MaxActivePerProject` | `5` | Queued plus building builds per project, 1 to 100 |
| `Builds:MemoryMb`, `Builds:Cpus`, `Builds:Timeout` | `2048`, `1`, `00:10:00` | Limits sent with every build (64 to 4,096, 0.1 to 4, 1 minute to 30 minutes) |
| `Builds:QueueTimeout` | `00:30:00` | How long a build may wait for the executor, 1 minute to 24 hours |
| `Builds:MaxLogBytes` | `5242880` | Stored log per build, 64 KiB to 50 MiB |
| `Builds:MaxLogWaitersPerProject` | `20` | Log reads of one project waiting at once, 1 to 1,000 |
| `Builds:KeepSucceeded`, `Builds:KeepFinished` | `10`, `30.00:00:00` | Retention (1 to 1,000; 1 to 365 days) |

Executor: `Builds:RuntimeRegistry` (`ORVANO_RUNTIME_REGISTRY`, default `ghcr.io/orvanohq`), and `Builds:BaseImages` now defaults to the three runtime images. Compose gives `orvano` the volume `orvano-functions`. Test hosts use a fresh temporary `SourcePath` per factory.

### Observability

AC-18's meter and log rules. The build log itself is tenant data, readable only through the API.

### Critical test scenarios

- Happy path per runtime: build each starter on its real runtime image through the executor, see its log stream, call it cold and warm, read its pinned version, verifies **AC-2**, **AC-3**, **AC-4**, **AC-12**.
- API happy path: create a function, upload the Node starter as a zip and as a tar.gz, follow the log with `wait` while the fake executor sends lines, see `succeeded`, the events and audit rows, verifies **AC-5**, **AC-6**, **AC-7**, **AC-8**, **AC-9**, **AC-14**.
- Hostile archives: zip slip, absolute paths, backslashes and control characters, symlink escapes, an entry under a symlink, hard links, devices, sparse entries, duplicate paths, a file and folder clash, too many entries, encrypted and deflate64 zip entries, a zip bomb with lying sizes, a gzip bomb, data after the tar end, two parts, a wrong format with a lying content type, each `422` or `413` with nothing written and no temporary file left; `__MACOSX/` dropped and a single top folder stripped, verifies **AC-6**.
- Hostile builds: a `postinstall` that tries Postgres, `orvano`, the executor's HTTP port, the Docker proxy and a host off the build allowlist (all fail, the build may still succeed); a script that floods the log (truncated at the cap, `log truncated`); one that prints a fake result line and NUL bytes (stored as text); a fork bomb; memory past the limit; a sleep past the timeout; a disk filler; a background process left behind; each ends as the AC says and the next build runs, verifies **AC-10**, **AC-11**, **AC-8**.
- Secrets: a build dumps its environment, `/proc/*/environ`, and searches the file system; neither the log nor the committed image holds the planted token, master key, database password or API key; `orvano`'s and the executor's logs hold no planted log line, verifies **AC-11**, **AC-18**.
- Cache isolation: project A's build writes markers into `/tmp`, `$HOME`, the npm, pub and NuGet caches and `/workspace`; project B's build on the same runtime finds none, and B cannot name A's image, verifies **AC-11**.
- Failures: executor busy then free (stays `queued`, then builds), a project's second build waiting for its first, `queue_timeout` against `executor_unavailable`, the last attempt failing the build, log text with surrogates and NUL past 16 KiB, the executor's own `log truncated` stored once, a cancel racing the final batch (no line after `done`), an image committed by a try that lost the race removed by `functions.delete_images`, executor away past the queue timeout (`executor_unavailable`), source missing, `build_exists`, a job try that dies after acceptance (`interrupted`), cancel while queued and while building (container gone within seconds, status stays `canceled`), delete function mid build (image removed), verifies **AC-7**, **AC-9**, **AC-13**.
- Limits and caps: the active build cap, the function cap, a timeout setting above the executor's, verifies **AC-5**, **AC-6**, **AC-10**.
- Access: a viewer cannot create, cancel or delete (`403`); an agent can create and build but not delete; another project's function is `404`; a key or user caller is refused, verifies **AC-15**.
- Retention and purge: `KeepSucceeded` trims the oldest with image removal; the daily trim; `project.deleted` empties rows, the source folder and the executor's objects, verifies **AC-13**.
- CLI: `functions create` writes the starter, `functions build` zips with the right exclusions, follows the log and exits by the result, `--json` and `--dry-run`, verifies **AC-15**.
- Smoke: Compose builds and runs a Node function build through Caddy, verifies **AC-17**.

## Build plan

Tracer bullet: one Node function built end to end through every layer first, then each runtime, each wall and each surface thickened.

1. Wire: `FunctionRuntimes`, `FunctionId`, `BuildId`, the public wire types, `SourcePaths`, `SandboxBuildLine.BaseImageId`, `SandboxErrors.BaseImageUnavailable`, satisfies **AC-1**, **AC-16**
2. The Node runtime image (`deploy/orvano-runtime-node22.Dockerfile`, `runtimes/node22/` bin, shim and template), `deploy/build-runtimes.sh`, and an executor test that builds the template and calls it, satisfies **AC-2**, **AC-3**, **AC-4**
3. Executor changes: `RuntimeRegistry` and the `BaseImages` default, `base_image_id`, the pull refusal, `SourceArchive` on `SourcePaths`; tests, satisfies **AC-16**, **AC-1**
4. The Functions module tracer: `FunctionsOptions`, the `functions` schema and `InitialFunctions`, function create and get, `SourcePackage` and `SourceFiles`, build create, `functions.run_build` with `BuildLogWriter`, the build get and the log read (no wait yet); events and audit; integration test with `FakeExecutor`, satisfies **AC-5**, **AC-6**, **AC-7**, **AC-8**, **AC-14**
5. Thicken the API: function list, update, delete; build list, cancel, delete; the caps; the long poll with `BuildLogSignals`; the runtimes list; every failure mapping and the interrupted path; tests, satisfies **AC-5**, **AC-7**, **AC-8**, **AC-9**, **AC-10**
6. The Dart and .NET runtime images, shims and templates, with the per runtime executor tests (versions, proxy through each HTTP stack), satisfies **AC-2**, **AC-3**, **AC-4**, **AC-12**
7. Cleanup: `KeepSucceeded`, `functions.delete_images`, `functions.builds.trim`, the `functions_projects` consumer and `functions.forget_project`; tests, satisfies **AC-13**
8. Security suites: hostile archives (unit and integration), hostile builds, secrets, cache isolation, the log scans, satisfies **AC-6**, **AC-10**, **AC-11**, **AC-18**
9. Surfaces: marks and MCP tools, contract export and `ContractCases`, SDK regeneration, the CLI commands with `SourceZip` and the embedded templates, satisfies **AC-15**
10. Deploy: Compose volume and variables, `orvano.Dockerfile` folder, `.env.example`, AppHost, smoke test step, release workflow and `ci-changes.sh`, satisfies **AC-17**
11. `FunctionsMetrics` and the log rules, satisfies **AC-18**
12. Docs page, sandbox page and CLI reference updates, sidebar test, satisfies **AC-19**

## Consequences

**Positive**:
- Every function builds the same way: one script per runtime inside the image, run by the wall spec 0053 already proved; `orvano` never runs tenant code.
- Logs are durable and live at once: the console, the CLI, an agent and a later reader all read the same rows, on any process, with no streaming protocol in the contract.
- Version pinning is real: a build records the exact base it used, and upgrading Orvano changes only new builds.
- Deployments (56), triggers (57, 58) and the console (61) start from a finished build record.

**Negative / tradeoffs**:
- Three more images to build, publish and keep patched every release, and their upstream digests need regular bumps.
- No build cache: every build downloads its dependencies again, so builds with many packages are slower and lean on the registries.
- A run image is the build container committed on a full SDK image (the .NET SDK, the Dart SDK), so images are large; base layers are shared, but a host keeps one SDK per runtime version.
- The Dart and .NET handler contracts are Orvano's own conventions (a `handle` function, a `Function.HandleAsync`), which users must learn; the templates and docs carry them.
- Log lines cost Postgres writes (up to 5 MiB per build) until the build is trimmed.
- A new volume for self hosters to back up (or not: it holds only sources waiting to build).

**Neutral**:
- Contributors run `deploy/build-runtimes.sh orvano-dev` once before building functions through the AppHost.
- The first build of each runtime on a fresh host pulls its image, which can take minutes; later builds start at once.

## Follow-up

- [x] Feature 56: `orvano functions deploy` on this upload and log code, deployments from succeeded builds, a deployed build never trimmed, secrets for runs only, and the MCP `deploy_function` tool with inline files (an agent cannot send a zip through MCP today) (done in feature 56, [spec 0060](../0060-function-deployments-secrets/index.md))
- [ ] Feature 61: the console's build list and live log view on `function_build.logs`, escaping control characters
- [ ] A per project build cache (a dependency layer kept per function and checked for isolation) once build times are measured
- [ ] An ignore file (`.orvanoignore`) for `functions build`
- [ ] Bump the upstream digests on a schedule (a CI check that names stale digests)
- [ ] Pre pull the runtime images when the executor starts, so the first build is fast

## Amendments

- 2026-12-11, during the build: the function's wire type is `FunctionInfo`, not `FunctionBody`. The SDK generator names a model after its schema, and `Function` would clash with the language's own type in TypeScript and Dart.
- 2026-12-11, during the build: .NET's `TarReader` refuses a GNU sparse entry itself, before `SourcePackage` sees it; that refusal answers `422` `function_build.source_invalid` like every other entry rule (AC-6), never a `500`.
- 2026-12-11, during the build: the docs page lives at `/docs/functions/runtimes-and-builds/` in a new Functions sidebar group after Realtime, and shows each starter file from `runtimes/<id>/template/` through a `<Starter>` component, so the page, the CLI and the executor tests share one copy.
- 2026-12-11, during the build: an unknown `runtime` answers `400` `request.validation_failed`, the platform's validation code; the spec first wrote `validation.failed`.
- 2026-12-12, after CI: the executor writes a build's `result` line only after it removed the build container (and released its address), so a caller that acts on the result never finds the container or anything the build left running in it. Found by `FunctionBuildSecurityTests` on CI, where the hostile build's container was still listed right after its result.
