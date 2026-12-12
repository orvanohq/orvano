# Verify: webhook retries, log and replay · spec 0058

You can run these against a real Orvano from `tools/Orvano.SdkTestServer`, started with webhooks allowed to reach loopback and `http`, plus a small loopback receiver on port 18765 whose path picks the answer (`/ok` 200, `/fail` 500, `/flaky` 500 twice then 200, `/redirect` 302) and logs each request's time, headers and raw body:

```bash
Webhooks__AllowHttp=true Webhooks__AllowPrivateRanges=127.0.0.0/8 Console__RootPath=$PWD/console/out \
  dotnet run --project tools/Orvano.SdkTestServer -- --out /tmp/sdk.json
```

`M` below is a request with the file's `cli_token` (an admin) and `Orvano-Project`; `S` is a request with its `server_key`. Each webhook listens to `db.notes.*`, and `S POST /v1/db/notes` raises the event. Each step names the acceptance criteria it exercises. Steps the automated suites prove (a runtime run cannot reach them without a clock or a fake DNS) are listed at the end.

## Retries

- [x] One row event to four endpoints: `/ok` gets one try, `succeeded` → AC-2
- [x] `/flaky`: tries at 0 s, 16 s, 76 s (10 s and 1 minute, jittered, run at the next 10 second mark), the same `webhook-id` and byte identical body, a fresh `webhook-timestamp` each time, then `succeeded` with `attempt_count` 3 → AC-1, AC-2, AC-4
- [x] `/fail`: the same first two waits, then `next_attempt_at` 4 minutes 50 seconds on (5 minutes times 0.97), status `retrying` with `response_status` 500 and `error` `http_status`; the fourth try ran at the next 10 second mark (06:34:30) → AC-1
- [x] `/redirect`: one try, `failed` `redirect` (302) at once, no retry, the receiver never gets the `location` target → AC-1
- [x] The webhook body has `disabled_reason` and `failing_since` (set to the first failed try's start on `/fail` and `/redirect`, null on `/ok`), and `last_delivery` has `attempt_count` and `next_attempt_at` → AC-13, AC-15

## The log

- [x] `M GET /v1/webhooks/{id}/messages` lists newest first with status, tries and last answer; `?status=` filters → AC-9
- [x] `M GET /v1/webhooks/{id}/messages/{message_id}` answers the body exactly as sent (same MD5 as the receiver's copy) and every attempt with number, trigger (`first`, `retry`, `replay`), status, error, `duration_ms`, `request_url` and the request headers with `webhook-signature: v1,[redacted]` → AC-6, AC-9
- [x] Loopback is allowed only by `AllowPrivateRanges`, so every attempt has `response_withheld: true`, no response headers and no body (46 of 46 rows) → AC-7
- [x] No `whsec_` and no unredacted `v1,` signature in any `webhooks.attempts` row or in the host log → AC-6, AC-21

## Replay, recover and tests

- [x] Replay of a `retrying` message → `409` `webhook_message.not_final` → AC-10
- [x] Dry run replay of a failed message → `200` with the reopened message and the `webhook_message.replayed` effect; the stored message stays `failed` with one try → AC-10, AC-16
- [x] After pointing the endpoint at `/ok`: replay → `200` `pending`; the same `Idempotency-Key` again → `Idempotency-Replayed: true`, no second try; the message ends `succeeded` with try 2 `replay` to the new URL, same `webhook-id` and body → AC-2, AC-10, AC-16
- [x] Recover with `since` an hour back on an endpoint with one failed message → `{"replayed":1,"skipped":0}`, then `succeeded` → AC-11
- [x] Recover with `since` after `until` → `400` `request.validation_failed`; recover on an endpoint that is off → `409` `webhook.disabled` → AC-11
- [x] Send test: `200`, a `webhook.test` message (`test: true`) whose body is `{id, type, topic: "webhook.test", occurred_at, data: {webhook_id}}`, tried once; the eleventh in an hour → `429` `webhook.test_limit_reached` with `Retry-After: 3600` → AC-12
- [x] Send test to an endpoint a member turned off → sent, `succeeded` → AC-12
- [x] `core.events` holds `webhook_message.replayed`, `webhook.recovered`, `webhook.test_sent` (actor `account`) for each action → AC-22

## Auto off

- [x] With the endpoint's `failing_since` set 6 days back in the database, the next row event's `302` ends `failed` and the same transaction turns it off: `enabled: false`, `disabled_reason: "failing"`; `core.events` and `core.audit_events` hold `webhook.disabled` with actor `system`; `disabled_notified_at` is set → AC-13, AC-14
- [x] Mailpit holds one email per admin, "A webhook in sdk-tests turned itself off", naming the URL, since when it failed, the last error and the console link with `&webhook=`; a second turn off after an admin joined went to both admins → AC-14
- [x] `M PATCH {"enabled":true}` → `disabled_reason` and `failing_since` back to null → AC-15
- [x] The host log has one line per try (webhook, message, try number, address, outcome, next state), one per turn off and one per notify → AC-21

## Agents and MCP

- [x] Agent token with `webhooks.read` and `webhooks.write`, no `admin`: list → `200`; get → `403` `agent.approval_required`; a dry run test send past the cap → `429` → AC-16
- [x] `/mcp` `tools/list` holds `list_webhook_messages`, `replay_webhook_message` and `send_test_webhook` and no tool on get; `list_webhook_messages` and `send_test_webhook` answer through the API → AC-17
- [x] A server key on the messages list → `403` `auth.forbidden` → AC-16

## CLI

- [x] `orvano webhooks list` shows each endpoint's last delivery; `orvano webhooks messages <id> --status retrying` shows `ID CREATED EVENT STATUS TRIES LAST ANSWER` with `500 (http_status)`; `replay` prints `Replaying msg_… See how it went with: orvano webhooks messages whk_…`; `test --json` answers the message with `test: true`; `--status lost` exits 2 with the usage hint → AC-19

## Console (signed in on the real host as an invited admin)

- [x] The Webhooks page shows the off banner ("… turned itself off", since when in local time, Turn on) and the status "Off, kept failing"; Turn on clears the banner and shows On → AC-18
- [x] Deliveries of an endpoint (`?webhook=`): status filter, the list with "Waiting to retry: Error status (500)" and the next try time, Recover failed and Send test event → AC-18
- [x] A message panel: IDs, the body sent, each try with its request headers (signature redacted) and "Not kept: the address is reachable only because this server allows a private range." for the answer → AC-7, AC-18
- [x] Replay in the panel adds try 2 `Replay`, Succeeded; Send test event opens the panel on the new message and follows it to Succeeded; the eleventh test shows the limit alert → AC-18, AC-12
- [x] Recover failed: the dialog with five choices labelled "The last hour" to "The last 7 days"; with nothing failed it says "No failed message to recover in that time." → AC-18
- [x] No console errors except the `401` before sign in and the `429` of the test cap → AC-18

## Docs

- [x] `pnpm --filter @orvano/website build`, then the Playwright suite on a free port (another checkout's preview holds 3200): 79 passed; `samples:check` compiles `replay-webhook.ts` → AC-20

## Proved by the automated suites (not reachable at runtime without a clock or a fake DNS)

- `WebhookRetryTests`: the whole table to try 8 and `failed` inside 24 hours on a manual clock (AC-1), a DNS answer that turns private on a retry gives `address_not_allowed` with nothing sent (AC-3), at most one try in flight per endpoint (AC-4), a dead lease restarted by the sweep (AC-5), the response redaction of cookies, echoed signatures and secrets and the caps (AC-6), the withheld answer (AC-7)
- `WebhookReplayTests`: the attempt limit, cross webhook and cross project `404`, the viewer, key and user matrix, auto off cancelling open messages and the notify job's one email per admin, the member off rule (AC-8, AC-10 to AC-16)
- `WebhookRetryUnitTests`: `RetrySchedule`, `WebhookJitter`, `Retryable`, `EndpointHealth`, `LogRedaction`, the test body
- `WebhookDeliveryTests` and `TelemetryMeterTests`: the trim and retention boundary (AC-8), the meter (AC-21)

## Findings (fixed)

- AC-21 (wording): the notify job logged `emailed 1 admins`; it now logs `admins emailed: 1`.

## Acceptance criteria coverage

AC-1 ✅ · AC-2 ✅ · AC-3 suites · AC-4 ✅ (lane timing; one in flight by suites) · AC-5 suites · AC-6 ✅ · AC-7 ✅ · AC-8 suites · AC-9 ✅ · AC-10 ✅ · AC-11 ✅ · AC-12 ✅ · AC-13 ✅ · AC-14 ✅ · AC-15 ✅ · AC-16 ✅ · AC-17 ✅ · AC-18 ✅ · AC-19 ✅ · AC-20 ✅ · AC-21 ✅ (log; meter by suites) · AC-22 ✅
