# 0101. Security follow-ups

**Date**: 2026-12-23
**Status**: Accepted

## Summary

The security review (spec 0097) fixed every high finding and left 17 medium and low ones as follow ups. This spec fixes them before the public beta, each with a test that fails first, or a check in the smoke test or `release-test.sh` where a test cannot show it. One finding (SR-07) gets its safe part here and stays open for the rest. Nothing changes in how an app calls Orvano; a self hoster gets one new small container, a non root Caddy and a few new settings.

## Requirements

**User stories**:
- As a self hoster, I want one tenant or stranger never to slow down, block or observe another, so that I can host people I do not know.
- As a project owner, I want the rules I set to hold for agents, channels and approvals alike, so that there is no side door.
- As an operator, I want the shipped stack to run with the fewest rights it needs, so that one broken part does not open the rest.

**Acceptance criteria** (one per finding; the ID in brackets is the finding):
- **AC-1** (SR-03): refused credentials from one caller never make Orvano refuse a credential it accepted or issued in the last day, and each project's sandboxes count on an address of their own, which only the executor can set.
- **AC-2** (SR-04): the SQL console's login can run no function that takes an instance wide lock, sends a notification or writes a logical message. A server where that cannot be ensured answers the console `503` `db.sql_unavailable` with the reason, and everything else keeps working.
- **AC-3** (SR-05): no outbound request to a URL a tenant chose connects to an address of the host's own public names, also under Compose, where the container cannot see them.
- **AC-4** (SR-06): with the default Compose file on Docker 27 or newer, an IPv6 client reaches `orvano` with its own address. A host that cannot do it still installs, and the CLI says so.
- **AC-5** (SR-07, the safe part): a build's disk cap is enforced by Docker where its storage driver can (`Executor:Builds:DiskQuota` `auto`, `required` or `off`), no single file may pass the cap on any host, and the watch reacts to a fast fill within a fraction of a second. SR-07 stays open.
- **AC-6** (SR-08): with several projects waiting, transform slots go round the projects in turn, one project never fills the queue, and a project alone still uses every slot.
- **AC-7** (SR-12): an approval runs only while its agent token and its issuer's membership are held, so a revoke, removal or role change lands wholly before the run (which is then voided) or wholly after it.
- **AC-8** (SR-13): console sign in is limited by failures per address as well as per email, before any password is hashed, and good sign ins never count.
- **AC-9** (SR-14): an anonymous `Idempotency-Key` answers only a request equal to the one that made it; another request with the same key runs as its own and learns nothing.
- **AC-10** (SR-17): a table channel refuses, with one answer, every caller whose read rules can never match a row, as a bucket channel does; so it never confirms a table the REST list hides.
- **AC-11** (SR-19): a project's SMTP host is checked by the outbound guard's rule, own addresses included; no second list of denied ranges exists.
- **AC-12** (SR-20): every Docker request passes `docker-guard`, a process of its own that refuses every route it does not list and checks create, connect, commit and pull requests by its own code; the executor cannot reach the socket proxy.
- **AC-13** (SR-21): Caddy runs as a non root user with no capabilities and a read only root, every image in `compose.yaml` is pinned by digest, and `Webhooks:AllowHttp` is checked at startup. An upgrade keeps Caddy's certificates.
- **AC-14** (SR-22): a forwarded header counts only when it comes from a host named in `Api:ProxyHosts` (Compose: `caddy`).
- **AC-15** (SR-23): a GitHub delivery is acted on at most once per signed body, whatever its unsigned headers say.
- **AC-16** (SR-24): `pnpm audit` reports no known advisory, and the docs site builds and passes its tests.
- **AC-17** (SR-26): an agent without `admin` cannot create a user while the project's sign up is off: `403` `agent.approval_required`.
- **AC-18**: the threat model, spec 0097's findings, the scope, the settings page and the security page match the result, and `ThreatModelDriftTests` passes. An open finding is public only by its ID, severity, boundary and invariant.

## Decision

**Chosen option**: Option 1: fix each finding where its invariant is decided, and add one new process only where a second independent check needs one.

