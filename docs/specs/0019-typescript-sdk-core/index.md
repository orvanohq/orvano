# 0019. TypeScript SDK core: one `fetch` based transport behind the seam, a user session that refreshes itself, an admin client for server keys, and the console on it

**Date**: 2026-12-06
**Status**: Accepted

> Amended 2026-12-06 by [spec 0023](../0023-nextjs-helpers/index.md): row 25 of *Handed to later specs* is done without `createClient`: the server client is built on `createTransport` with a credential that reads the cookies on every call and keeps no session store, and the proxy and the token route refresh. The package gains the `./next`, `./next/proxy` and `./next/client` exports, and `OrvanoError` gains an optional `code` for errors the SDK makes itself. *Security model*, *Servers* holds: `createServerClient` makes one user client per request.

> Amended 2026-12-06 by [spec 0022](../0022-google-apple-sign-in/index.md): the client adds `startOAuth({ provider, redirectUrl, createUser?, navigate? })`, which keeps a PKCE verifier in the client's storage under `orvano.oauth.<project>`; `handleEmailLink` handles `orvano_action=oauth` (with `orvano_token`, or with `orvano_error`, which it also removes from the address) and answers `{ action: "oauth", user }` or `{ action: "oauth", error }`.

> Amended 2026-12-08 by [spec 0029](../0029-release-pipeline/index.md): the release stamps the version and removes `private` and `publish_to: none` on copies on the runner, never in the repo, so the committed manifests keep `0.0.0` and stay unpublishable by hand. The npm package is packed with `pnpm pack` (which applies `publishConfig`) and the tarball is published with npm trusted publishing and provenance; the Dart packages publish to pub.dev over OIDC, `orvano_flutter` depending on `orvano: ^<version>`. The README and docs install lines now point to npm (`orvano@next`) and pub.dev.

> Amended 2026-12-09 by [spec 0036](../0036-typed-models-sdk-queries/index.md): `createClient<D>()` and `createAdminClient<D>()` take an optional `Database` type argument (from `orvano types --lang ts`) and expose `db`, the chained query builder over `row.*` (`db.from('posts').select(...).eq(...)`); `createAdminClient` now answers `AdminClient<D>`, the server services plus `db`. The SDK adds `OrvanoRowHiddenError` (`sdk.row_hidden`).

> Amended 2026-12-10 by [spec 0048](../0048-realtime-sdks/index.md): `createClient` and `createAdminClient` gain `realtime` (`OrvanoRealtime`: channels as callbacks and async iterators, presence, broadcast, reconnect and resume on their own) and the `webSocket` option; the session gains the internal `RealtimeAuth` (token, renew, identity changes). The package gains the `./react` export (`orvano/react`, the realtime hooks), and `OrvanoRealtimeError` joins the errors.
>
> Amended 2027-01-01: the transport and the resumable upload refuse an empty, `.` or `..` part of a call's path before sending (`TypeError`), since a URL drops such a part.

> Amended 2027-01-01: one call, with its retries and its resend after a `401`, goes out as one user (AC-10, AC-11): a resend needs a session of the same user, else the call throws the answer it already had, or `OrvanoError` `sdk.user_changed` when it was never sent. A resumable upload is one call in this sense (spec 0045, AC-20). An answer about an earlier session never ends the one held now (AC-11). Store changes run one after another, a sign in, sign out or `clear()` made during any store read or write wins over it, and a refresh token this client already moved on from is never taken back from the store (AC-10).

## Summary

