# Scope: Realtime

Live events, presence and broadcast over one WebSocket per client. Part of the [Orvano scope](index.md).

## M4 (Phase 2: Core services)

### 49. Realtime connection & events · done · Beta
One socket, a small JSON protocol, and row, file and account events checked against the same rules as the REST API. A gap here leaks data, so it gets the stricter tier.
**Done when:** a client opens one WebSocket at `/v1/realtime` and subscribes to `db.{table}`, `db.{table}.{rowId}`, `storage.{bucket}` and `account`; table subscriptions accept equality filters joined with AND; events come from the outbox; each event is checked per subscriber with the permission engine before delivery.
Spec [0042](../specs/0042-realtime-connection-events/index.md)
- [x] Design it (spec): `/architect realtime connection & events`
- [x] Build it: `/develop realtime connection & events`
  - [x] The thread: `/v1/realtime`, guest `auth`, `db.{table}` and the dispatcher on the log (AC-1, AC-2, AC-3, AC-6, AC-17)
  - [x] Credential checks shared with the identify stages, rows in full, filters and the isolation suite (AC-2, AC-4, AC-5, AC-7, AC-8, AC-9)
  - [x] Control events: endings, labels, rules, expiry, renew, recheck and the `account` channel (AC-10, AC-11, AC-12, AC-13)
  - [x] Limits, backpressure, contract (`realtime.yaml`), docs page and sample (AC-15, AC-16, AC-18, AC-19, AC-20)
  - [x] `storage.{bucket}` once feature 42 is on main (AC-14)
- [x] Verify it: `/check verify realtime connection & events`
- [x] Test it: `/test realtime connection & events`

### 50. Presence & broadcast · done
Who is in a room right now, and short lived messages to everyone in it.
**Done when:** clients join and leave `presence.{room}` with a small state object that is cleaned up on disconnect; `broadcast.{room}` delivers messages that are never stored and are size and rate limited; room rules are set per room prefix and default to signed in users.
Spec [0044](../specs/0044-presence-broadcast/index.md)
- [x] Design it (spec): `/architect presence & broadcast`
- [x] Build it: `/develop presence & broadcast`
  - [x] The thread and presence: room channels, broadcast, track, sync, cleanup on every close (AC-1, AC-3, AC-4, AC-5)
  - [x] Room rules: the table, the five endpoints, events and audit, agents, live changes (AC-2, AC-8, AC-9, AC-10, AC-11)
  - [x] Limits, isolation, silence and the one process rule (AC-6, AC-7, AC-12, AC-13)
  - [x] Contract, SDKs, CLI, MCP, console and docs (AC-14, AC-15, AC-16, AC-17)
- [x] Verify it: `/check verify presence & broadcast`
- [x] Test it: `/test presence & broadcast`

### 51. Resume after reconnect · done · Beta
A client that drops and comes back does not miss events. A replay that showed more than the caller may read now would leak data, so it gets the stricter tier.
**Done when:** a client that reconnects with its last event id receives the events it missed from a short buffer (about 2 minutes); a longer gap is reported so the client can fetch again.
Spec [0046](../specs/0046-realtime-resume/index.md)
- [x] Design it (spec): `/architect resume after reconnect`
- [x] Build it: `/develop resume after reconnect`
  - [x] The thread: the signed cursor, `resume`, the hold, the log pass, the flush and `resumed` (AC-1, AC-2, AC-3, AC-4, AC-9)
  - [x] The checks: the shared matcher, the caller and rules of now, the credential binding (AC-4, AC-5, AC-6)
  - [x] The boundaries: changes in the gap, the epoch and caller check, the window, scan, frame and slot bounds, rooms refused (AC-1, AC-7, AC-8, AC-11)
  - [x] Resilience and silence: two processes on one database, metrics, logs, nothing written (AC-9, AC-10, AC-12)
  - [x] Contract, SDK regeneration, the Resume page and its sample (AC-13, AC-14)
- [x] Verify it: `/check verify resume after reconnect`
- [x] Test it: `/test resume after reconnect`

### 52. Realtime in the SDKs · done
The hand written socket clients for Dart and TypeScript.
**Done when:** Dart exposes channels as a `Stream` and TypeScript as a callback or an async iterator; both reconnect and resume on their own; the docs show a `StreamBuilder` example and a React hook.
**Note:** resume is in the protocol since spec [0046](../specs/0046-realtime-resume/index.md): the SDK clients keep the latest `cursor` from `ready`, `event`, `pong` and `resumed`, ping every 20 to 25 seconds, and after a drop reconnect with jittered backoff, send `auth`, then one `resume` with the cursor and every non room subscription; on `complete: false` they tell the app to fetch again, subscribe room channels after `resumed`, and apply each event once by `event.id`.
Spec [0048](../specs/0048-realtime-sdks/index.md) · code `sdks/ts/orvano/src/core/realtime/`, `sdks/ts/orvano/src/react/`, `sdks/dart/orvano/lib/src/realtime/`, docs `/docs/realtime/typescript/` and `/docs/realtime/dart/`
- [x] Design it (spec): `/architect realtime in the sdks`
- [x] Build it: `/develop realtime in the sdks`
  - [x] TypeScript thread and resilience: socket, auth, subscribe, cursor, pings, close codes, backoff, resume, dedupe, renew (AC-1 to AC-11, AC-15, AC-16)
  - [x] TypeScript rooms and React: presence, broadcast, `orvano/react`, the Next.js sample (AC-12 to AC-14, AC-17, AC-18)
  - [x] Dart and Flutter: the same client on `web_socket`, streams, the lifecycle (AC-1 to AC-16)
  - [x] Close: drift tests, docs pages and samples (AC-18, AC-19)
- [x] Verify it: `/check verify realtime in the sdks`
- [x] Test it: `/test realtime in the sdks` (asked for by the parent session)

### 53. Realtime console · in-progress · Beta
A window into what is flowing right now. The inspector is an operator view that passes rules, so a leak here shows data to the wrong role: it gets the stricter tier.
**Done when:** the console shows a live event inspector and the active connection count.
Spec [0050](../specs/0050-realtime-console/index.md) · code: `server/src/Modules/Orvano.Modules.Realtime/Inspector/`, `Stats/`, `console/src/realtime/`
- [x] Design it (spec): `/architect realtime console`
- [x] Build it: `/develop realtime console`
  - [x] The thread: open with its audit row, the signed cursor, the window read with the socket's bodies (AC-3, AC-4, AC-6)
  - [x] Stats from process memory and its MCP tool (AC-1, AC-2)
  - [x] Filters, gaps and limits, then the Beta suite: access, isolation, silence (AC-5, AC-7 to AC-11)
  - [x] Console Connections and Live events, contract, SDKs and the docs page (AC-12 to AC-15)
- [x] Verify it: `/check verify realtime console`
- [ ] Test it: `/test realtime console`

## Deferred
- **Offline sync**: local changes that merge when back online
- **Full filter syntax**: more than equality filters on subscriptions
- **Inspector "view as"**: show the live events a given guest or user would get, through the same matcher (from spec 0050)
- **Inspector row filter**: equality filters on the inspector, reusing the socket's `RowFilter` (from spec 0050)
- **Change streams to external sinks**: events pushed to outside systems
- **Function execution events**: live events for function runs
