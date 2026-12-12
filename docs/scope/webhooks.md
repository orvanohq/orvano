# Scope: Webhooks

Signed HTTPS callbacks for events, with retries, a delivery log and replay. Part of the [Orvano scope](index.md).

## M5 (Phase 2: Core services)

### 62. Webhook endpoints & signed delivery · done · Beta
Subscribe a URL to event patterns and receive signed deliveries. A webhook sends data out of the server to an address a member chooses, so it gets the stricter tier (SSRF, secrets, tenant isolation).
**Done when:** an HTTPS URL can subscribe to event patterns (such as `db.posts.*`); each delivery is signed in the Standard Webhooks format and its id works as an idempotency key; endpoints, event selection and secret rotation are managed from the API and the console.
Spec [0057](../specs/0057-webhook-endpoints-signed-delivery/index.md)
- [x] Design it (spec): `/architect webhook endpoints & signed delivery`
- [x] Build it: `/develop webhook endpoints & signed delivery`
  - [x] The thread: module, tables, create and list, shared event bodies, consumer, deliver job, signer and the guarded sender (AC-1, AC-9 to AC-12, AC-16)
  - [x] The outbound guard and URL rules, patterns and the event type list (AC-5 to AC-8, AC-13 to AC-15)
  - [x] Get, update, delete, limit, rotation, events and audit, access, agents and MCP (AC-2 to AC-4, AC-17 to AC-19)
  - [x] Lifecycle, backlog, cleanup, metrics, contract, SDK and CLI (AC-20 to AC-22, AC-24, AC-26, AC-27)
  - [x] Console page and docs (AC-23, AC-25)
- [x] Verify it: `/check verify webhook endpoints & signed delivery`
- [x] Test it: `/test webhook endpoints & signed delivery`

### 63. Webhook retries, log & replay · in-progress · Beta
What happens when the other side is down, and how you see and repair it. Outbound traffic to tenant URLs, so it keeps the stricter tier (SSRF on every retry and replay, secrets in the log, log size and retention).
**Done when:** failed deliveries retry with exponential backoff for up to 24 hours; after repeated failures the webhook turns itself off and the instance admin gets an email; the delivery log keeps request, response and latency for 7 days; replay and send test event work from the API and the console.
Spec [0058](../specs/0058-webhook-retries-log-replay/index.md)
- [x] Design it (spec): `/architect webhook retries, log & replay`
- [x] Build it: `/develop webhook retries, log & replay`
  - [x] The thread: schema, the lane with lease and drain, the retry table, attempt rows, the consumer (AC-1 to AC-4)
  - [x] The log record, redaction, withheld answers, trim, overdue and the sweep (AC-5 to AC-8)
  - [x] Reading the log and the webhook body's new fields (AC-9, AC-15)
  - [x] Replay, recover, send test and the update rule (AC-10 to AC-12, AC-15)
  - [x] Auto off and the admin email (AC-13, AC-14)
  - [x] Access, agents, MCP, metrics, contract, SDK and CLI (AC-16, AC-17, AC-19, AC-21, AC-22)
  - [x] Console deliveries view and docs (AC-18, AC-20)
- [x] Verify it: `/check verify webhook retries, log & replay`
- [ ] Test it: `/test webhook retries, log & replay`

## Deferred
- **Filter expressions**: conditions on the event payload
- **Fan out to queues**: deliver to a queue instead of a URL
- **Longer log retention**: beyond 7 days
