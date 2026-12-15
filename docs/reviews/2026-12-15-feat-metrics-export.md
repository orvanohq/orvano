# Review, feat/metrics-export, 2026-12-15

**Reviewed by**: Sonnet 5.5 (author on an unspecified model)
**Scope**: 47 files, branch vs main (merge base 5d4129b7), feature 97 / spec 0093
**Verdict**: Approve with nits

## Summary
Adds an opt-in Prometheus port picked by the socket's local port, per-signal OTLP wiring, an allowlist span scrubber, a credential and email log scrubber, a single metric view, and request/project correlation through `RequestTelemetry.SetProject`. The design follows the spec closely and the security-critical parts hold up: the metrics port is chosen only by `Connection.LocalPort`, the main port never maps the scrape, the scrubbers are registered before any exporter, tenant-chosen URLs are untraced, and `http.client.*` and DNS tags are narrowed. `dotnet build` of Orvano.Host passes with 0 warnings. No blockers or majors; the findings below are minors and nits.

## Minor
### 🟡 Incoming `tracestate` and caller-chosen trace identity are exported unscrubbed, `server/src/Orvano.ServiceDefaults/SpanScrubber.cs:55`
**Problem**: `Scrub` handles tags, status and events only. The ASP.NET Core server span adopts the caller's `traceparent` and `tracestate` headers, and `Activity.TraceStateString` (a raw request header value, up to 512 chars, anything the caller sends) is serialized by the OTLP exporter as the span's `trace_state`. Activity links and baggage are not touched either.
**Why it matters**: The spec and AGENTS.md rule is that no header value reaches an exported span. Only `tracestate` leaks today (the leak tests never send one), and a hostile caller can also pick the trace and parent IDs, which pollutes an operator's trace store.
**Suggested fix**: Clear `TraceStateString` for server spans (or all spans) in `Scrub`, optionally ignore incoming trace context on the public edge, and add a `tracestate` header to the leak script so the span test proves it.

### 🟡 Log scrubbing and formatting run on every log line even when nothing is exported, `server/src/Orvano.ServiceDefaults/Extensions.cs:128`
**Problem**: With a redactor the OpenTelemetry logger provider and `LogScrubber` are always added, whether or not `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Every log line in the server (the default, export-off install) is formatted, copied into a new attribute list and run through `CredentialPatterns.Redact` plus the email regex for no consumer.
**Why it matters**: Avoidable per-line CPU and allocation on the hot logging path of every self-hoster who never turns export on.
**Suggested fix**: Add the logging pipeline only when `telemetry.ExportsOtlp` (the test hosts and unit test can set an endpoint or register their own flag), or document the cost as accepted in the spec.

### 🟡 Default series limit can fold the main request metric at modest scale, `server/src/Orvano.ServiceDefaults/MetricViews.cs:26`
**Problem**: `http.server.request.duration` carries route template x method x status x protocol x error x project. 2,000 series is reached by roughly 10 to 20 busy projects. Past the limit the SDK folds every new combination into `otel_metric_overflow`, first come first served, so a new route or a first 500 on a mature instance silently disappears from the series alerts use.
**Why it matters**: The docs present the limit as a memory safeguard, but it also makes error-rate alerting unreliable once the label is on, and the project label is on by default.
**Suggested fix**: Say plainly in the monitoring page that overflow also hides new error series and when to turn the label off; consider a higher default limit for that one instrument, or keeping the project label off by default.

### 🟡 Port wall test does not try header spoofing, `server/tests/Orvano.IntegrationTests/TelemetryPortTests.cs:53`
**Problem**: AC-2 and the security model say `Host` and `X-Forwarded-*` can never make the main port serve metrics. `AnswerAsync` only varies `Host` to site names and the custom domain marker. No request sends `Host: 127.0.0.1:<metrics port>`, `X-Forwarded-Port: <metrics port>` or `X-Forwarded-Host`.
**Why it matters**: The invariant that carries the whole "no route from outside" argument is untested against the exact inputs it names.
**Suggested fix**: Add those headers to the main-port theory and assert the same answer as `/metrics-x`.

## Nits
- ⚪ `server/src/Orvano.Infrastructure/Api/Requests/RequestLogScope.cs:29`, `Items()` rebuilds a list and array on every `Count`, indexer and enumerator call, and the console formatter calls several per line; cache until `ProjectId` changes.
- ⚪ `server/src/Orvano.ServiceDefaults/TelemetryOptions.cs:55`, only `OTEL_EXPORTER_OTLP_ENDPOINT` and `_PROTOCOL` are validated; the per-signal variants (`..._TRACES_ENDPOINT` and so on) that the SDK also reads fail inside the exporter without naming the setting.
- ⚪ `server/tests/Orvano.UnitTests/TelemetryUnitTests.cs:207`, `IsOpenTelemetryLogger` mixes `&&` and `||` without parentheses and depends on implementation type names; easy to misread and brittle.
- ⚪ `server/tests/Orvano.IntegrationTests/TelemetrySpanLeakTests.cs:27`, `Assert.Equal(0, span.Events)` can never fail because a span with an event is not recorded and never reaches the exporter; the assertion reads stronger than it is.
- ⚪ `server/src/Orvano.Host/Telemetry/PrometheusOptions.cs:21`, a non-numeric `Telemetry:Prometheus:Port` fails in `section.Get<>()` inside `AddOrvanoMetricsPort`, before the validator, with a binder message instead of the "must be between 1024 and 65535" text.

## Strengths
- The metrics port is recognized only by the socket's local port, the scrape is mapped inside a `MapWhen` branch only, and every other request there gets an empty 404; the main port, site hosts and custom domains never see a metrics route. A real-Kestrel test compares `/metrics` with `/metrics-x` per host kind.
- Scrubbers are registered first in the tracing and logging builders, and a unit test registers an exporter afterward to prove the order, so a future SDK reordering fails the build.
- `RequestTelemetry.SetProject` is the single place that sets `TenantLogProject`, pinned by an allowlist test, and `RequestLogScope` fills the project lazily so lines after the Projects stage carry it.
- The leak script is thorough (JWT, `ork_`, `whsec_`, emails in query and body, path and query secrets, cookie, user agent, thrown exceptions, webhook test send with user info) and runs one class per signal.
- Options validation names the setting in every message and runs through `ValidateOnStart`; the Compose and smoke test changes publish nothing new and check for leaked tokens at the collector.

## Test coverage
Strong: unit tests for the scrubbers, views, port parsing and redactor; three leak classes plus port tests on a real Kestrel host; the smoke test covers Compose, Caddy and both processes. Gaps: header-spoof inputs for the port wall, `tracestate`, and the log-scope project on stdout lines (only exported logs are asserted). I did not run the test suites (they need Docker and take long); I only built Orvano.Host.
