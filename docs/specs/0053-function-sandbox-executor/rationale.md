# 0053. Function sandbox and executor: rationale

## Context

Orvano runs code its users upload (functions in M5, Next.js sites in M8). That code is untrusted by definition: a project's function may be written by anyone who can deploy to that project, including an AI agent. The design spec (Functions, Sandbox; Security) fixes the shape: each function runs in its own Docker container with CPU and memory limits, a read only root filesystem and no access to Orvano's internal network; build sandboxes get an egress allowlist; warm containers are kept; gVisor is an optional hardening; the executor talks to Docker only through a restricted socket proxy, never the raw socket. Spec 0002 already put the executor on its own internal network with no route to Postgres. Feature 54 is the first M5 feature and the base every later functions and sites feature builds on, so the scope marks it Beta: a gap here hands over the server.

The forces: the operator runs one Linux server with Docker Compose and no orchestrator, so the wall has to be built from Docker's own primitives (networks, cgroups, seccomp, capabilities, runtimes) plus whatever Orvano ships in its containers; nothing may need host configuration beyond what Compose does, except gVisor, which is optional. Docker's socket is root on the host, so whatever holds it is the most sensitive piece. The same server holds Postgres, the master key (in `orvano`'s environment) and every other tenant. Functions still need to reach the internet (payment providers, email APIs, the Orvano API itself) and builds need package registries. Contributors run the stack through the Aspire AppHost on macOS and Linux, CI runs on GitHub's Ubuntu runners (Docker Engine 28 at the time of writing), and the tests must prove isolation against a real Docker daemon, not mocks.

If this is not decided now, features 55 to 58 each invent their own container setup, and the first time a wall is missing is when a tenant finds it.

## Options considered

### Option A: One shared sandbox network for every function, raw HTTP to containers, a stock socket proxy

Every function container joins one internal network with the executor; the executor calls containers by address; egress goes through an off the shelf HTTP proxy container (such as Squid or Smokescreen); Docker through `tecnativa/docker-socket-proxy`.

**Pros**:
- Fewest moving parts in the executor: no subnet allocation, one network for all.
- A battle tested egress proxy (Smokescreen exists for exactly this job: deny internal addresses, allowlist hosts).

**Cons**:
- Every tenant's containers share a layer 2 segment: project A's function can connect to project B's function's ports directly, past every check `orvano` makes.
- Turning inter container traffic off on that bridge (`enable_icc=false`) also cuts the executor off from the containers.
- Two more third party images (egress proxy and socket proxy), and Smokescreen publishes no official image, so Orvano would build and ship it.
- `tecnativa/docker-socket-proxy` allows by API section: once containers are allowed, the executor can inspect any container (and read `orvano`'s master key from its env), archive into Postgres's container or kill it.

### Option B: Per project internal networks, the executor's own egress proxy, wollomatic's path filtered socket proxy, builds as committed containers (chosen)

Each project gets its own internal bridge network with no host address (`inhibit_ipv4`), holding only its containers and the executor; the executor's egress proxy on that network is the only way out and checks host, port and resolved address; Docker through `wollomatic/socket-proxy` with method and path regexes that allow only `orvano-sb-` names and no bind mounts; builds run in the same hardened container shape and are committed into images.

**Pros**:
- Tenants are separated at the network layer, and the egress proxy knows which project each connection belongs to from the network it arrived on.
- Name prefixed paths keep the executor away from every container it did not make, including `orvano` and Postgres, even if the executor is compromised.
- One container shape for builds and runs, checked by one policy class, and no BuildKit (whose `RUN` steps get a default bridge with full internet and cannot join a custom network).
- Egress rules live in Orvano's code beside the tests that prove them, with no new image.

**Cons**:
- The executor allocates subnets and joins one network per active project, which caps active projects by the pool (256 by default) and needs a pool that does not clash with the operator's networks.
- Orvano writes and owns an egress proxy, which parses untrusted bytes.
- The socket proxy still does not check create bodies, so a compromised executor could ask for a privileged container.

### Option C: No network at all (`--network none`), requests and egress over Unix sockets in a shared folder

Containers get only a loopback interface; the executor and the container exchange requests through Unix sockets in a shared volume, and egress goes through a socket the executor serves.

**Pros**:
- The strongest network wall: a container has no IP stack beyond loopback, so there is nothing to reach.
- No subnets, no pool.

**Cons**:
- Every runtime's shim needs a local forwarder from a TCP port to the Unix socket, since HTTP clients do not speak proxy over Unix sockets.
- gVisor refuses host Unix sockets unless the operator adds `--host-uds` to its runtime arguments, which turns the optional hardening into a fiddly one.
- Shared volumes between the executor and tenant containers are a new mount (the socket proxy would have to allow it), and the socket files become a cross tenant surface of their own.
- Sites in M8 (Next.js servers) and ordinary tooling expect a network.

### Option D: Orvano's own body checking socket guard instead of a stock proxy

Same as Option B, but the socket proxy is a mode of the executor binary (`orvano-executor socket-guard`) run in its own container with the socket, which allows the same routes and also parses each create body and refuses `Privileged`, `CapAdd`, binds, host namespaces, other runtimes and networks outside the pool.

**Pros**:
- Closes the last gap: even a fully compromised executor could not get a privileged container.
- The policy that builds bodies and the policy that checks them can share tests.

**Cons**:
- Orvano code running as root with the raw socket: a bug in the guard is worse than a bug in the executor.
- More to build and prove in this feature (a streaming reverse proxy for logs and archives, body parsing for every create shape), and it departs from the design spec's choice of a stock `docker-socket-proxy`.

## Rationale

Option B is the only option that separates tenants at the network layer without breaking the executor's path to its containers, and that is the gap that matters most: Option A leaves one tenant's code a TCP connect away from another's. Per project networks also give the egress proxy a free, unforgeable answer to "whose connection is this" (the network it arrived on), which a shared network can only answer by source address. `inhibit_ipv4` together with `internal` removes the host from the network entirely, and since Engine 25.0.5 internal networks no longer forward external DNS (the fix for CVE-2024-29018), so a sandbox cannot even leak data through name lookups. The subnet pool is the cost, and 256 active projects on one server is well past what a single Compose host serves in v1; the pool and prefix are settings.

The egress proxy belongs in the executor because the executor already sits on every sandbox network and already holds the map from addresses to projects; a separate proxy container would need that map too. The proxy is small (CONNECT and one plain request), bounded in size and time, written in managed code, and its rules (resolve once, check every address, connect to the checked one) are the standard defence against server side request forgery and DNS rebinding. Requiring HTTP proxy settings is a real limit (no direct database connections out), accepted because a transparent route out would need host firewall rules that Compose cannot set.

For Docker access, `wollomatic/socket-proxy` beats `tecnativa/docker-socket-proxy` because its method and path regexes let the executor address only containers, networks and images whose names start with `orvano-sb-`, and `-allowbindmountfrom` refuses bind mounts; tecnativa's section switches would let even a buggy executor read `orvano`'s environment and write into Postgres's container by name. wollomatic still checks only the path, so a fully compromised executor can get around it (a privileged create, a `volume` mount, a `/commit` naming another container in its query); the spec lists that as a residual risk. Option D would be stronger still, but it puts Orvano's own code next to the raw socket as root and doubles this feature's surface; with the executor's inputs bounded and authenticated, a compromised executor is a second failure, not a first. It stays recorded as a follow-up.

Building by committing a hardened container instead of using Docker's build API keeps one policy for everything tenant code touches, keeps builds on the same network and egress rules as runs, and avoids BuildKit's network modes, which offer only the default bridge, the host or nothing.

### Smaller calls made in this spec

- **A hand written Docker client** over `Docker.DotNet`: the executor uses about twenty routes, the proxy allowlist must match them exactly, and a small client with source generated JSON keeps every body visible to `SandboxPolicy`. Runner up: `Docker.DotNet` (maintained, v3.125), which hides the request shapes behind its own models.
- **API version 1.44, Engine 25.0.5 or newer**: every field used exists in 1.44, Engine 29 still accepts it, and 25.0.5 is the first release without external DNS on internal networks. Runner up: negotiating the newest version, which buys nothing used here.
- **A shared token plus the address check** for the control API: the address check stops sandboxes, the token stops everything else that can reach the executor (the host through the `egress` bridge). Runner up: the address check alone, which leaves the host's local users able to run containers as any project.
- **Default `RunHosts` of `*`**: most functions call third party APIs, and the private address rules already stop the dangerous destinations; operators narrow it. Runner up: deny by default, which breaks most functions on day one.
- **One invocation per container at a time**: a timeout can then kill the container without hurting another call. Runner up: concurrent requests per container, which feature 56 can revisit with its concurrency caps.
- **uid 10001 forced** on every container: no image can choose root. Runner up: trusting the image's `USER`.
- **The tests run the executor container from the test build's output** on the same base image as the Dockerfile, rather than building the image: seconds instead of minutes, while the Compose smoke test covers the real image.
- **An exit code of 137 the executor did not cause counts as out of memory** (amended 2026-12-13, [PR #106](https://github.com/orvanohq/orvano/pull/106), whose description holds the diagnostic run): Docker's `OOMKilled` alone missed 3 kernel memory kills in 120 calls on the GitHub runner, with no `oom` event either. Inside a sandbox the senders of SIGKILL are the kernel, the executor and the function itself; `dockerd` and an operator could also kill a container from outside, but no other sender is expected on a healthy host during a call. The executor cannot see who sent the signal; it infers that it did not, because it decides before any kill of its own and a purge takes the container out of the pool first. Runner up: reading the cgroup's `memory.events` or Docker's `oom` event, which do not work here: the cgroup is gone once the container exits, the executor has no host cgroup access, and the `oom` event is the very signal Docker dropped. An earlier fix ([PR #105](https://github.com/orvanohq/orvano/pull/105)) waited 5 seconds for a late flag and did not hold, because the flag never comes.
- **The Functions module appears now**, holding only the client and options: the client is exercised by the isolation suite from day one and features 55 onward add to it. Runner up: leaving the client to feature 55, which would leave this feature's orvano side untested.

## References

**Project sources**:
- `docs/design/spec.md`: Functions (Sandbox, Limits, Builds), Security, Hosting topology, Tech stack (function sandbox row)
- Spec 0001 (reference rules for the executor), spec 0002 (Compose networks, the executor placeholder, `ExecutorOptions`)
- `deploy/AGENTS.md` (only Caddy publishes ports; the executor reaches Docker only through `docker-socket-proxy`)
- `docs/scope/functions.md`, feature 54

**Practices & standards**:
- Least privilege for containers: drop all capabilities, no new privileges, read only root, non root user, default seccomp
- Server side request forgery defence: resolve once, check every address, connect to the checked address, deny private and special ranges
- Positive controls in negative tests: prove the target is reachable from outside the sandbox before trusting "unreachable" from inside

**Links**:
- wollomatic/socket-proxy: https://github.com/wollomatic/socket-proxy
- Tecnativa docker-socket-proxy: https://github.com/Tecnativa/docker-socket-proxy
- Docker bridge network driver options: https://docs.docker.com/engine/network/drivers/bridge/
- Docker Engine 28, hardening container networking by default: https://www.docker.com/blog/docker-engine-28-hardening-container-networking-by-default/
- Internal networks no longer forward external DNS (CVE-2024-29018 fix): https://github.com/moby/moby/pull/47589
- gVisor installation: https://gvisor.dev/docs/user_guide/install/
- Docker Engine API version history: https://docs.docker.com/reference/api/engine/version-history/
