# Verify, realtime in the SDKs (feature 52, spec 0048), 2026-12-10

**Branch**: `feat/realtime-sdks`
**Steps**: `docs/specs/0048-realtime-sdks/verify.md`
**Build approach**: Tracer Bullet. Run against `tools/Orvano.SdkTestServer` (Postgres 17 in Docker, the real `orvano` host) with the workspace SDKs: TypeScript on Node 26's WebSocket, Dart on `package:web_socket`, and a TCP proxy in each test that cuts connections for real.

## /check verify realtime SDKs · PASS

**Every acceptance criterion is met. Both integration suites pass against the real server (TypeScript 25 of 25 with 6 realtime tests, Dart 28 of 28 with 6 realtime tests), the Next.js sample 12 of 12, the docs site 78 of 78, and one live check by hand.**

Against the real server: a dropped connection mid stream resumes with every missed event exactly once and in order, then live ones (AC-4, AC-7, AC-9, AC-11); a label change while away gives one `resync` before new events (AC-10); a session refresh renews `auth` on the open socket (AC-6); ending the user's sessions closes `4001`, and the client signs out and comes back as a guest (AC-8, AC-15); two users meet in a presence room and broadcast to each other (AC-12, AC-13); a server key subscribes in both SDKs (AC-1). By hand: a fresh server key subscribed, then was revoked, and the client stopped with `realtime.credential_revoked` and no retry loop (AC-8). The Next.js sample shows a note written on another device without a reload (AC-18).

Through unit tests with a fake socket and fake timers instead of the live host: pings and the pong deadline, the open timeout, backoff and `4029`, `4003`, `4004`, `1003`, `1009`, `disconnect`, `connect`, linger, the async iterator and its overflow, identity changes, size checks and pacing, the Flutter lifecycle, the React hooks under SSR, and the contract drift tests (AC-5, AC-14, AC-16, AC-17, AC-19).

### Found and fixed during verify

- **The docs said every client has `dispose()`.** The admin client has none; the page now says a user client's `dispose()` closes realtime.
- **The docs site's sidebar test** did not list the two new pages; it does now.

### Notes

- The docs Playwright suite reuses any server on port 3200; another checkout's preview held that port, so this run served this checkout's build on its own port. CI is unaffected.
