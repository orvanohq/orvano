# Verify: webhook endpoints and signed delivery · spec 0057

You can run these against a real Orvano from `tools/Orvano.SdkTestServer`, started with webhooks allowed to reach loopback and `http`, plus a small loopback receiver that logs each request's headers and raw body:

```bash
Webhooks__AllowHttp=true Webhooks__AllowPrivateRanges=127.0.0.0/8 Console__RootPath=$PWD/console/out \
  dotnet run --project tools/Orvano.SdkTestServer -- --out /tmp/sdk.json
```

`M` below is a request with the file's `cli_token` (an admin) and `Orvano-Project`; `S` is a request with its `server_key`. Each step names the acceptance criteria it exercises. Steps the automated suites prove (and a runtime run cannot reach without a clock or a fake DNS) are listed at the end.

## API

- [x] `M GET /v1/webhooks/event_types` → `200`, `{data: [...]}` with 25 types in a fixed order, each with `type`, `summary`, `resource`, `topic` → AC-5
- [x] `M POST /v1/webhooks {"url":"http://127.0.0.1:18765/hook","events":["db.notes.*"]}` → `201`, the body of AC-4 plus `secret` (`whsec_…`) → AC-1, AC-4
- [x] `M GET /v1/webhooks` and `GET /v1/webhooks/{id}` → `200`, no `whsec_` anywhere in either answer → AC-2, AC-16
- [x] `M PATCH /v1/webhooks/{id} {"description":"verify run"}` → `200`, only `description` and `updated_at` change → AC-2
- [x] `M DELETE /v1/webhooks/{id}` → `204` → AC-2
- [x] With 20 endpoints, one more create → `409` `webhook.limit_reached` → AC-3
- [x] A dry run create with `ftp://…`, `https://user:pw@…`, `https://…/#frag` → `422` `webhook.url_invalid` → AC-6
- [x] A dry run create with `https://169.254.169.254/`, `https://[::ffff:169.254.169.254]/`, `https://0xa9.0xfe.0xa9.0xfe/`, `https://10.0.0.1/`, `https://[64:ff9b::a9fe:a9fe]/` → `422` `webhook.url_not_allowed` (the metadata address even with loopback allowed) → AC-7, AC-13
- [x] Patterns `nonsense`, `db.a.b.c`, `DB.posts.*`, `api_key.created` → `422` `webhook.event_pattern_invalid`; `*` and `db.*.created` → accepted → AC-8

## Delivery

- [x] `S POST /v1/db/notes {"title":"hello webhook"}` → the receiver gets one `POST /hook HTTP/1.1` with `content-type`, `user-agent: Orvano-Webhooks/1`, `webhook-id` (`msg_…`), `webhook-timestamp`, `webhook-signature`, plus `Host`, `Content-Length`, `Connection: close` and no other header (after the fix below) → AC-9, AC-10
- [x] The body is `{id, type: "db.row.created", topic: "db.notes.created", occurred_at, data: {table, row}}` → AC-11
- [x] The docs sample's `verifyWebhook` accepts the request with the endpoint's secret and refuses it with another → AC-10, AC-25
- [x] `last_delivery` reads `succeeded`, `response_status` 200 → AC-4, AC-12
- [x] Rotate with `grace_seconds: 3600` → `200`, new `whsec_`, `previous_secret_expires_at` one hour on; the next delivery carries two signatures, both verify with their own secret → AC-17
- [x] Rotate with `grace_seconds: 0` → `previous_secret_expires_at` null; the next delivery carries one signature that only the new secret verifies → AC-17
- [x] A repeated rotate with the same `Idempotency-Key` → `409` `idempotency.response_unavailable`, no second rotation → AC-2, AC-16
- [x] Receiver answers `500` → `failed` `http_status` (500) → AC-12
- [x] Receiver answers `302` → `failed` `redirect` (302), no second request → AC-12, AC-14
- [x] URL changed to `http://localhost:18765/hook` (resolves to `127.0.0.1`, allowed, and `::1`, not allowed) → `failed` `address_not_allowed`, the receiver gets nothing → AC-13
- [x] A disabled endpoint gets no message for a new event → AC-9, AC-20
- [x] The host log has one line per failed message naming webhook ID, message ID, host and outcome, a warning for the guard refusal and for `AllowPrivateRanges` covering loopback, and no `whsec_` anywhere → AC-16, AC-26

