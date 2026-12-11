# 0053. Function sandbox and executor: hardened containers on a per project internal network, Docker only through a path filtered socket proxy, one egress proxy with an allowlist, warm reuse and optional gVisor

**Date**: 2026-12-11
**Status**: In Progress

## Summary

This spec builds the wall around code that Orvano did not write: every function build and every function run happens in its own Docker container that the `orvano-executor` creates, with CPU, memory and process limits, a read only root filesystem (runs), no Linux capabilities, and a network of its own per project that has no route to Postgres, `orvano`, the Docker socket, the host or the internet. The only way out is the executor's own egress proxy (a small forwarding server that checks each destination against an allowlist and refuses every private address), and the executor reaches Docker only through a socket proxy that allows a fixed list of API paths. Warm containers are reused between calls, and gVisor (`runsc`, a kernel in user space that stands between the code and the host kernel) can be turned on with one setting. For building, this means a Docker client and a control API in the executor, the socket proxy and two new networks in Compose, a shared token between `orvano` and the executor, a new `Orvano.Modules.Functions` module with the executor client, and an isolation test suite that runs real containers and proves each wall with a positive control.

## Requirements

**User stories**:
- As a self hoster, I want code that my users deploy to be unable to reach my database, my host or my other projects, so that running functions never hands over my server.
- As a self hoster, I want to turn on gVisor with one setting when my host has it, so that a kernel bug is not enough to escape.
- As a self hoster, I want to choose which internet hosts functions may call, so that I can stop a function from sending data where it should not.
- As an app developer, I want my function's second call to skip the start up, so that calls stay fast.
- As a contributor building runtimes (55), deployments (56), HTTP triggers (57), event triggers (58), logs (59) and sites (M8), I want one build call and one invoke call with the limits as inputs, so that each feature plugs into the same wall instead of making its own.

