# 0093. Metrics and tracing export: rationale

## Context

The design spec promises "`/healthz` and `/readyz`, structured JSON logs to stdout, optional Prometheus `/metrics`; OpenTelemetry export off by default" for self hosters, and "OpenTelemetry traces, metrics and logs from every process, with tenant and request id as attributes" in its observability section. Feature 97's scope: an optional Prometheus `/metrics` endpoint and an optional OpenTelemetry export, both off by default, that work and carry the project and request ID.

Much of the plumbing exists. `Orvano.ServiceDefaults` builds one OpenTelemetry setup for `orvano` and the executor: every Orvano meter (`OrvanoMeters`, pinned by `TelemetryMeterTests`), ASP.NET Core, `HttpClient` and runtime instrumentation, traces from ASP.NET Core and `HttpClient`, and logs through the OpenTelemetry logger provider. Export runs only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, which the Aspire AppHost does for contributors. Stage 2 already tags the server span with `orvano.request_id`. What is missing: any Prometheus endpoint, any Compose setting to turn export on, the project ID anywhere in telemetry, and any control over what the instrumentation libraries put in spans and logs. Today, with an endpoint set, a span carries `url.path` as sent (which can hold a signed link, a `/fn` path or a tenant's names), the query keys, `user_agent.original` and the `Host` header; an `HttpClient` span to a webhook carries the tenant's full URL, and some providers (Slack, Discord) put their secret in the path; exception events carry messages; logs carry exception messages and whatever a log template formatted.

The walls that constrain this: Caddy is the only service that publishes ports, and its three host blocks (the instance, the sites wildcard, the custom domain catch all) all proxy to `orvano:8080`; the Sites host branch (spec 0076) must keep every endpoint off site and custom domain hosts; sandboxed code reaches `orvano` only through the executor's API route; spec 0065 keeps every header, query, body, path as sent and secret out of the tenant log stream, with `CredentialPatterns` as the one redaction; the executor may reference only Wire and ServiceDefaults, and ServiceDefaults no repo project. Every setting is validated at startup.

Cardinality is the other force. A Prometheus label with an unbounded value (a request ID, a raw path) grows memory without limit in both Orvano and the operator's Prometheus. A self hosted instance usually has a handful of projects, but nothing stops one from having thousands.

## Options considered

### Option 1: `/metrics` on the main port behind a bearer token

Map `/metrics` on `8080` (API host only, not the host branches) and require `Telemetry:Prometheus:Token` as a bearer token.

**Pros**:
- Prometheus anywhere can scrape it through Caddy, with no Docker network change.
- One listener.

**Cons**:
- The endpoint is on the public internet, guarded by a long lived shared secret that sits in Prometheus's config; that makes it a Beta tier, security critical surface.
- Every host branch, rate limit and forwarded header rule has to keep it out of the wrong hosts, and a mistake there exposes it on a site or custom domain.
- A new secret to generate, rotate, validate and keep out of logs.

### Option 2: a separate metrics port that Caddy never forwards to, picked by local port (chosen)

A second Kestrel listener (`9464`, Prometheus's registered default for OpenTelemetry exporters) answers only `/metrics`, decided by the socket's local port before the API pipeline. Compose publishes nothing; Prometheus joins the `edge` network or the operator publishes the port to loopback. OTLP export keeps the existing switch, gains Compose settings, and every signal passes a scrubber.

**Pros**:
- Unreachable from the internet by construction: no Caddy block forwards to it, and no header can make the main port serve it.
- No secret to manage; Alpha tier.
- Reuses the one `MeterProvider`, so `/metrics` and OTLP show the same numbers.

**Cons**:
- The operator must put Prometheus on a Docker network or publish the port to loopback.
- Anything already on the `edge` or `data` network can read the metrics.
- Two listeners to configure without disturbing the main address.

### Option 3: OTLP only; Prometheus through a collector

Ship no `/metrics`; tell Prometheus users to run an OpenTelemetry Collector with its Prometheus exporter.

**Pros**:
- No listener at all; one export path.

**Cons**:
- Misses the scope's done when (an optional Prometheus `/metrics` endpoint).
- Makes every Prometheus user run and configure a collector.

### Option 4: `prometheus-net` beside OpenTelemetry

Use the popular `prometheus-net` library for `/metrics`.

**Pros**:
- Stable package with years of use.

**Cons**:
- A second metrics path: every Orvano meter would need a bridge or a second set of instruments, against the "reuse the OTLP wiring" constraint, and the two would drift.

## Rationale

Option 2 keeps the one rule that matters most for a self hoster, that turning monitoring on adds nothing to the public surface, without asking them to manage a token. Telling the port apart by `Connection.LocalPort` makes the wall independent of every host and header rule: the sites and custom domain branches, `X-Forwarded-Host` and a forged `Host` all act on requests that arrived on `8080`, where `/metrics` does not exist. Running it before `UseOrvanoApi` keeps the pipeline's stage list untouched and means a scrape costs no rate limit token, request ID or tenant log entry. Option 1 would make the same data public and security critical for the convenience of not joining a network. Option 3 skips half the scope. Option 4 violates the brief to reuse the existing wiring.

The project ID goes where it is bounded and useful: on `http.server.request.duration` (through ASP.NET Core's own `IHttpMetricsTagsFeature`, so no second request metric), on the server span and in the log scope. The request ID goes only on spans and logs; on a metric it would be a new series per request. A switch turns the metric label off, and the SDK's per instrument cardinality limit with its overflow series bounds memory either way. Setting the project in one helper at the two places that already establish it for the tenant log stream keeps one definition of "the request's project" for both.

Scrubbing is an allowlist for spans and a redaction for logs because their shapes differ. A span's useful content is a small, known set of typed attributes, so keeping only those is both safe against future library changes and cheap. Log lines are free text from our own templates; the tenant stream's `CredentialPatterns` is the one maintained list of secret shapes, so exported logs reuse it and add an email pattern (user emails matter in platform logs even where they are not secrets). The executor cannot reference `CredentialPatterns`, and duplicating it would split the one list, so the executor exports no logs; its traces and metrics are typed and pass the same span allowlist and views, and its logs stay on stdout where operators already collect them.

## Design interview (answered in this session)

The user chose fully autonomous feature sessions (2026-12-11): the questions below were answered with the recommendation and recorded here, not asked.

| Question | Answer | Why |
|---|---|---|
| How is `/metrics` protected? | A separate internal port, matched by local port; no token | No public surface; no secret to manage |
| Which port? | `9464`, configurable | The OpenTelemetry Prometheus exporter's registered default |
| Which metrics? | The existing meters, ASP.NET Core, Kestrel, `HttpClient`, runtime; no new meter | They already cover requests, the pipeline, jobs and every module |
| Project ID on metrics? | Only on `http.server.request.duration`, switchable, with the SDK cardinality limit | Bounded by the number of projects, which the limit caps anyway |
| Request ID on metrics? | Never; spans and logs only | One series per request otherwise |
| Does the executor export? | OTLP traces and metrics; no logs; no `/metrics` | A listener on the executor would be reachable from its sandbox networks (a wall change); its logs cannot pass `CredentialPatterns` |
| OTLP switch | The standard `OTEL_EXPORTER_OTLP_*` variables, already read by service defaults | "Reuse that wiring rather than adding a second path" |
| Span content | Allowlist of typed attributes; no events; no status description | Libraries add raw values; an allowlist survives their upgrades |
| Exported logs | `CredentialPatterns` plus an email pattern; exception type and stack trace only | One secret list; exception messages carry raw values |
| Workflow tier | Alpha | Nothing reachable from the public internet |
| Prometheus package | `OpenTelemetry.Exporter.Prometheus.AspNetCore` `1.21.0-beta.1` | The official exporter; its beta matches the pinned stable SDK |

## Cross check (another model, 2026-12-15)

A read only pass on a different model found three blockers and several gaps; every recommended fix was applied:

- The integration host is an in memory test server, where the local port is `0`: the port tests and the leak tests now run on Kestrel with ephemeral ports, and a local port of `0` is never the metrics port (AC-2, AC-13).
- How the second address is added was underspecified: one `urls` value through `UseUrls`, its sources in order, the `BindingAddress` parser for the conflict check, and `*` only inside a container, `localhost` otherwise (AC-1, AC-4).
- Processor order was asserted, not proven: a unit test now proves an exporter added after service defaults gets scrubbed data. Scopes cannot be filtered on a `LogRecord`, so the OpenTelemetry logger runs without scopes and the scrubber takes the IDs from the current span (AC-12).
- The scrape mapping is a predicate on local port, path and `GET`, with the response cache off; the guard runs before `UseWebSockets` (AC-2).
- One view function returns a configuration for every instrument; the project label switch acts in `SetProject`, not in a view (AC-7, AC-11).
- The allowlist keeps `network.protocol.name` and applies to every source and kind, the in process MCP span included (AC-10).
- A tenant's webhook host and an agent client's metadata URL would reach `server.address` on client spans: those two requests now carry the existing `Orvano.Untraced` option (AC-10).
- `/metrics` on a site or custom domain host is answered by the Sites branch, so AC-3 compares each host's `/metrics` with an unknown path instead of naming a `404`.
- Log redaction is stated as best effort for text it has no pattern for; spans and metrics are structural (AC-12). The leak tests are split per signal (AC-13).
