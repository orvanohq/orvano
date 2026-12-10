# 0048. Rationale: realtime in the SDKs

## Context

The realtime server is done (specs 0042, 0044, 0046): one WebSocket per client at `/v1/realtime`, the credential sent as the first message, data channels checked per subscriber, presence and broadcast rooms held in process memory, and a signed cursor on every `ready`, `event`, `pong` and `resumed` that lets a dropped client replay what it missed for about two minutes. Today only hand written samples use it. Every app that wants live data must write the socket, the `auth` message, renewal before `expires_at`, pings, reconnect with backoff, the `resume` exchange, the "fetch again" path, room resubscription and duplicate removal, and each of those has an ordering rule that is easy to get wrong in a way that only shows on a bad network.

The SDKs this lands in have fixed shapes. The TypeScript package (`orvano`) runs on browsers, React Native, Node, Bun, Deno and edge runtimes, keeps its user session in `SessionManager` (one refresh flight, a cross tab lock, sign out on ended sessions), and has a Next.js browser client that fetches access tokens from the app's own token route and keeps them only in memory. Only `src/next/` may import React today. The Dart package (`orvano`) runs on the VM, Flutter and the web with `http` as its only dependency, keeps its session in its own `SessionManager` with a `changes` stream, and `orvano_flutter` wraps it for iOS and Android. Both SDKs are a hand written seam plus folders generated from `contract/openapi.json`; the realtime protocol lives in a separate generated file, `contract/realtime.yaml`, that the generator does not read.

The forces: the server caps sockets per credential (20) and per address (50), so an SDK must share one socket among all channels; tokens live 15 minutes and the server closes a socket at `expires_at` unless renewed; after a deploy every client reconnects at once while the server runs at most 8 replays per process; mobile operating systems freeze sockets of paused apps; Next.js renders components on the server, where no socket may open; and the cursor is bound to the session, so a client that changes user cannot resume. Without an SDK client, feature 53's console and every sample keep reimplementing this, and apps that skip resume silently show stale lists after a drop.

## Options considered

### Option A: a hand written client per SDK on a credential source seam (chosen)

Each SDK core gets a realtime folder with the protocol types, one connection state machine and channel objects. The client takes its credential from a small interface (`token`, `renew`, `onChange`) that the session, the Next.js browser client and the server key clients implement, so renewal and sign out reuse the session's own logic. TypeScript channels take listeners and are async iterables; Dart channels expose broadcast Streams; React hooks live in a new `orvano/react` entry. A drift test reads `realtime.yaml`.

**Pros**:
- Each SDK reads like the rest of its package and fits its language's idioms.
- Renewal, sign out and identity change go through the one session path the REST calls use.
- The state machine is small enough to test every state with a fake socket.

**Cons**:
- The protocol is written by hand in two more places; a changed field is caught by tests against the real server, not by the drift test.
- A new public entry (`orvano/react`) and a new Dart dependency.

### Option B: generate the protocol layer from `contract/realtime.yaml`

Extend `Orvano.SdkGen` to read `realtime.yaml` and write the message types (and perhaps the channel name helpers) into the generated folders, with the state machine hand written on top.

**Pros**:
- Message fields follow the contract automatically.
- One more place where the server's code is the single source.

**Cons**:
- A second input format and template set in the generator for about twenty small types, most of which the state machine reads only a few fields of.
- The hard part (ordering, resume, renewal) cannot be generated, so the gain is small.

### Option C: a thin socket wrapper with no reconnect or resume

Expose an authenticated socket that parses frames and routes them to channel listeners, and leave reconnect, resume and renewal to the app, with docs.

**Pros**:
- Small and quick to build.
- Apps keep full control.

**Cons**:
- Fails the scope's "reconnect and resume on their own".
- Every app repeats the subtle parts, which is exactly where stale screens and data leaks across users come from.

### Option D: a separate realtime package per SDK

Ship `@orvano/realtime` and `orvano_realtime` that take a client and add realtime.

**Pros**:
- Apps that never use realtime never download it.
- The core packages keep their current dependency list.

**Cons**:
- Needs access to the session internals across packages, which the cores keep private.
- Two more packages to version, publish and stamp (spec 0029) for a feature most apps will want.

## Rationale

The scope promises that the SDKs reconnect and resume on their own, which rules out Option C, and the core value is in ordering rules that no generator can express, which makes Option B's gain small for its cost. A hand written state machine in each core, close to the session it depends on, is the simplest design that meets the promise: renewal is the session's refresh, a session that ends signs out through the same path a REST call takes, and sign in and sign out flow into the socket through one `onChange`. Option D's separation would force the session internals public for no user benefit; tree shaking already drops an unused realtime module in TypeScript.

The rest of the calls follow the server's own forces. One socket per client respects the per credential and per address caps. Equal jitter backoff spreads a deploy's reconnects across the 8 replay slots per process. Renewing on the session's refresh costs no extra request in the common case, and the `expires_at` timer covers the idle limit and retiring signing keys, which a token's `exp` does not show. Bounding the `4001` and `4003` retries to one each keeps a revoked credential from becoming a reconnect loop against the rejection limiter. A per channel `resync` in the same ordered sequence as events is what a screen needs: it reloads exactly the list that missed something, before any event of the new connection lands on it.

The idiom choices follow each audience: listeners and `for await` are what TypeScript developers reach for, Streams and stream errors are what `StreamBuilder` consumes, and hooks that take the realtime object work in Next.js, Vite and React Native alike. `package:web_socket` is the Dart team's own cross platform socket from the repository `http` comes from, so it adds no new publisher and its only dependency (`web`) is already in the graph.

## References

**Project sources**:
- Spec 0042 (connection, `auth`, close codes, AC-12 renew), spec 0044 (presence and broadcast), spec 0046 (resume, handed row 52)
- `contract/realtime.yaml` (`close_codes`, messages, channel grammar)
- `sdks/AGENTS.md` (seam versus generated folders, the import rules, the Dart floor and dependency rule)
- Specs 0019, 0020, 0023, 0025 (the TypeScript and Dart cores, the Next.js helpers, the Flutter package)
- `website/samples/typescript/realtime-resume.ts` (the hand written resume loop this generalizes)

**Practices & standards**:
- Exponential backoff with jitter for reconnect storms
- At least once delivery made idempotent by event ID
- RFC 6455 close codes (`1000`, `1001`, `1006`, the `4000` to `4999` private range)