**Implementation skills**: `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`) · `caddy-reverse-proxy` (`dimdasci/vps-setup`, `.claude/skills/caddy-reverse-proxy/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`)

## Feature design

### Who is calling (AC-1, AC-8, AC-9, AC-14)

- **Forwarded headers (AC-14).** A new stage right before stage 1 removes `X-Forwarded-For`, `-Proto` and `-Host` unless the peer is an address of a name in `Api:ProxyHosts`. The setting is one comma separated string, checked at startup. Names resolve in the background every 30 seconds and once more on a miss, at most once a second; a failed lookup keeps the last answer. An empty list turns the stage off, so the AppHost and a run without Compose behave as today. The range check of `Api:TrustedProxies` stays after it. Compose sets `ORVANO_PROXY_HOSTS` (default `caddy`).
- **Sandbox source (AC-1).** The executor's API route adds `Orvano-Sandbox-Source: v1.<address>.<unix seconds>.<hex HMAC-SHA256>`. The address is the executor's own on that project's network (the local address of the proxy's accepted socket, `ProjectNetwork.ExecutorAddress`), so each project has one. The value is read from the right, since an address holds dots. The HMAC key is derived from `Executor:Token` with the label `orvano.sandbox_source.v1`, and the MAC covers the version, address and time. `ApiRoute` drops any copy a sandbox sends. A step right after stage 1 always removes the header, and makes the address the request's peer only when the MAC matches and the time is within 60 seconds.
- **Recently accepted credentials (AC-1).** Each `RejectionLimiter` remembers a keyed hash (a random key per process) of each credential a check accepted or this process issued: sessions, keys, tokens, the rotated refresh token, emailed links, OAuth states and codes. Two generations turn over every 12 hours, and a use moves an entry to the new one. Accepted credentials (at most 100,000 a generation) sit apart from the links, states and codes issued to a caller who proved nothing yet (at most 25,000), so a flood of those pushes no key out. `Allows(address, credential)` lets a remembered one past a full limiter from any address, and it is still read from the database as always. A credential that is then refused loses its entry and counts; a revoked or expired key loses its entry too. For an access token the signing key's ID with its project is what is remembered, because one read caches the key. A passcode (six digits) and a provider's ID token are never remembered; they count by address alone.
- **Sign in per address (AC-8).** A window of `AuthLimiter` by address (an IPv6 address by its /64, as `CallerKeys` does), apart from the limits an operator may turn off. An attempt is counted before the email throttle and before hashing, so guesses sent at once cannot pass together, and given back when it succeeds or the hasher is busy. An unknown email counts like a wrong password. An address at `Auth:SignIn:MaxFailuresPerAddress` (default 50) in `Auth:SignIn:FailureWindow` answers the `429` `auth.sign_in_throttled` of the email throttle. The account page's password check uses the same limit. With `ORVANO_IPV6=false` every IPv6 client shares one address here.
- **Anonymous idempotency (AC-9).** The scope of an anonymous caller becomes the hash of its address, the `Orvano-Project` and `Content-Type` headers and the keyed request hash. A caller sending the same key with another body gets its own run instead of `422`. The one case that must replay, spec 0021's `202` with `Retry-After`, repeats the same request, so it still does.

### Fairness and access (AC-6, AC-7, AC-10, AC-17)

- **Transform gate (AC-6).** `Join` takes the project. Waiting work sits in one queue per project; a free slot goes to the next project in turn that has work it may start. Limits: 4 × `MaxConcurrent` waiting in all as today, of which one project holds at most half; guests hold at most `MaxConcurrent` − 1 slots when it is 2 or more, else the one slot as today; while another project waits, a project already holding a slot goes behind one holding none. The queue timeout, sharing of equal work and remembered `422`s stay.
- **Approval hold (AC-7).** `AgentCap` reads the token `FOR SHARE` in the decision's transaction, and the issuer's membership through a new `IMembershipDirectory.HoldByAccountAsync(connection, transaction, account)`, which reads the member row `FOR SHARE` (as `IProjectDirectory.HoldAsync` does for a project). Both last until the decision commits, after the target ran. A token revoke, a role change and a member removal wait for it at most 10 seconds (`lock_timeout`), then answer `503` `service.unavailable` with `Retry-After` and change nothing, so a long migration never queues them up. Lock order: approval, token, member.
- **Channel parity (AC-10).** `TableRules.OpenTo` uses the evaluator's `CanEver(caller, Read)`, as `BucketRules.OpenTo` does. A table closed to a caller in REST has no list that can match, so it is refused here too. A caller who may only create gets the refusal as well: it could never receive an event.
- **Agent created users (AC-17).** `user.create` asks `SignInGate`'s sign up setting for an agent without `admin`, under the same read the sign up flows use. The `create_user` tool text says so.

