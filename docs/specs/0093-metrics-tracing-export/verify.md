# Verify: Metrics and tracing export · spec 0093

These steps run a real `orvano` from this checkout (`dotnet server/src/Orvano.Host/bin/Debug/net10.0/Orvano.Host.dll`, `ASPNETCORE_ENVIRONMENT=Production`) against a Postgres 17 container, with `ASPNETCORE_URLS=http://127.0.0.1:7693`, `Telemetry__Prometheus__Enabled=true`, `Telemetry__Prometheus__Port=9493`, `OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:54318` and `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`. Docker could not pull the OpenTelemetry Collector image on this machine (Docker Hub and GHCR pulls both hung), so a small OTLP/HTTP receiver stood in for it: it stored every `POST /v1/traces`, `/v1/metrics` and `/v1/logs` body as it came. OTLP is protobuf, where strings are plain UTF-8, so a byte search of those bodies finds any value that was sent. The real collector path runs in the smoke test (AC-14) in CI.

Verified 2026-12-15 on `feat/metrics-export`.

## Commands

- [x] The host logs `Now listening on: http://127.0.0.1:7693` and `Now listening on: http://localhost:9493` (the metrics address appended to the main one, loopback outside a container) → AC-1
- [x] `GET http://localhost:9493/metrics` → `200`, `text/plain; version=0.0.4`, 45 metric families with `dotnet_*` runtime metrics, `orvano_jobs_ready` and, after requests, `http_server_request_duration_seconds` → AC-2
- [x] On port 9493, `HEAD /metrics`, `POST /metrics`, `GET /metrics/`, `/METRICS`, `/healthz`, `/v1/projects` and `/metrics-x` → `404` with an empty body → AC-2
- [x] On the main port, `GET /metrics` and `GET /metrics-x` give the same `404` `route.not_found` problem and the same headers, apart from the path in `detail` and the request ID → AC-3
- [x] Claimed the instance, created a project and a key with `auth.read,auth.write,database.read`, signed a user up, listed users with the key, then sent: an unknown path holding a marker with `?token=…&email=…`, a made up JWT, a user agent and a second cookie; a made up `ork_` key; a `Basic` credential with an email; a `/fn/<project>/<marker>/more?q=<marker>` call with the user's access token; a sign in with a wrong password → each answered as before this feature (`201`, `200`, `404`, `401`)
- [x] The scrape has `http_server_request_duration_seconds_count{…http_route="/v1/users/"…,orvano_project_id="prj_…"}` for the project's requests and no `request_id` anywhere → AC-5, AC-7, AC-11
- [x] The receiver got 6 trace, 13 metric and 15 log bodies (335,632 bytes). None of them, and not the scrape, holds the session cookie, the CSRF token, the key, the access or refresh token, the setup token, any of the three passwords, the admin or user email, the query email, the JWT signature, any path, query, agent or cookie marker, the made up key, the Basic password or its base64; an email pattern over all bodies finds none → AC-10, AC-11, AC-12
- [x] The spans carry `orvano.request_id` (16), `orvano.project_id` and `orvano.operation`; no body holds `url.full`, `url.path`, `client.address` or `exception.message` → AC-5, AC-10
- [x] The exported log records carry `request_id` and `project_id` attributes, and exceptions arrive as `exception.type` and `exception.stacktrace` only → AC-12
- [x] A stdout JSON line written after the project is known carries `project_id` in its request scope beside `request_id` → AC-6
- [x] The only `user_agent` text in the bodies is EF Core's logged SQL text (`INSERT … user_agent) VALUES (@p9, …`), column names and placeholders with no value → AC-12

## Covered by tests, not by hand

- The scrape and the wall on a real Kestrel host, the main port's `/metrics` on the instance host, a site host and a custom domain, no listener with the port off, and every bad setting refused at startup: `TelemetryPortTests`, `TelemetryPortsUnitTests` → AC-1 to AC-4, AC-8
- The project label switch (`Telemetry:Metrics:ProjectLabel=false` drops the label, spans keep the project) and the scrape's content: `TelemetryMetricLeakTests` → AC-7, AC-11
- The full leak script per signal, including a webhook to a receiver with a secret path, query and userinfo (no span to it), a refused create, a probe log line with a secret and an email (`[redacted]`, `[email]`), and an exception: `TelemetrySpanLeakTests`, `TelemetryLogLeakTests`, `TelemetryMetricLeakTests` → AC-10 to AC-13
- The scrubbers on their own and their order before exporters, and no log export without a redactor (the executor): `TelemetryUnitTests` → AC-9, AC-10, AC-12
- Only `RequestTelemetry` makes a `TenantLogProject`: `TenantLogProjectAllowListTests` → AC-5
- Compose passes the settings and publishes nothing new (`docker compose config` with metrics and OTLP set shows the three `Telemetry__*` and four `OTEL_*` values on `orvano`, the four `OTEL_*` on the executor); the collector, the scrape from the edge network, the Caddy `404` and the received spans of both processes: `deploy/smoke-test.sh` in CI → AC-9, AC-14
- The docs page in the sidebar after Check your server, its sample in the Markdown and `llms` files: `website/tests/docs.spec.ts`, `llms.spec.ts` (135 passed); the sample run against a fixture scrape printed `prj_a 7` and `(no project) 3` → AC-15

## Build notes (where the build differs from the spec's text)

- The integration tests use small snapshot exporters of their own (`SpanSnapshots`, `LogSnapshots` in `TelemetryTestSupport`) instead of `OpenTelemetry.Exporter.InMemory`, so that package is not pinned: a snapshot is taken when the span or record ends, after the scrubbers ran.
- `PasswordLeakTests` found its control span by `CONTROL` in `url.full`; the span scrubber now cuts `url.full` to its origin, so the test finds it by the range server's `server.port`.
- The review (`docs/reviews/2026-12-15-feat-metrics-export.md`) found two gaps, now fixed: the span scrubber also clears a caller's `tracestate` (the leak script sends one, and `TelemetrySpanLeakTests` asserts no span keeps it), and the logging pipeline is added only when an OTLP endpoint is set as well as a redactor, so an install with export off formats and scrubs nothing per log line. The test hosts set an endpoint with no listener to exercise the real pipeline. `TelemetryPortTests` now also sends a spoofed `Host`, `X-Forwarded-*` and `Forwarded` to the main port.
- The smoke test passed locally with the collector (`deploy/smoke-test.sh`, about 4 minutes). Its first run found a bug in the check itself: `docker logs | grep -q` under `pipefail` fails on a match once the collector's log is large (SIGPIPE), so the log now goes to a file first. On this Mac, pulls need a `DOCKER_CONFIG` with no `credsStore` (see `tools/AGENTS.md`).