## Agents and MCP

- [x] An agent token with `webhooks.read` and `webhooks.write` (no `admin`): list → `200`; create, and a dry run create → `403` `agent.approval_required` → AC-18
- [x] `/mcp` `tools/list` for that agent holds `list_webhooks` and no `create_webhook`; `tools/call list_webhooks` answers the project's webhooks → AC-19

## CLI

- [x] `orvano webhooks list` (with `ORVANO_URL`, `ORVANO_TOKEN`, `ORVANO_PROJECT`) → the table `ID URL EVENTS ENABLED LAST DELIVERY`, exit 0; `--json` answers all 20 → AC-24

## Console (signed in on the real host as an invited admin)

- [x] `/console/project/webhooks/?project=…` lists every endpoint with URL, events, On or Off and the last delivery in words (`Failed: Address not allowed`, `None yet`) → AC-23
- [x] Add webhook: URL labelled, 25 event checkboxes, free patterns; submit shows "Your webhook's signing secret" once, Escape does not close it, Done does → AC-23
- [x] At the limit, the dialog shows the limit alert → AC-23, AC-3
- [x] Rotate: "Rotate the signing secret?" with 24 hours (chosen), 1 hour, 7 days, None; then "Your new signing secret" once → AC-23, AC-17
- [x] No console errors except the expected `401` before sign in and the `409` at the limit → AC-23

## Docs

- [x] `pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` (79 passed; a docs preview already on port 3200 serves another checkout, so use a free port) → the Webhooks page in the sidebar after Realtime, `samples.spec.ts` checks the vector → AC-25

## Proved by the automated suites (not reachable at runtime without a clock or a fake DNS)

- `WebhookDeliveryTests`, `WebhookEndpointTests`, `WebhookUnitTests`: AC-3 (the parallel race), AC-9 (idempotent consumer, cross project, one message for several matching patterns, endpoint made after the event), AC-11 (payload review), AC-13 and AC-14 (rebinding through a fake `IOutboundDns`, own interface addresses, zone IDs), AC-15 (header flood, timeout), AC-17 (grace expiry on a manual clock), AC-18 (the viewer, key and user matrix), AC-20 (`canceled` when disabled after queueing, dropped when deleted or the project is gone), AC-21 (`project.deleted`, the trim boundary, the stale sweep), AC-22, AC-27 (the pending cap).

## Findings (fixed)

- AC-10: with tracing on (the real host), the sender's handler added a `traceparent` header to every delivery, which is not one of the exact headers and handed an internal trace ID to the tenant's URL. `WebhookSender` now sets `ActivityHeadersPropagator = null`; `WebhookDeliveryTests` delivers under an activity listener and checks the exact header names (it failed before the fix), and `OutboundGuardAllowListTests` pins the setting. Checked again on the live server: exactly the eight headers above.
- AC-26 (wording): a failed message with no answer logged `ended address_not_allowed ((null))`; it now logs `ended address_not_allowed with no answer`.

## Acceptance criteria coverage

AC-1 ✅ · AC-2 ✅ · AC-3 ✅ · AC-4 ✅ · AC-5 ✅ · AC-6 ✅ · AC-7 ✅ · AC-8 ✅ · AC-9 ✅ · AC-10 ✅ · AC-11 ✅ · AC-12 ✅ · AC-13 ✅ · AC-14 ✅ · AC-15 suites · AC-16 ✅ · AC-17 ✅ · AC-18 ✅ · AC-19 ✅ · AC-20 ✅ · AC-21 suites · AC-22 suites · AC-23 ✅ · AC-24 ✅ · AC-25 ✅ · AC-26 ✅ (log; meter by `TelemetryMeterTests`) · AC-27 suites