### Where Orvano connects (AC-3, AC-11)

`OwnAddresses` (Infrastructure, `Outbound/`) holds this machine's interface addresses plus those of the hosts of `Api:PublicUrl` and `Sites:BaseUrl` and of `Sites:Domains:RoutingAddresses`. It refreshes when older than a minute, before a guarded connect; a failed lookup keeps the last answer. A name that does not exist is an answer (no address), which is normal for a sites domain with only a wildcard record. Until each name has had one answer since the start, guarded connects are refused as a failed lookup and retried like one. `Outbound:OwnAddresses` (Compose `ORVANO_OWN_ADDRESSES`, one comma separated string checked at startup), when set, replaces the lookups: for a server behind a CDN whose addresses other sites share, or behind NAT. `GuardedConnector` checks through it for webhooks, GitHub, client metadata and SMTP. `Webhooks:AllowPrivateRanges` still lifts an own address, for an operator who wants webhooks to their own functions. SMTP uses `GuardedConnector.ResolveAsync`; `Email:Smtp:AllowPrivateHosts` still turns the check off.

### The SQL console (AC-2)

`DatabaseGrants.HardenAsync` first grants, then revokes: every `pg_catalog` function named `pg_advisory_*` or `pg_try_advisory_*`, `pg_notify` and `pg_logical_emit_message` goes to the app login and leaves `PUBLIC`. The owner login can do this as a superuser (Compose). Where it is not one, an administrator runs one documented `DO` block in the database, which for each of those functions grants it to the owner login with grant option, grants it to the app login, then revokes it from `PUBLIC`, in that order so a running server keeps working. Startup finds nothing left to do. The block is per database, so it is run again after an instance restore or a move, and the docs page says so. The test fixture runs the same block, because its owner is no superuser. A backup of a changed database must restore on both kinds of owner. `SqlRunner` asks, on the login's own connection before the caller's text, whether it can still run any of them, and answers `503` `db.sql_unavailable` if so. `SqlFunctionCatalogTests` compares every volatile function the login can run with a reviewed list, so a new Postgres version cannot add one unseen.

### The sandbox (AC-5, AC-12)

