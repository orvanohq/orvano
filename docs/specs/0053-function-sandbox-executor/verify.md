# Verify: Function sandbox and executor · spec 0053

These steps prove the sandbox against real Docker: a real executor container, the real socket proxy started with the flags from `deploy/compose.yaml`, Postgres, and a probe function built and run through the executor. There is no console screen in this feature, so every step is a command. You need Docker running. On a Mac with Docker Desktop the suites run as they are; the gVisor run needs Linux.

## Commands

- [x] `dotnet build Orvano.slnx` → builds with no warnings → AC-12
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-namespace "Orvano.Executor.Tests.Unit"` → all pass (policy, archive, egress rules, run pool, input rules, settings, engine version) → AC-3, AC-4, AC-5, AC-6, AC-7, AC-12
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*TracerBulletTests"` → one build, a cold then a warm run with the same `sandbox_id`, one allowed egress call → AC-5, AC-6, AC-7, AC-12
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*SocketProxyTests"` → only the executor's name gets answers; every listed refusal (other names, `..`, `%2e`, `%2f`, `//`, exec, build, volumes, swarm, plugins, bind mounts) answers `403`; the recorded gaps (privileged create, volume mount, `/commit` of another container) still pass → AC-1
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*RuntimeTests"` → an unknown runtime shows `available: false` and builds and runs answer `503` `sandbox.runtime_unavailable`; the executor exits `1` with the Docker socket in its file system, with a non `http` Docker URL, or with a short token, naming the setting and never printing the token → AC-1, AC-2, AC-10, AC-12
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*RunTests"` → token `401`, status passthrough, hop by hop headers removed, `Host: sandbox`, every failure outcome (`crashed`, `timeout`, `out_of_memory`, `start_failed`, `response_too_large`), `busy`, bad bodies `400`, `413`, another project's image and a base image `404` → AC-2, AC-6
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*BuildTests"` → build outcomes, the committed image (user, workdir, empty entrypoint, no build env left), the workspace owned by `10001` with no setuid bit, log cut and truncation, bad base image and source, `build_exists`, build egress allowed and denied → AC-4, AC-5, AC-7
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*IsolationTests"` → the project network is internal with no host address and the executor at `.2`; Postgres, the host, every gateway, the proxy, `orvano`, the executor's port, metadata, another project and a public address all fail from a run while a control container reaches each live one; no name resolves; every refused egress target answers `403` with its reason; an allowed host answers through `CONNECT` and a plain request → AC-2, AC-3, AC-7, AC-8
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*EscapeTests"` → read only root, `/tmp` full at its size, fork bomb capped and the executor still answers, raw and packet sockets, `mount`, `chroot`, `unshare`, `setuid(0)` and `su` fail, uid and gid `10001`, no capabilities, `NoNewPrivs` 1, `Seccomp` 2 under `runc`, no Docker socket, `/proc` shows only the function's processes, every hardened field on a live run container → AC-4, AC-9
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*CleanupTests"` → a second executor removes its own instance's leftovers at start and leaves another instance's alone, then reaps an idle container and network and keeps the image; forgetting a project removes everything and can repeat; a purge leaves other projects warm → AC-3, AC-11
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*ConcurrencyTests"` → twenty parallel cold runs across five projects all answer, with five distinct subnets and no shared address → AC-3, AC-6
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*LogScanTests"` → no planted env value, body, header, build line or the token reaches the executor's log, and every line is JSON → AC-2, AC-14
- [x] `dotnet test --project server/tests/Orvano.Executor.Tests --no-build --filter-class "*MeterTests"` → the meter `Orvano.Executor` is exported → AC-14
- [x] `deploy/smoke-test.sh` → the Compose stack comes up; `executor status` exits `0` with Docker reachable, supported and the runtime available; the control API without the token answers `401`; only `docker-socket-proxy` mounts the socket, read only; the proxy answers no one but the executor; the executor is non root, read only and has no shell → AC-1, AC-2, AC-12, AC-13
- [x] `pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` → the `/docs/start/function-sandbox/` page builds and the sidebar lists Function sandbox after Check your server → AC-15
- [x] `dotnet run --project server/src/Orvano.AppHost` → the `docker-socket-proxy` and `orvano-executor` containers start, the executor turns healthy and its log shows Docker answering through the proxy and the startup cleanup of instance `dev` → AC-13
- [ ] On Linux with gVisor: `ORVANO_TEST_SANDBOX_RUNTIME=runsc dotnet test --project server/tests/Orvano.Executor.Tests --no-build -- --filter-class "Orvano.Executor.Tests.IsolationTests" --filter-class "Orvano.Executor.Tests.EscapeTests"` → the same probes fail under `runsc` (CI job "Sandbox tests on gVisor") → AC-10

## Acceptance criteria coverage

- AC-1 · socket proxy: SocketProxyTests, RuntimeTests (socket and URL refusals), smoke test
- AC-2 · executor access: RunTests (token), IsolationTests (control API from a project network), RuntimeTests (short token), LogScanTests (token never logged), smoke test
- AC-3 · project networks: IsolationTests (network shape), ConcurrencyTests, CleanupTests, unit subnet pool tests
- AC-4 · run container hardening: unit SandboxPolicyTests, EscapeTests (live run container), BuildTests (live build container)
- AC-5 · build sandbox: BuildTests, unit SourceArchiveTests, TracerBulletTests
- AC-6 · runs and warm reuse: RunTests, unit RunPoolTests and InvocationRulesTests, ConcurrencyTests
- AC-7 · egress proxy: IsolationTests, BuildTests (build egress), unit EgressRuleTests
- AC-8 · isolation: IsolationTests
- AC-9 · escapes: EscapeTests, RunTests (out of memory, timeout)
- AC-10 · gVisor: RuntimeTests (unknown runtime), the "Sandbox tests on gVisor" CI job
- AC-11 · cleanup: CleanupTests
- AC-12 · status and settings: RuntimeTests, unit SettingsTests and EngineVersionTests, smoke test (`executor status`)
- AC-13 · Compose, AppHost, images: smoke test, `deploy/compose.yaml`, `.env.example`, the AppHost
- AC-14 · observability: LogScanTests, MeterTests
- AC-15 · docs: the docs build and its Playwright suite
