# 0058 rationale: webhook retries, log and replay

## Context

Spec 0057 shipped webhook endpoints with one try per message: a receiver that is down for a minute loses every event in that minute, and the only trace is the newest message's status on the list. Feature 63 closes that gap: retries with backoff for up to 24 hours, a delivery log that keeps request, response and latency for 7 days, replay and test sends from the API and the console, and an endpoint that turns itself off after repeated failures with an email to the instance admin (scope, *Webhooks*, row 63). Spec 0057 left the seams on purpose: the stored message row and its exact body, `DeliveryOutcome.Retryable`, and a list of work handed to this spec, including per endpoint fairness.

Retries change the cost model. With one try, a dead receiver that hangs for the 10 second timeout costs one slot for 10 seconds per message. With 8 tries it costs eight times that, and the deliver job kind runs at most 4 at a time per process. A project with a busy table and a hanging receiver could keep every delivery slot of the instance busy for hours, so other projects' webhooks wait. Fairness is no longer optional.

The log changes the security model. Spec 0057 never read the answer's body, so a webhook was a blind request: a member learned only a status code. Keeping the answer turns it into a way to read whatever the receiver returns. For public addresses that is the member's own server, which is fine; for ranges an operator allowed with `Webhooks:AllowPrivateRanges` it would let a member read internal services. The log is also read by viewers and agents, and the request carries a signature that a reader could replay inside a receiver's 5 minute window, and bodies that hold rows past every table rule. Replays and test sends are member triggered outbound requests, so they must stay bounded and pass the same guard as the first try.

The forces, then: keep every rule of spec 0057 (consumers do database work only, outside calls run as jobs outside transactions, one guard for every request, the bytes signed are the bytes stored); bound the cost of a bad receiver; bound the log's size and what it reveals; and build only on what the stack already runs (Postgres, the job queue, the scheduler, the Email module), with no new infrastructure.

## Options considered

### Option 1: one lane per endpoint, drained by a job that holds the endpoint's lease (chosen)

`webhooks.deliver` works for one endpoint. It takes a lease on the endpoint row, sends that endpoint's due messages one at a time within a budget, records each try in `webhooks.attempts`, schedules retries as a row state plus a delayed job, and gives the lease back. Jobs that find the lease held end at once; a sweep every 5 minutes restarts lanes whose holder died.

**Pros**:
- At most one try in flight per endpoint, instance wide, so a hanging receiver costs one slot, and the budget hands even that slot back to the queue every minute.
- Retries, replays and test sends all flow through one path, so the guard, signer and log run the same way on every try.
- Retry state lives in the message row, so the log, the list and the console read it directly; the job queue holds only short lived wakeups.
- Delivery to one endpoint is roughly in order, a side benefit.

**Cons**:
- Serial delivery per endpoint caps one receiver at about one message per round trip.
- The lease, the hand back race and the sweep are real moving parts that need careful tests.
- A dead holder's work waits for the lease to expire and the next sweep, up to about 6 minutes.

### Option 2: one job per message, retried by the job queue itself

Keep spec 0057's job per message and throw `JobRetryException` with the table's wait after a retryable outcome, so the queue's own retry carries the message for 24 hours.

**Pros**:
- The least new code: no lease, no sweep, no new job kind.
- Full parallelism per endpoint.

**Cons**:
- No fairness: a hanging receiver with a backlog takes every slot of the kind for hours, the problem this spec must solve.
- The job's try count mixes receiver failures with database hiccups, and every retry logs a job warning; a job row lives for 24 hours per failing message.
- Replay and test sends need a second way to start a try.

### Option 3: one job per try, with a per endpoint lease and waiting jobs that reschedule themselves

Keep a job per message, but let a try go out only while it holds the endpoint's lease; a job that finds the lease busy queues itself again a little later.

**Pros**:
- Fairness like option 1 with less change to the job's shape.

**Cons**:
- Waiting jobs wake again and again: a backlog of 1,000 messages behind a slow receiver turns into hundreds of tiny transactions a second, all to learn the lease is still busy.
- Order and progress depend on which waiting job happens to wake first.

### Option 4: hand delivery to a dedicated webhook service

Run an open source webhook sender beside Orvano and post messages to it.

**Pros**:
- Retries, a log and a portal that others maintain.

