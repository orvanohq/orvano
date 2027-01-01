# 0048. Realtime in the SDKs: one hand written socket client per SDK that reconnects and resumes on its own, with channels as callbacks and async iterators in TypeScript, Streams in Dart, and React hooks in `orvano/react`

**Date**: 2026-12-10
**Status**: Accepted

## Summary

This spec adds a realtime client to the TypeScript and Dart SDKs, so an app gets live rows, files, account events, presence and broadcast without writing WebSocket code. Each client object gets a `realtime` property that opens one socket when the first channel opens, signs in with the client's own credential, renews it before it runs out, pings, and after a drop reconnects with a random wait, resumes from the last cursor (spec 0046) and tells each channel to fetch again only when the server says it could not catch up. TypeScript channels take callbacks or work as async iterators, Dart channels are `Stream`s, and React apps get hooks from a new `orvano/react` entry that `orvano/next/client` also exports. For building, this means a hand written protocol layer in each SDK core (nothing generated), one new Dart dependency (`web_socket`), docs pages with a `StreamBuilder` and a React hook sample, and live updates in both sample apps.

## Requirements

**User stories**:
- As an app developer, I want `client.realtime.channel("db.messages", { filter })` to hand me events, so that my screen updates live without me writing socket, reconnect or resume code.
- As an app user on a flaky network, I want the app to catch up by itself after a drop, and to reload only when it really missed something, so that I never look at a stale list that seems live.
- As a Flutter developer, I want channels as `Stream`s, so that a `StreamBuilder` shows them and my app sleeps cleanly in the background.
- As a React or Next.js developer, I want a hook that subscribes on mount and unsubscribes on unmount, safe during server rendering, so that a component goes live in a few lines.
- As a server developer with a server key or an agent token, I want the same channels on my server, so that a worker reacts to changes live.