- **`docker-guard` (AC-12).** The executor image started with the argument `docker-guard`: a separate container and process, with code under `Orvano.Executor/Guard/` that shares nothing with `SandboxPolicy` or `DockerModels`. Networks: the executor and the guard share `docker`; the guard and the socket proxy share a new internal network `docker-socket`; the proxy takes requests only from the guard. The guard asks Docker's DNS for the executor's address on every request, with no cache, and refuses any other caller; it passes requests and answers through as streams. It refuses every method and path that is not on its own list, compared as sent: a path with `%`, `//`, `..` or a version other than the executor's is refused, and so is a query key not listed for its route. For the kinds of body that make something it reads at most 2 MiB, parses JSON strictly (a name not in the table below, in another case or twice is refused, because Docker ignores case and takes the last), checks, and sends a body rebuilt from what it checked. An archive upload is streamed with no body limit of the guard's own.

  | Request | What the guard accepts |
  |---|---|
  | `containers/create`, query | `name` alone, `orvano-sb-*` |
  | `containers/create`, free values | `Image`, `Hostname`, `WorkingDir`, `Env`, `Cmd` as strings; `Labels` exactly `orvano.sandbox`, `orvano.instance` and `orvano.project` |
  | `containers/create`, fixed | `User` `10001:10001`; `Entrypoint` `[""]`; the five attach and terminal flags and `NetworkDisabled` false |
  | `HostConfig`, fixed | `CapDrop` `["ALL"]`; `SecurityOpt` exactly `no-new-privileges:true` and `seccomp=builtin`; `Privileged`, `AutoRemove`, `PublishAllPorts` false; `Init` true; `RestartPolicy` `no`; `Tmpfs` only `/tmp`, mounted `rw,nosuid,nodev` with a size; `LogConfig` `json-file` with only `max-size` and `max-file` |
  | `HostConfig`, bounded | `Memory`, `NanoCpus`, `PidsLimit` above zero; `MemorySwap` equal to `Memory`; `ShmSize` from zero; `OomScoreAdj` from zero; `Ulimits` only `nofile` and `fsize`; `StorageOpt` only `size`; `ReadonlyRootfs` true, or false for a build (its name says which); `Runtime` absent, `runc`, `runsc` or the one in `Guard:Runtime` |
  | `HostConfig`, never | `CapAdd`, `Binds`, `Mounts`, `Devices`, `VolumesFrom`, `Links`, `ExtraHosts`, `Dns`, `Sysctls`, `PortBindings`, `PidMode`, `IpcMode`, `UTSMode`, `UsernsMode`, `CgroupnsMode`, `GroupAdd`, `OomKillDisable`, when present at all |
  | The network of a container | `NetworkMode` `orvano-sb-*`, and `EndpointsConfig` holding that one name with at most an IPv4 address |
  | `networks/create` | `Name` `orvano-sb-*`; `Driver` `bridge`; `Internal` true; `Attachable`, `EnableIPv6` false; `CheckDuplicate` true; `IPAM` driver `default` with one private IPv4 subnet of /24 or smaller and no gateway; `Options` exactly `inhibit_ipv4` and `enable_icc` of the bridge driver, `true`; the same three labels |
  | `networks/*/connect` | the container is the executor's own (`Guard:ExecutorHost`), with exactly the private IPv4 address the executor takes on a project network (`.2`) (amended 2026-12-31, SR-29: a sandbox container gets its one network in its create body and never joins another) |
  | `networks/*/disconnect` | the container is the executor's own or `orvano-sb-*`, with `Force` true |
  | `commit` | query `container` (`orvano-sb-*-b-*`), `repo` (`orvano-sb-img/*`), `tag`, `pause`; the six config fields the executor sends; never `changes` |
  | `images/create` | query `fromImage` and `tag` alone; no body, no `X-Registry-Auth` |

  A value the table fixes is refused, never corrected. The exact values are read from `SandboxPolicy` once and written again by hand in the guard; a unit test runs every body the policy builds through the guard.
  Any refusal is `403` in Docker's error shape and a warning naming the field, never the value. The proxy's route list stays the second wall. It listens on port 2375 and answers `/healthz` for its health check. `Executor__Docker__Url` becomes `http://docker-guard:2375`; `ORVANO_DOCKER_PROXY_URL` now names what the guard calls (`Guard:Upstream`), and `ORVANO_SANDBOX_RUNTIME` goes to both. The proxy's `-allowfrom` becomes `docker-guard`. The AppHost and the executor's test environment run the guard the same way, and the CLI's service lists name it.
- **Build disk (AC-5).** `Executor:Builds:DiskQuota`: `auto` sets `StorageOpt` `size` when Docker takes it, `required` refuses to build where it does not (`503` `sandbox.disk_quota_unavailable`, a new code of the control API, whose hint names the setting), `off` never sets it. Whether Docker takes it is learned from the first build itself: a create refused for its storage option is sent once more without it under `auto`, and the answer is kept until the executor restarts, so no probe container or image is needed. With Docker's containerd image store `auto` leaves the size out and `required` refuses, without asking. A build that ends on an error with its disk full reports `disk_limit`. Every build container gets the `fsize` limit at the cap. `WatchDiskAsync` also reads the free space of the executor's own root every 100 ms and measures the container at once when it fell by more than the build's remaining room.