**Cons**:
- A new service, database and set of secrets for every self hoster, against the stack rule of one monolith with its own Postgres queue.
- Its guard, signing and log would need the same review again, and its rules would differ from spec 0057's.

## Rationale

Option 1 is the only one that solves fairness without wake storms. The forces in Context say retries multiply the cost of a bad receiver, so the design has to put a ceiling on what one endpoint can hold, and the endpoint row is the natural place: it is already the unit members manage, it already sits behind the project wall, and a lease with a token is plain Postgres. The drain loop turns "who sends next for this endpoint" into a single holder question, and the race with new work is closed by ordering rather than locks across processes: a job runs only after the work that queued it committed, and the holder checks for due work under the endpoint's row lock before it lets go, so either the holder sees the work or the new job finds the lease free. The sweep covers the one remaining gap, a holder that died, which the job queue's own retry usually covers first.

Option 2 was the tempting choice, since the job queue already retries with backoff. It fails the fairness force outright and blurs two kinds of failure that the log must keep apart. Option 3 reaches fairness but pays for it with constant polling, which the 2am test rules out. Option 4 breaks the stack rule and would make the guard of spec 0057, which took a full review, someone else's problem.

The retry table follows the shape the Standard Webhooks ecosystem uses (short waits first, then hours), stretched to end inside the 24 hours the scope names, with a clamp so jitter never pushes the last try past it. Jitter spreads a recovered receiver's retries; tests pin it. Only outcomes a later try can change are retried: a redirect is a setup mistake, a refused address must not be probed again and again, and a broken key ring is an operator problem. Every try opens a fresh connection through the guard, which spec 0057 already forces (no pooling), so a name that later resolves to a private address is refused on the retry exactly as on the first try.

The log keeps what a member needs to debug and nothing that widens access. The signature is redacted, and any echo of it in the answer, because a stored signature is a request a reader could replay inside the receiver's window. Cookies are redacted because they are the receiver's session, not debugging data. The 4 KiB body and 8 KiB header caps, the 20 try cap per message and the retention bound the size. Withholding the answer from operator allowed private addresses keeps spec 0057's promise that such a range only lets members *reach* it: with the answer kept, it would let them read it. Bodies need an agent token with `admin`, matching spec 0057's rule that only callers past table rules may point a webhook somewhere.

Replay is a single try because an automatic retry chain started by a member would multiply the request budget each replay adds; recover is capped per call and by the open message cap; tests are capped at 10 an hour and never touch the endpoint's health, so a member cannot test an endpoint into or out of the off state. Replays go to the current URL because the URL is the endpoint's configuration and a member who fixed a typo expects the fix to apply.

Auto off uses time without a success rather than a count of failures, because a quiet endpoint and a busy one should both turn off after the same stretch of being broken. Five days matches the common practice of the hosted webhook services and fits inside the 7 day retention, so a member who turns the endpoint back on can still recover every message from the outage. The email reuses the Email module's account email path (sealed link, SMTP retries, the account message log) rather than a second mailer, and goes to the organization's admins, who are the instance admins in a self hosted Orvano.

### Design questions answered in this run (recorded for the engineer)

This feature ran autonomously; each design question was answered with its recommendation:

