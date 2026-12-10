# Verify: Resume after reconnect · spec 0046 · updated 2026-12-10

_Steps derived from spec 0046's acceptance criteria. `/check verify` runs them against a real Orvano over real sockets with a real dropped connection; `/test` locks the durable ones (`RealtimeResumeTests`, `RealtimeResumeIsolationTests`, `ResumeCursorTests`)._

Set up once (recommended): run Orvano against a Postgres you can reach twice (two `orvano` processes on one database with one master key, on two ports), for example `dotnet run --project tools/Orvano.SdkTestServer` for the first and a second `Orvano.Host` with the same `ConnectionStrings:orvano` and `Secrets:MasterKey`. With the server key make a table `notes` (`title` text) whose `read` rule is `users`, two end users A and B with a session each, and a second project with its own user Y. Open sockets with `new WebSocket("ws://…/v1/realtime?project=<prj>", "orvano.v1")` in Node 22 or newer. Cut a connection for real: destroy the TCP socket under the WebSocket (`socket._socket.destroy()` in the `ws` package, or kill the client process), never a close frame. Keep the server log for the silence check at the end.

## The cursor

- [ ] A signs in → `ready` carries `cursor` (`rsm_` and 55 base64url characters) → AC-1
- [ ] A subscribes `db.notes` and `account`, a row is created → the `event` carries `cursor` beside `event`; a `ping` → `pong` with a `cursor` → AC-1
- [ ] Two cursors issued for the same place a moment apart differ (the nonce) and neither shows a position or a time → AC-1

## A real drop, then resume

- [ ] Cut A's TCP stream; create, update and delete a row over REST, and start a second session of A → the server notices the drop (the connection count falls) → AC-10
- [ ] Refresh A's session, open a new socket, `auth` with the new access token, then `{"type":"resume","cursor":<last>,"subscriptions":[{"id":"notes","channel":"db.notes"},{"id":"me","channel":"account"}]}` → two `subscribed`, then four `event` frames in log order (`db.row.created`, `db.row.updated`, `db.row.deleted`, `user_session.created` with `current: false`), then `resumed` `complete: true`, `replayed` 4 → AC-2, AC-3, AC-4, AC-10
- [ ] A new row → one live `event`, nothing twice → AC-4
- [ ] Cut A again, stop the first process, create a row through the second process, resume there with the last cursor → the row, then `resumed` `complete: true` → AC-10

## Isolation

- [ ] B resumes with a cursor taken from A's stream → `subscribed`, then `resumed` `complete: false`, `reason` `realtime.resume_invalid`, `replayed` 0, and none of A's rows; a new row of B's → B gets it, a row only A may read → B gets nothing → AC-5, AC-6
- [ ] Y in the second project resumes with A's cursor → `realtime.resume_invalid` → AC-6
- [ ] A cursor with one character changed, cut short, or with a prefix other than `rsm_` → `realtime.resume_invalid` → AC-6
- [ ] Covered by tests: the whole binding matrix (guest, user, other session, other user, key, rolled key, agent token, other project, master key rotated), a place above the head and an issue time ahead (`RealtimeResumeIsolationTests`, `ResumeCursorTests`) → AC-6, AC-8

## Changes in the gap

- [ ] Cut A; change A's labels through `PATCH /v1/users/{A}`; resume → `realtime.resume_changed`, the entries still live → AC-7
- [ ] Cut A; apply a `set_rules` migration on `notes`; resume → `realtime.resume_changed` → AC-7
- [ ] Cut A; sign A out (`DELETE /v1/auth/session`), sign in again, resume with the old cursor → `realtime.resume_invalid` → AC-6, AC-7
- [ ] Covered by tests: a block, a signing key revoke, another user's change and another session's end (`RealtimeResumeIsolationTests`) → AC-7

## Bounds

- [ ] Wait past the window (a host with `Realtime:ResumeWindow` at 10 seconds), then resume → `realtime.resume_expired`, and live events still arrive → AC-8
- [ ] Covered by tests: the frame bound, the slots with no queue wait, malformed `resume` messages, a room entry, a second `resume` and a `resume` after `subscribe` (`RealtimeResumeTests`) → AC-2, AC-8, AC-11

## Silence

- [ ] After all of the above the server log holds no `rsm_`, no access token and no row title; no row was added to `core.outbox_events`, `core.events` or `core.audit_events` by a resume → AC-12

## Contract and docs

- [ ] `contract export --check` and `generate --check` → both exit `0`; `contract/realtime.yaml` lists `resume`, `resumed`, `cursor` on `ready`, `event` and `pong`, and an empty `reserved_messages` → AC-13
- [ ] `/docs/realtime/resume/` builds and is in the sidebar; `realtime-resume.ts` compiles in the docs typecheck; the overview's gap line links to it → AC-14