### The stack (AC-4, AC-13, AC-16)

- **IPv6 (AC-4).** A new network `client`, which only `caddy` joins beside `edge`, gets `enable_ipv6: ${ORVANO_IPV6:-true}`; Docker 27 and newer gives it a private IPv6 range itself, already inside the trusted ranges. `server init` and `server upgrade` test it on the host: they create and remove an internal network `orvano-ipv6-check` with `--ipv6`, and write `ORVANO_IPV6=false` with a printed reason when Docker refuses it. That covers an old Docker, a kernel without IPv6 and address pools without an IPv6 range. A value already in `.env` is never changed. It is a network of its own because Compose cannot change one that is in use: with IPv6 on `edge`, `docker compose run` and `up` failed on a server from before (found by the review). So a network a release shipped never changes its settings, and a CLI test holds that. The dev layer turns it off (it serves loopback only). Compose recreates a network whose IPv6 setting changed, but a container whose own settings did not change then fails to start on the old one; `docker compose down`, then `up -d`, always works, and the README says so.
- **Caddy (AC-13).** User `1654:1654`, `cap_drop: ALL`, `read_only`, a `/tmp` tmpfs. The image is built with `XCADDY_SETCAP=0`, since a binary carrying a file capability cannot start with none allowed. Docker lets a container's non root process bind 80 and 443. A one shot service `caddy-volumes` (same image, root with only `CHOWN` and `DAC_OVERRIDE`, no network) gives `caddy-data` and `caddy-config` to that user before Caddy starts, so an upgrade keeps its certificates.
- **Pins (AC-13).** `postgres`, `wollomatic/socket-proxy` and Mailpit carry `@sha256:` index digests, moved by the `docker-compose` entry already in `dependabot.yml`; `release-test.sh` fails on an image with neither a digest nor `ORVANO_VERSION`.
- **`Webhooks:AllowHttp` (AC-13).** Startup refuses it unless `Api:PublicUrl` is a loopback host or `Webhooks:AllowPrivateRanges` is set, naming the setting.
- **Dependencies (AC-16).** Parents first; a narrow override in `pnpm-workspace.yaml` only where no parent has the fix, with a comment saying when it goes.

### GitHub deliveries (AC-15)

`github.deliveries` gains `body_hash` (SHA-256 of the signed body, unique, `bytea`, required). The insert does nothing on either conflict, and a conflict answers `duplicate`. The event type must fit the signed body (`push` has `ref` and `after`; `pull_request` has `pull_request` and `number`; `ping` has `zen`), or `400` `github.delivery_invalid`. A redelivery by GitHub of a delivery that failed still works, because a failure rolls the row back.

**Data model sketch**: one new column, `github.deliveries.body_hash`. Everything else new is in memory. No new event, so no new audit action.

**API surface**: no new endpoint.

| Endpoint | Change | Key errors |
|---|---|---|
| `POST /v1/users`, `create_user` | refuses an agent without `admin` when sign up is off | `403` `agent.approval_required` (declared today) |
| `POST /v1/db/{database}/sql` | refuses when the login is not contained | `503` `db.sql_unavailable` |
| `POST /v1/account/session` | a second reason for the throttle | `429` `auth.sign_in_throttled` (declared today) |
| `POST /github/webhook` | the type must fit the body | `400` `github.delivery_invalid` |

**Value sourcing**:
| Action | Value | Source |
|---|---|---|
| Sandbox source header | address | the executor's address on the project's network (`ProjectNetwork.ExecutorAddress`) |
| Sandbox source header | key | HMAC of a fixed label under `Executor:Token`, on both sides |
| Own addresses | host names | `Api:PublicUrl`, `Sites:BaseUrl`, `Sites:Domains:RoutingAddresses`, or `Outbound:OwnAddresses` |
| Proxy check | addresses | Docker's DNS answer for each name in `Api:ProxyHosts` |
| Transform turn | project | the file's own project, never the caller's |
| Sign in limit | `Retry-After` | the end of the address's window |
| Guard, connect | the executor's container ID | its host name, sent as the executor sends it today; the guard reads the container's address by DNS and compares |
| `ORVANO_IPV6` | true or false | whether Docker creates the test network |