| Question | Answer | Runner up |
|---|---|---|
| Fairness mechanism | Lane per endpoint with a lease and drain | Job per message with self rescheduling (wake storms) |
| Retry schedule | Fixed table 10 s, 1 m, 5 m, 30 m, 2 h, 6 h, 15 h, jitter 0.9 to 1.1, clamp at 24 h | A config driven table (more knobs to validate, little benefit) |
| Which outcomes retry | Network errors, timeouts, TLS, any non `2xx`/`3xx` status | Only `5xx` and `429` (would drop data on a receiver's transient `4xx`) |
| Replay of an open message | Refused (`409`) | Pull the next try forward (two triggers racing on one row) |
| Replay retries | One try, no retry chain | A new 24 hour chain (multiplies a member's request budget) |
| Bulk repair | `webhook.recover` with `since`, capped | Replay one by one only (an outage of thousands needs a bulk path) |
| Test sends | A real message row, `test: true`, sent once, works while off | A synchronous request from the API (blocks a request up to 30 s, bypasses the lane) |
| Auto off rule | No success for `Webhooks:DisableAfter` (5 days), checked when a message ends `failed` | N final failures in a row (quiet endpoints would never turn off) |
| Who gets the email | Every admin member of the project's organization | The project's creator (not recorded, may have left) |
| Email path | A third `IAccountEmails` kind | A new mailer in Webhooks (a second SMTP path) |
| Response capture | First 4,096 bytes and 50 headers / 8 KiB, cookies and echoed signatures redacted | Status only (not enough to debug a `400`) |
| Private allowed ranges | Answer withheld | Keep it (turns blind SSRF into a read) |
| Who reads bodies | Viewers and up; agents only with `admin` | Agents with `webhooks.read` (bypass rows to a ruled agent) |
| MCP | List, replay, send test | Also get (needs `admin` anyway; kept to the API) |
| Attempt identity | `(message_id, number)`, no new ID prefix | A `wat_` ID (a prefix for rows nobody addresses alone) |

### Cross check (another model, applied)

The drafted spec was read by another model for decision completeness. Applied:
- The lease margin grew to `Webhooks:Timeout` plus 60 seconds, and a holder that finds at its record step that the lease ran out records its try and stops, so a slow send never makes two holders.
- The record step reads the endpoint `FOR UPDATE` and guards on `attempt_count`, so a double send records once.
- A message carries `sending_until`, so turning an endpoint off (by a member or automatically) leaves a try in flight to its record step instead of cancelling under it.
- Health starts again from `health_reset_at` (set at create, turn on and URL change), and `secret_unavailable` never counts, so an operator's broken key ring cannot turn endpoints off.
- Retention runs from `completed_at`, so a replayed message's log is kept as long as any other.
- The response redaction covers the authorization and authentication headers, `set-cookie2`, every signature shaped run and the endpoint's own secrets.
- The withheld rule reads neither headers nor body, not only stores none.
- The sweep's dedupe key carries its 5 minute round; the pick order when off cancels first, then sends tests; `DisableAfter` starts at 1 day so a short receiver outage cannot turn an endpoint off; the list cursor, the replay's kept fields, recover's dry run and range, the test limit's `Retry-After`, the admin cap of 50 and `last_delivery` are now stated.

Rejected, with reasons:
- *Delayed retries could be stranded behind a live lease.* The holder checks for due work under the endpoint row lock before it gives the lease back, and a job runs only after its enqueuing transaction committed, so the work is seen by one of them; the sweep covers a dead holder.
- *Give immediate wakeups a dedupe key, or use one key per endpoint with a `wake_at`.* A dedupe key held by a running job that already passed its final check drops the new wakeup (a lost wakeup), and a queued far future job would block a new immediate one. Wakeups stay keyless; duplicates end at once on the live lease.
- *Cap log rows per endpoint.* The open message cap, 20 attempts per message, the body and header caps and the 7 day retention already bound the size; the bound is stated in the spec's Consequences.

### Build amendment: the actions answer `200`

The design said `202` for replay, recover and the test send, since the work happens later in the lane. The SDK generator (spec 0015) allows no body on a `202`, and every one of these answers carries one (the reopened message, or the counts). So they answer `200` with the same body. Nothing else changes: the message is still sent later, and its `status` (`pending`) says so.

### Build amendment: the docs sample calls the API with `fetch`

AC-20 said the sample goes "through the management SDK". `@orvano/management` is private and never published (spec 0015), so a reader cannot install it. The sample `replay-webhook.ts` calls the same endpoints with `fetch` and an agent token holding `webhooks.read` and `webhooks.write`, as the other management samples do, and CI compiles it.

## References

**Project sources**:
- Spec 0057, the message row, `DeliveryOutcome`, the outbound guard, AC-18's agent rule, *Handed to later specs*.
- Spec 0008, the job queue (`RunAt`, dedupe keys that cover queued and running jobs, `JobRetryException`) and the scheduler (Cronos cron lines).
- Spec 0024, account emails through `IAccountEmails` and the account message log.
- Spec 0011, roles; spec 0014, audit rows for every event.

**Practices & standards**:
- Standard Webhooks: the same `webhook-id` across retries, a fresh timestamp and signature per try, receivers dedupe by ID and reject stale timestamps.
- Exponential backoff with jitter for retries against a recovering service.
- OWASP SSRF prevention: the guard on every connection, and no read back from internal addresses.
