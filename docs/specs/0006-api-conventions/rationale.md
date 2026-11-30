# 0006. Rationale: API conventions

The build spec is [index.md](index.md). This file holds the reasoning. `/develop` does not need it.

## Context

Orvano's promise is that an agent can build a whole app against the API without a person stepping in. That only works when every endpoint behaves the same way: the same error shape, the same way to page a list, the same safe retry, the same dry run. Feature 8 is where those rules are built once. About ninety later features add endpoints on top, and three SDKs, the CLI and the MCP tools are generated from what those endpoints look like. A rule that changes after that is a breaking change in five places.

The design spec names the rules (problem+json with `code` and `hint`, cursor pages, `Idempotency-Key` for 24 hours, `Orvano-Dry-Run`, `RateLimit-*` headers, `snake_case`, `client` and `server` tags) but not how they behave at the edges. It does not say what a list looks like, what happens to an unknown field, whether a retried `DELETE` is safe, what a dry run sends back, or what a retry gets when the server died halfway. It also says "every POST" for idempotency where `AGENTS.md` says "every mutating endpoint".

Forces that shape the answer:

- **No endpoint exists yet.** The first real `/v1` endpoints arrive with features 12 to 15. Whatever feature 8 builds has to be proven without them, and has to apply to them without each author remembering to opt in.
- **The app login can only insert into `core`**, and the outbox writer already runs inside every change's transaction, also inside a tenant transaction ([spec 0005](../0005-platform-data-model-tenancy/index.md)). Anything that must commit together with a change has a ready place to live.
- **One process, one Postgres, no Valkey** ([spec 0001](../0001-stack-architecture/index.md)). Rate limit counters live in memory. The idempotency store is a Postgres table.
- **Sign in does not exist yet.** Rate limits per caller, idempotency scopes per caller and the tags' enforcement all need a caller. Feature 8 must work with no caller today and pick the caller up from `ITenantContext` once features 12, 15 and 18 set it.
- **Secrets are shown once and stored only as a hash** (design spec, Security). A store that replays saved responses must not become a second copy of every new API key.
- **`orvano` sits behind Caddy.** Without a rule for forwarded headers, every request looks like it came from Caddy.
- **Dry runs are the headline agent feature.** A dry run that quietly applies a change would destroy trust in the whole product, so "it rolled back" needs more than a code convention behind it.

Not deciding means each module invents its own answers, the contract pipeline (feature 9) freezes whatever came first, and the SDKs inherit the mix.

## Options considered

### Option 1: One shared pipeline that every endpoint passes through

All the rules live in `Orvano.Infrastructure` as middleware plus one `/v1` route group. A module maps its endpoints into that group and gets every rule without writing a line for it. Idempotency marks its key inside the change's own transaction through the outbox writer. A dry run runs the real handler and rolls back, with a database trigger as a backstop. Convention tests read the endpoint list and fail a `/v1` endpoint that breaks a rule.

**Pros**:
- A new endpoint cannot forget a rule, because it never opts in.
- Errors in a dry run are the errors of the real call, since the same code ran.
- A retry can never apply a change twice, even when the server dies between the commit and the response.
- One place to fix when a rule turns out wrong.

**Cons**:
- The most machinery up front: several middlewares, one table, one trigger, changes to the outbox writer and to both commit points.
- Hidden behaviour. A handler author has to know that a commit may roll back in a dry run and that the response must be built before the commit point.
- The pipeline order matters and is easy to break by moving one line in `Program.cs`.

### Option 2: A toolbox each endpoint opts into

The same pieces, offered as endpoint filters and helpers. Each endpoint adds `.WithIdempotency()`, `.WithDryRun(plan)` and so on, and writes its own dry run plan. Idempotency claims the key, runs the handler and saves the response afterwards.

**Pros**:
- Explicit. Reading an endpoint shows exactly which rules apply.
- Each piece is small and easy to follow.
- No trigger, no change to the outbox writer.

**Cons**:
- Every author must remember every rule on every endpoint, across ninety features and many agent written changes. Drift is certain.
- A hand written plan is a second code path that can disagree with the real one.
- If the server dies between the commit and the save, a retry runs the change again.

### Option 3: Lean on what the platform and Caddy already give

Use ASP.NET Core's `UseRateLimiter` and default `ProblemDetails`, the default validation response, rate limits and security headers in Caddy, and leave retry safety to clients.

**Pros**:
- By far the least code to write and own.
- Well known behaviour with public documentation.

**Cons**:
- `UseRateLimiter` cannot put `RateLimit-*` headers on a successful response and does not report when a window resets.
- The default problem and validation shapes lack `code`, `hint`, `docs_url` and `request_id`, which the design spec requires.
- Rules in Caddy do not exist when `orvano` runs under Aspire or behind another proxy, and Caddy cannot see who the caller is.
- No idempotency and no dry run at all, which are two of the product's stated differences.

## Rationale

Option 1 wins because of who writes the endpoints. Most of them will be written by coding agents working from a spec, one feature at a time, and the first force above says none of them exist yet. A rule that an author must remember will be forgotten somewhere. A rule that the route group applies cannot be. That is worth the hidden behaviour, and the hidden parts are few enough to list in `server/AGENTS.md`.

The transaction work is cheaper than it looks, because spec 0005 already put the outbox writer inside every change's transaction. Marking the idempotency key there is one more statement in a place every change already visits. The same writer is where a dry run learns which events would fire, and where the commit backstop hooks in. Option 2 would need each handler to do that by hand.

Option 3 is right about one thing: use the platform where it fits. The spec keeps `System.Threading.RateLimiting` for partitions and cleanup, data annotation attributes for request rules, ASP.NET Core's forwarded headers and exception handler, and EF Core's own interceptor for the dry run commit point. It only writes its own code where the built in part cannot meet the design spec.

Calls on single dimensions, each with its runner up, are listed under *Decision* in [index.md](index.md), because `/develop` needs them.
