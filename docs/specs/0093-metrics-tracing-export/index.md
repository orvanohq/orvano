# 0093. Metrics and tracing export: an internal `/metrics` port and scrubbed OpenTelemetry export

**Date**: 2026-12-15
**Status**: Accepted

## Summary

If you run your own dashboards, Orvano can now feed them. Set one setting and `orvano` serves Prometheus metrics (numbers a monitoring server reads every few seconds) on a separate port, `9464`, that only your Docker networks can reach: Caddy never forwards to it, so it is never on the public internet, a site or a custom domain. Set an OTLP endpoint (the OpenTelemetry wire format) and `orvano` sends traces, metrics and logs to your collector, and the executor sends traces and metrics. Both are off by default. Every request's span (one timed step of a trace) and log line carries the request ID and the project ID, and the request metrics carry the project ID. Before anything leaves the process, Orvano scrubs it: spans keep only an allowlist of typed attributes, logs pass the same credential patterns as the tenant log stream plus an email pattern, and no path, query, header, body or exception message as sent reaches a label, attribute or exported log.

## Requirements

**User stories**:
- As an operator with Prometheus and Grafana, I want `orvano` to expose metrics I can scrape, so I can graph request rates, errors, latency, the job queue and runtime health next to my other services.
- As an operator with an OpenTelemetry collector (Grafana Alloy, the OTel Collector, a vendor agent), I want traces, metrics and logs pushed to it, so I can follow one slow request across `orvano` and the executor.
- As an operator, I want every span and log line to carry the request ID the client saw in `Orvano-Request-Id`, and the project ID, so I can go from a user's bug report to the exact trace and see which project is noisy.
- As an operator, I want none of this on the public internet and none of my tenants' secrets, tokens, emails or request contents in my monitoring stack, so turning it on adds no new risk.

**Acceptance criteria**:

The Prometheus endpoint:

- **AC-1**: `Telemetry:Prometheus:Enabled` (default `false`, Compose `ORVANO_METRICS_ENABLED`) adds a second Kestrel address on `Telemetry:Prometheus:Port` (default `9464`, Compose `ORVANO_METRICS_PORT`) beside the main one (`8080` in the image). `TelemetryPorts.Addresses` computes one `urls` value and the host applies it with `builder.WebHost.UseUrls(...)` (never `Listen*` in `ConfigureKestrel`, which would drop the configured addresses): the main entries are configuration `urls` (the same key as `ASPNETCORE_URLS` and `DOTNET_URLS`) split on `;`, else each `http_ports` entry as `http://*:<p>` and each `https_ports` entry as `https://*:<p>`, else `http://localhost:5000` (Kestrel's own default); the metrics entry `http://*:<port>` is appended when `DOTNET_RUNNING_IN_CONTAINER` is `true`, else `http://localhost:<port>`, so a bare metal run never opens the port beyond the machine. Disabled, the addresses are left exactly as configured and nothing answers `/metrics` anywhere.
- **AC-2**: The scrape is the official OpenTelemetry Prometheus exporter (`AddPrometheusExporter`, added to the one `MeterProvider` only when enabled, with `ScrapeResponseCacheDurationMilliseconds` `0`), mapped by `UseOpenTelemetryPrometheusScrapingEndpoint` with the predicate `MetricsPort.IsScrape`: the connection's local port equals the setting, the path is exactly `/metrics` and the method is `GET`. It answers the Prometheus text format (OpenMetrics when asked) for every meter the provider collects: `OrvanoMeters`, ASP.NET Core hosting and Kestrel, `HttpClient` and the .NET runtime. Every other request on the metrics port (another path, `HEAD`, `POST`, a WebSocket upgrade) gets `404` with an empty body from `MetricsPort`'s guard. The port is recognized only by `HttpContext.Connection.LocalPort`, never by `Host`, `X-Forwarded-*` or anything else a caller sends; a local port of `0` (an in memory test server) is never the metrics port. `app.UseOrvanoMetricsPort()` is the first middleware, before `UseWebSockets` and `UseOrvanoApi`, so these requests get no request ID, rate limit, credential or tenant log entry. On the metrics port the server span is marked not recorded (`Recorded` cleared, `IsAllDataRequested` off, so no exporter sends it) and `IHttpMetricsTagsFeature.MetricsDisabled` is set, so a scrape is not counted in `http.server.request.duration` or any other metric of finished requests. (Amended 2027-01-01: `http.server.active_requests` does count it, because the host raises that gauge before any middleware runs, so every scrape shows itself as one; the docs say to subtract 1.)
- **AC-3**: The main port answers every path, `/metrics` included, exactly as it did before this feature, on every host: the API host, a site host under `Sites:BaseUrl` and a custom domain each give for `/metrics` the same answer they give for an unknown path such as `/metrics-x` (the test compares the two, per host), never metric text. Caddy's blocks are unchanged and proxy only to `orvano:8080`. Sandboxed functions and sites run on per project networks that do not include `orvano` (spec 0053), and reach it only through the executor's API route to `Executor:Egress:ApiUpstream` (`orvano:8080`); the egress proxy refuses private ranges. Only containers on the `edge`, `data` and `executor` networks (Caddy, Postgres, the executor and whatever the operator adds) can open `orvano:9464`.
- **AC-4**: Startup refuses (exit `1`, the error names the setting) a `Telemetry:Prometheus:Port` outside `1024` to `65535`, or, while enabled, one equal to the port of a main entry. `TelemetryPorts` reads the port of each main entry with `BindingAddress.Parse` (so `http://+:8080`, `http://*:8080`, `http://[::]:8080` and `http://localhost:8080` all give `8080`); a Unix socket entry or a port of `0` never conflicts. (Amended 2027-01-01: while enabled, startup also refuses any setting under `Kestrel:Endpoints`, naming it: those endpoints replace every `urls` address, the metrics entry too. And every setting, wherever startup reads it, ends the process with exit `1` and the message on stderr.)
- **AC-5**: When a request's project is resolved, which today happens in exactly the two places that set `TenantLogProject` (the Projects stage on `Found`, and `/fn` after it finds the project in its path; from 2027-01-01 also the realtime upgrade, after it finds the project in its `project` parameter), `RequestTelemetry.SetProject` does all of: sets `TenantLogProject` (unchanged behavior), tags `Activity.Current` with `orvano.project_id` (the HTTP server span; for a request the MCP server runs in process, its `orvano.mcp.tool_call` span), adds `orvano.project_id` to the request's `IHttpMetricsTagsFeature` when `Telemetry:Metrics:ProjectLabel` is on (so `http.server.request.duration` carries it), and sets `project_id` on the request's `RequestLogScope`. Each step skips quietly when its target is missing: no activity (no listener), no metrics feature (an in process request, an in memory test server). `TenantLogProjectAllowListTests` pins that only `RequestTelemetry` constructs `TenantLogProject`. The value is the project's `prj_` ID, never its name.
- **AC-6**: Stage 2's log scope becomes `RequestLogScope`, a key value list with `request_id` (always), `mcp_tool` (when set, as today) and `project_id` (once AC-5 sets it), so every stdout JSON log line written after the project is known carries it. Exported logs take the same three values from the current span instead (AC-12). Log lines outside a request (jobs, consumers, startup) carry none of them; that is expected. The server span keeps `orvano.request_id` (stage 2, today) and gains `orvano.operation` (the endpoint name, such as `bucket.list`) when an endpoint matched.
- **AC-7**: `Telemetry:Metrics:ProjectLabel` (default `true`, Compose `ORVANO_METRICS_PROJECT_LABEL`) turns the `orvano.project_id` metric label off for instances with many projects (`SetProject` then adds no metric tag); spans and logs keep the ID either way. Every metric stream has the cardinality limit `MetricStreamConfiguration.CardinalityLimit` (`Telemetry:Metrics:CardinalityLimit`, 100 to 100,000, default 2,000 series per instrument); series beyond it fold into one overflow series (`otel_metric_overflow="true"`), so memory stays bounded however many projects exist. No metric ever carries the request ID.

OpenTelemetry export:

- **AC-8**: Export stays off unless `OTEL_EXPORTER_OTLP_ENDPOINT` is set (the wiring service defaults already have; the AppHost sets it for contributors). Compose passes `ORVANO_OTLP_ENDPOINT`, `ORVANO_OTLP_PROTOCOL` (`grpc` or `http/protobuf`, default `grpc`) and `ORVANO_OTLP_HEADERS` (for a collector that needs a key; a secret, never logged) to both `orvano` and the executor as the standard `OTEL_EXPORTER_OTLP_*` variables, and sets `OTEL_SERVICE_NAME` to `orvano` and `orvano-executor`. `TelemetryOptions` (service defaults, `ValidateOnStart`, both processes) reads the same configuration keys the SDK reads (environment variables included) and refuses a non empty endpoint that is not an absolute `http` or `https` URI and a protocol outside those two, naming the setting.
- **AC-9**: `orvano` exports traces, metrics and logs. The executor exports traces and metrics only; its logs stay on stdout, because it has no access to `CredentialPatterns` (AC-12). Spans from `orvano` to the executor already carry `traceparent`, so one trace covers a function call across both processes.

Scrubbing (no secret or raw request value leaves):

- **AC-10**: `SpanScrubber`, a span processor in service defaults, runs on every finished span of every source and kind (ASP.NET Core, `HttpClient`, the in process MCP activity, the app's own source) and keeps only the attributes in its allowlist: `http.request.method` (the SDK already maps unknown methods to `_OTHER`), `http.response.status_code`, `http.route` (the route template), `url.scheme`, `network.protocol.name`, `network.protocol.version`, `error.type`, `orvano.request_id`, `orvano.project_id`, `orvano.operation`, `orvano.mcp.tool`, and on client spans `server.address`, `server.port` and `url.full` cut to its origin (`scheme://host:port`, never user info, path or query). Everything else is removed: `url.path`, `url.query`, `user_agent.original`, `client.address`, `network.peer.*`, the server span's `server.address` and `server.port` (the `Host` sent), any `http.request.header.*`, and anything a library adds later. It clears the status description, and a span that carries any event (an exception event holds its message) is marked not recorded, so no exporter sends it; neither instrumentation records exceptions (`RecordException` stays off), so none should. The span name stays the SDK's (`GET /v1/storage/buckets/{bucket}` from the template, or `GET` when nothing matched). Requests to an address a tenant or caller chose carry the existing `Orvano.Untraced` request option and record no span at all: `WebhookSender` (spec 0057) and the Ai module's `ClientMetadataFetcher` (spec 0063) join the breached password check and the GitHub client, so no tenant host reaches a span.
- **AC-11**: Metric label keys are the instrument's own: Orvano's meters tag only fixed vocabularies (codes, outcomes, kinds, consumer and tool names), ASP.NET Core's server metrics carry method, scheme, route template, status, protocol, error type and (AC-5) project. One view function (`MetricViews.For`, registered once with `AddView(Func<Instrument, MetricStreamConfiguration?>)`, so each instrument gets exactly one stream) returns a configuration for every instrument: `CardinalityLimit` alone for most (so `orvano.project_id`, added at run time through the tags feature, survives), and `TagKeys` plus `CardinalityLimit` to narrow the `http.client.*` instruments to `http.request.method`, `http.response.status_code`, `error.type`, `url.scheme` and `network.protocol.version` (dropping `server.address` and `server.port`, which name tenants' webhook hosts) and `dns.lookup.duration` to `error.type` (dropping the looked up name).
- **AC-12**: `LogScrubber`, a log processor in service defaults, is added only when the host passes a text redactor (`orvano` passes `TelemetryText.Redact`: `CredentialPatterns.Redact`, then an email pattern, `[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}` with `RegexOptions.NonBacktracking` so it runs in linear time, that turns each address into `[email]`). The OpenTelemetry logger runs with `IncludeScopes` off; the scrubber adds `request_id`, `project_id` and `mcp_tool` itself from the nearest span (the current activity or a parent) that carries `orvano.request_id`, `orvano.project_id` and `orvano.mcp.tool`. It runs the redactor over the formatted message, the body and every string attribute value (rebuilding `Attributes`), and replaces an attached exception with `exception.type` (its full type name) and `exception.stacktrace` (its `StackTrace` only, never its message, and none for inner exceptions). Log text redaction is pattern based, so it is best effort for values it has no pattern for (a raw value a log template formats); spans and metrics are allowlisted and structural. The docs say so.
- **AC-13**: Integration tests prove it end to end on a real Kestrel host (`OrvanoAppFactory` started with Kestrel on ephemeral ports, the main one and the metrics one, with in memory exporters added after the scrubbers), one class per signal (`TelemetrySpanLeakTests`, `TelemetryLogLeakTests`, `TelemetryMetricLeakTests`) sharing one request script: a credential in `Authorization`, an `ork_` key, a JSON Web Token, a `whsec_` secret, an email in the body and in the query, a secret in the query and in a path segment (an unknown `/v1` path and a `/fn` call path), a `User-Agent` and a cookie, a user sign up, a request that fails with an exception, and a webhook test send to the existing test receiver at a URL whose path and user info hold a secret. They read every exported span (name, every attribute, status description, events), every exported log record (message, body, attributes, exception) and the whole `/metrics` text, and assert that none of the sent values and no email appears, and that: the request's span carries `orvano.request_id` equal to its `Orvano-Request-Id`, `orvano.project_id` and `orvano.operation`; a log line inside the request carries `request_id` and `project_id`; `http_server_request_duration_seconds` has a series with `orvano_project_id`. A unit test registers a recording exporter after `AddServiceDefaults` and proves the scrubbers ran before it, for spans and for logs.

Delivery:

- **AC-14**: `deploy/compose.yaml` passes the settings of AC-1, AC-7 and AC-8 to `orvano` (and AC-8's to the executor) with the defaults above and publishes nothing new; `.env.example` lists them commented out with no value for `ORVANO_OTLP_HEADERS`. `deploy/smoke-test.sh` turns metrics on and points OTLP at a local OpenTelemetry Collector container (on the `edge` and `executor` networks, debug exporter), then checks: `/metrics` on `orvano:9464` from inside the `edge` network has `http_server_request_duration_seconds` and `orvano_jobs_ready`; `/metrics` through Caddy is not metric text; the collector received spans from `orvano` with `orvano.request_id` and from `orvano-executor`; and its received data holds none of the smoke test's own tokens. No dev setting enters `compose.yaml` (`DevAssetTests`).
- **AC-15**: A docs page, `/docs/start/monitoring/` (after Check your server in `website/sidebar.mjs`), explains `/healthz`, `/readyz`, the JSON logs, the metrics port with a `compose.override.yaml` that adds Prometheus on the `edge` network and a scrape config, the main metric names and labels, the project label switch and cardinality limit, the OTLP settings with a collector on the `edge` and `executor` networks, what is scrubbed, and why publishing port `9464` is a bad idea. Its compiling sample is a TypeScript script (`website/samples/`) that reads `/metrics` and prints the request count per project from the `http_server_request_duration_seconds_count` series.

## Decision

**Chosen option**: Option 2: a separate metrics port that Caddy never forwards to, picked by local port, plus the existing OTLP switch, with an allowlist span scrubber and a credential and email log scrubber in front of every exporter.

`orvano` serves Prometheus metrics on an internal port off by default, both processes push OTLP to a collector when it is set, and every exported span, log and metric label passes a scrubber first.

**Implementation skills**: `aspire` (`.claude/skills/aspire/`) for the AppHost's OTLP wiring that stays as it is · `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`) for the Compose settings and the smoke test collector · `caddy-reverse-proxy` (`dimdasci/vps-setup`, `.claude/skills/caddy-reverse-proxy/`) to confirm no block reaches the new port · `testcontainers-dotnet` (`.claude/skills/testcontainers-dotnet/`) for the integration tests

## Feature design

**Data model sketch**: none. Nothing is stored and no schema changes. Metric values live in the SDK's in memory aggregation.

In code (not stored):

| Type | Where | Role |
|---|---|---|
| `TelemetryOptions` | `Orvano.ServiceDefaults` | `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_EXPORTER_OTLP_PROTOCOL` and `Telemetry:Metrics:CardinalityLimit`, validated (AC-7, AC-8) |
| `SpanScrubber` | `Orvano.ServiceDefaults` | the span allowlist (AC-10) |
| `LogScrubber` | `Orvano.ServiceDefaults` | the log redaction and the IDs from the current span (AC-12), given a `Func<string, string>` |
| `MetricViews` | `Orvano.ServiceDefaults` | the one view function (AC-7, AC-11), given the cardinality limit |
| `RequestLogScope` | `Orvano.Infrastructure/Api/Requests/` | the stage 2 scope list for stdout, `request_id`, `mcp_tool`, `project_id` (AC-6) |
| `PrometheusOptions` | `Orvano.Host/Telemetry/` | `Telemetry:Prometheus:` (AC-1, AC-4), `ValidateOnStart` |
| `TelemetryPorts` | `Orvano.Host/Telemetry/` | the `urls` value with the metrics address appended, and the main port parser (AC-1, AC-4) |
| `MetricsPort` | `Orvano.Host/Telemetry/` | `IsScrape`, the scrape mapping and the `404` guard (AC-2, AC-3) |
| `RequestTelemetryOptions` | `Orvano.Infrastructure/Api/Requests/` | `Telemetry:Metrics:ProjectLabel` (AC-7) |
| `RequestTelemetry` | `Orvano.Infrastructure/Api/Requests/` | `SetProject` (AC-5) and `SetOperation` (AC-6) |
| `TelemetryText` | `Orvano.Infrastructure/Redaction/` | `CredentialPatterns.Redact` plus the email pattern (AC-12) |

`AddServiceDefaults(builder, Func<string, string>? redactLogText = null)` gains the optional redactor; with none, no OpenTelemetry logger provider is added (the executor, AC-9). The scrubbers are added inside `ConfigureOpenTelemetry`, before `UseOtlpExporter`. The Prometheus packages stay out of service defaults and Infrastructure: the Host calls `builder.AddServiceDefaults(TelemetryText.Redact)`, then `builder.AddOrvanoMetricsPort()` (`PrometheusOptions`, the `urls` value and, when enabled, `services.AddOpenTelemetry().WithMetrics(m => m.AddPrometheusExporter(...))`), and `app.UseOrvanoMetricsPort()` as the first middleware.

**State transitions**: none.

**API surface**: no `/v1` operation; the contract does not change.

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `http://orvano:<Telemetry:Prometheus:Port>/metrics` (metrics port only, when enabled) | GET | `Accept` (text or OpenMetrics) | Prometheus exposition | none; reachable only on the Docker networks | `404` for any other path on the port |

**Metric names** (OpenTelemetry instrument names; the Prometheus exporter turns dots into underscores, adds the unit, and `_total` to counters):

| Instrument | Prometheus | Labels |
|---|---|---|
| `http.server.request.duration` (ASP.NET Core) | `http_server_request_duration_seconds_{bucket,sum,count}` | `http_request_method`, `http_route`, `http_response_status_code`, `url_scheme`, `network_protocol_version`, `error_type`, `orvano_project_id` |
| `http.server.active_requests`, `kestrel.*`, `aspnetcore.*` | as named | their SDK labels (no client address); `http_server_active_requests` includes the scrape itself |
| `http.client.request.duration` and the other `http.client.*` | as named | AC-11's five |
| every `Orvano.*` meter (`orvano.api.problems`, `orvano.jobs.ready`, `orvano.events.consumer_lag`, ...) | `orvano_api_problems_total`, `orvano_jobs_ready`, ... | unchanged from their specs |
| `process.runtime.dotnet.*` (runtime instrumentation) | as named | none |

No new Orvano meter is added, so `OrvanoMeters` and `TelemetryMeterTests` do not change.

**Value sourcing**:

| Action | Value | Source |
|---|---|---|
| scrape | the metric values | the `MeterProvider` from service defaults (AC-2) |
| scrape | `orvano_project_id` label | `RequestTelemetry.SetProject`, from the Projects stage's `Found` or `/fn`'s project (AC-5) |
| recognize the metrics port | the port | `HttpContext.Connection.LocalPort` compared with `Telemetry:Prometheus:Port` (AC-2) |
| listen | the main addresses kept | configuration `urls`, else `http_ports`/`https_ports`, else `http://localhost:5000` (AC-1) |
| span | `orvano.request_id` | stage 2's `RequestId` (existing) |
| span | `orvano.project_id` | AC-5 |
| span | `orvano.operation` | the matched endpoint's `IEndpointNameMetadata` (AC-6) |
| stdout log line | `request_id`, `mcp_tool`, `project_id` | `RequestLogScope`, filled by stage 2 and AC-5 |
| exported log record | `request_id`, `mcp_tool`, `project_id` | the nearest span's `orvano.*` tags (AC-12) |
| listen | the metrics entry's host | `*` when `DOTNET_RUNNING_IN_CONTAINER` is `true`, else `localhost` (AC-1) |
| OTLP export | endpoint, protocol, headers | `OTEL_EXPORTER_OTLP_*` from Compose's `ORVANO_OTLP_*` (AC-8) |
| OTLP export | `service.name` | `OTEL_SERVICE_NAME` from Compose; the entry assembly name otherwise |
| client span | `url.full` | the request URI's scheme, host and port only (AC-10) |

**Key invariants**:
- The metrics port answers only `/metrics`, and the main port never answers metrics, whatever a caller sends; only the socket's local port decides.
- No exporter sees a span or log before its scrubber: `SpanScrubber` and `LogScrubber` are added in service defaults before `UseOtlpExporter`, a unit test proves an exporter added after them gets scrubbed data, and the leak tests add their in memory exporters after, so they see exactly what an exporter sees. If the SDK ever ran them out of order, that unit test fails the build.
- A span attribute not on the allowlist never leaves the process. Adding one is a spec change.
- No metric carries the request ID; only `http.server.request.duration` carries the project ID.
- Exported logs exist only where a text redactor exists (`orvano`).

**Security model**: `/metrics` has no credential because it has no route from outside: Compose publishes only Caddy's ports, every Caddy block proxies to `orvano:8080`, and the metrics listener is told apart by the socket's local port, which no header can change. Anything on the `edge` network (Caddy, and whatever the operator adds there, such as Prometheus) can read it; the `data` network (Postgres) can too, and neither runs untrusted code. Sandboxed functions and Next.js sites run on per project networks and reach `orvano` only through the executor's API route to `orvano:8080`; the egress proxy refuses the private range `orvano` lives in. The metrics show counts, durations, route templates, project IDs and error codes; no tenant data, secret or address. An operator who publishes `9464` exposes those to anyone; the docs say not to, and to put a proxy with a credential in front if they must. The OTLP headers value is a secret: it goes to `orvano` and the executor only, appears in no log, and `.env.example` gives it no value. The tier is Alpha: nothing here is reachable from the public internet.

**Configuration required** (validated at startup with `ValidateOnStart`):
- `Telemetry:Prometheus:Enabled` (`ORVANO_METRICS_ENABLED`, default `false`).
- `Telemetry:Prometheus:Port` (`ORVANO_METRICS_PORT`, `1024` to `65535`, default `9464`, never a main port).
- `Telemetry:Metrics:ProjectLabel` (`ORVANO_METRICS_PROJECT_LABEL`, default `true`).
- `Telemetry:Metrics:CardinalityLimit` (100 to 100,000, default 2,000; no Compose variable, set it in an override).
- `OTEL_EXPORTER_OTLP_ENDPOINT` (`ORVANO_OTLP_ENDPOINT`, empty by default: export off), `OTEL_EXPORTER_OTLP_PROTOCOL` (`ORVANO_OTLP_PROTOCOL`, default `grpc`), `OTEL_EXPORTER_OTLP_HEADERS` (`ORVANO_OTLP_HEADERS`, empty), `OTEL_SERVICE_NAME` (fixed in Compose).

**Critical test scenarios**:
- Happy path: with metrics on, a real Kestrel host answers `/metrics` on the metrics port with `http_server_request_duration_seconds` carrying the project label after a project request; the main port still answers the API, verifies **AC-1**, **AC-2**, **AC-5**.
- Port wall: `/metrics` on the main port with the API host, a site host and a custom domain host gets the same answer as `/metrics-x` on that host; any other path, `HEAD` and `POST` on the metrics port get an empty `404`; disabled, the metrics port refuses connections, verifies **AC-2**, **AC-3**.
- Bad settings: a port of `80`, a port equal to the main port, an endpoint `collector:4317` (no scheme) and a protocol `udp` each stop startup naming the setting, verifies **AC-4**, **AC-8**.
- Correlation: a project request's span has `orvano.request_id` equal to its header, `orvano.project_id` and `orvano.operation`; a log line written after the Projects stage carries `project_id`; with `ProjectLabel` off the metric has no project label but the span does, verifies **AC-5**, **AC-6**, **AC-7**.
- Leak proof: the three leak test classes of AC-13, verifies **AC-10**, **AC-11**, **AC-12**, **AC-13**.
- Units: `SpanScrubber` keeps only the allowlist, rewrites `url.full` to its origin (with user info dropped), drops events and the status description; `LogScrubber` redacts the message, body and string attributes, replaces the exception, adds the IDs from the nearest span; an exporter registered after `AddServiceDefaults` receives scrubbed spans and logs; `MetricViews` narrows `http.client.*` and `dns.lookup.duration` and sets the limit; `TelemetryPorts` appends the address to `urls`, to `http_ports`, to `https_ports` and to the default, picks `*` or `localhost` by `DOTNET_RUNNING_IN_CONTAINER`, and finds the main ports of `http://+:8080`, `http://[::]:8080` and `http://localhost:8080`, verifies **AC-1**, **AC-10** to **AC-12**.
- Executor: built with no redactor, it registers no OpenTelemetry logger provider, verifies **AC-9**.
- Stack: the smoke test steps of AC-14, verifies **AC-3**, **AC-8**, **AC-9**, **AC-14**.

## Build plan

Tracer Bullet: the thinnest whole path first (the metrics port answering through a real Kestrel host), then the correlation, then the scrubbers and the leak proof, then the stack and docs.

1. Add `OpenTelemetry.Exporter.Prometheus.AspNetCore` (`1.21.0-beta.1`, the beta that matches the pinned `1.21.0`) to `Directory.Packages.props` and the Host project, and `OpenTelemetry.Exporter.InMemory` (`1.21.0`) for the integration tests. Write `PrometheusOptions`, `TelemetryPorts` and `MetricsPort` with `AddOrvanoMetricsPort` and `UseOrvanoMetricsPort`, wire them in `Program.cs`, let `OrvanoAppFactory` start on Kestrel with ephemeral ports, and prove the scrape and the `404`s there, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**.
2. `TelemetryOptions` in service defaults with its validation and the `redactLogText` parameter; the executor keeps `AddServiceDefaults()` and exports no logs, satisfies **AC-8**, **AC-9**.
3. `RequestTelemetry.SetProject` and `SetOperation`, `RequestLogScope` in stage 2, the two call sites, `TenantLogProjectAllowListTests`, the project label switch, satisfies **AC-5**, **AC-6**, **AC-7**.
4. `SpanScrubber`, `MetricViews`, `LogScrubber` and `TelemetryText`, registered before the exporter, with their unit tests, satisfies **AC-7**, **AC-10**, **AC-11**, **AC-12**.
5. Mark `WebhookSender` and `ClientMetadataFetcher` requests `Orvano.Untraced`; the three leak test classes, satisfies **AC-10**, **AC-13**.
6. Compose, `.env.example`, the smoke test's metrics and collector steps, satisfies **AC-14**.
7. The docs page, its sample and the sidebar entry (and `website/tests/docs.spec.ts`), satisfies **AC-15**.

## Consequences

**Positive**:
- Operators with Prometheus get the platform's existing meters (pipeline, jobs, API problems, realtime, functions, usage) and the request histogram per project with one setting and no public exposure.
- One trace follows a request from Caddy's request ID through `orvano` into the executor, and every log line in it carries the request and the project.
- The scrubbers make today's contributor OTLP path safer too: before this, `url.path`, the user agent and exception messages left the process whenever an endpoint was set.

**Negative / tradeoffs**:
- The Prometheus exporter for ASP.NET Core is still a beta package upstream; it is pinned to the build that matches our stable `1.21.0` and replaced when it goes stable.
- Spans lose detail an operator might want (the raw path, the user agent, exception messages). The request ID ties a span to the stdout JSON log line, which keeps the full exception for the operator's own eyes.
- The executor's logs are not exported; operators collect them from stdout (Docker's log driver), as today.
- A Prometheus that is not on the `edge` network needs the operator to publish the port to loopback or add a network, which the docs explain.
- No credential on `/metrics`: anyone the operator lets onto the Docker networks can read it.

**Neutral**:
- No contract, SDK, CLI, console, MCP or migration change. No new meter.
- `Program.cs` gains one middleware before `UseOrvanoApi`, the only one allowed there, and it answers only on the metrics port.

## Follow-up

- [ ] Replace the beta Prometheus exporter with the stable release when it ships.
- [ ] Site and custom domain requests do not set a project yet (they do not set `TenantLogProject` today); if operators ask for per site metrics, add `RequestTelemetry.SetProject` to the sites branch with its own test.
- [ ] A Grafana dashboard JSON in the docs, once the metric set has settled through the beta.

## Rationale

See [rationale.md](rationale.md).