This spec builds the hand written heart of the `orvano` npm package: the transport that every generated method calls (spec 0015's seam). It sends requests with nothing but `fetch`, adds the project and the credential, makes one idempotency key per call and reuses it on every safe retry, and turns problem answers into one typed error class. `createClient()` keeps a user's session (by default in `localStorage` in a browser, in memory elsewhere), stores the tokens any sign in answers with, refreshes the access token before it runs out or when the server says it expired, and signs out locally when the session ends. `createAdminClient()` from `orvano/server` uses a server key and refuses to run in a browser or a React Native app. For building, this means a new `src/core/` in `sdks/ts/orvano`, a `dist/` build with publishing fields, ESLint for both SDK packages, the console moved fully onto `@orvano/management` with its hand written types deleted, a Node integration suite run against a real Orvano through the shared SDK test server, and a docs page.

## Requirements

**User stories**:
- As an app developer, I want to call `createClient({ url, project })`, sign a user in and then just call methods, so that tokens, refreshes and retries are never my code.
- As an app developer on a flaky mobile network, I want changes retried with the same idempotency key, so that a retry never makes a change twice.
- As a backend developer, I want `createAdminClient({ url, project, apiKey })` in Node, Bun or Deno, and a loud failure if that code ever lands in a browser bundle, so that my server key never ships to users.
- As a coding agent, I want one error class with a stable, typed `code` and a `hint`, so that I can branch on failures without parsing text.
- As the console team, I want the console on the same transport as every app, so that it dogfoods the SDK and loses its hand written API types.

**Acceptance criteria**:

*Client and requests*
- **AC-1**: `createClient(options)` from `orvano` takes `url` (an absolute `http` or `https` URL with no query, fragment or user info, or `"/"` for the page's own origin, kept relative and resolved by `fetch` at request time, so creating a client during a Node prerender works and only a request with no `location` throws `TypeError`), `project` (a `prj_` ID), and optional `storage`, `fetch`, `retries` and `timeout`. A bad `url`, `project`, `retries` (not a whole number from 0 to 10) or `timeout` (not a whole number of milliseconds from 0 to 600000) throws `TypeError` naming the option. It sends no request. It answers an object with every generated client service (`auth`, `contract`, and any later group), `session`, `handleEmailLink` and `dispose` (removes the `storage` event listener and every `onChange` listener). A unit test fails when a generated client or server group is named `session`, `handleEmailLink` or `dispose`.
- **AC-2**: A call is sent to `url` plus `call.path` (a trailing `/` on `url` is dropped, a path prefix is kept), with `query` entries that are not `null` or `undefined` (booleans and numbers as their string form), `call.headers`, `Accept: application/json`, `Content-Type: application/json` and the JSON body when there is a body, the headers the credential gives for this call (AC-15), and `credentials: "omit"` unless a transport option says otherwise. `Orvano-Project` is `call.project`, else the client's project, sent only when `projectScope` is `required` or `optional`; `required` with neither throws `TypeError` before sending. The session and key credentials add `Authorization` only when `authenticated` is `true`. In a browser the SDK sends no header outside spec 0012's CORS allow list (`ApiHeaders.AllowedRequestHeaders`) except the console's same origin `Orvano-Csrf`.
- **AC-3**: A call with `idempotent: true` sends `Idempotency-Key`: the caller's `idempotencyKey` when given, else one fresh UUID v4 made once for that call. The same key goes on every retry of the call and on the resend after a refresh (AC-10). A call with `dryRun: true` sends `Orvano-Dry-Run: true` and no `Idempotency-Key`. A call with `idempotent: false` sends no key.
- **AC-4**: A safe call (method `GET`, a dry run, or `idempotent: true`) whose attempt fails with no answer, a timeout, `429`, `502`, `503`, `504`, or `409` `idempotency.in_progress` is sent again, up to `retries` more times (default 2, so 3 attempts). A `secretResponse` call (sign in, sign up, reset, key create) is retried only after `429`, `503` or `409` `idempotency.in_progress`, answers sent before anything committed, and never after no answer, a timeout, `502` or `504`, because a retry of a change that did commit answers `idempotency.response_unavailable` and the secret (a new session's tokens) is lost. The wait is the answer's `Retry-After` (whole seconds, or an HTTP date turned into seconds from now, rounded up, at least 0) when present, else 500 ms × 2^(n−1) with equal jitter (half fixed, half random); a `Retry-After` over 10 seconds is not waited for and the error is thrown at once, so one call waits at most 10 seconds per retry. Any other answer, `idempotency.response_unavailable` included, is thrown without a retry. A call that is not safe (today only `auth.refresh_session` made by an app) is never retried. `retries: 0` turns retries off.
- **AC-5**: Each attempt is aborted after `timeout` milliseconds (default 30000; `0` means none) and counts as a failure with no answer. A caller's `signal` that aborts stops the call at once, during a request or a wait, and the call rejects with the signal's `reason`, never wrapped and never retried.

*Answers and errors*
- **AC-6**: A `2xx` answer with no body (`202`, `204`, or an empty body) answers `undefined`; any other `2xx` answers its parsed JSON. A non `2xx` answer whose body is a problem (an object with a string `code`) throws `OrvanoApiError` with `status`, `code`, `title` (`""` when missing), `detail` (`Orvano answered <status>.` when missing), `hint` (`""` when missing), `docsUrl` (or `null`), `requestId` (the body's `request_id`, else the `Orvano-Request-Id` header, else `null`), `errors` (the field problems, `[]` when none), `retryAfter` (whole seconds or `null`) and `operation` (the call's operation ID), and its `message` is `detail`. Any other failing answer, a `304`, and a `2xx` body that is not JSON, throw `OrvanoApiError` with code `sdk.unexpected_response`, the real status, and `requestId` from the header. A request that got no answer throws `OrvanoNetworkError` (`timedOut` true for a timeout, the original failure as `cause`). Both extend `OrvanoError`; each class's `name` is its class name. `isOrvanoError(error, code?)` narrows an unknown error, and `code` is typed `OrvanoErrorCode | (string & {})` so editors suggest every known code while new server codes still compile. No server error code starts with `sdk.`.
- **AC-7**: The core sends no `If-None-Match` and keeps no answer cache: a repeated `contract.*` read is a full `200` (in a browser the HTTP cache revalidates it through the server's `ETag` with no SDK code), so generated code never sees a `304`, as spec 0015 requires. A `secretResponse` answer is never logged or written anywhere except the session store (AC-8).

*The user session*
- **AC-8**: On a `createClient` client, a `2xx` answer of a call that is not a dry run, whose body has a string `access_token`, a string `refresh_token`, a number `expires_in`, a `session` object with a string `id` and a `user` object with a string `id`, is a new session. The SDK writes it to the store and waits for that write before the call resolves, keeps it in memory with the access token's local expiry (`Date.now()` plus `expires_in` seconds, so a wrong device clock does not matter), and emits `signed_in`. A store write that throws or rejects (full quota, private mode, a locked secure store) keeps the session in memory only and the call still resolves; the SDK never fails a call whose tokens were already issued. Every sign in answer works this way with no extra code (sign up, sign in, password reset, and spec 0021's magic link and passcode). A dry run, and every answer on a `createAdminClient` client (such as `user.createSession`), stores nothing.
- **AC-9**: `client.session.get()` answers `{ user, session, accessTokenExpiresAt }` (a `Date`) or `null`, reading the store on first use (a read that throws or rejects counts as no session). `client.session.getAccessToken()` answers the access token, refreshing first when it has under 60 seconds left, or `null` with no session. The refresh token is never returned by any SDK method, kept in any error, or logged. `client.session.onChange(listener)` calls the listener with `{ type, session }`, where `type` is `signed_in`, `refreshed`, `updated` or `signed_out` (with a `reason`), and answers a function that removes the listener. A `2xx` answer of `auth.get_session` for the stored session, and of `auth.verify_email` for the stored user, updates the stored user and session and emits `updated`.
- **AC-10**: Before an authenticated call, an access token with under 60 seconds left is refreshed first; when that refresh fails with no answer or a retryable status and the access token has not yet expired, the call is still sent with it. A `401` `auth.token_expired` or `auth.token_invalid` answer to an authenticated call that carried the session's access token refreshes (or, when the stored token already changed since the call was sent, skips the refresh) and sends the call once more with the same idempotency key; a second `401` is thrown. A call belongs to the user signed in when it starts (or to the guest): a retry, a resend, or a first send that waited for a refresh goes out only while that user is still the one signed in. Otherwise it throws the error of the attempt before, or `OrvanoError` `sdk.user_changed` when there was none. Every refresh first reads the store again: when it holds a refresh token other than the one in memory (another tab or client already refreshed) and that session's access token has 60 seconds or more left, the SDK adopts it and sends no request. A refresh token this client already refreshed, replaced or signed out is not "other": after a store write that failed, the store may still hold it, and memory stays the truth. Otherwise it calls `auth.refresh_session` with the stored refresh token, writes the new tokens to the store and waits for that write before any call uses them, and emits `refreshed`. Only one refresh runs at a time per client: every call waiting on it shares its result, and a caller whose signal aborts while waiting is rejected while the refresh goes on. Where `navigator.locks` exists, the refresh runs inside the Web Lock `orvano.refresh.<project>`; when the lock is not granted within 8 seconds the refresh goes on without it. A refresh spends at most 8 seconds in all since its first attempt (each attempt's timeout is cut to what remains), inside the server's 10 second reuse grace; it retries no answer, a timeout, `429`, `502`, `503` or `504` within that budget with the waits of AC-4, then throws and keeps the session. A refresh result is dropped when the session changed while it ran (a sign out, `clear()`, a new sign in or a `storage` event moved a generation counter; it is compared after every wait for the server or the store), so it never stores an ended session again. Store writes and removals run one after another, so the store ends with the last change.
- **AC-11**: The session is cleared from memory and the store, `signed_out` is emitted with the reason, and the error is thrown, when a refresh answers `401` `auth.refresh_token_invalid`, `auth.refresh_token_reused` or `auth.session_ended`, or an authenticated call answers `401` `auth.session_ended`. Before clearing, the SDK reads the store again: when it now holds another session (another client refreshed or signed in), it adopts that one instead, emits `refreshed` or `signed_in`, and a call is sent again once with it when it is the same user's (AC-10). A `2xx` answer of `auth.end_session` or `auth.end_sessions` clears the session with reason `signed_out`. Both this `2xx` and a call's `401` `auth.session_ended` are about the session the call was sent with: when another one is held by then, it stays. A sign out that fails with no answer keeps the session and throws; `client.session.clear()` clears it locally with reason `cleared` and sends nothing. An authenticated call with no session is sent with no credential and the server's answer is thrown as usual. A new session answer while another is stored replaces it (the old session is not ended on the server). A store failure while clearing still clears memory.
- **AC-12**: `storage` is a `SessionStore`, any object with `getItem`, `setItem` and `removeItem` that return a value or a promise (so `localStorage`, React Native's `AsyncStorage`, or an app's own secure store fit), or `null` for memory only. With no `storage` option the SDK uses `globalThis.localStorage` when it runs in a browser page (a `window` and a `document` exist and a test write works), else memory; that holds too where the browser throws on reading `localStorage` itself. The key is `orvano.session.<project>`; the value is JSON with a version (`{"v":1,…}`) holding both tokens, the local access expiry, the session and the user. A value that does not parse or has another version counts as no session and is removed. In a browser page with the default store, a `storage` event for the key updates memory and emits: `signed_out` with reason `other_tab` when the new value is empty (or the event's `key` is `null`, a cleared store), `signed_in` when the session `id` differs, `refreshed` when only the access token differs, else `updated`.
- **AC-13**: `client.handleEmailLink(url?)` reads `orvano_token` and `orvano_action` from `url` (default the page's `location.href`; with neither it answers `null`) and answers `null` when there is no token. When it read the page's own address, it removes both parameters with `history.replaceState(history.state, "", cleanUrl)` (keeping a router's state) before any request, and it keeps the answer's promise for that address, so a second call for it (React's double effects, a cancelled first effect) gets the same promise rather than `null`. Until that answer is there, a call with no `url` on the cleaned address gets it too (amended 2027-01-01): a second effect runs after the first one cleaned the address. A link whose call failed is not remembered, so calling again with its address tries again. Afterwards the cleaned address holds no link, so a later visit to the page answers `null`. For `verify_email` it calls `auth.verifyEmail({ token })` and answers `{ action: "verify_email", user }` (AC-9 updates a stored user). For `reset_password` it answers `{ action: "reset_password", token }`, and the app then calls `auth.resetPassword({ token, password })`, which signs the user in (AC-8). For `magic_link` (spec 0021) it calls `auth.signInWithMagicLink({ token })` when that method exists on the client and answers `{ action: "magic_link", user }`; otherwise, and for any other action, it answers `{ action, token }`, with `action` `null` when the link has none. A failed post throws the `OrvanoApiError`.

*Server surface*
- **AC-14**: `createAdminClient(options)` from `orvano/server` takes `url`, `project`, `apiKey` (a non empty string, sent as `Authorization: Bearer`), and optional `fetch`, `retries` and `timeout`, and answers every generated server service. It keeps no session and stores nothing. In a browser page or a React Native app it throws `OrvanoError` with a message that says server keys never belong in an app, both at call time (a runtime check: `window` and `document` both exist, or `navigator.product === "ReactNative"`; this includes jsdom, so server code is tested in a Node test environment) and at import time through the `browser` and `react-native` export conditions, which point at a module that throws when loaded. The conditions `workerd`, `edge-light`, `worker`, `deno`, `bun` and `node` come first and point at the real module, in both `exports` and `publishConfig.exports`, so Cloudflare Workers, edge runtimes, Deno, Bun and Node load it and work.
- **AC-15**: `createTransport(options)` from `orvano` builds a `Transport` from `url`, an optional default `project`, `fetch`, `retries`, `timeout`, `credentials` (`"omit"`, `"same-origin"` or `"include"`, default `"omit"`) and an optional `credential` with `headers(call)` (called for every call, before each attempt; it decides from `call` what to add), an optional `recover(error, call)` (called once on a `401` of an authenticated call; `true` sends it again) and an optional `observe(call, body)` (sees each `2xx` body that is not a dry run). `createClient` and `createAdminClient` are built on it, the console uses it, and feature 25 (`orvano/next`) is meant to. Public types use no DOM only type (`credentials` is a string union), so they compile with Node, Bun or Deno types and no `DOM` lib.

*Package, lint and console*
- **AC-16**: `pnpm --filter orvano build` compiles `src/` with `tsc -p tsconfig.build.json` (no `@types/node` in its `types`) to `dist/` (ES2022 JavaScript, `.d.ts` and declaration maps, `.ts` import endings rewritten to `.js`). `package.json` keeps `exports` on `src/` for the workspace and adds `publishConfig.exports` and `publishConfig.types` on `dist/`, plus `files` (`dist`, `README.md`, `LICENSE`), `engines` (`node >=22`), `repository`, `homepage`, `bugs`, `keywords`, `publishConfig.access: public` and `publishConfig.provenance: true`. `private: true` and version `0.0.0` stay until feature 40. It has no runtime dependency and is ESM only. `dist/` is in `.gitignore`, `.prettierignore` and the ESLint ignores. `pnpm --filter orvano test:dist` packs the package with `pnpm pack` into a temporary folder, checks that the packed `package.json` has `exports` on `dist/` and that every file it names exists, imports `dist/index.js` and `dist/server.js` in Node and checks their exports, and type checks a small consumer file against `dist/` with Node types and no `DOM` lib; CI runs it after the build.
- **AC-17**: Both SDK packages have a `lint` script that runs ESLint with `typescript-eslint`'s type checked strict rules on their hand written files (generated folders ignored), and in `sdks/ts/orvano/src` refuses `node:` imports, the globals `process`, `Buffer`, `require` and `__dirname`, and `console`. `pnpm lint` at the root runs them, so CI's web job does.
- **AC-18**: The console calls the API only through `@orvano/management` on a `createTransport` transport (`url: "/"`, `credentials: "same-origin"`, `retries: 0`, so spec 0010's rule that the console never retries by itself holds, and a credential whose `headers(call)` adds `Orvano-Csrf` on every `POST`, `PATCH` and `DELETE`, anonymous ones included, when the last session read gave a token, as `apiFetch` does today; it has no `recover`). The console wraps `Transport.request` once: any `OrvanoApiError` with status `401` drops the cached session, and a `403` `auth.role_required` or `auth.forbidden` reads the session again, before the error is rethrown. `apiFetch` and `console/src/lib/api/types.ts` are deleted and every console type comes from the generated models. `isUnreachable` covers `OrvanoNetworkError`, `503` and `429`, and every existing console Playwright and axe test passes (WCAG AA, light and dark).

*Proof*
- **AC-19**: Unit tests (`node --test`, an injected fake `fetch`, no server) cover AC-1 to AC-15, and a test checks that every operation ID the core names (`auth.refresh_session`, `auth.end_session`, `auth.end_sessions`, `auth.get_session`, `auth.verify_email`) exists in the generated client. An integration suite (`sdks/ts/orvano/test/integration/*.integration.ts`, `pnpm --filter orvano test:integration`) runs against a real Orvano from the shared SDK test server (spec 0020, `tools/Orvano.SdkTestServer`) and covers sign up, sign in, the session read, a proactive refresh (a test store rewrites the stored access expiry into the past), two clients on one store refreshing at once, sign out, a server key ending the user's sessions (the user client then signs out locally with `session_ended`), a typed problem, an idempotent replay, a dry run storing nothing, the verification link through Mailpit and `handleEmailLink` (the test server provisions SMTP to its Mailpit; if spec 0020 does not, the suite asks for it in the shared note before this step), and the admin client. Without the test server file it skips with a reason, except when the `CI` environment variable is set, where it fails. CI runs it as a step in spec 0020's integration job, whose `ci-changes.sh` inputs include `sdks/ts/`, `server/src/`, `tools/` and `contract/`.
- **AC-20**: The docs site gains `/docs/sdks/typescript/` in a new "SDKs" sidebar group: install, `createClient`, signing in and the session, `onChange`, storage choices (`localStorage`, memory, React Native), retries and idempotency, errors, the email link helper, `createAdminClient` and why it throws in apps, and `createTransport`. Its samples compile in CI through `<Sample>`: `sdk-client.ts` and `sdk-admin.ts`, and the existing `password-sign-in.ts` and `server-sign-in.ts` now use the SDK. The docs sidebar test lists the page. The `sdks/ts/orvano` README shows the same quick start. Every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: one hand written `fetch` transport with a pluggable credential, a session credential for `createClient`, a key credential for `createAdminClient`, and the console on the same transport.

The generated services stay as they are; everything that knows about HTTP, tokens and retries lives in `sdks/ts/orvano/src/core/`, and the client object is the generated services plus three hand written members (`session`, `handleEmailLink`, `dispose`).

Chosen with the engineer in the design conversation:

- **Entry names**: `createClient` from `orvano`, `createAdminClient` from `orvano/server`. `orvano/next` keeps `createServerClient` for feature 25. Runner up: `createClient` in both, one name for two very different powers.
- **Default browser storage**: `localStorage`, so a reload keeps the user signed in and tabs share one session; any app can pass its own storage or `null`. Runner up: memory only, which signs the user out on every reload.
- **Retries**: safe calls retry on their own (reads, dry runs and changes that carry an idempotency key), up to 3 attempts, on no answer, `429`, `502`, `503`, `504` and `idempotency.in_progress`. Runner up: no retries unless asked.
- **Integration tests**: against a real Orvano started from .NET with Testcontainers. The engineer picked a test inside `Orvano.IntegrationTests` here; while this spec was written, feature 22 (same design question, same engineer) had already chosen a shared tool, `tools/Orvano.SdkTestServer` (spec 0020), that starts Postgres, Mailpit and the real host and writes its address to a file. This spec uses that tool, so every SDK shares one harness. Runner up: the harness inside `Orvano.IntegrationTests` as first picked, a second harness to keep in step with the first.

Calls made while writing, each with its runner up (reasoning in `rationale.md`):

- **Tokens are recognized by shape**, not by a list of sign in methods: any non dry run `2xx` body with both tokens, `expires_in`, `session` and `user` on a user client is a session. Features 23 and 24 add sign in methods with no SDK change. Runner up: a hand written override per sign in method, which a new generated method silently skips.
- **Refresh on `auth.token_invalid` too**, not only `auth.token_expired` (spec 0016's handoff): after a signing key is revoked, old tokens answer `token_invalid` and a refresh fixes them; a refresh that fails signs out as usual. Runner up: refresh on `token_expired` only, which signs nobody out but leaves calls failing until the user reloads.
- **Local expiry from `expires_in`**, not `access_token_expires_at`, so a phone with a wrong clock neither refreshes on every call nor too late. Runner up: the server timestamp, which needs a skew guess.
- **60 seconds before expiry** for the early refresh, the margin spec 0016 gave the Next.js middleware. Runner up: 30 seconds.
- **Cross tab refresh** through the Web Locks API where it exists, plus re-reading storage before refreshing; the server's 10 second grace covers runtimes without locks. Runner up: no lock, leaning on the grace alone, which sends needless refreshes from every tab.
- **The refresh token stays inside the SDK**: `session.get()` shows the user, the session and the expiry, and `getAccessToken()` the access token, but nothing answers the refresh token. Runner up: expose the whole token set, which invites apps to log or send it.
- **Session helpers on `client.session`**, the link helper as `client.handleEmailLink` and `client.dispose()`, beside the generated groups. Runner up: subclass the generated `AuthService`, which a regeneration would not know about.
- **Sign out is the generated `auth.endSession()`**, which clears the local session when it succeeds; `session.clear()` is the local only escape. Runner up: a hand written `signOut()` that hides whether the server call worked.
- **One error class family**: `OrvanoError`, `OrvanoApiError` (any answer) and `OrvanoNetworkError` (no answer); SDK made codes use the area `sdk.`, which the server never uses. Runner up: one class per status, which spreads the stable `code` across many types.
- **`code` typed with the server target's `OrvanoErrorCode`** (the widest published list, which holds every client code) widened with `string & {}`. Runner up: plain `string`, which loses editor suggestions.
- **`credentials: "omit"`** for app and admin clients, so a console session cookie on the same site can never stand in for the user (the cookie stage runs before the user token stage, spec 0016). The console passes `same-origin`. Runner up: the `fetch` default, `same-origin`.
- **No answer cache and no `If-None-Match`** (from the cross check): only `contract.*` sends an `ETag`, a cross origin browser cannot read it (spec 0012), and the browser's HTTP cache already revalidates; never asking for a `304` meets spec 0015's rule with no code. Runner up: a per client `ETag` cache for anonymous reads, a cache and a same origin rule for a few saved bytes.
- **Build with `tsc` to `dist/`, ESM only**, with `publishConfig.exports` so the workspace keeps importing `src/` directly (the console and the tests need no build step). Runner up: a bundler (tsup or tsdown) with ESM and CommonJS, a new tool for little gain on Node 22 and later, which load ESM from `require`.
- **`orvano/server` guard in two layers**: the `browser` and `react-native` export conditions (a bundler for an app gets a module that throws) and a runtime check in `createAdminClient` (for bundlers or test setups that ignore conditions). Runner up: the runtime check alone, which fails later and quieter.
- **ESLint**: `typescript-eslint` `strictTypeChecked` (the version the website already uses) plus rules that keep `src/` free of Node only APIs, so the isomorphic promise is checked, not hoped. Runner up: `recommended` only.
- **The console keeps its own credential and handlers** in `console/src/lib/api/`, built on `createTransport`; `@orvano/management` stays generated code plus its entry file. Runner up: a console credential exported from `orvano`, which would publish a console only shape.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | What it says now | What it will say |
|---|---|---|
| Design spec, SDK table (`orvano` npm row) | `orvano/server` throws in browsers | It throws in browsers and React Native apps, at import (export conditions) and at `createAdminClient` |
| Spec 0010, *API client* | `apiFetch<T>(path, init)` sends the console's calls with the CSRF header, an `Idempotency-Key` and the `401` handler | The console calls `@orvano/management` on the SDK transport with `retries: 0` and the same CSRF, key and handler rules (AC-18); `apiFetch` and the hand written types are gone |
| Spec 0015, *The packages* and *Console* | Packages export `.ts` sources, the build is feature 21's; every other console call stays on `apiFetch` until feature 21 | `exports` stays on `src/` for the workspace and `publishConfig.exports` points at `dist/` (AC-16); no console call uses `apiFetch`, which is gone (AC-18) |
| Spec 0015, *Handed to later specs*, row 21 | Feature 21's list | Done by this spec |
| Spec 0016, *Handed to later specs*, rows 21 and 22 | Refresh on `auth.token_expired` | Feature 21 also refreshes on `auth.token_invalid` (signing key revoked); the rest holds |
| Spec 0018, *Handed to later specs*, row 21 | A helper that reads `orvano_token` and `orvano_action`, posts it, and clears it | `handleEmailLink` (AC-13): it posts only `verify_email` (and `magic_link`); a reset needs the new password, so it answers the token |
| `sdks/AGENTS.md` (by `/sync`) | Real cores arrive with features 21 and 22; build and ESLint come with feature 21 | Records the core layout, the build, lint and integration commands |

### Projects and files this feature creates or changes

| Path | What changes |
|---|---|
| `sdks/ts/orvano/src/core/` | Keeps `transport.ts` (the seam, unchanged) and `page.ts`; adds `create-transport.ts` (send, retry, timeout, idempotency), `errors.ts` (`OrvanoError`, `OrvanoApiError`, `OrvanoNetworkError`, `isOrvanoError`), `session.ts` (the session credential, storage, refresh, events), `storage.ts` (the storage type and defaults), `email-link.ts`, `runtime.ts` (`isAppRuntime`), `options.ts` (option checks); `index.ts` exports the public pieces |
| `sdks/ts/orvano/src/index.ts` | Exports the seam, the core's public API, `createClient`, and the client services |
| `sdks/ts/orvano/src/server.ts`, `src/server-browser.ts` | `createAdminClient` and the server services; the module that throws for app bundles |
| `sdks/ts/orvano/package.json`, `tsconfig.build.json`, `eslint.config.mjs`, `README.md`, `.gitignore` (`dist/`) | Build, publishing fields, export conditions, lint, `test:dist`, `test:integration` |
| `sdks/ts/orvano/test/` | Unit tests on a fake `fetch`; `dist.test.mjs` for `test:dist`; `integration/*.integration.ts` |
| `sdks/ts/management/package.json`, `eslint.config.mjs` | `lint` script |
| `console/src/lib/api/` | `transport.ts` on `createTransport`; `client.ts` becomes the CSRF and handler hooks plus `isUnreachable`, `isSignedOut`, `waitInWords`; `types.ts` deleted |
| `console/src/**` | Every `apiFetch` call becomes a `management` call; every type import comes from `@orvano/management`; `ApiProblem` becomes `OrvanoApiError` |
| `website/src/content/docs/docs/sdks/typescript.mdx`, `astro.config.mjs`, `website/samples/typescript/`, `website/package.json`, `website/tests/` | The page, its sidebar group, two new samples, two samples moved onto the SDK, `orvano` as a workspace dev dependency, the sidebar test |
| `.github/workflows/ci.yml`, `.github/scripts/ci-changes.sh` | `test:dist` after the build; the integration step beside the test server; `sdks/ts/**` inputs where missing |
| `docs/design/spec.md`, specs 0010, 0015, 0016, 0018 | Dated amendment notes from the table above |

No server code, contract or generated folder changes, so no contract export or SDK regeneration is needed. If one is needed after rebasing on features 22 and 23, regenerate as usual.

### The client object

```ts
// orvano
export function createClient(options: ClientOptions): OrvanoClient;

export type ClientOptions = {
  url: string | URL;            // "https://orvano.example.com", or "/" for the page's own origin
  project: ProjectId;           // "prj_..."
  storage?: SessionStore | null;  // default: localStorage in a browser page, else memory; null = memory
  fetch?: typeof globalThis.fetch;
  retries?: number;             // 0 to 10, default 2
  timeout?: number;             // ms per attempt, 0 to 600000, default 30000, 0 = none
};

export type OrvanoClient = ClientServices & {
  readonly session: OrvanoSession;
  handleEmailLink(url?: string | URL, options?: CallOptions): Promise<EmailLinkResult | null>;
  dispose(): void;
};

export interface OrvanoSession {
  get(): Promise<SessionState | null>;
  getAccessToken(options?: CallOptions): Promise<string | null>;
  onChange(listener: (event: SessionEvent) => void): () => void;
  clear(): Promise<void>;
}

export type SessionState = { user: User; session: UserSession; accessTokenExpiresAt: Date };
export type SessionEvent =
  | { type: "signed_in" | "refreshed" | "updated"; session: SessionState }
  | { type: "signed_out"; session: null; reason: SignOutReason };
export type SignOutReason =
  | "signed_out" | "session_ended" | "refresh_token_invalid" | "refresh_token_reused" | "cleared" | "other_tab";

export type SessionStore = {
  getItem(key: string): string | null | Promise<string | null>;
  setItem(key: string, value: string): void | Promise<void>;
  removeItem(key: string): void | Promise<void>;
};

export type EmailLinkResult =
  | { action: "verify_email"; user: User }
  | { action: "magic_link"; user: User }
  | { action: "reset_password"; token: string }
  | { action: string | null; token: string };

// orvano/server
export function createAdminClient(options: AdminClientOptions): ServerServices;
export type AdminClientOptions = {
  url: string | URL; project: ProjectId; apiKey: string;
  fetch?: typeof globalThis.fetch; retries?: number; timeout?: number;
};

// orvano (advanced; the console and feature 25 build on it)
export function createTransport(options: TransportOptions): Transport;
export type TransportOptions = {
  url: string | URL; project?: ProjectId;
  fetch?: typeof globalThis.fetch; retries?: number; timeout?: number;
  credentials?: "omit" | "same-origin" | "include"; // default "omit"
  credential?: Credential;
};
export interface Credential {
  headers(call: ApiCall): Readonly<Record<string, string>> | Promise<Readonly<Record<string, string>>>;
  recover?(error: OrvanoApiError, call: ApiCall): Promise<boolean>;
  observe?(call: ApiCall, body: unknown): void | Promise<void>;
}

// errors
export class OrvanoError extends Error {}
export class OrvanoApiError extends OrvanoError {
  readonly status: number; readonly code: OrvanoErrorCode | (string & {});
  readonly title: string; readonly detail: string; readonly hint: string;
  readonly docsUrl: string | null; readonly requestId: string | null;
  readonly errors: readonly FieldProblem[]; readonly retryAfter: number | null;
  readonly operation: string;
}
export class OrvanoNetworkError extends OrvanoError { readonly timedOut: boolean; readonly operation: string }
export function isOrvanoError(error: unknown, code?: OrvanoErrorCode | (string & {})): error is OrvanoApiError;
export type FieldProblem = { in: string; field: string; code: string; detail: string };
```

`isOrvanoError(error)` with no code is true for any `OrvanoApiError`; with a code, only for that code. Names in this block are the public API; internal helpers may be named freely. TypeScript stays erasable syntax only (spec 0015), relative imports keep `.ts`.

### Sending a call

1. Check the call: `projectScope: "required"` with no project throws `TypeError`. Pick the idempotency key (AC-3).
2. Credential: ask `credential.headers(call)` for every call, before each attempt (the session and key credentials answer nothing when `authenticated` is `false`; the session credential first refreshes an access token with under 60 seconds left; the console's answers `Orvano-Csrf` on changes).
3. Attempt: build the URL and headers (AC-2), `fetch` with a signal that joins the caller's signal and the timeout (a hand written join, since `AbortSignal.any` is missing on some React Native engines).
4. Answer: `2xx` goes to `observe` (unless a dry run), then answers (AC-6). A `401` of an authenticated call goes once to `credential.recover`; `true` repeats from step 2 with the same key. A retryable failure of a safe call waits (AC-4) and repeats from step 3 while attempts remain. Anything else throws.

The idempotency key is made with `crypto.randomUUID()`, else from `crypto.getRandomValues()`, else `TypeError` naming the missing API (React Native needs `react-native-get-random-values`, which the docs say).

### The session credential

- State: memory copy plus storage. Loaded once from storage on first use (a shared promise).
- `headers(call)`: not authenticated or no session, no header. Access token with under 60 seconds left: refresh first (single flight). Then `Authorization: Bearer <access>`.
- `recover(error, call)`: `auth.token_expired` or `auth.token_invalid` refreshes (skipped when the stored access token is no longer the one sent) and answers `true`; `auth.session_ended` clears with reason `session_ended` and answers `false`; anything else `false`.
- `observe(call, body)`: a token body stores a new session (AC-8); `auth.end_session` and `auth.end_sessions` clear (AC-11); `auth.get_session` and `auth.verify_email` update (AC-9).
- Refresh: under `navigator.locks.request("orvano.refresh." + project)` when present (given up after 8 seconds, then without the lock); always read the store again first and adopt a session whose refresh token differs from memory's and whose access token has 60 seconds or more left; else call the generated `auth.refreshSession({ refresh_token })` on an internal transport that has no session credential (so the answer is not stored twice and never recurses); persist, then update memory, then emit. Its own attempts share AC-10's 8 second budget (each attempt's timeout cut to what remains); it ignores callers' signals (one caller giving up does not cancel a refresh others wait on). A generation counter moves on every sign in, sign out, `clear()` and `storage` event; a refresh whose start generation is stale drops its result. On a sign out code it reads the store again and adopts another session instead of clearing when one is there (AC-11). Store reads and writes that throw or reject are caught: memory stays the truth for this client.
- Events go to listeners in order; a listener that throws is skipped and the rest still run (the error is not logged, since `console` is refused in `src/`; it is rethrown in a microtask so it surfaces as an unhandled error, as `EventTarget` does).

### Integration suite

Runs only against the shared test server (spec 0020): it reads `ORVANO_TEST_SERVER` (default `<repo>/.sdk-test-server.json`) for `url`, `project`, `server_key`, `mailpit_url` and `redirect_url`, and skips every test with that reason when the file is missing (fails instead when `CI` is set). Each test uses fresh random emails, so tests can share one server. The proactive refresh test wraps a memory store and rewrites the stored access expiry into the past. CI: a step `pnpm --filter orvano test:integration` in spec 0020's integration job, after its Dart step; the job needs Node 26 and `pnpm install`. Feature 22 lands that job first (this feature closes after it).

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Any call | Base URL, default project | `url`, `project` options |
| Any call | Method, path, query, body, operation headers, flags | The generated `ApiCall` |
| Change | `Idempotency-Key` | `options.idempotencyKey`, else `crypto.randomUUID()` once per call |
| Authenticated user call | `Authorization` | Stored access token, refreshed through `auth.refresh_session` |
| Authenticated admin call | `Authorization` | `apiKey` option |
| Console change | `Orvano-Csrf` | `csrf_token` of the last `account.getSession`, `setup.claim`, `account.createSession` or `invitation.accept` answer (specs 0010, 0011) |
| Retry wait | Seconds | `Retry-After` header, else the backoff formula (AC-4) |
| Early refresh | Access expiry | Local receipt time plus `expires_in` |
| Cross tab lock | Lock name | `"orvano.refresh." + project` |
| Storage | Key | `"orvano.session." + project` |
| `OrvanoApiError` | Every field | The problem body; `requestId` falls back to `Orvano-Request-Id`; `operation` from the call |
| `handleEmailLink` | Token, action | `orvano_token`, `orvano_action` query parameters (spec 0018, spec 0021) |
| Sign out reason | `reason` | The problem code's reason part, or `signed_out`, `cleared`, `other_tab` |

### Key invariants

- Generated code is untouched and holds no transport logic; the seam file does not change.
- A change is never sent twice with different idempotency keys; every resend of one call reuses its key.
- A new refresh token is in storage before any request uses it.
- At most one refresh per client is in flight.
- The refresh token never leaves the SDK through its API, an error or a log; `src/` has no `console` call.
- An admin client never stores or reads a session; a user client never sends a server key.
- `src/` uses only `fetch`, `URL`, `URLSearchParams`, `AbortController`, `crypto`, `TextDecoder`, timers and optional browser globals (`localStorage`, `navigator.locks`, `location`, `history`) behind feature checks; no Node only API (ESLint).
- No SDK made error code collides with a server code (the `sdk.` area).

### Security model

- **Server keys**: `orvano/server` refuses app runtimes twice (export conditions and a runtime check); docs say a server key belongs in a server's environment only.
- **Tokens in browsers**: `localStorage` is readable by any script on the page, so an XSS hole exposes the session; the docs say so and point Next.js apps to feature 25's `httpOnly` cookies and other apps to memory storage when they prefer that tradeoff. Refresh token reuse detection (spec 0016) limits a stolen token's life.
- **No ambient credentials**: `credentials: "omit"` on app and admin clients, so a console cookie never authorizes an app's call; the console's own transport is same origin with its CSRF header (spec 0010).
- **Secrets**: `secretResponse` answers are never cached or logged, and are not retried after a lost answer (AC-4); the email link token is removed from the address bar before it is posted, so it does not stay in history or leak through `Referer` after that.
- **CORS**: in a browser the SDK sends only headers spec 0012 allows, so no request is blocked by a preflight it caused itself.
- **Servers**: a `createClient` made at module scope in a server process keeps one session for every request it serves, so one user could act as another. The docs say: on a server, make one user client per request (feature 25 does this for Next.js), or use `createAdminClient`.

### Configuration required

None. No server setting, environment variable or secret. The SDK's options are code (`url`, `project`, `apiKey`, `storage`, `retries`, `timeout`).

### Observability

The SDK logs nothing. Errors carry `requestId` (to match server logs, spec 0006) and `operation`. `session.onChange` is the hook for an app's own logging or analytics.

### Docs site

`/docs/sdks/typescript/` in a new "SDKs" sidebar group (after "API"), as AC-20 lists. `sdk-client.ts` (reads `ORVANO_URL`, `ORVANO_PROJECT`; signs up a random email with memory storage, prints the session, listens for changes, handles `auth.invalid_credentials` with `isOrvanoError`, signs out) and `sdk-admin.ts` (reads `ORVANO_URL`, `ORVANO_PROJECT`, `ORVANO_API_KEY`; creates a user, starts a session for them, ends it). The website gains `"orvano": "workspace:*"` as a dev dependency so samples type check against the real package, and `samples/typescript/tsconfig.json` gains what the SDK's `.ts` sources need to type check (`allowImportingTsExtensions` with `noEmit`, and the `DOM` lib or Node types as the SDK's `tsconfig.json` has). The page also warns against a module scope `createClient` on a server (see *Security model*) and names `react-native-get-random-values` for React Native.

### Critical test scenarios

- Requests: URL joining, query dropping, headers per scope and credential, `credentials: "omit"`, `required` project missing, verifies **AC-1**, **AC-2**, **AC-15**
- Keys and retries: one key across three attempts and a refresh resend; `Retry-After` honored and the 10 second cap; no retry for `422`, `response_unavailable` or an unsafe call; `retries: 0`; timeout counts as a failure; abort mid wait rejects with the reason, verifies **AC-3**, **AC-4**, **AC-5**
- Errors: problem fields, header fallback for `requestId`, an HTML `502` body, a bad JSON `200`, a network failure, `isOrvanoError` narrowing, verifies **AC-6**
- No cache: no `If-None-Match` is ever sent; a `304` throws `sdk.unexpected_response`, verifies **AC-7**
- Session: shape detection (a dry run and an admin client store nothing), write before resolve (a slow storage), events, `get`, `getAccessToken`, the refresh token absent from every answer and error, verifies **AC-8**, **AC-9**
- Refresh: early refresh at 59 seconds, reactive on `token_expired` and `token_invalid`, ten parallel calls share one refresh, a lock adopter sends nothing, retry inside 8 seconds, session kept on a network failure, verifies **AC-10**
- Sign out: each clearing code, sign out success and network failure, `clear`, replacement by a new sign in, verifies **AC-11**
- Storage: async storage, corrupt and old version values, default detection with and without `window`, `storage` events, verifies **AC-12**
- Email link: each action, address cleared before the post, a second call answers `null`, verifies **AC-13**
- Server guard: a fake browser and a fake React Native both throw; Node works; the `browser` condition module throws on import, verifies **AC-14**
- Build and lint: `test:dist` and `pnpm lint` in CI, a `node:` import in `src/` fails lint, verifies **AC-16**, **AC-17**
- Console: every Playwright and axe test passes with the new transport; no `apiFetch` or `lib/api/types` reference remains, verifies **AC-18**
- Real server: the integration suite, verifies **AC-19**
- Docs: the samples compile, the sidebar test lists the page, verifies **AC-20**

### Handed to later specs

| Feature | What it takes over, and what this spec already fixed for it |
|---|---|
| 22. Dart SDK core | Same behaviour where it makes sense (shape detection, local expiry from `expires_in`, persist before use, the retry policy), and the shared test server |
| 23. Magic link & passcode | Nothing: sign ins store sessions by shape and `handleEmailLink` already handles `magic_link` |
| 25. Next.js helpers | Builds `orvano/next` on `createTransport` with a credential that reads the `__Host-orvano_access` cookie (spec 0016's cookie contract), `storage: null`, and its own refresh in middleware; adds a `./next` export |
| 26. Flutter SDK | Nothing here |
| 40. Release pipeline | Removes `private`, sets the version, publishes with provenance (`publishConfig` is ready) |
| 52. Realtime in the SDKs | Adds the `WebSocket` client to the core, using `session.getAccessToken()` |

## Build plan

Tracer Bullet: first one thin thread from `createClient` through a real sign in against a running Orvano to the session, then each strand thickened, the console moved last but one, and the shared harness last (it lands with feature 22).

1. The thread: `createTransport` with plain sends, problem errors and idempotency keys; the session credential with storage, shape detection and the bearer header; `createClient`; checked by hand against a local Orvano (AppHost) and by unit tests on a fake `fetch`, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-6**, **AC-8**, **AC-15**
2. Retries (with the secret call rule), timeouts and aborts; no answer cache, satisfies **AC-4**, **AC-5**, **AC-7**
3. The session in full: `get`, `getAccessToken`, events, early and reactive refresh, single flight, Web Locks, sign out paths, storage defaults and `storage` events, the email link helper, satisfies **AC-9**, **AC-10**, **AC-11**, **AC-12**, **AC-13**
4. `orvano/server`: `createAdminClient`, the runtime check, the export conditions and `server-browser.ts`, satisfies **AC-14**
5. The package: `tsconfig.build.json`, `dist/`, publishing fields, `test:dist`, ESLint for both packages, CI steps, satisfies **AC-16**, **AC-17**
6. The console: the transport, the hooks, every call on `management`, `types.ts` and `apiFetch` deleted, Playwright and axe green, satisfies **AC-18**
7. Docs: the page, the four samples, the sidebar group and test, the README; the amendment notes, satisfies **AC-20**
8. Proof: the unit suite completed and the integration suite against the shared test server, wired into CI, satisfies **AC-19**

## Consequences

**Positive**:
- An app needs two lines (`createClient`, a sign in) and gets refresh, retries and typed errors; new sign in methods need no SDK change.
- The console dogfoods the SDK, and its hand written API types are gone.
- `orvano/next`, realtime and the CLI's TypeScript tooling have one transport and one credential seam to build on.
- A server key in an app bundle fails at import, not in production logs.

**Negative / tradeoffs**:
- `localStorage` by default trades XSS exposure for reload survival; apps that want otherwise must pass `storage`.
- Shape detection means any future endpoint that answers both tokens, `session` and `user` signs the client in; a server author must know that (recorded in `sdks/AGENTS.md`).
- The core names five operation IDs; renaming one breaks the build through the unit test, by design, but it is a coupling.
- Retries make a failing call slower to fail (about 1.5 seconds of waits by default, at most 10 seconds per retry with a `Retry-After`, so up to about 20 seconds with the default 2 retries).
- A sign in whose answer is lost on the network is not retried (AC-4), so the app sees `OrvanoNetworkError` and the user signs in again; the server may hold an orphan session until it idles out (30 days, spec 0016).
- The console keeps `retries: 0` for now, so it does not yet dogfood retries.
- The integration suite depends on feature 22's tool; this feature cannot close until that tool is on `main`.

**Neutral**:
- The package is still private and `0.0.0`; publishing is feature 40.
- Two error class names change for the console (`ApiProblem` to `OrvanoApiError`, `ApiUnreachable` to `OrvanoNetworkError`).
- `typescript-eslint` joins the SDK packages' dev dependencies at the website's version.

## Follow-up

- [ ] Feature 22 (spec 0020): the shared test server; this feature's integration step waits for it on `main`.
- [ ] `/sync`: record in `sdks/AGENTS.md` the core layout, the commands (`build`, `lint`, `test:dist`, `test:integration`), shape detection, the reserved names `session` and `handleEmailLink`, the `sdk.` error area, and the five operation IDs the core names.
- [x] Feature 40 (spec 0029): the release packs with `pnpm pack`, which applies `publishConfig.exports`, checks the packed manifest, and publishes that tarball.
- [ ] Feature 22 (spec 0020): the shared test server provisions SMTP to its Mailpit, which the verification link test needs.