**Acceptance criteria**:
- **AC-1**: Every client object has `realtime`: TypeScript `createClient`, `createAdminClient` and the Next.js browser client (`useOrvano().realtime`); Dart `Orvano` and `OrvanoServer` (and through them `OrvanoFlutter.client`). Nothing is sent until the first channel opens. The socket URL is the client's endpoint with `http` changed to `ws` and `https` to `wss` (TypeScript `url: "/"` uses the page's origin), path `/v1/realtime`, query `project=<prj_ id>`, subprotocol `orvano.v1`. No credential is ever put in the URL or a header. The first message is `auth`: the session's access token for a user client (or no token as a guest), the key or agent token for a server client.
- **AC-2**: Channels. `realtime.channel(name, { filter? })` opens a data channel for `db.{table}`, `db.{table}.{row_id}`, `storage.{bucket}` or `account`; `realtime.presence(room)` opens `presence.{room}`; `realtime.broadcast(room)` opens `broadcast.{room}`. A name or room that breaks the grammar in `contract/realtime.yaml`, or a filter on any channel but `db.{table}`, throws at once (TypeScript `TypeError`, Dart `ArgumentError`) and sends nothing. Each channel gets an SDK made subscription `id` (`s1`, `s2`, …, unique per realtime client), keeps it across reconnects, and is subscribed as soon as the connection is ready. `close()` ends the channel at once and is safe to call twice: when its `subscribe` (or `resume` entry) already went out on the current socket it sends `unsubscribe` (held until `resumed` while a resume runs, since the server reads in order an `unsubscribe` right after a `subscribe` is valid), and when nothing went out it sends nothing. A channel has a status: `pending` (waiting for the connection or the `subscribed` answer), `subscribed`, `failed` (with its error) or `closed`. A data channel whose `subscribe` frame would be over `max_message_bytes` fails with `realtime.payload_too_large` and sends nothing. Room channels are shared: the server takes one subscription per room channel per connection (spec 0044 AC-1), so every `presence(room)` (or `broadcast(room)`) of one realtime client is a handle on one shared subscription, counted by reference; each handle has its own listeners and `close()`, and the last handle's `close()` unsubscribes. A channel opened while the client is `disconnected` or `failed` stays `pending` until `connect()` (or, for `failed`, a sign in or sign out).
- **AC-3**: Delivery. TypeScript: `channel.on("event", fn)`, `channel.on("resync", fn)` and `channel.on("error", fn)` each answer a function that removes the listener; a channel is also an async iterable of `{ type: "event", event }` and `{ type: "resync", reason }`. Each iterator buffers from the moment it is made (`[Symbol.asyncIterator]()`, which `for await` calls at once), several may exist, each yields everything it buffered before it throws the channel's error, one made after the channel failed throws at once and one made after it closed ends at once; the loop ending early (`break`, `return`, a throw in the loop body) closes the channel. An iterator holds at most 1,000 unread messages; on overflow it drops all it holds and keeps one `resync` with reason `sdk.buffer_overflow`, after which new messages queue again. Several `next()` calls may wait at once: they are served in order, and all settle when the channel closes or fails. Dart: `channel.stream` is a broadcast `Stream<RealtimeMessage>` (sealed: `RealtimeEvent`, `RealtimeResync`), `channel.events` the `RealtimeEvent`s only; like every broadcast stream it drops what arrives before the first listener, so a screen listens before it fetches. The one fatal failure is added as a stream error (`OrvanoRealtimeException`, also on `errors`) and then the stream closes, except a refusal a sign in can lift (`realtime.channel_forbidden`, `realtime.channel_not_found`, AC-10): that stream stays open so the revived channel keeps delivering on it; `close()` closes it. Errors that leave a channel open (AC-12) never go on `stream`: they go on the channel's `errors` stream. An event carries `id`, `type`, `topic`, `occurredAt`, `data` (as sent) and `truncated`. One server `event` frame listing several subscription IDs reaches each of those channels once.
- **AC-4**: The cursor. The client keeps the latest `cursor` of any `event`, `pong` or `resumed` frame, and of the first `ready` of a socket only when it holds no cursor yet; the first `ready` after a reconnect never replaces the held cursor before the `resume` that uses it, and a renew's `ready` never replaces it. An `event` dropped as a duplicate (AC-11) still moves the cursor. The cursor lives in memory only, is never logged or stored, survives reconnects, `disconnect()` and `connect()`, and is cleared when the client goes `idle` and on an identity change (AC-6).
- **AC-5**: Pings and dead sockets. While ready, the client sends `ping` 20 seconds plus a random 0 to 5 seconds after the last ping. When no frame at all arrives within 25 seconds of a sent ping, the client closes the socket with code `4000` (reason `sdk.ping_timeout`) and treats it as a drop (AC-7). Before `ready` no ping goes, so a socket that opened but got no first `ready` within 25 seconds is closed and treated as a drop too, with `sdk.open_timeout` (amended 2027-01-01).
- **AC-6**: Renewing the credential. A user client sends a new `auth` with the new access token on the same socket (a) whenever the session reports a refresh of the same user (TypeScript `onChange` `refreshed`, Next.js browser client `refreshed`, Dart `AuthEvent.tokenRefreshed`), and (b) when a timer set at `ready.expires_at` minus 90 seconds by the local clock (at least 5 seconds from now) fires: the client then asks the session for a refreshed token, forcing a refresh unless the session already holds a token other than the one on the socket. At most one renew is in flight: a renew started while one waits for its `ready` waits, and after that `ready` the client sends one more `auth` only when the session's token now differs from the one on the socket (so the timer's forced refresh and the refresh event it causes send one `auth`, not two). A renew that comes up while a resume runs is sent after `resumed`. The renew `ready` (told apart from the socket's first `ready` by the client's state, not guessed) rearms the timer only when its `expires_at` is later than before; a null `expires_at` (a guest, a key without expiry) arms no timer. A key or agent token is never renewed (a server client's `expires_at` ends it, AC-8). Before any renew the client compares the session's user (the last `onChange`, else the session's state) with `ready.caller.user_id` of the socket: a sign in of another user, a user while the socket is a guest, and a sign out are identity changes, which close the socket with `1000`, clear the cursor, and connect again at once with the new caller (a guest after a sign out); every data channel that had been subscribed then gets a `resync` with reason `sdk.not_resumed` at its `subscribed`, and every channel that failed with `realtime.channel_forbidden` or `realtime.channel_not_found` goes back to `pending` and subscribes again. A renew never changes the caller.
- **AC-7**: Reconnect. After a drop (any close but `1000` sent by the client and those AC-8 handles: `1001`, `1006`, `1011`, `4008`, `4011`, `4029`, a failed handshake, a ping timeout, and also `1003` and `1009`, which the client reports as an error first) the client waits, then connects again and sends `auth`. The wait for attempt `n` (from 0) is a random value from 50% to 100% of `min(30 s, 1 s × 2^n)`, at least 5 seconds after `4029`; the attempt count goes back to 0 once a connection has stayed ready for 10 seconds. `connect()`, and in a browser the `online` event, skip the wait that is running. The client retries forever (a browser cannot read why an upgrade failed, so a wrong URL or a deleted project looks like a network drop); `realtime.error` holds the last drop's error meanwhile. The SDK's own codes: `sdk.connection_lost` (`1006`, `1005`, a failed handshake, a `1000` the server sent, any unknown code), `sdk.open_timeout` (no open within 10 seconds, or no `ready` within 25 seconds of the open, AC-5), `sdk.ping_timeout` (AC-5), `sdk.binary_frame` (`1003`), `sdk.frame_too_large` (`1009`); a close after an `error` frame with no `id` carries that frame's code. Once the SDK closes a socket (on purpose, or for a ping or open timeout) it detaches the socket's handlers and treats it as gone at once, without waiting for its close event, and ignores every frame of an older socket. After `4008` and `4011` the resume's verdict is the only judge: the server replays from its log, so a `complete: true` after either means nothing was missed.
- **AC-8**: Closes that stop or change course. `4004` stops for good: status `failed` with `realtime.project_gone`, every channel fails with it, and no reconnect happens until `connect()`. `4001` asks the credential source for a new credential, naming the refused one and the code from the `error` before the close: a user client refreshes its session (a session that cannot refresh signs out, and the client then connects as a guest); a key or agent token has no other credential. When the source answers a credential other than the refused one (or the guest after a sign out), the client connects again at once; when it answers the same one, the client stops for good with that code; when `renew` throws (the refresh could not reach the server), it is a drop (AC-7). `4003` connects again at once with the source's current credential. One counter, refusals (`4001` or `4003`) since the last connection that stayed ready 10 seconds, allows one immediate retry: a second refusal stops for good with its code. A stopped client goes back to `connecting` on `connect()` and on any credential change (AC-6).
- **AC-9**: Resume. After the first `ready` of a socket, when the client held a cursor before that `ready` and at least one data channel owes a `resync` (it was `subscribed` when a connection dropped, and no `resync` or complete resume has paid it since), it sends one `resume` with that cursor and every such channel (its `id`, `channel` and `filter`, at most `limits.max_subscriptions` entries), and sends nothing else but `ping` until `resumed`. Then it subscribes, with `subscribe`, the data channels that were not in the resume (opened since, or over the cap), then the room channels, and sends each tracked room's remembered state after that room's own `subscribed` (AC-12). With no cursor, or no such channel, it sends a `subscribe` per channel at once. When the `resume` frame would be over `max_message_bytes`, the client sends no `resume`: it subscribes every channel and each owing channel gets its `resync` (`sdk.not_resumed`). A per entry `error` fails that channel only, with no `resync`.
- **AC-10**: Fetch again. A data channel that owes a `resync` gets exactly one, before any event of the new connection: at `resumed` when its resume answered `complete: false` (the `reason` is `resumed.reason`: `realtime.resume_invalid`, `realtime.resume_expired`, `realtime.resume_changed` or `realtime.resume_unavailable`), or at its `subscribed` when it was subscribed again without a resume (`sdk.not_resumed`). A `complete: true` pays the debt with no `resync`. A drop before the debt is paid carries it to the next connection. A channel never `subscribed` before owes nothing: the app fetches once it is `subscribed` (the status event tells it when; fetching before that can miss a row written in between).
- **AC-11**: Exactly once. Each data channel remembers the last 1,000 `event.id`s it delivered, across reconnects, and drops an event it already delivered, so a resume that repeats a few events delivers each once per channel; the memory goes with the channel when it closes.
- **AC-12**: Presence. `realtime.presence(room)` holds `members` (the room's members on this connection: the `sync` list, then each `join`, `update` and `leave` applied by `key`) and delivers each change: TypeScript `on("change", fn)` with `{ event, member, members }` (`member` null for `sync`, else `members[0]` of the frame), Dart `stream` of `PresenceChange`. When the connection drops, `members` empties and one change `{ event: "sync", member: null, members: [] }` is delivered (nobody is known to be there while offline); the reconnect's fresh `sync` fills it again (the client's own entry comes back under a new `key`, with no synthetic `leave` or `join`). `track(state)` remembers `state` (a JSON object; the room's handles share one, the last `track` wins) and sends `presence` with it when the room is `subscribed` (else after its next `subscribed`), so it is sent again after every reconnect; `untrack()` forgets it and sends `state: null` when subscribed. `track` on a failed or closed handle does nothing. `byUser()` groups members by `caller.user_id` (members with no user left out). Errors the server sends with the room's `id` while it stays subscribed (`realtime.payload_too_large`, `realtime.room_rate_limited`, `realtime.room_full` on a join, `realtime.send_forbidden`, `realtime.message_invalid`) reach `on("error")` (TypeScript) or the room's `errors` stream (Dart) without failing it; an error with no listener is dropped. Frames for a closed room are ignored.
- **AC-13**: Broadcast. `realtime.broadcast(room)` delivers each `broadcast` frame as `{ event, payload, from }` (TypeScript `on("message", fn)` and the async iterator, Dart `stream` of `BroadcastMessage`). `send(event, payload)` answers `true` when the channel is `subscribed` and the message goes out, at once or as soon as the send window allows (AC-14). It answers `false`, sending nothing, when the channel is not `subscribed` (a broadcast never waits for a connection) or when a whole window of room messages already waits (amended 2027-01-01). An `event` name that breaks `^[A-Za-z0-9_.:-]{1,64}$` throws.
- **AC-14**: Sizes are checked before sending. A presence `state` whose JSON text is over `ready.limits.max_presence_state_bytes`, a broadcast `payload` over `max_broadcast_bytes`, or any frame over `max_message_bytes` (all counted in UTF-8 bytes of the text the SDK sends) throws `realtime.payload_too_large` and sends nothing; before the first `ready` the client uses the defaults (1 KiB, 8 KiB, 16 KiB). The client also paces what it sends: at most `max_messages_per_window` minus 10 messages per `window_seconds` (from `ready.limits`, default 100 per 10 seconds), so a reconnect with many rooms never trips `4029`; frames over the budget wait for the window to move. They go in this order (amended 2027-01-01): a `ping`, which may use the 10 kept back, so its 25 seconds (AC-5) start when it is sent; then the client's own frames (`auth`, `resume`, `subscribe`, `unsubscribe`); then the rooms' messages, each group in the order it came. A presence room keeps only its newest waiting state, and a broadcast is refused (AC-13) once as many room messages wait as one window takes (90 by default). A broadcast room that closes sends what it had accepted before its `unsubscribe`; a presence room drops its waiting state. It does not pace room sends below `max_room_sends_per_window`: the server answers `realtime.room_rate_limited`, which reaches the room's errors (AC-12).
- **AC-15**: Status and errors. `realtime.status` is one of `idle` (no open channel, no socket), `connecting`, `connected` (ready, and resumed when it resumed), `reconnecting`, `disconnected` (after `disconnect()`) or `failed`; TypeScript `realtime.on("status", fn)`, Dart `realtime.statusChanges`. `realtime.error` holds the last stop or drop error. Every error is an `OrvanoRealtimeError` (TypeScript, an `OrvanoError`) or `OrvanoRealtimeException` (Dart, an `OrvanoException`) with `code`, `message`, `hint`, `field` and `closeCode` (or null); a channel failure carries the server's code (`realtime.channel_not_found`, `realtime.channel_forbidden`, `realtime.filter_invalid`, `realtime.subscription_limit`, `realtime.channel_gone`, and so on). An `unsubscribed` with a reason other than `requested` fails the channel with that reason as its code. An `error` with no `id` that no close follows reaches `realtime.on("error")` (TypeScript) or `realtime.errors` (Dart).
- **AC-16**: Lifecycle. The socket closes with `1000` one second after the last channel closes (status `idle`). `disconnect()` closes it with `1000`, cancels every timer and any renew or resume in flight (a resume in flight leaves its debts owed), and keeps the channels, the cursor and tracked states; nothing connects, not even a new channel, until `connect()`. `connect()` connects at once (its `auth` asks the source for a token, which refreshes one that ran out while asleep) and resumes; with no open channel it does nothing (`idle`). `close()` (TypeScript also the client's `dispose()`, Dart the client's `close()`) closes every channel and the socket for good; a channel opened afterwards throws. `orvano_flutter` calls `disconnect()` when the app is paused (`AppLifecycleState.paused`; not `inactive` or `hidden`, which calls and the app switcher cause) and `connect()` when it resumes, unless `OrvanoFlutter.initialize(keepRealtimeInBackground: true)`.
- **AC-17**: React. `orvano/react` (a `"use client"` entry that imports only `react` and the core) exports `useRealtime(realtime, channel, { filter, onEvent, onResync, enabled })` answering `{ status, error }`, `usePresence(realtime, room, { state, enabled })` answering `{ members, status, error }`, `useBroadcast(realtime, room, { onMessage, enabled })` answering `{ send, status, error }`, and `useRealtimeStatus(realtime)`. Each opens its channel in an effect and closes it on unmount or when the channel name, the filter (compared as JSON with its keys sorted) or `realtime` changes; the callbacks may change on every render without reopening. `usePresence` tracks a render's `state` only in that render's room, also when both change at once, and takes it back when the state becomes `undefined`, the room changes or the component unmounts while another component holds the room (that one's own state then shows again; amended 2027-01-01). A hook's close waits one macrotask and a hook of the same realtime, name and filter that mounts meanwhile takes the channel over, so React strict mode's mount, unmount, mount keeps one subscription (and one presence `key`). During server rendering they open nothing and answer `pending` (`idle` for the status hook). `orvano/next/client` exports the same hooks; `useOrvano().realtime` connects only in a browser page and otherwise throws `sdk.browser_only` like its other calls. `react` stays an optional peer.
- **AC-18**: Docs and samples. The docs site's Realtime group gains `/docs/realtime/typescript/` (TypeScript and React: channels, callbacks and iterators, fetch again, presence, broadcast, status, the hooks and their SSR behaviour, the close codes table as the SDK applies it) and `/docs/realtime/dart/` (Dart and Flutter: streams, a `StreamBuilder` example, presence, broadcast, the app lifecycle), each with compiled samples (`website/samples/typescript/realtime-sdk.ts`, `website/samples/next/realtime-hook.tsx`, `website/samples/dart/realtime_channel.dart`, `website/samples/flutter/realtime_stream.dart`). The Next.js sample's notes page and the Flutter sample's notes screen update live from `db.notes`.
- **AC-19**: The protocol is hand written and checked against the contract: a test in each SDK reads `contract/realtime.yaml` and fails when its protocol name, client message types, server message types or close codes differ from the lists the SDK handles.

## Decision

**Chosen option**: Option A: one hand written realtime client per SDK core, on a credential source seam the session, the Next.js browser client and the server clients each implement, with channel objects that are callbacks plus async iterators in TypeScript and Streams in Dart, and React hooks in a new `orvano/react` entry.

The client runs one state machine per realtime object (connect, `auth`, resume or subscribe, live, drop, wait, again), keeps the cursor and the last 1,000 event IDs in memory, and turns the server's two outcomes (caught up, or fetch again) into a `resync` per channel.

**Implementation skills**: `dart-add-unit-test` (`dart-lang/skills`, `.claude/skills/dart-add-unit-test/`) · `dart-write-documentation` (`dart-lang/skills`, `.claude/skills/dart-write-documentation/`) · `dart-run-static-analysis` (`dart-lang/skills`, `.claude/skills/dart-run-static-analysis/`) · `playwright-best-practices` (`.claude/skills/playwright-best-practices/`)

Calls made here, each with its runner up:

- **Hand written, not generated, with a drift test.** The protocol is small, stateful and full of ordering rules a template cannot express; the generator reads `openapi.json` and refuses free unions. A test per SDK reads `contract/realtime.yaml` and compares the message and close code lists, so a server change that adds a message fails the SDK build (basis: spec 0042 "The protocol lives in its own generated file"). Runner up: generate the message types from `realtime.yaml` with `Orvano.SdkGen`, which adds a second input format to the generator for about twenty small types.
- **One socket per realtime client, opened lazily, closed one second after the last channel.** The server caps connections per credential (20) and per address (50); one socket per channel would hit them. The one second linger absorbs React strict mode's mount, unmount, mount. Runner up: open on client creation, which holds a socket for apps that never use realtime.
- **A credential source seam, not a token option.** `RealtimeAuth` has `token()`, `renew(refused, code)` and `onChange(listener)`; the session (TypeScript `SessionManager`, Dart `SessionManager`), the Next.js browser client and the server clients implement it. Renewal then rides on the session's own refresh (one refresh flight, the cross tab lock, the sign out rules), and a session that ended signs out through the same path REST uses. Runner up: a `getToken` callback option, which leaves renewal, sign out and identity changes to every app.
- **Renew on the session's refresh, and at `expires_at` minus 90 seconds as a backstop.** The session already refreshes 60 seconds before the token's `exp`, so the socket follows for free; the timer covers an `expires_at` earlier than `exp` (the session idle limit, a retiring signing key), where a forced refresh moves both. Clock skew past the margin costs one `4001` and a resumed reconnect, never data (basis: spec 0042 AC-12). Runner up: timer only, which refreshes twice per token.
- **Close codes.** `4004` stops for good. `4001` refreshes and retries once, then stops. `4003` retries once with the current credential, then stops. Every other close reconnects with backoff and resumes. This is the contract's `client_should` column, with the retries bounded so a refused credential never loops (basis: `contract/realtime.yaml` `close_codes`). Runner up: stop on `4001`, `4003` and `4004` alike, which breaks the common case of a token that ran out while the app slept.
- **Backoff: 1 second doubling to 30 seconds, equal jitter (50% to 100%), at least 5 seconds after `4029`, reset after 10 stable seconds.** After a deploy every client reconnects at once and the server runs at most 8 replays per process (spec 0046 AC-8); jitter spreads them. Runner up: full jitter (0% to 100%), which reconnects some clients at once and others late.
- **Fetch again is a message on the channel, not a separate stream.** It must arrive in order with events (before the first event of the new connection), which one ordered sequence guarantees. Runner up: a `realtime.on("resync")` client wide signal, which leaves each screen to work out which of its lists to reload.
- **Dart errors as stream errors.** A `StreamBuilder` shows `snapshot.error` with no extra code; a fatal error closes the stream. Runner up: errors as a third message subtype, which every `switch` must handle.
- **TypeScript channels open at creation and close on `close()`; the async iterator closes the channel when the loop ends.** Explicit and the same in callbacks and loops; `for await` never leaks a subscription. Dart channels follow the same explicit rule (open at creation, `close()` in `dispose`), so the two SDKs agree. Runner up: subscribe on first listener, which surprises apps that open a channel and attach later.
- **`orvano/react` holds the hooks, `orvano/next/client` re-exports them.** React Native and Vite apps use `createClient` with no Next.js; the hooks take the realtime object as their first argument, so one implementation serves every React app. Runner up: hooks only in `orvano/next/client`, which leaves React Native without them.
- **Dart uses `package:web_socket`.** Published by the Dart team from the same repository as `http`, it gives one API on the VM, Flutter and the web (`dart:io` underneath on mobile, the browser's `WebSocket` on the web) and adds one transitive package (`web`) that `http` already pulls in. Runner up: conditional imports over `dart:io` and `package:web` written by hand, which is the same code with our bugs.
- **The Flutter app lifecycle disconnects in the background.** Mobile operating systems freeze or kill sockets of a paused app; a clean `disconnect()` on pause and `connect()` on resume lets a short absence resume (within two minutes) and a longer one fetch again, instead of waiting for a ping timeout. Runner up: keep the socket and rely on the ping timeout, which shows a stale screen for up to 45 seconds after the app returns.
- **No presence echo or broadcast ack.** The server has neither (spec 0044) and apps can show their own change locally; adding them needs a protocol change first. Runner up: a client side echo, which differs from what other members see.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| Spec 0042, handed row 52; spec 0044, handed row 52; spec 0046, handed row 52 | Done through this spec; spec 0044's "optional echo and ack" is declined (*Decision*) |
| Spec 0019 (TypeScript SDK core) | `createClient` and `createAdminClient` gain `realtime` and the `webSocket` option; `SessionManager` gains the internal `RealtimeAuth` methods |
| Spec 0020 (Dart SDK core) | `Orvano` and `OrvanoServer` gain `realtime`; `SessionManager` gains `RealtimeAuth`; `Seams` gains `connect` and `timer`; the package gains the `web_socket` dependency ("`http` is the only dependency" no longer holds) |
| Spec 0023 (Next.js helpers) | The browser client gains `realtime`; `orvano/next/client` re-exports the hooks; the ESLint import rules let `src/react/` import `react` |
| Spec 0025 (Flutter SDK) | `OrvanoFlutter.initialize` gains `keepRealtimeInBackground` and the lifecycle listener |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `sdks/ts/orvano/src/core/realtime/` | `protocol.ts` (message types, channel grammar, close codes, the limits defaults), `auth.ts` (`RealtimeAuth`, the key source), `channels.ts` (`RealtimeChannel`, `PresenceChannel`, `BroadcastChannel`, the iterator), `realtime.ts` (`OrvanoRealtime`, `createRealtime` and the state machine: socket, `auth`, resume, pings, renew, backoff, dedupe), `errors.ts` (`OrvanoRealtimeError`) |
| `sdks/ts/orvano/src/core/create-client.ts`, `create-admin-client.ts`, `session.ts`, `index.ts`, `src/index.ts`, `src/server.ts` | `realtime` on both clients, the `webSocket` option, the session's `RealtimeAuth`, exports |
| `sdks/ts/orvano/src/react/` and `src/react.ts` | The `orvano/react` entry and its hooks |
| `sdks/ts/orvano/src/next/client/browser-client.ts`, `src/next/client.ts` | `realtime` on the browser client, the hooks re-exported |
| `sdks/ts/orvano/package.json`, `eslint.config.mjs`, `scripts/test-dist.mjs`, `tsconfig*.json` | The `./react` export (source and `publishConfig`), the import rule, the dist checks |
| `sdks/ts/orvano/test/realtime/`, `test/integration/realtime.integration.ts` | Unit tests with a fake socket and fake timers; integration tests with a cutting TCP proxy |
| `sdks/dart/orvano/lib/src/realtime/` | `protocol.dart`, `auth.dart`, `connection.dart`, `channels.dart`, `realtime.dart` (`OrvanoRealtime`), exported from `orvano.dart` and `server.dart`; `OrvanoRealtimeException` joins `lib/src/client/errors.dart` |
| `sdks/dart/orvano/lib/src/client/` | `orvano.dart`, `orvano_server.dart` (`realtime`), `session.dart` (`RealtimeAuth`), `seams.dart` (`connect`, `timer`); a key client uses `FixedRealtimeAuth` from `lib/src/realtime/auth.dart` |
| `sdks/dart/orvano/pubspec.yaml`, `test/realtime/`, `test/integration/realtime_test.dart` | `web_socket: ^1.0.1`; unit and integration tests |
| `sdks/dart/orvano_flutter/lib/src/orvano_flutter.dart`, `test/` | The lifecycle listener and its option, its test |
| `examples/next/app/notes/`, `examples/next/tests/sample.spec.ts` | A client component that refreshes the list on `db.notes` events; a Playwright test |
| `examples/flutter/lib/notes_screen.dart` | Reload on `db.notes` events |
| `website/src/content/docs/docs/realtime/typescript.mdx`, `dart.mdx`, `website/samples/…`, `website/astro.config.mjs`, `website/tests/docs.spec.ts`, `realtime/index.mdx` | The two pages, four samples, the sidebar, the sidebar test, links from the index page |
| `sdks/AGENTS.md`, `examples/*/AGENTS.md` | Through `/sync` |

### Data model

No server change, no table. Everything lives in the memory of one realtime client:

| Thing | Holds |
|---|---|
| Realtime client | status, last error, the socket (or none) and its generation (a counter raised for every socket, so a frame or close of an older socket is ignored), the socket's phase (`opening`, `authing`, `resuming`, `live`), the cursor, the limits from the last `ready` (defaults before), the credential on the socket and `ready.caller`, a renew in flight (the token sent, or none) and the renew expiry, the attempt count, the refusal count, the timers (backoff, open, ping, pong deadline, renew, stable, linger), the outbound pacing window and its queue, the next subscription number, the channels by `id`, the room handles by channel name, and the frames held until `resumed` |
| Channel | `id`, kind (`data`, `presence`, `broadcast`), name, filter, status, error, the socket generation its `subscribe` went out on, whether it owes a `resync`, the ring of its last 1,000 delivered event IDs (data), listeners (TypeScript) or stream controllers (Dart), iterators (TypeScript) |
| Room channel | the above plus its handles (reference count); presence adds `members` by `key` in arrival order and the remembered `state` (or none) |

### State transitions

Realtime client: `idle` → (first channel) `connecting` → (`ready`, then `resumed` when it resumed) `connected` → (a drop) `reconnecting` → (wait, then the socket opens) `connecting` → … ; `connected` → (last channel closed, one second) `idle`; any → (`disconnect()`) `disconnected` → (`connect()`) `connecting`; any → (`4004`, a final `4001` or `4003`) `failed` → (`connect()`) `connecting`; any → (`close()`) closed for good (status `idle`, every call afterwards throws).

Channel: `pending` → (`subscribed`) `subscribed` → (a drop) `pending` → (`subscribed` again) `subscribed`; `pending` or `subscribed` → (an `error` with its `id`, an `unsubscribed` not `requested`, the client stopping) `failed`; any → (`close()`) `closed`.

### Protocol use, step by step

1. **Open** (`connecting`): build the URL (AC-1) and open the socket with subprotocol `orvano.v1`. A socket that does not open within 10 seconds is a drop.
2. **Sign in**: on open, ask the source for `token()` and send `{"type":"auth","token":…}` (no `token` for a guest). The answer is `ready`: keep `limits`, `expires_at` and `caller`; take its `cursor` only when the client holds none (AC-4); arm the renew timer (AC-6) and the ping timer (AC-5).
3. **Subscribe or resume** (AC-9): resume when it applies, holding every other outgoing message until `resumed`; then room channels, then tracked states. Each `subscribed` sets its channel `subscribed`; each `error` with an `id` fails that channel (or for a room message, AC-12, reports it).
4. **Live**: `event` → keep its `cursor`, then for each listed channel that is not closed, drop it when the channel already delivered that `event.id` (AC-11), else deliver; `presence` → apply to `members` by `key`, deliver; `broadcast` → deliver; `pong` → keep its `cursor`; `unsubscribed` with `requested` → nothing (the channel was closed), any other reason → fail the channel; `ready` (a renew) → keep `expires_at` (never its `cursor`), rearm the renew timer only when it is later, compare `caller` for an identity change (AC-6); `error` with no `id` → hold it as the pending close reason and report it (AC-15).
5. **Drop**: stop the timers, set every non closed channel `pending`, set the status and run AC-7 or AC-8 from the close code and the last `error` code.

A message that is not JSON, has no string `type`, or names a type the SDK does not know is ignored (a newer server may add types; the drift test catches it in this repo).

### API surface

TypeScript (names are the contract; listener functions answer an unsubscribe function):

```ts
type RealtimeStatus = "idle" | "connecting" | "connected" | "reconnecting" | "disconnected" | "failed";
type ChannelStatus = "pending" | "subscribed" | "failed" | "closed";
type RealtimeEvent = { id: string; type: string; topic: string; occurredAt: string; data: unknown; truncated: boolean };
type RealtimeMessage = { type: "event"; event: RealtimeEvent } | { type: "resync"; reason: string };
type ChannelFilter = Readonly<Record<string, string | number | boolean | null>>;

interface OrvanoRealtime {
  readonly status: RealtimeStatus;
  readonly error: OrvanoRealtimeError | null;
  channel(name: string, options?: { filter?: ChannelFilter }): RealtimeChannel;
  presence(room: string): PresenceChannel;
  broadcast(room: string): BroadcastChannel;
  on(type: "status", fn: (status: RealtimeStatus) => void): () => void;
  on(type: "error", fn: (error: OrvanoRealtimeError) => void): () => void;
  connect(): void;
  disconnect(): void;
  close(): void;
}
interface RealtimeChannel extends AsyncIterable<RealtimeMessage> {
  readonly id: string; readonly name: string; readonly status: ChannelStatus; readonly error: OrvanoRealtimeError | null;
  on(type: "event", fn: (event: RealtimeEvent) => void): () => void;
  on(type: "resync", fn: (reason: string) => void): () => void;
  on(type: "error", fn: (error: OrvanoRealtimeError) => void): () => void;
  on(type: "status", fn: (status: ChannelStatus) => void): () => void;
  close(): void;
}
interface PresenceChannel {
  /* id, name, status, error, close, on("status"|"error") as above */
  readonly members: readonly PresenceMember[];
  on(type: "change", fn: (change: PresenceChange) => void): () => void;
  track(state: Readonly<Record<string, unknown>>): void;
  untrack(): void;
  byUser(): ReadonlyMap<string, readonly PresenceMember[]>;
}
type PresenceMember = { key: string; caller: { type: string; userId: string | null }; state: unknown; self: boolean };
type PresenceChange = { event: "sync" | "join" | "update" | "leave"; member: PresenceMember | null; members: readonly PresenceMember[] };
interface BroadcastChannel extends AsyncIterable<BroadcastMessage> {
  /* id, name, status, error, close, on("status"|"error") as above */
  on(type: "message", fn: (message: BroadcastMessage) => void): () => void;
  send(event: string, payload?: unknown): boolean;
}
type BroadcastMessage = { event: string; payload: unknown; from: { type: string; userId: string | null } };
```

`createClient` and `createAdminClient` take `webSocket?: WebSocketConstructor` (default `globalThis.WebSocket`; none and none given throws `TypeError` at the first channel, naming the option). The SDK's own minimal shape, so any standard WebSocket (the browser's, Node's, Deno's, Bun's, the `ws` package) fits without a DOM type:

```ts
interface WebSocketLike {
  readonly readyState: number;
  send(data: string): void;
  close(code?: number, reason?: string): void;
  addEventListener(type: "open" | "message" | "close" | "error", listener: (event: WebSocketEventLike) => void): void;
  removeEventListener(type: "open" | "message" | "close" | "error", listener: (event: WebSocketEventLike) => void): void;
}
type WebSocketEventLike = { readonly type: string }; // the client reads `data` on a message and `code`, `reason` on a close
type WebSocketConstructor = new (url: string, protocols: string | string[]) => WebSocketLike;
```

`presence(room)` and `broadcast(room)` answer a new handle each call; handles of one room share one server subscription (counted), and the room leaves the server when its last handle closes. Each handle sees every frame of its room; `track` on any handle sets the one shared state (the last wins).

Dart:

```dart
enum RealtimeStatus { idle, connecting, connected, reconnecting, disconnected, failed }
enum ChannelStatus { pending, subscribed, failed, closed }
sealed class RealtimeMessage {}
final class RealtimeEvent extends RealtimeMessage { String id, type, topic; DateTime occurredAt; Object? data; bool truncated; }
final class RealtimeResync extends RealtimeMessage { String reason; }
final class OrvanoRealtime {
  RealtimeStatus get status; Stream<RealtimeStatus> get statusChanges; OrvanoRealtimeException? get error;
  Stream<OrvanoRealtimeException> get errors;
  RealtimeChannel channel(String name, {Map<String, Object?>? filter});
  PresenceChannel presence(String room);
  BroadcastChannel broadcast(String room);
  void connect(); void disconnect(); Future<void> close();
}
final class RealtimeChannel { String id, name; ChannelStatus status; OrvanoRealtimeException? error; Stream<ChannelStatus> statusChanges; Stream<RealtimeMessage> stream; Stream<RealtimeEvent> events; Stream<OrvanoRealtimeException> errors; Future<void> close(); }
final class PresenceChannel { /* id, name, status, error, statusChanges, errors, close */ List<PresenceMember> members; Stream<PresenceChange> stream; void track(Map<String, Object?> state); void untrack(); Map<String, List<PresenceMember>> byUser(); }
final class BroadcastChannel { /* id, name, status, error, statusChanges, errors, close */ Stream<BroadcastMessage> stream; bool send(String event, [Object? payload]); }
final class OrvanoRealtimeException extends OrvanoException { String code, message; String? hint, field; int? closeCode; }
```

`occurredAt` is a `DateTime` in Dart (parsed, UTC) and the RFC 3339 string in TypeScript, as each SDK shows times elsewhere. Every public Dart type name starts with `Realtime`, `Presence`, `Broadcast`, `Channel` or `Orvano` and joins the server's reserved list (`TypeNamesSdkTests`) per `sdks/AGENTS.md`.

React (`orvano/react`, re-exported by `orvano/next/client`):

```ts
function useRealtime(realtime: OrvanoRealtime | null | undefined, channel: string, options?: { filter?: ChannelFilter; onEvent?: (e: RealtimeEvent) => void; onResync?: (reason: string) => void; enabled?: boolean }): { status: ChannelStatus; error: OrvanoRealtimeError | null };
function usePresence(realtime, room: string, options?: { state?: Readonly<Record<string, unknown>> | null; enabled?: boolean }): { members: readonly PresenceMember[]; status: ChannelStatus; error: OrvanoRealtimeError | null };
function useBroadcast(realtime, room: string, options?: { onMessage?: (m: BroadcastMessage) => void; enabled?: boolean }): { send: (event: string, payload?: unknown) => boolean; status: ChannelStatus; error: OrvanoRealtimeError | null };
function useRealtimeStatus(realtime): RealtimeStatus;
```

### Close codes as the SDK applies them

| Close | SDK |
|---|---|
| `1000` sent by the SDK | nothing (it closed on purpose) |
| `1000` or `1005` sent by the server, `1001`, `1006`, `1011`, `1012`, `1013`, `4008`, `4011`, a failed handshake, an open timeout, `4000` ping timeout, any unknown code | reconnect with backoff, resume (its verdict decides any `resync`) |
| `1003`, `1009` | report the error, then as above |
| `4029` | reconnect with backoff of at least 5 seconds, resume |
| `4001` | renew the credential, retry at once; the same credential, or a second refusal (`4001` or `4003`) before a connection stayed ready 10 seconds: stop (`failed`) |
| `4003` | retry at once with the current credential; a second refusal before 10 stable seconds: stop |
| `4004` | stop (`failed`, `realtime.project_gone`) |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Open | Socket URL | The client's `url` (TypeScript) or `endpoint` (Dart), scheme mapped; `"/"` maps to `location.origin` |
| Open | Project | The client's `project` option |
| Sign in | Credential | `RealtimeAuth.token()`: the session's access token (refreshed when under 60 seconds left, as REST does), the browser client's token route answer, or the key or agent token |
| Renew | When | `ready.expires_at` minus 90 seconds by the local clock, and the session's refresh event |
| Renew | New token | `RealtimeAuth.renew(onSocket, "sdk.renew")`: the session's current token when it differs from `onSocket`, else a forced refresh |
| 4001 | Refused code | The `error` frame before the close (`code`), else the close reason text |
| 4001 | Next credential | `RealtimeAuth.renew(refused, code)` |
| Identity change | Who the caller is | The session event's user ID, and a renew's `ready.caller`, against `ready.caller.user_id` of the socket |
| Resume | Cursor | The latest of `event`, `pong`, `resumed`, or the first `ready` when none was held |
| Resume | Entries | Every data channel that owes a `resync` (it was `subscribed` before): its `id`, name and filter, at most `max_subscriptions` |
| Resync | Reason | `resumed.reason`, or `sdk.not_resumed`, or `sdk.buffer_overflow` |
| Dedupe | Seen IDs | Each channel's ring of its last 1,000 delivered `event.id`s |
| Sizes | Limits | `ready.limits`, else the defaults 1,024, 8,192 and 16,384 bytes |
| Backoff | Random part | `Math.random()` (TypeScript), `Seams.random` (Dart) |
| Presence | Members, `self` | The `presence` frames, keyed by `key` |
| Lifecycle | Paused, resumed | Flutter's `AppLifecycleListener` `onPause` and `onResume` |

### Key invariants

- The credential is only ever in the `auth` message: never in the URL, a header, a log line, an error message or `toString`.
- At most one socket per realtime client; at most one connect attempt in flight.
- A data channel never receives an event of the new connection before the `resync` it owes.
- An `event.id` reaches each channel at most once (within its last 1,000).
- A reconnect's `ready` never replaces the cursor its `resume` uses.
- One server subscription per room channel per connection, however many handles.
- Nothing but `auth` goes out before `ready`, nothing but `ping` goes out between `resume` and `resumed` (pings may queue behind the server's replay), and room channels subscribe only after `resumed`.
- `4004` never reconnects on its own; `4001` and `4003` never loop.
- A closed channel never delivers anything again.

### Security model

- A user client signs in as whoever its session says now, and follows sign in and sign out; a renew never changes the caller (the server would close `4003`).
- `createAdminClient` still refuses to run in an app runtime, so a key or agent token never opens a socket from a browser or a phone; the Dart `OrvanoServer` keeps its web refusal.
- The cursor is bound to the credential on the server (spec 0046); the SDK keeps it in memory only and drops nothing else about it.
- Events are applied as the server sends them; the SDK adds no permission logic and never widens what a subscriber sees.

### Configuration required

No environment variable, no secret. New options: TypeScript `webSocket` on `createClient` and `createAdminClient`; Dart `OrvanoFlutter.initialize(keepRealtimeInBackground:)`. Timings (ping 20 to 25 seconds, pong deadline 25 seconds, open timeout 10 seconds, backoff bounds, renew margin 90 seconds, linger 1 second, 1,000 IDs, 1,000 iterator messages) are constants in the realtime core, not options, as the refresh margin is.

### Critical test scenarios

- Thread (integration, both SDKs): a signed in user opens `db.notes` and `account`, rows are written over REST and arrive; the TCP stream is cut by a proxy in the test; rows are created, updated and deleted; the proxy lets the client back in; it resumes and each channel gets exactly the missed events once, in order, no `resync`, then a live event, verifies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-7**, **AC-9**, **AC-11**
- Fetch again (integration): the user's labels change while cut (`resume_changed`) and each channel gets one `resync` before new events, verifies **AC-10**
- Renew (integration): a REST refresh of the session sends a new `auth` on the open socket and the server answers `ready`; the socket stays open and keeps delivering, verifies **AC-6**
- Forced close (integration): the session is ended over REST; the socket closes `4001`, the session signs out, the client reconnects as a guest and `account` fails with `realtime.channel_forbidden`, verifies **AC-8**, **AC-15**
- Every protocol state (unit, fake socket and fake timers, both SDKs): `auth` first; `ready`; subscribe answered and refused; `unsubscribed` gone; an event for two channels; dedupe; ping, pong and the ping timeout; the renew timer and the forced refresh; each close code row of the table; backoff values with a fixed random; resume complete and each incomplete reason; rooms after `resumed`; a channel opened while resuming; tracked state sent again; broadcast while disconnected; size checks; the linger; `disconnect()` and `connect()`; `close()`; an unknown message type ignored, verifies **AC-2** to **AC-16**
- Presence and broadcast (integration): two clients in `presence.doc.<id>` see each other's join and state; one broadcasts and only the other receives it, verifies **AC-12**, **AC-13**
- React (unit with a fake realtime, and the Next.js sample in Playwright): a hook opens on mount, closes on unmount, does not reopen when its callback changes, reopens when the filter changes; server rendering opens nothing; the notes page shows a note created over REST without a reload, verifies **AC-17**, **AC-18**
- Flutter: pausing the app disconnects and resuming connects, unless `keepRealtimeInBackground`, verifies **AC-16**
- Drift: each SDK's lists equal `contract/realtime.yaml`, verifies **AC-19**

## Build plan

Tracer bullet: the TypeScript thread first, end to end against the real server, then the same thread in Dart, then thicken.

1. TypeScript thread: `protocol.ts`, `RealtimeAuth` on the session and the key source, `connection.ts` with open, `auth`, `ready`, subscribe, events, close; `client.realtime.channel` with `on("event")`; one integration test against `tools/Orvano.SdkTestServer`, satisfies **AC-1**, **AC-2**, **AC-3**
2. TypeScript resilience: cursor, pings and the ping timeout, the close code table, backoff, resume and `resync`, dedupe, renew, identity changes, status and errors, the iterator, `disconnect`, `connect`, linger; the fake socket unit suite; the cutting proxy integration tests, satisfies **AC-4** to **AC-11**, **AC-15**, **AC-16**
3. TypeScript rooms: presence and broadcast channels, track again after reconnect, size checks, satisfies **AC-12**, **AC-13**, **AC-14**
4. React and Next.js: `orvano/react`, the browser client's `realtime`, the re-exports, ESLint and dist checks, the hook tests, the Next.js sample and its Playwright test, satisfies **AC-17**, **AC-18**
5. Dart thread and resilience: `web_socket`, `Seams.connect` and `Seams.timer`, `RealtimeAuth` on the session and the key credentials, the same state machine, streams, rooms; unit and integration suites, satisfies **AC-1** to **AC-16**
6. Flutter: the lifecycle listener and option, its test, the Flutter sample's notes screen, satisfies **AC-16**, **AC-18**
7. Contract drift tests in both SDKs, satisfies **AC-19**
8. Docs: the two pages, four samples, sidebar, index links, satisfies **AC-18**

## Consequences

**Positive**:
- Apps get live data with a few lines, and the hard parts (renew, reconnect, resume, exactly once) are written once per SDK and tested against the real server.
- A drop costs nothing when the server can replay, and costs one fetch with a clear signal when it cannot.
- The same channel API in callbacks, loops, Streams and hooks.

**Negative / tradeoffs**:
- The Dart package gains its second dependency (`web_socket`, and through it `web`, already in the graph through `http`).
- The protocol is written three times by hand (server, TypeScript, Dart); the drift test only catches missing message types, not a changed field.
- Presence state and tracked rooms come back only after `resumed`, so a room's `sync` lags a resume by its replay.
- An app whose clock is more than about a minute off renews late and sees one `4001` and a resumed reconnect per token.
- The Flutter lifecycle choice makes a backgrounded app miss live presence; an app that needs it sets `keepRealtimeInBackground`.

**Neutral**:
- New public names: `OrvanoRealtime`, `RealtimeChannel`, `PresenceChannel`, `BroadcastChannel`, the message and status types, `OrvanoRealtimeError` / `OrvanoRealtimeException`; the Dart ones join the reserved type names.
- `orvano/react` is a new published entry.

## Follow-up

- [x] `/sync`: `sdks/AGENTS.md` (the realtime folders, `orvano/react`, `web_socket`, the import rule), `examples/next/AGENTS.md`, `examples/flutter/AGENTS.md`, the root realtime line
- [x] Amend specs 0019, 0020, 0023, 0025 and the handed rows of 0042, 0044 and 0046 as *Where this spec changes earlier documents* says (in `/develop`'s close)
- [x] Agent Skill and MCP discovery for `web_socket`: skipped at `/sync` too (a small library with no skill ecosystem)