**Acceptance criteria**:
- **AC-1** (socket proxy): Compose gains the service `docker-socket-proxy` (image `wollomatic/socket-proxy:1.14.0`), the only service that mounts `/var/run/docker.sock`, read only. It runs with `user: "0:0"`, `read_only: true`, `cap_drop: [ALL]` and `no-new-privileges`, listens on `0.0.0.0:2375`, accepts connections only from `orvano-executor` (`-allowfrom`), refuses every bind mount (`-allowbindmountfrom` set to `/orvano-no-bind-mounts`, a folder that never exists), and allows exactly the method and path patterns in *Socket proxy allowlist* below; every other request answers `403` from the proxy. The proxy matches the path only, never the query (checked against 1.14.0). It sits on a new network `docker` (`internal: true`) whose only other member is the executor. The executor's `Executor:Docker:Url` must be an absolute `http` or `https` address: a `unix:` address, a path or anything else fails startup with exit code 1 naming the setting, and the executor also refuses to start when `/var/run/docker.sock` exists in its own filesystem, so the raw socket can never reach it. A test starts the proxy with the flag list read from `deploy/compose.yaml` and shows each allowed route answers and each of these is refused: inspecting, archiving into or killing a container whose name lacks the `orvano-sb-` prefix; a path with `..`, `%2e`, `%2f` or `//` in it; `exec`, `build`, any volume, swarm or plugin route; a container create with a `Binds` or `Mounts` bind. It also records, as the residual risk says, that a `volume` mount, a privileged create and a `/commit` naming another container in its query pass the proxy.
- **AC-2** (executor access): On the executor's HTTP port, every request whose local or remote address (IPv4 mapped IPv6 normalised to IPv4) lies inside `Executor:Sandbox:SubnetPool` answers `403` `sandbox.forbidden`, `/healthz` included, so code in a sandbox reaches no route of the executor's HTTP port at all. Every route under `/v1/sandbox/` also needs `Authorization: Bearer <Executor:Token>`, compared in fixed time; a missing or wrong token answers `401` `sandbox.unauthorized`. `/healthz` answers others with `{"status":"ok"}` only. The egress port (3128) serves only connections whose local address lies in the pool (AC-7). `Executor:Token` is required in both `orvano` and the executor, at least 32 characters, validated at startup (`ValidateOnStart`, exit code 1 naming the setting); Compose passes `ORVANO_EXECUTOR_TOKEN` to both (`${ORVANO_EXECUTOR_TOKEN:?ORVANO_EXECUTOR_TOKEN is required}`); no log line holds it.
- **AC-3** (project networks): Each project with a live sandbox container has exactly one Docker network `orvano-sb-<instance>-n-<project id>`: driver `bridge`, `Internal: true`, `EnableIPv6: false`, options `com.docker.network.bridge.inhibit_ipv4=true` (the host gets no address on it) and `com.docker.network.bridge.enable_icc=true`, labels `orvano.sandbox=network`, `orvano.instance` and `orvano.project`, and a subnet of `Executor:Sandbox:SubnetPrefix` (default `/24`) from `Executor:Sandbox:SubnetPool` (default `10.213.0.0/16`) that overlaps no existing Docker network. The executor assigns every address itself: it joins at the subnet's second host address (`.2`) right after creating the network and before any container, and gives each container a free address from `.3` up in the create body (`EndpointsConfig.IPAMConfig`), registered in its address map before the container starts and removed after the container is removed. Subnet allocation runs under one process wide lock, and every ensure, join, container add and teardown of one project's network under that project's lock, so two calls never pick one subnet and the reaper never removes a network between its ensure and its first container; a Docker answer that the pool overlaps retries with the next free subnet. Containers of two projects never share a network. When the project's last container is removed the network's idle clock starts; after `Executor:Sandbox:IdleTimeout` with no container the executor leaves and removes it. A full pool, or a network with no free address, answers `503` `sandbox.busy`. Startup refuses (exit 1, naming the settings) a prefix not longer than the pool's, or a prefix whose usable addresses (all but the network address, the broadcast address and `.2`) are fewer than `MaxContainersPerProject` plus `Builds:MaxConcurrent`. Exactly one executor per Docker daemon and `Executor:Sandbox:Instance` is supported; two instances on one daemon (a contributor's AppHost and the tests) must use different instance names and pools.
- **AC-4** (run container hardening): `SandboxPolicy` is the only builder of container create bodies, and before sending it compares every body with the canonical body below: a `HostConfig` or `Config` field outside the listed set, or a listed field with another value, refuses the create (`500`, error log), and a unit test feeds it each forbidden field. Every run container is created with exactly: `User` `10001:10001`; `ReadonlyRootfs: true`; one tmpfs at `/tmp` (`rw,nosuid,nodev,size=<Executor:Sandbox:TmpSizeMb>m`, default 64); `ShmSize` 16 MiB; `CapDrop: ["ALL"]` and no `CapAdd`; `SecurityOpt: ["no-new-privileges:true"]` (Docker's default seccomp and AppArmor profiles stay on, never `unconfined`); `Privileged: false`; no `Binds`, `Mounts`, `Devices`, `VolumesFrom`, `PortBindings`, `ExtraHosts`, `Dns`, `Sysctls`, `Links`, `GroupAdd` or `StorageOpt`; `NetworkMode` the project network; `PidMode`, `IpcMode`, `UTSMode`, `UsernsMode`, `CgroupnsMode` left empty or `private`, never `host` or `container:`; `Tty`, `OpenStdin` and the attach flags false; `Init: true`; `Memory` and `MemorySwap` equal to the request's memory; `NanoCpus` from the request's CPUs; `PidsLimit` `Executor:Sandbox:PidsLimit` (default 256); `Ulimits` `nofile` 1024; `OomScoreAdj` 500; `RestartPolicy` `no`; `AutoRemove: false`; `LogConfig` `json-file` with `max-size=1m`, `max-file=2`; `Runtime` `Executor:Sandbox:Runtime`; `Hostname` `sandbox`; name `orvano-sb-<instance>-r-<12 random lowercase hex>`; labels `orvano.sandbox=run`, `orvano.instance`, `orvano.project`; `Env` exactly `PORT=8080`, `HTTP_PROXY`, `HTTPS_PROXY`, `http_proxy`, `https_proxy` (all `http://<executor address on the project network>:3128`), `NO_PROXY=` and `no_proxy=` (empty), `ORVANO_SANDBOX=1`, plus the request's `env`. The image's `Config.Volumes` must be empty (a run image or base image that declares a `VOLUME` answers `422` `sandbox.base_image_not_allowed` at build or `404` `sandbox.image_not_found` at run), so Docker never makes an anonymous writable volume. The network create body is checked the same way (`SandboxPolicy.CheckNetwork`: exactly AC-3's fields).
- **AC-5** (build sandbox): `POST /v1/sandbox/builds` takes a `multipart/form-data` body, read as a stream with the route's request size limit at `Executor:Builds:MaxSourceMb` plus 1 MiB: a `spec` part (JSON `SandboxBuildRequest`: `project_id`, `build_id`, `base_image`, `command` (array), `start_command` (array), `limits` {`memory_mb`, `cpus`, `timeout_ms`}, each optional) then a `source` part (`application/x-tar`, at most `Executor:Builds:MaxSourceMb`, default 256). Each limit left out takes `Builds:MemoryMb` (1024), `Builds:Cpus` (1) or `Builds:Timeout` (10 minutes), and each given one must lie within 64 to `Builds:MaxMemoryMb` (4096), 0.1 to `Builds:MaxCpus` (4) and 1 second to `Builds:MaxTimeout` (30 minutes), else `422` `sandbox.limit_out_of_range`. `base_image` must equal one of `Executor:Builds:BaseImages` (exact reference; none by default until feature 55 adds the runtimes) and declare no `VOLUME`, else `422` `sandbox.base_image_not_allowed`; it is pulled through the proxy if missing. A build container or image already named for this `build_id` answers `409` `sandbox.build_exists`. The tar is checked and written again as a new tar before Docker sees it: only regular files, folders and symbolic links are kept, each as a fresh entry with only its name, mode (setuid, setgid and sticky bits cleared, at most `0755`), size, link target and modification time, owned by `10001:10001` and placed under `workspace/`, with a first entry for `workspace/` itself (`0755`, `10001:10001`); PAX records, extended attributes, capabilities and owner names are dropped. An absolute path, a `..` segment, a path over 1,024 bytes, the same path twice, a hard link, a symlink whose target is absolute or leaves `workspace/`, a sparse, device, FIFO or socket entry, more than `Executor:Builds:MaxSourceEntries` (default 50,000) entries, or a body that is not a tar answers `422` `sandbox.source_invalid`; a tar over the size cap answers `413` `sandbox.source_too_large`; either way nothing is created. The rewritten tar waits in a file under the executor's `/tmp` (a tmpfs of `Executor:Builds:MaxSourceMb` times `MaxConcurrent` plus 256 MiB, set in Compose) and is deleted when the build ends. The build container gets AC-4's configuration except: `ReadonlyRootfs: false`, name `orvano-sb-<instance>-b-<build id>`, label `orvano.sandbox=build`, `WorkingDir` `/workspace`, `HOME=/tmp`, `PidsLimit` `Builds:PidsLimit` (1024), `/tmp` of `Builds:TmpSizeMb` (512; it counts against the build's memory), the build limits, `Cmd` the request's `command`. The answer streams `application/x-ndjson`: `{"type":"log","stream":"stdout|stderr","line":"..."}` lines (each line at most 16 KiB, cut there; at most `Executor:Builds:MaxLogBytes`, default 5 MB, then one `{"type":"log","stream":"system","line":"log truncated"}`), then exactly one `{"type":"result",...}`: `succeeded` with `image_id` (`sha256:` ID), or `failed` with `reason` `exit_code` (and `exit_code`), `timeout`, `out_of_memory`, `disk_limit` or `start_failed`. A succeeded build commits the container to `orvano-sb-img/<instance>/<project id>:<build id>` with `User 10001:10001`, `WorkingDir /workspace`, `Entrypoint []`, `Cmd` the `start_command`, `Env` the base image's own variables plus every variable only the build container set, named with an empty value (Docker's commit keeps any container variable the commit does not name, so naming each is the only way to leave none behind), and labels `orvano.sandbox=image`, `orvano.instance` and `orvano.project`. The build's writable layer is checked every 5 seconds and before the commit (`size=true` inspect); above `Executor:Builds:MaxDiskMb` (default 2048) the build is killed with `disk_limit` and nothing is committed. If the caller disconnects, the build is killed. The build container is always removed. At most `Executor:Builds:MaxConcurrent` (default 2) builds run at once; more answer `503` `sandbox.busy`. `DELETE /v1/sandbox/images/{project_id}/{build_id}` removes one function image and answers `204` (also when it was not there); a warm container of that image is removed first.
- **AC-6** (runs and warm reuse): `POST /v1/sandbox/invocations` takes JSON `SandboxInvocationRequest` (`project_id`, `image_id`, `key` (the caller's warm key, such as a deployment ID, 1 to 128 printable ASCII characters), `limits` {`memory_mb`, `cpus`, `timeout_ms`, `concurrency`}, `env`, `request` {`method`, `path`, `query`, `headers`, `body_base64`}) and answers `200` `SandboxInvocationResult` (`outcome`, `status`, `headers`, `body_base64`, `duration_ms`, `cold_start`, `sandbox_id`). Input rules (`400` `sandbox.invalid_request` naming the field): `method` matches `^[A-Z]{1,16}$`; `path` starts with `/`, at most 2,048 bytes, no control character, space, `#` or `\`; `query` at most 8,192 bytes with no control character, space or `#`; at most 100 request headers, 32 KiB in all, names HTTP tokens, values without control characters; `env` at most 100 names matching `^[A-Za-z_][A-Za-z0-9_]{0,127}$`, 64 KiB in all, none of `PORT`, `HOME`, `PATH`, `HTTP_PROXY`, `HTTPS_PROXY`, `NO_PROXY` in either case, nor `ORVANO_SANDBOX` or any name starting `ORVANO_SANDBOX_`. Limits: `memory_mb` 64 to `Sandbox:MaxMemoryMb` (2048), `cpus` 0.1 to `Sandbox:MaxCpus` (2), `timeout_ms` 1,000 to 300,000, `concurrency` 1 to `Sandbox:MaxContainersPerProject` (default 10), else `422` `sandbox.limit_out_of_range`. The image must exist, carry `orvano.sandbox=image`, this `orvano.instance` and the same `orvano.project`, and declare no volume, else `404` `sandbox.image_not_found` (an image of another project and a base image look the same). The warm key is an HMAC (a key made at executor start) over the length prefixed project, image, key, memory, CPUs and sorted env; it lives only in the executor's memory. A warm idle container with the same warm key is reused (`cold_start: false`, same `sandbox_id`); otherwise a new one is admitted only while the project holds fewer than `concurrency` containers for this warm key and fewer than `MaxContainersPerProject` in all, the executor holds fewer than `Sandbox:MaxContainers` (50), and the memory of every run container plus this one stays within `Sandbox:MaxTotalMemoryMb` (default 4096). When a global cap is reached, an idle container is evicted to make room: the project's own least recently used one first, then any project's least recently used one; with none idle the call answers `503` `sandbox.busy`. A new container must answer `GET /_orvano/ready` with `200` within `Executor:Sandbox:StartTimeout` (default 10 s), polled every 100 ms; a container that exits while starting, or misses the deadline, gives `outcome: "start_failed"` at once. `timeout_ms` counts from the moment the request is sent to the container, not the cold start, so the longest call is `StartTimeout` plus `timeout_ms`. A container serves one invocation at a time. The request goes to `http://<container address>:8080<path>?<query>` with `Host: sandbox`, and with `Connection`, `Keep-Alive`, `Proxy-Connection`, `Proxy-Authenticate`, `Proxy-Authorization`, `TE`, `Trailer`, `Transfer-Encoding`, `Upgrade`, `Host`, `Content-Length` and every header named in `Connection` removed (the executor sets its own `Content-Length`); the same list is removed from the answer. The bodies are capped at `Executor:Sandbox:MaxBodyBytes` (default 6 MiB) each way: a larger request body answers `413` `sandbox.body_too_large`, a larger answer, or one with more than 100 headers or 32 KiB of them, gives `response_too_large`. Outcomes: `ok` (the function answered with a status from 200 to 599, whatever it is), `timeout` (past `timeout_ms`: the container is killed and removed, never reused), `out_of_memory` (the container died with `OOMKilled`), `crashed` (the container died, the connection failed, or the status was outside 200 to 599), `start_failed`, `response_too_large`. Every outcome but `ok` removes the container. If `orvano` disconnects during a call, the forward is cancelled and the container is killed and removed. `duration_ms` is the wall time from the request's arrival to the answer, cold start included; `sandbox_id` is the container name without `orvano-sb-<instance>-` (so `r-<12 hex>`). The reaper runs every 30 seconds and removes idle containers older than `Executor:Sandbox:IdleTimeout` (default 5 minutes) and networks idle that long.
- **AC-7** (egress proxy): The executor listens on port 3128 and serves only connections whose local address lies in the subnet pool (every other connection is closed at once). It answers a connection only when the local address names a project network the executor has joined and the remote address is a live container registered on that same network (the address map of AC-3); anything else is refused. It accepts one request per connection and reads its head within 10 seconds and 16 KiB with at most 100 headers: `CONNECT host:port HTTP/1.1` (authority form only), or an absolute form `http://` request with HTTP/1.0 or 1.1 whose URL has no user info and whose `Host` header, if sent, equals the URL's authority; it refuses `Upgrade`, `Transfer-Encoding` on the request and a body without `Content-Length`. The host is lowercased, one trailing dot dropped and a non ASCII name turned into its punycode form before any check. An IP literal is accepted only as a canonical dotted quad (four decimal parts from 0 to 255, no leading zeros) or a bracketed IPv6 address; any other all numeric or hexadecimal form (`2130706433`, `0x7f.1`, `0177.0.0.1`) is refused. A destination is allowed when its port is in `Executor:Egress:Ports` (default `80,443`) and its host matches the allowlist of the container's kind: `Executor:Egress:RunHosts` (default `*`) for runs, `Executor:Egress:BuildHosts` (default `registry.npmjs.org,pub.dev,storage.googleapis.com,api.nuget.org,globalcdn.nuget.org`) for builds; a pattern is an exact host name, `*.example.com` (any name under it, not itself) or `*` (any). The proxy resolves the host once (5 second timeout, at most 32 lookups at once), refuses the request when any resolved address (or the IP literal) is in the denied ranges (see *Egress denied ranges*), and connects (10 seconds) to one of exactly those checked addresses, so a name cannot resolve twice. `Executor:Egress:AllowPrivate` (CIDR list, empty by default) lifts the private range rule for the operator's own networks, but never for loopback, the subnet pool, any subnet of an interface of the executor (which covers `orvano`'s and the Docker proxy's networks) or the Docker proxy's addresses. A refusal answers `403` with `Orvano-Egress-Denied: host_not_allowed`, `port_not_allowed` or `address_not_allowed` (a name that does not resolve answers `address_not_allowed` too, so tenant code cannot learn which internal names exist) and a short text body, logs a warning with the project ID, host, port and the exact reason, and counts `orvano.executor.egress.denied`. After a `CONNECT` the proxy answers `200 Connection established` and copies both ways; a plain request is sent upstream with `Connection: close` and its exact `Content-Length` body, the answer is copied back, and the connection closes. Tunnels: at most `Egress:MaxTunnelsPerProject` (64) per project and `Egress:MaxTunnels` (1,024) in all (more answer `503`), closed after 60 seconds idle or `Egress:MaxTunnelLifetime` (30 minutes) in all.
- **AC-8** (isolation, proven): An integration suite runs the real executor container, the socket proxy from AC-1's flags, Postgres and a probe function, and from a run container shows that each of these fails, while a control container outside the sandbox reaches the same target where one can (so the target is live): a TCP connect to Postgres's address and port; a TCP listener the test process opens, at the host gateway address (`host-gateway`) and at every gateway address of every network the executor knows; the socket proxy's address and port; `orvano`'s address (a stand in container on the executor's network) and the executor's HTTP port (`403` `sandbox.forbidden`, or no connection); `169.254.169.254:80` (no positive control: it exists only on some hosts); a container of another project; a public address directly (`1.1.1.1:443`); a DNS lookup of a public name and of `postgres`, `docker-socket-proxy` and the `orvano` stand in. A lookup of the executor's own container name may resolve, but only to its address on that project network. Through the egress proxy it shows a `CONNECT` to each of those private addresses, to `127.0.0.1`, to `2130706433`, to a name that resolves to a private address, to an allowed host on a port off the list and to a host off the allowlist answers `403`, a plain request with user info or a `Host` header naming another host answers `403`, and a host on the allowlist (a test server reached through `AllowPrivate` on a test network) answers `200` through both `CONNECT` and a plain request.
- **AC-9** (escape attempts, proven): From a run container the probe shows: writing under `/` fails with a read only file system error; `/tmp` stops at its size; a fork bomb stops at the pids limit and the executor still answers the next call; opening a raw socket, `mount`, `chroot`, `unshare` and `setuid(0)` all fail; it runs as uid and gid 10001 with `CapEff` 0, `NoNewPrivs` 1 and, under `runc`, `Seccomp` 2 in `/proc/self/status`; `/var/run/docker.sock` does not exist; `/proc` shows only its own processes and the init process; allocating past the memory limit ends the invocation with `out_of_memory`; a busy loop past the timeout ends with `timeout` and the next call is a cold start. The suite also inspects one run and one build container and asserts every field AC-4 and AC-5 name. Under `runsc` the same probes must fail, but an error code or a `/proc` field that gVisor reports differently is allowed where the test names the difference.
- **AC-10** (gVisor): `Executor:Sandbox:Runtime` (default `runc`; any Docker runtime name matching `^[a-z0-9][a-z0-9_.-]{0,63}$`, such as `runsc`) is the `Runtime` of every sandbox container. When Docker's `/info` does not list it, `GET /v1/sandbox/status` says so and every build and invocation answers `503` `sandbox.runtime_unavailable`; the executor never falls back to another runtime. A CI job installs gVisor from its apt repository and runs the isolation and escape suites (AC-8, AC-9) with `Runtime` `runsc`, and a test shows an unknown runtime name answers `503` `sandbox.runtime_unavailable`.
- **AC-11** (cleanup): Before it serves any build or invocation, the executor removes every container and every network labeled `orvano.sandbox` with its own `orvano.instance` (leaving the network first), so a restart never leaves a stale warm container and never touches another instance's objects. `DELETE /v1/sandbox/projects/{project_id}` removes that project's containers, its `orvano-sb-img/<instance>/<project id>` images and its network, and answers `204` (also when there was nothing).
- **AC-12** (status, settings and the orvano side): `GET /v1/sandbox/status` answers `SandboxStatus` (`docker` {`reachable`, `supported`, `engine_version`, `api_version`}, `runtime` {`name`, `available`}, `warm_containers`, `busy_containers`, `networks`, `builds_running`). The executor sends every Docker request on API version `1.44`; an engine older than 25.0.5 (the first with no outside name lookups on internal networks) shows `supported: false` and every build and invocation answers `503` `sandbox.docker_too_old`; an unreachable proxy shows `reachable: false` and they answer `503` `sandbox.docker_unavailable`. Every executor setting is validated at startup and a bad one exits 1 naming it (a bad pool, prefix, instance, runtime name, URL, host pattern, CIDR, or a limit outside its range). A new module `Orvano.Modules.Functions` holds `ExecutorOptions` (moved from the Host, now `BaseUrl` and `Token`) and `IExecutorClient` (`GetStatusAsync`, `BuildAsync` returning the log lines and the result, `InvokeAsync`, `DeleteImageAsync`, `ForgetProjectAsync`), and the isolation suite drives the executor through it. `dotnet Orvano.Host.dll executor status` runs before the web host (like `account list`), prints the status JSON and exits `0` when Docker is reachable and supported and the runtime available, `1` otherwise or when the executor cannot be reached, `2` on bad input. The Compose smoke test runs it and expects `0`.
- **AC-13** (Compose, AppHost, images): `deploy/compose.yaml` gains `docker-socket-proxy`, the networks `docker` (`internal: true`) and `egress` (a plain bridge), puts the executor on `executor`, `docker` and `egress` (never `data` or `edge`), gives the executor a `/tmp` tmpfs sized for builds (AC-5), passes the sandbox settings in *Configuration required* to the executor only, and keeps every other service's networks. `.env.example` lists `ORVANO_EXECUTOR_TOKEN` (required, no value, with `openssl rand -base64 32` as the way to make one) and the optional sandbox settings commented out. The AppHost runs the executor as a container built from `deploy/orvano-executor.Dockerfile` with a `docker-socket-proxy` container beside it and a persisted token parameter given to both, instead of the executor project, with its own instance name and pool. The smoke test and the alpha gate scripts set the token. The executor image stays chiseled with no `RUN` in its final stage.
- **AC-14** (observability): The meter `Orvano.Executor` has `orvano.executor.invocations` (counter, tag `outcome`), `orvano.executor.invocation.duration` (histogram, ms, tags `outcome`, `cold_start`), `orvano.executor.builds` (counter, tag `result`), `orvano.executor.containers` (gauge, tag `state` warm or busy), `orvano.executor.egress.allowed` and `orvano.executor.egress.denied` (counters, tag `reason` on denied). Logs name project IDs, container names, outcomes and reasons; they never hold an env value, the token, a request or response body, a header value, build source or a build log line. A test scans the executor's log output during the suites for a planted secret env value and a planted body and finds neither.
- **AC-15** (docs): The docs site gains `/docs/start/function-sandbox/` (self hosters: what the wall stops and how each part works, the settings, the egress allowlist and `AllowPrivate`, turning on gVisor step by step, the `executor status` check, and what it does not stop yet: see *Residual risks*), linked from the sidebar after the server check page; the sidebar test is updated. `deploy/README.md` names the new service, networks and token.

## Decision

**Chosen option**: Option B: per project internal networks with the executor's own egress proxy, Docker through wollomatic's path filtered socket proxy, builds as hardened containers committed to images.

Each build and run is a plain Docker container the executor creates with one fixed hardened configuration on an internal network that holds only that project's containers and the executor; the only way out is the executor's egress proxy, and the executor reaches Docker only through a socket proxy limited to the routes and names it needs and no bind mounts.

**Implementation skills**: `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`) · `testcontainers-dotnet` (`.claude/skills/testcontainers-dotnet/`) · `dotnet-webapi` (`.claude/skills/dotnet-webapi/`)

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0001, reference rules | Unchanged: the executor still references only `Orvano.Wire` and `Orvano.ServiceDefaults`. The wire types it shares with `orvano` live in `Orvano.Wire/Sandbox/` |
| Spec 0002, Compose | Adds `docker-socket-proxy`, networks `docker` and `egress`, the executor on three networks with a larger `/tmp`, `ORVANO_EXECUTOR_TOKEN`. "Only caddy publishes ports" and "the executor never joins `data`" still hold. `ExecutorOptions` moves to the Functions module and gains `Token` |
| Spec 0002, AppHost | The executor runs as a container from its Dockerfile with a socket proxy beside it, not as a project |
| `docs/design/spec.md`, Functions sandbox | Unchanged in intent; this spec names the parts (socket proxy product, per project networks, egress proxy) |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Orvano.Wire/Sandbox/` | `SandboxBuildRequest`, `SandboxBuildLimits`, `SandboxBuildLine`, `SandboxInvocationRequest`, `SandboxInvocationResult`, `SandboxOutcome`, `SandboxLimits`, `SandboxHttpRequest`, `SandboxStatus`, `SandboxErrors` (the internal codes; never registered with `orvano`'s catalog, so not in `contract/errors.yaml`), `SandboxJsonContext` (apart from `OrvanoJsonContext`) |
| `server/src/Orvano.Executor/` | `Docker/` (`DockerClient`: a small hand written client for the routes in the allowlist, API `1.44`, source generated JSON; `DockerModels`), `Sandbox/` (`SandboxPolicy`, `ProjectNetworks`, `SubnetAllocator`, `AddressMap`, `RunPool`, `RunInvoker`, `BuildRunner`, `SourceArchive`, `SandboxReaper`, `StartupCleanup`, `DockerGate`), `Egress/` (`EgressProxy`, `EgressRequest` (the head parser), `EgressPolicy`, `DeniedRanges`, `HostPattern`), `Api/` (`AddressGuard` middleware, `ControlEndpoints`, `ProblemWriter`), `ExecutorSettings` (options), `ExecutorMetrics` |
| `server/src/Modules/Orvano.Modules.Functions/` | New module: `ExecutorOptions`, `IExecutorClient`/`ExecutorClient`, `ExecutorCommand` (the `executor status` command), `FunctionsModule` registration. No DbContext and no schema yet |
| `server/src/Orvano.Host/` | Wires the module, removes `Executor/ExecutorOptions.cs`, dispatches `executor status` before the web host |
| `server/src/Orvano.AppHost/AppHost.cs` | Executor container, socket proxy container, token parameter |
| `deploy/` | `compose.yaml`, `.env.example`, `README.md`, `smoke-test.sh`, `orvano.Dockerfile` (the module's csproj in the restore layer) |
| `tools/alpha-gate/` | The token in the generated `.env` |
| `server/tests/Orvano.IntegrationTests/Sandbox/` | `SandboxEnvironment` (fixture), `probe/` (the probe function source), the suites (trait `Sandbox=docker`) |
| `server/tests/Orvano.UnitTests/Sandbox/` | `SandboxPolicy`, `SourceArchive`, `EgressRequest`, `DeniedRanges`, `HostPattern`, `SubnetAllocator`, settings validation |
| `.github/workflows/ci.yml`, `.github/scripts/ci-changes.sh` | A `sandbox-gvisor` job |
| `website/` | The docs page and the sidebar test |

### Data model

No tables. The executor keeps no database (it has no route to Postgres) and its state is Docker's: containers, networks and images carry `orvano.sandbox`, `orvano.instance` and `orvano.project` labels, and the warm pool, the address map and the network locks live in the executor's memory, rebuilt from nothing on start (AC-11). Names (`<instance>` is `Executor:Sandbox:Instance`, `^[a-z0-9]{1,16}$`, default `main`; a project ID is `prj_` and 26 characters of lowercase Crockford base32, `[0-9a-hjkmnp-tv-z]`; a build ID is 1 to 64 characters of `[a-z0-9_]`):

| Docker object | Name | Labels |
|---|---|---|
| Project network | `orvano-sb-<instance>-n-<project id>` | `orvano.sandbox=network`, `orvano.instance`, `orvano.project` |
| Run container | `orvano-sb-<instance>-r-<12 hex>` | `orvano.sandbox=run`, `orvano.instance`, `orvano.project` |
| Build container | `orvano-sb-<instance>-b-<build id>` | `orvano.sandbox=build`, `orvano.instance`, `orvano.project` |
| Function image | `orvano-sb-img/<instance>/<project id>:<build id>` | `orvano.sandbox=image`, `orvano.instance`, `orvano.project` |

### State transitions

A run container: `starting` (address registered, created, started, waiting for ready) → `idle` (in the pool) ⇄ `busy` (serving one invocation) → `removed` (timeout, crash, out of memory, start failure, eviction, idle timeout, image delete, project purge, executor start). Only `idle` may become `busy`. A build container: `created` (source copied) → `running` → `committing` → `removed` (always). A project network: `active` (has containers) → `idle` (none, clock running) → `removed`; a new container in `idle` makes it `active` again under the project lock.

### API surface (executor control API, internal: not routed by Caddy, not in the contract)

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/healthz` | GET | none | `{"status":"ok"}` | address | `403` from the pool |
| `/v1/sandbox/status` | GET | none | `SandboxStatus` | token, address | `401`, `403` |
| `/v1/sandbox/builds` | POST | multipart `spec` (JSON), `source` (tar) | NDJSON log lines, then one result line | token, address | `401`, `403`, `409` `sandbox.build_exists`, `413` `sandbox.source_too_large`, `422` `sandbox.base_image_not_allowed`, `sandbox.source_invalid`, `sandbox.limit_out_of_range`, `400` `sandbox.invalid_request`, `503` `sandbox.busy`, `sandbox.runtime_unavailable`, `sandbox.docker_unavailable`, `sandbox.docker_too_old` |
| `/v1/sandbox/invocations` | POST | `SandboxInvocationRequest` | `SandboxInvocationResult` | token, address | `401`, `403`, `404` `sandbox.image_not_found`, `413` `sandbox.body_too_large`, `422` `sandbox.limit_out_of_range`, `400` `sandbox.invalid_request`, `503` (as above) |
| `/v1/sandbox/images/{project_id}/{build_id}` | DELETE | project and build IDs | `204` | token, address | `400`, `503` `sandbox.docker_unavailable` |
| `/v1/sandbox/projects/{project_id}` | DELETE | project ID | `204` | token, address | `400` `sandbox.invalid_request`, `503` `sandbox.docker_unavailable` |

Errors are problem+json with `code` and `hint`, as everywhere. No `Idempotency-Key` and no `Orvano-Dry-Run`: this is an internal API between two Orvano processes and nothing public reaches it; the public endpoints that will call it (features 55 to 58) carry those. The JSON request body of an invocation is capped at `MaxBodyBytes` times 1.4 plus 128 KiB.

In container contract (what feature 55's shims implement): listen on `0.0.0.0:$PORT` (8080); answer `GET /_orvano/ready` with `200` once ready; send outbound HTTP through `HTTPS_PROXY`/`HTTP_PROXY`; run as any uid (it is forced to 10001) with only `/tmp` writable.

### Socket proxy allowlist

Every path starts with `/v1\.[0-9]+`. `I` is `[a-z0-9]{1,16}`, `P` is `prj_[0-9a-hjkmnp-tv-z]{26}`, `B` is `[a-z0-9_]{1,64}`, `N` is `orvano-sb-I-(n-P|r-[a-f0-9]{12}|b-B)`. The base image reference pattern `R` is `[a-z0-9]+([._-][a-z0-9]+)*(/[a-z0-9]+([._-][a-z0-9]+)*)*(:[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?(@sha256:[a-f0-9]{64})?` (no `..`, `%` or `//` can match).

| Method | Paths |
|---|---|
| GET | `/_ping`, `/version`, `/info`, `/containers/json`, `/containers/N/json`, `/containers/N/logs`, `/networks`, `/networks/N`, `/images/json`, `/images/orvano-sb-img/I/P:B/json`, `/images/sha256:[a-f0-9]{64}/json`, `/images/R/json` |
| HEAD | `/_ping` |
| POST | `/containers/create`, `/containers/N/(start\|kill\|wait)`, `/networks/create`, `/networks/N/(connect\|disconnect)`, `/images/create`, `/commit` |
| PUT | `/containers/N/archive` |
| DELETE | `/containers/N`, `/networks/N`, `/images/orvano-sb-img/I/P:B` |

The executor always names containers and networks by these names in paths (never by ID), always sends `?name=` with a create, and joins networks by its own container ID in the connect body (`Executor:Sandbox:SelfContainer`, default the `HOSTNAME` variable Docker sets).

### Egress denied ranges

IPv4: `0.0.0.0/8`, `10.0.0.0/8`, `100.64.0.0/10`, `127.0.0.0/8`, `169.254.0.0/16`, `172.16.0.0/12`, `192.0.0.0/24`, `192.0.2.0/24`, `192.88.99.0/24`, `192.168.0.0/16`, `198.18.0.0/15`, `198.51.100.0/24`, `203.0.113.0/24`, `224.0.0.0/4`, `240.0.0.0/4` (which holds `255.255.255.255`). IPv6: `::/96` (IPv4 compatible, and `::` and `::1` with it), `::ffff:0:0/96` (checked as its IPv4 address), `64:ff9b::/96` (checked as its embedded IPv4 address), `64:ff9b:1::/48`, `100::/64`, `2001::/32` (Teredo), `2001:db8::/32`, `2002::/16` (6to4, checked as its embedded IPv4 address and denied either way), `fc00::/7`, `fe80::/10`, `fec0::/10`, `ff00::/8`. Always denied even under `AllowPrivate`: loopback, the subnet pool, every subnet of every interface of the executor, every address the Docker proxy's host name resolves to.

### Flows

- **Invocation**: address guard → token → Docker and runtime gate → validate the body → image inspect (labels, project, no volumes) → warm key → pool lookup → reuse idle, or admit (caps, eviction) → under the project lock: ensure the network (subnet lock: list networks, pick a free subnet, create through `CheckNetwork`, connect self at `.2`), take a free address, register it → create (policy check) → start → wait for ready → mark busy → forward with the timeout → read the answer up to the caps → inspect on failure for `OOMKilled` → return to pool, or remove and unregister → metrics.
- **Build**: address guard → token → gates → parse `spec` → check limits, the base image allowlist and the build name → validate and rewrite the tar into `/tmp` → pull the base image when missing, inspect it for volumes → under the project lock: ensure the network, take and register an address → create (policy check) → `PUT archive` at `/` → start → follow logs and stream them, watch size and time → wait → commit → remove, unregister, delete the temp file → result line.
- **Egress**: accept on 3128 → local address in pool, else close → local address to a joined network, remote address to a container registered on that network, else `403` → read the head (16 KiB, 100 headers, 10 seconds) → parse and normalise → port and host allowlist → resolve (5 seconds) → range check → connect (10 seconds) to a checked address → `200 Connection established` and copy both ways, or forward one plain request with `Connection: close` → close on idle, lifetime or either side's end.

### Value sourcing

| Action | Value produced / displayed | Source |
|---|---|---|
| Any HTTP call to the executor | Whether the caller may call | Connection addresses against `Executor:Sandbox:SubnetPool`; for `/v1/sandbox/`, the `Authorization` header against `Executor:Token` |
| Invocation | Project | Request `project_id` (from `orvano`, which resolved it for its own caller) |
| Invocation | Image | Request `image_id`, then Docker's image labels (`orvano.project` and `orvano.instance` must equal the request's and the executor's) |
| Invocation | Warm key | HMAC under a random key made at executor start, over the length prefixed `project_id`, `image_id`, `key`, `memory_mb`, `cpus` and sorted `env` |
| Invocation | Container address | The executor's address map: the lowest free address from `.3` in the project's subnet, sent in the create body |
| Invocation | Executor's proxy address | The subnet's second host address, fixed when the network is made |
| Invocation | `cold_start`, `sandbox_id` | Whether the pool reused a container; the container's name without `orvano-sb-<instance>-` |
| Invocation | `outcome` | The forward's result, the timeout, the status range and the inspect's `State.OOMKilled` and `State.Running` |
| Invocation | `duration_ms` | Wall clock from the request's arrival at the executor to the answer |
| Invocation | Admission | Counts in the pool against `concurrency`, `MaxContainersPerProject`, `MaxContainers`, and the summed memory against `MaxTotalMemoryMb` |
| Build | Base image | Request `base_image`, checked against `Executor:Builds:BaseImages` and the image's `Config.Volumes` |
| Build | Limits | Request `limits`, each else `Executor:Builds:MemoryMb`, `Cpus`, `Timeout`; bounds `Builds:Max*` |
| Build | `image_id` | Docker's commit answer |
| Build | Disk used | Docker's `SizeRw` from a `size=true` inspect |
| Network | Subnet | The first free `/SubnetPrefix` block of `SubnetPool`, free meaning no existing Docker network's subnet overlaps it (from `GET /networks`) |
| Network | Idle since | The time its last container was removed (executor memory) |
| Egress | Project and kind of a connection | Local address → the joined network (address map) → project; remote address → the container registered on that same network → its kind |
| Egress | Allowlist | `Executor:Egress:RunHosts` or `BuildHosts` by kind; `Ports`; `AllowPrivate` |
| All | Runtime | `Executor:Sandbox:Runtime`, checked against Docker's `/info` `Runtimes` |
| All | Instance | `Executor:Sandbox:Instance` |
| Status | Engine and API versions | Docker's `/version` |

### Key invariants

- No sandbox container or network is created from a body `SandboxPolicy` did not build and check; there is no other code path to `/containers/create` or `/networks/create`.
- A run container's image carries `orvano.sandbox=image`, this instance and the request's project, and declares no volume; containers of two projects never share a network; a warm container is reused only for the same warm key.
- No sandbox container has a route other than its project network, and the only addresses on that network are the project's containers and the executor, every one assigned and registered by the executor before the container starts.
- The executor's HTTP port answers nothing to a pool address, and the egress port answers nothing to an address outside the pool.
- The executor never connects the egress proxy to a denied address, and never resolves a name twice for one connection.
- The runtime is the configured one or nothing: no fallback.
- The executor reaches Docker only through `Executor:Docker:Url`, which can never be a socket path, and it never starts with a Docker socket in its filesystem.
- A timed out, crashed or out of memory container is never reused.
- The executor touches only objects of its own instance.

### Security model

- Who calls the executor: only `orvano`, with the token, from outside the pool. Sandbox code cannot (address guard on every route), the host cannot without the token, Caddy cannot (no network). The token goes only to `orvano` and the executor, never into a sandbox's env.
- Who the executor trusts: nothing from a sandbox. Bytes from a sandbox (egress requests, invocation answers, build logs) are bounded in size and time and never reach a Docker request, a log line or an env value. Tenant input from `orvano` (path, query, headers, env, the tar) is checked before use; reserved env names cannot be overwritten.
- Tenant separation: per project networks; per project image labels checked on every run; per project caps and eviction that prefers the project's own idle containers; per project purge; the egress map tied to the network.
- Host protection: no capabilities, no new privileges, default seccomp and AppArmor, read only root (runs), pids, memory, CPU, nofile, shm and tmpfs limits, no mounts or volumes, uid 10001, internal networks with no host address, a total memory budget, optional gVisor.
- Docker protection: the socket proxy allows only the listed routes, only the executor's own names in paths and no bind mounts. It keeps a buggy executor from touching other containers by path. It does not contain a fully compromised executor (see *Residual risks*).
- Compliance: none new. No personal data is stored by this feature; the function code and its env are the tenant's.

### Residual risks (accepted in v1, written in the docs page)

- A fully compromised executor can still reach the host through the proxy: the proxy checks the method, the path (not the query) and bind mount sources, but not the rest of a create body, so it allows a privileged container or a `volume` mount (such as Postgres's data volume), a `/commit` naming any container in its query (whose image then shows that container's env, `orvano`'s master key included) and an `images/create` of any source. All were checked by hand against `wollomatic/socket-proxy:1.14.0`. Mitigations: the executor's inputs are authenticated and bounded and its code is managed; [#84](https://github.com/orvanohq/orvano/issues/84) replaces the proxy with one that checks bodies and queries.
- Under `runc`, a Linux kernel bug reachable through the default seccomp profile is an escape; gVisor is the answer and is one setting away.
- Egress has no bandwidth limit, and a run with `*` can send data to any public host; the operator narrows `RunHosts`.
- A build's writable layer is checked every 5 seconds, so a fast writer can pass `MaxDiskMb` by a few gigabytes before it is killed, and images are kept until feature 56 deletes them; a host disk with no quota (overlay2 without xfs project quotas) can fill. The docs page names both.
- Functions and builds of one project can reach each other on their network (`enable_icc`), past any check `orvano` makes on calls. They belong to the same tenant.

### Configuration required

Executor (`Executor:` section; Compose variable in brackets):

| Setting | Default | Purpose |
|---|---|---|
| `Token` (`ORVANO_EXECUTOR_TOKEN`, required, also on `orvano`) | none | Shared secret for the control API, 32 characters or more |
| `Docker:Url` (`ORVANO_DOCKER_PROXY_URL`) | `http://docker-socket-proxy:2375` | The socket proxy; `http` or `https` only |
| `Sandbox:Instance` | `main` | Names and labels this executor's Docker objects |
| `Sandbox:Runtime` (`ORVANO_SANDBOX_RUNTIME`) | `runc` | `runsc` turns on gVisor |
| `Sandbox:SubnetPool` (`ORVANO_SANDBOX_SUBNET_POOL`) | `10.213.0.0/16` | Where project networks come from; must not overlap the host's networks |
| `Sandbox:SubnetPrefix` | `24` | Size of each project network, 16 to 28, longer than the pool's |
| `Sandbox:MaxContainers` (`ORVANO_SANDBOX_MAX_CONTAINERS`) | `50` | Run containers at once |
| `Sandbox:MaxContainersPerProject` | `10` | Run containers of one project at once |
| `Sandbox:MaxTotalMemoryMb` (`ORVANO_SANDBOX_MAX_TOTAL_MEMORY_MB`) | `4096` | Memory of all run containers together |
| `Sandbox:IdleTimeout` | `00:05:00` | How long a warm container or an empty network waits |
| `Sandbox:StartTimeout` | `00:00:10` | Cold start deadline |
| `Sandbox:MaxMemoryMb`, `Sandbox:MaxCpus` | `2048`, `2` | Highest limits a run may ask for |
| `Sandbox:PidsLimit`, `Sandbox:TmpSizeMb` | `256`, `64` | Per run container |
| `Sandbox:MaxBodyBytes` | `6291456` | Request and response body cap |
| `Sandbox:SelfContainer` | `HOSTNAME` | The executor's own container, to join networks |
| `Builds:BaseImages` (`ORVANO_BUILD_BASE_IMAGES`) | empty | Exact base image references builds may use (feature 55 fills it) |
| `Builds:MemoryMb`, `Builds:Cpus`, `Builds:Timeout` | `1024`, `1`, `00:10:00` | Build limits when the request gives none |
| `Builds:MaxMemoryMb`, `Builds:MaxCpus`, `Builds:MaxTimeout` | `4096`, `4`, `00:30:00` | Highest build limits a request may ask for |
| `Builds:PidsLimit`, `Builds:TmpSizeMb` | `1024`, `512` | Per build container |
| `Builds:MaxConcurrent`, `Builds:MaxSourceMb`, `Builds:MaxSourceEntries`, `Builds:MaxDiskMb`, `Builds:MaxLogBytes` | `2`, `256`, `50000`, `2048`, `5242880` | Build bounds |
| `Egress:RunHosts` (`ORVANO_EGRESS_RUN_HOSTS`) | `*` | Comma separated host patterns runs may reach |
| `Egress:BuildHosts` (`ORVANO_EGRESS_BUILD_HOSTS`) | the package registries in AC-7 | Hosts builds may reach |
| `Egress:Ports` | `80,443` | Destination ports |
| `Egress:AllowPrivate` (`ORVANO_EGRESS_ALLOW_PRIVATE`) | empty | CIDRs of the operator's own networks functions may reach |
| `Egress:MaxTunnelsPerProject`, `Egress:MaxTunnels`, `Egress:MaxTunnelLifetime` | `64`, `1024`, `00:30:00` | Tunnel caps |

`orvano` (`Executor:`): `BaseUrl` (unchanged) and `Token`. Every options class validates at startup. Compose gives the executor's `/tmp` tmpfs `size=1g`.

### Observability

AC-14's meter and logs. The status endpoint is the operator's health view; `executor status` prints it.

### Critical test scenarios

- Happy path (the tracer bullet): build the probe from a tar on the allowed base image, stream its logs, run it twice and see one cold start and one warm reuse with the same `sandbox_id`, and make one allowed egress call from it, verifies **AC-5**, **AC-6**, **AC-7**.
- Isolation: every target in AC-8 fails from the sandbox while the control container reaches it, verifies **AC-8**, **AC-3**.
- Egress: allowed host `200`; other host, other port, private address, numeric forms, rebinding name, user info, `Host` mismatch all `403` with the reason header, verifies **AC-7**.
- Escapes and limits: every probe in AC-9, plus the inspected configuration, verifies **AC-9**, **AC-4**, **AC-5**.
- Access: no token `401`, wrong token `401`, any route from a sandbox address `403`, verifies **AC-2**.
- Socket proxy: the compose flags allow the listed routes and refuse the rest, traversal included, and the known gaps behave as recorded, verifies **AC-1**.
- Tenant: project A's invocation with project B's image answers `404` `sandbox.image_not_found`; A's container cannot reach B's; A at its cap cannot evict B's busy containers, verifies **AC-6**, **AC-8**.
- Failures: timeout, out of memory, crash, start failure, busy, response too large, a disconnected caller, each with the container removed, verifies **AC-6**.
- Concurrency: twenty parallel cold invocations across five projects get distinct subnets and addresses and all answer, verifies **AC-3**, **AC-6**.
- Runtime: unknown runtime `503`; the gVisor job passes the suites under `runsc`, verifies **AC-10**.
- Cleanup: restart the executor with a warm container and a network present and see both gone, and another instance's objects untouched; purge a project; delete one image, verifies **AC-11**, **AC-5**.
- Bad input: tars with `..`, absolute paths, long paths, duplicates, escaping symlinks, devices, hard links, too many entries; a duplicate build ID; reserved env names; bad paths and headers; limits out of range, verifies **AC-5**, **AC-6**.
- Settings: a `unix:` Docker URL, a short token, a bad pool, prefix or instance each exit 1 naming the setting, verifies **AC-1**, **AC-2**, **AC-12**.
- Logs: no planted secret or body in the executor's output, verifies **AC-14**.
- Operator: `executor status` exits 0 in the smoke test and 1 with no executor, verifies **AC-12**, **AC-13**.

## Build plan

Tracer bullet: one thin build, run and egress call through every layer first, then each wall thickened and proven.

1. Wire sandbox types; the Functions module with `ExecutorOptions` (`BaseUrl`, `Token`) and `ExecutorClient`; the Host wiring and the `executor status` command; the executor's settings, `AddressGuard`, token check, Docker client, status route and the Docker and runtime gate, satisfies **AC-2**, **AC-12**, **AC-10**
2. Compose (`docker-socket-proxy` with the allowlist flags, networks, token, settings, executor `/tmp`), `.env.example`, `orvano.Dockerfile` restore layer, alpha gate scripts, AppHost containers, smoke test step, satisfies **AC-1**, **AC-13**
3. `SandboxEnvironment` test fixture: networks, socket proxy from the compose flags, the executor container from the build output on the image's base, Postgres, the probe source, satisfies **AC-1**, **AC-8**
4. The thin slice: `SubnetAllocator`, `AddressMap` and `ProjectNetworks` with their locks; `SandboxPolicy` (run, build, network); `SourceArchive`; `BuildRunner` with the NDJSON stream and commit; `RunPool` and `RunInvoker` (cold start, ready wait, forward, warm reuse); `EgressProxy` with `EgressRequest`, `EgressPolicy`, `HostPattern` and `DeniedRanges`; test: build the probe, run it twice, one allowed egress call, satisfies **AC-3**, **AC-4**, **AC-5**, **AC-6**, **AC-7**
5. Thicken runs: input rules, admission and eviction, every failure outcome, disconnects, image checks, image delete; tests, satisfies **AC-6**, **AC-5**
6. Thicken egress: every parsing and range rule, tunnel caps and lifetimes; unit and integration tests, satisfies **AC-7**
7. Socket proxy allowlist test; isolation and escape suites with positive controls and the configuration inspection, satisfies **AC-1**, **AC-8**, **AC-9**, **AC-4**
8. `StartupCleanup`, `SandboxReaper`, project purge; tests, satisfies **AC-11**, **AC-3**
9. gVisor CI job and the unknown runtime test, satisfies **AC-10**
10. `ExecutorMetrics`, log rules and the log scan test, satisfies **AC-14**
11. Docs page, sidebar test, `deploy/README.md`, satisfies **AC-15**

## Consequences

**Positive**:
- One wall for builds, runs and later sites: features 55 to 61 and M8 call a few routes with limits and never touch Docker.
- Each part of the wall is proven by a test that also proves the target was reachable, so a test cannot pass because the target was down.
- An operator can turn on gVisor or narrow egress without a code change, and `executor status` says whether it works.

**Negative / tradeoffs**:
- A new required setting (`ORVANO_EXECUTOR_TOKEN`) for every self hoster, and a fourth third party image (the socket proxy).
- Functions reach the internet only through HTTP proxy settings: a client that ignores `HTTPS_PROXY`, or a non HTTP protocol (a direct Postgres or SMTP connection to an outside server), gets no route. Feature 55's shims set up the proxy for each runtime's HTTP stack.
- The subnet pool caps active projects at 256 by default, and the operator must pick a pool that does not clash with their network.
- The executor becomes the hub every sandbox talks to; its egress proxy adds latency and is a single point of failure for function egress. One executor per Docker daemon and instance.
- The socket proxy narrows what a buggy executor can do but does not contain a compromised one (Residual risks).
- The isolation suite starts several containers and adds a few minutes to the test run; the gVisor job adds a CI job.

**Neutral**:
- The AppHost now builds the executor image, so a contributor's first `dotnet run` of the AppHost takes longer.
- No database change, no public endpoint, no contract or SDK change.

## Follow-up

- [ ] Replace or front the socket proxy with one that also checks container create bodies and queries (no `Privileged`, no `CapAdd`, no volume mounts, `/commit` only of `orvano-sb-` containers, `images/create` only of allowed references), closing the compromised executor gap ([#84](https://github.com/orvanohq/orvano/issues/84))
- [ ] Feature 55: the runtime base images implement the in container contract, set each runtime's HTTP stack to use the proxy, fill `Builds:BaseImages` and confirm `BuildHosts`; it also adds the worker queue and live build logs
- [ ] Feature 56: per function limits and concurrency into `SandboxLimits`, secrets into `env`, image retention through `DeleteImageAsync`, and `project.deleted` calling `ForgetProjectAsync`
- [ ] Feature 57: a route from a sandbox to the Orvano API (the instance's public host through the egress proxy even when it resolves to a private address), and invocation log capture
- [ ] The first run setup check (design spec, First run) shows `executor status`
- [ ] Document user namespace remapping, rootless Docker and xfs project quotas as further host hardening on the docs page once tested
