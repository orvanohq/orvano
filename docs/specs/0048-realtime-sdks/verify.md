# Verify: Realtime in the SDKs · spec 0048 · updated 2026-12-10

_Steps derived from spec 0048's acceptance criteria. `/check verify` ran them on 2026-12-10 against a real Orvano (`tools/Orvano.SdkTestServer`) with the real SDK clients: the TypeScript client on Node 26's built in WebSocket, the Dart client on `package:web_socket`, each through a TCP proxy in the test that cuts the connection for real (no close frame). `/test` locks the protocol states with a fake socket and fake timers (`test/realtime/` in both packages)._

Set up once (recommended): start `dotnet run --project tools/Orvano.SdkTestServer` (needs Docker); it writes `.sdk-test-server.json`, which both integration suites and the Next.js sample read.

## The thread: subscribe, drop, resume

- [x] A signed in user opens `db.notes` and `account`; rows written over REST arrive as events → AC-1, AC-2, AC-3
- [x] Cut the TCP stream under the socket; create, update and delete rows; let the client back in → it reconnects on its own, resumes, and each channel gets exactly the missed events once, in log order, no `resync`, then a live event (`pnpm --filter orvano test:integration`, `dart test -P integration`) → AC-4, AC-7, AC-9, AC-11
- [x] Cut it again and change the user's labels while it is away → one `resync` with `realtime.resume_changed` before any new event → AC-10

## The credential

- [x] Refresh the session while subscribed → a second `auth` on the same socket, no reconnect, events keep arriving → AC-6
- [x] End the user's sessions with the server key → the server closes `4001`, the session cannot refresh, the client signs out and comes back as a guest; the guest's `account` channel fails with `realtime.channel_forbidden` (Dart: the stream stays open for a later sign in) → AC-3, AC-8, AC-15
- [x] Live: a new server key subscribes with `createAdminClient`, then is revoked → `4001`, no other credential, status `failed` with `realtime.credential_revoked`, no retry loop → AC-8
- [x] A server key subscribes with `createAdminClient` and `OrvanoServer` → AC-1

## Rooms

- [x] Two users join `presence.<room>`, track a state, and broadcast to each other → each sees the other's `join`, and the message arrives with `from` → AC-12, AC-13
- [x] Covered by tests: track again after a reconnect, `members` empty while down, sizes checked before sending, pacing → AC-12, AC-14

## The apps

- [x] The Next.js sample's notes page shows a note added on another device without a reload (`pnpm --filter @orvano/example-next test:e2e`) → AC-17, AC-18
- [x] `flutter test` in `orvano_flutter`: pausing disconnects, resuming connects, `inactive` keeps it, `keepRealtimeInBackground` keeps it open → AC-16
- [x] The docs site builds with both SDK pages in the Realtime group, and every sample compiles in its CI job (`pnpm --filter @orvano/website typecheck`, `dart analyze` and `flutter analyze` on `website/samples/`) → AC-18

## Covered by tests only

- [x] Pings at 20 to 25 seconds and the 25 second pong deadline (`4000`), the open timeout, backoff and its reset, `4029`, `4003`, `4004`, `1003`, `1009`, `disconnect`, `connect`, linger, the iterator and its overflow, identity changes and revival, the React hooks under SSR → AC-5, AC-7, AC-8, AC-15, AC-16, AC-17
- [x] Each SDK's protocol lists equal `contract/realtime.yaml` (`test/realtime/contract.test.ts`, `test/realtime/contract_test.dart`) → AC-19