**Key invariants**:
- No remembered credential grants anything: every credential is still read on every request.
- The executor holds no address of the socket proxy and shares no network with it.
- A revoke that has answered is seen by every later approval.

**Configuration required**:
- `ORVANO_PROXY_HOSTS` (`Api:ProxyHosts`, default `caddy` in Compose): who may set forwarded headers
- `ORVANO_OWN_ADDRESSES` (`Outbound:OwnAddresses`, default empty): the server's public addresses, when DNS does not give them
- `ORVANO_IPV6` (default `true`): IPv6 on the `client` network
- `ORVANO_BUILD_DISK_QUOTA` (`Executor:Builds:DiskQuota`, default `auto`)
- `Auth:SignIn:MaxFailuresPerAddress` (default 50)
- `Guard:Upstream`, `Guard:ExecutorHost` and `Guard:Runtime` (set by Compose): what the guard calls, whom it may connect, and the one extra runtime it lets pass

**Critical test scenarios**:
- Happy path: a sandbox floods wrong keys; another project's sandbox and a caller with a known key on the same address still get answers, verifies **AC-1**
- Failure case: a revoke started while an approved plan runs waits, and one that finished first voids the plan, verifies **AC-7**
- Auth/permission: a privileged, bind mounting or case varied create body sent to the guard gets `403` and Docker never sees it, verifies **AC-12**
- Upgrade: a stack with root owned Caddy volumes comes up with its certificate kept, verifies **AC-13**

## Migration plan

**Phases**: one release. The `InitialGitHub` baseline is regenerated (until v1.0 dev databases are recreated).
**Rollback strategy**: `orvano server rollback` as in spec 0095. The older Caddy runs as root and reads the files whoever owns them; the older image restores grants it needs at startup, because the app login keeps its own grants.
**Risk points**: Compose cannot change a network that is in use, so IPv6 sits on a new one, `client`; changing `ORVANO_IPV6` later needs `docker compose down` first. A one shot service must not count as a failed one in `ServerStack`.
**Verification**: the smoke, restore and upgrade tests.

## Build plan

Tracer Bullet: each group goes from failing test to fix to green and is one commit.

1. Limits and addresses: proxy hosts, sandbox source, accepted credentials, sign in per address, anonymous keys, satisfies AC-1, AC-8, AC-9, AC-14
2. Database and approvals: the function grants and the console's check, the approval hold, the delivery hash, satisfies AC-2, AC-7, AC-15
3. Outbound: `OwnAddresses` in the guard, SMTP on the guard, satisfies AC-3, AC-11
4. Fairness and access: the transform gate, channel parity, agent created users, satisfies AC-6, AC-10, AC-17
5. The sandbox: `docker-guard`, the disk quota, `fsize` and the faster watch, satisfies AC-5, AC-12
6. The stack: IPv6, Caddy, pins, the `AllowHttp` check, the CLI, the smoke, restore, upgrade and release checks, satisfies AC-4, AC-13
7. Dependencies, satisfies AC-16
8. The threat model, spec 0097, the scope and the docs pages, satisfies AC-18

## Consequences

**Positive**:
- Every finding of the first review is closed or, for one, narrowed, before strangers run Orvano.
- A bug in the executor's own policy no longer reaches Docker unchecked.

**Negative / tradeoffs**:
- One more long running container (about 60 MB of memory) and a one shot one.
- A new field on a sandbox container now goes in two places, on purpose.
- A webhook to the instance's own address is refused under Compose too, unless the operator allows it.
- On a Postgres where nobody can run the one statement, the SQL console stays off.

**Neutral**:
- The memory of accepted credentials is per process and starts empty; right after a restart a busy shared address can meet a full limiter as today.
- One project alone may fill only half of the transform queue.

## Follow-up

- [ ] SR-07 (Medium, B11, B12): a build never uses more than its caps

## Rationale

See [rationale.md](rationale.md).
