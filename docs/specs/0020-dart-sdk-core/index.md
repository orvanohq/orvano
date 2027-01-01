# 0020. Dart SDK core: an HTTP transport over package:http that keeps the user's session, retries safely and cancels per call, with a shared test server for SDK integration tests

**Date**: 2026-12-06
**Status**: Accepted

> Amended 2026-12-06 by [spec 0021](../0021-magic-link-passcode/index.md): `AuthLinkAction` adds `magicLink`. For `orvano_action=magic_link`, `orvano.session.handleLink(link)` calls `auth.signInWithMagicLink` at once, so the session adopts the new tokens, and answers the signed in user; any other unknown action still passes through as `unknown`.

> Amended 2026-12-06 by [spec 0022](../0022-google-apple-sign-in/index.md): `AuthLinkAction` adds `oauth`, and `AuthLinkResult` adds `error`; `Orvano` adds `startOAuth`, which keeps its PKCE verifier as an `oauth` field of the one value in `SessionStorage` (beside the session, so a sign out keeps it). The SDK test server also starts `Orvano.OidcStub`, saves both providers pointing at it, and its file gains `oauth_providers`.

> Amended 2026-12-06 by [spec 0025](../0025-flutter-sdk/index.md): the feature 26 row is done by `orvano_flutter` (secure storage, `AuthStateBuilder`, emailed links through `app_links`, native Google and Apple sign in); native HTTP clients stay opt in through `httpClient`. `startOAuth`'s `redirectUrl` may be a web page or an app scheme address.

> Amended 2026-12-08 by [spec 0029](../0029-release-pipeline/index.md): the release stamps the version and removes `private` and `publish_to: none` on copies on the runner, never in the repo, so the committed manifests keep `0.0.0` and stay unpublishable by hand. The npm package is packed with `pnpm pack` (which applies `publishConfig`) and the tarball is published with npm trusted publishing and provenance; the Dart packages publish to pub.dev over OIDC, `orvano_flutter` depending on `orvano: ^<version>`. The README and docs install lines now point to npm (`orvano@next`) and pub.dev.

> Amended 2026-12-09 by [spec 0036](../0036-typed-models-sdk-queries/index.md): `Orvano` and `OrvanoServer` expose `db` (`OrvanoDb`): `db.from('posts')` builds queries on maps, and `db.table(Tables.posts)` builds typed ones through the file `orvano types --lang dart` writes. The sealed `OrvanoException` family adds `OrvanoRowHiddenException`.

> Amended 2026-12-10 by [spec 0048](../0048-realtime-sdks/index.md): `Orvano` and `OrvanoServer` gain `realtime` (`OrvanoRealtime`: channels as broadcast Streams, presence, broadcast, reconnect and resume on their own); `SessionManager` gains the internal `RealtimeAuth`; `Seams` gains `connect` and `timer`. The package gains its second dependency, `web_socket` ("`http` is the only dependency" no longer holds), and the sealed `OrvanoException` family adds `OrvanoRealtimeException`.
>
> Amended 2027-01-01: the transport refuses an empty, `.` or `..` part of a call's path before sending (`ArgumentError`, `checkPath`), since a URL drops such a part.
>
> Amended 2027-01-01: a call stays with the user who started it (AC-12; the sealed `OrvanoException` family adds `OrvanoUserChangedException`), a sign out ends the session it started with also when its tokens were refreshed meanwhile (AC-15), and a refresh and a newer user that overlap both take effect (AC-9).

## Summary

This spec builds the hand written heart of the pure Dart `orvano` package: the part that actually sends requests, which spec 0015 left as an empty seam. In client mode (`Orvano`) it signs a user in, keeps both tokens in a storage you can swap (Flutter will plug in secure storage), refreshes the short lived access token before it runs out or when the server says it expired, and signs out locally when the session ends. In server mode (`OrvanoServer`) it sends a server key instead. Every call retries only when a retry cannot do a change twice, turns every error into one sealed exception type, and can be cancelled through an optional `abortTrigger` (a Future that aborts the call when it completes). Generated models gain value equality, the lowest Dart SDK becomes 3.8, and a new .NET tool starts a real Orvano so the Dart tests (and later the TypeScript ones) run against the real server in CI.

## Requirements

**User stories**:
- As a Dart or Flutter developer, I want `Orvano(endpoint: …, project: …)` and `orvano.auth.signInWithPassword(…)` to sign the user in and keep them signed in, so that I never handle tokens myself.
- As a Dart backend developer, I want `OrvanoServer(…, apiKey: …)` to call the server surface with my key, so that my backend can create users and start sessions for them.
- As an app developer on a flaky phone network, I want calls retried only when that is safe, so that a dropped connection never signs a user up twice or charges an action twice.
- As a Flutter developer, I want a stream of auth state changes and a storage interface, so that `AuthStateBuilder` and secure token storage (feature 26) are thin wrappers over this package.
- As a Flutter developer, I want to cancel a call when its screen closes, so that a slow request does not update a page that is gone.
- As a Flutter developer, I want models with value equality, so that state tools skip rebuilds when nothing changed.
- As a contributor, I want one command that starts a real Orvano with a project and a key, so that every SDK's integration tests run the same way on my machine and in CI.

**Acceptance criteria** (the contract, each criterion is IDed and independently checkable):
- **AC-1**: `package:orvano/orvano.dart` exports `Orvano`. `Orvano(endpoint: 'https://orvano.example.com', project: 'prj_…')` exposes every group of the generated `ClientServices` (today `orvano.auth` and `orvano.contract`) by extending it, all on one `HttpTransport`. `endpoint` must be an absolute `https` URL with no path other than `/`, no query, fragment or user info (a trailing `/` is dropped); `http` is allowed only for a loopback host (`127.0.0.1`, `::1`, `localhost`, `*.localhost`, the same list as the server's own loopback rule) unless `allowInsecureHttp: true` is passed. `project` must match `^prj_[0-9a-hjkmnp-tv-z]{26}$`, `timeout` must be positive and `maxAttempts` at least 1. A bad value throws `ArgumentError` naming the parameter, before any request.
- **AC-2**: `package:orvano/server.dart` exports `OrvanoServer`. `OrvanoServer(endpoint: …, project: …, apiKey: 'ork_…')` exposes every group of the generated `ServerServices` (which already holds the client groups, today `apiKey`, `auth`, `contract` and `user`) by extending it, with AC-1's rules for `endpoint`, `project`, `timeout` and `maxAttempts`. `apiKey` must match `^ork_[0-9a-hjkmnp-tv-z]{48}$`, else `ArgumentError`. It sends `Authorization: Bearer <apiKey>` on every call whose `authenticated` is true (also `auth.` calls a key may not make: the server's `401` or `403` is thrown as it is) and no `Authorization` on the others, never adopts the tokens in an answer as its own session (`user.createSession` hands them to the caller only), and has no `session` member. Constructing it in a program compiled for the web throws `UnsupportedError` with a message that a server key must not ship in a web app.
- **AC-3**: For each `ApiCall` the transport sends `call.method` to `Uri.parse('<endpoint><call.path>')` with `call.query` set through `Uri.replace(queryParameters: …)` (the path's own percent encoding is kept), and these headers: `Accept: application/json`; `Content-Type: application/json` exactly (the body goes as `bodyBytes` of `utf8.encode(jsonEncode(call.body))`, so no charset is appended) when the body is not null; `Orvano-Project: <project>` when `projectScope` is not `none`; every entry of `call.headers`, except that the core's own `Authorization`, `Orvano-Project`, `Idempotency-Key` and `Orvano-Dry-Run` always win; `Orvano-Dry-Run: true` when `dryRun`; `User-Agent: orvano-dart/<package version>` on the Dart VM only (never on the web, where browsers and the CORS allow list refuse it). Redirects are not followed (`followRedirects = false` on the VM; on the web the browser decides, which the docs say): a `3xx` answer is an `OrvanoResponseException`, so `Authorization` never reaches another host. Every body is decoded as UTF-8 from its bytes, whatever its charset. A `2xx` answer whose body parses as JSON is returned decoded; a `202`, a `204` or an empty body returns `null`.
- **AC-4**: A call with `idempotent: true` and `dryRun: false` sends `Idempotency-Key`: `call.idempotencyKey` when the caller gave one, else a key the core makes once per call (32 lowercase hex characters from `Random.secure()`). Every retry of that call, including the one after a token refresh (AC-12), sends the same key. A dry run or a call with `idempotent: false` sends none.
- **AC-5**: Every failure is a subclass of the sealed `OrvanoException`: `OrvanoApiException` for a problem answer, carrying `status`, `code`, `title`, `detail`, `hint`, `docsUrl`, `requestId`, `fieldErrors` (a list of `OrvanoFieldError` with `inValue` (wire `in`, a reserved word in Dart), `field`, `code`, `detail`; empty when the problem has none) and `retryAfter`; `OrvanoResponseException` for an error status without a readable problem, a `3xx`, or a `2xx` body that does not parse as JSON (it holds the status and the `Orvano-Request-Id` header when present, never any part of the body); `OrvanoNetworkException` when no answer came (connection, TLS or timeout, with `isTimeout` and the `cause`); `OrvanoAbortedException` when the caller's `abortTrigger` fired or the client was closed; `OrvanoUserChangedException` when a call was not sent because its user is no longer signed in (AC-12); `OrvanoSessionStorageException` when the session storage failed (AC-10 says when it is thrown). An answer is a problem only when its media type, ignoring case and parameters, is `application/problem+json`, its body is valid JSON and its `code` is a string. `Retry-After` is read only as a whole number of seconds from 0 to 2,147,483,647; any other form (an HTTP date, empty, negative, too large) counts as absent, so `retryAfter` is null. `toString()` of each holds the class, status, code, detail and request ID only, never a header, a token, a key or a body.
- **AC-6**: A call is retried, up to `maxAttempts` attempts in all (default 3), only when it is safe and the failure is passing: safe means `method` is `GET`, or the call carries an `Idempotency-Key` (AC-4), or `dryRun` is true; passing means `OrvanoNetworkException` (also a timeout), a `503` (with or without a problem body, such as `service.unavailable`), a `502` or `504` without a problem body, a `429` with code `rate_limit.exceeded`, or a `409` with code `idempotency.in_progress`. The wait before retry `n` (the first retry is `n = 1`) is `Retry-After` when the answer has one (`0` retries at once; over 10 seconds the call is not retried and the error is thrown), else equal jitter: half of `min(5 s, 500 ms × 2^(n - 1))` plus a random part up to the other half. Any other failure, and every failure of a call that is not safe, is thrown at once. The refresh call follows AC-12 instead. These rules match the TypeScript core (spec 0019).
- **AC-7**: Each attempt has a time limit, `timeout` (default 30 seconds; a refresh uses `min(timeout, 4 s)`, AC-12). An attempt that passes it is aborted and counts as `OrvanoNetworkException` with `isTimeout: true`, which AC-6 may retry.
- **AC-8**: Every generated Dart method, dry run method and `<method>All` walker takes an optional named `Future<void>? abortTrigger`, which reaches the transport in the new `ApiCall.abortTrigger` field. When it completes (with a value or with an error) before the answer, the request is aborted (package:http's `AbortableRequest`), the pending answer is raced against the trigger so the call ends at once even on an HTTP client that ignores aborts, no further attempt or wait happens (a trigger during a retry wait ends the wait), and the call throws `OrvanoAbortedException`; when it completed before the call, nothing is sent. A walker passes the trigger to every page call; cancelling the walker's stream subscription stops it before the next page is fetched.
- **AC-9**: In client mode, any successful answer that is not a dry run and whose JSON body is an object with string `access_token` and `refresh_token`, integer `expires_in` and object `session` and `user` becomes the current session, replacing any other, before the call returns. Today that is `signUpWithPassword`, `signInWithPassword`, `resetPassword` and `refreshSession`; every later sign in method of that shape needs no core change (the same rule as the TypeScript core). The event is `tokenRefreshed` for `auth.refresh_session` and `signedIn` otherwise. An answer to `auth.get_session` replaces the stored `session` and `user`, and an answer to `auth.verify_email` for the current user's ID replaces the stored `user`. A refresh answer is adopted only when the refresh token it sent is still the current one (a sign in that finished meanwhile wins). Answers that overlap lose nothing: a newer `session` or `user` goes beside whatever tokens of the same session or user are held when it arrives, and a `user` with an older `updated_at`, or a `session` with an older `last_refreshed_at`, than the one held is not taken.
- **AC-10**: The current session is written to the client's `SessionStorage` (`read`, `write`, `delete` of one string; `MemorySessionStorage` by default) before the call that adopted or refreshed it returns, as the JSON under *Stored session*. Writes and deletes run one at a time in order, so an older write never lands after a newer one. The first call, the first listener of `session.changes`, or `await orvano.session.restore()` reads the storage once; until then `session.current` and `session.user` are null, and a later `restore()` answers the current state without reading again. A value that is missing, not valid JSON, not version `1`, missing a field or of a wrong type (also a `TypeError` from `fromJson`) counts as signed out and is deleted. A `read()` that throws makes the call (or `restore()`) throw `OrvanoSessionStorageException`, and the next call reads again. A `write()` or `delete()` that throws never undoes what the server already did: the session stays in memory (or is still cleared), the causing call returns normally, `session.changes` emits `AuthEvent.storageFailed` with the `error`, and the next change writes again. Only `setSession`, `restore` and `signOut` throw `OrvanoSessionStorageException` for a failed write.
- **AC-11**: In client mode, a call with `authenticated: true` sends `Authorization: Bearer <access token>` when a session exists and nothing when none does (the server then answers `401` `auth.required`); a call with `authenticated: false` never sends the token. The access token's local expiry is the local time the adopting request was sent plus `expires_in` (earlier than the arrival, so on the safe side); when it is less than 60 seconds away, the core refreshes before the call (the same margin as the TypeScript core and the Next.js middleware).
- **AC-12**: Only one refresh runs per client at a time: every call that needs one waits for the same refresh, and every waiter gets its result or its exception. The core builds the refresh call itself (`auth.refresh_session`, `POST`, body `{"refresh_token": <stored token>}`, `authenticated: false`, `projectScope: required`, `secretResponse: true`, no idempotency key) and sends it without the proactive check or the `401` handling. A refresh attempt has the time limit `min(timeout, 4 s)` and is retried on the passing failures of AC-6 (up to `maxAttempts`) only while its first attempt was less than 8 seconds ago, waits included (a wait that would pass 8 seconds throws instead), so a retry stays inside the server's 10 second reuse grace. A user call to `orvano.auth.refreshSession()` with no token sends the stored one and joins the same flight; with another token it is an ordinary call adopted by AC-9. When a proactive refresh fails with a passing failure while the access token has not yet expired, the call goes ahead with the current token; when it has expired, the call throws that failure. When an authenticated call answers `401` with `auth.token_expired` or `auth.token_invalid` (a revoked signing key, spec 0016 AC-15): if the access token it sent is no longer the current one, the call repeats once with the current token; else the core refreshes once and repeats the call once with the new token. A second `401` is thrown. An authenticated call belongs to the user signed in when it started (or to none): when another user, or none, is signed in by the time of a repeat or a retry, nothing more is sent and the first failure is thrown; when that happens before its first attempt, it throws `OrvanoUserChangedException` (`code` `sdk.user_changed`, the TypeScript SDK's code) without sending. The same user signed in again still counts as the same user.
- **AC-13**: When a refresh answers `auth.session_ended`, `auth.refresh_token_invalid` or `auth.refresh_token_reused`, or an authenticated call answers `401` `auth.session_ended` with the access token that is still the current one, the session is deleted from memory and storage, `session.changes` emits `signedOut` with that code as `reason`, and the call throws that `OrvanoApiException`. A `401` `auth.session_ended` for an access token that is no longer current (the user signed in again meanwhile) is thrown without touching the new session. A refresh that fails for any other reason keeps the session and throws.
- **AC-14**: `orvano.session.changes` is a broadcast `Stream<AuthState>` (`Stream.multi`). A new listener first gets `AuthEvent.initial` with the current session (after the storage is read once), never a replay of the last event, then each change (a listener that heard a failed read first gets `initial` when a later read works, amended 2027-01-01): `signedIn`, `tokenRefreshed`, `userUpdated` (AC-9's `get_session` or `verify_email` gave a `User` that is not `==` the stored one; an equal one is stored silently), `signedOut` (with `reason`: `signed_out` for a sign out, else the error code of AC-13) and `storageFailed` (with `error`, AC-10). Each change is added to the stream before the causing call's future completes; delivery is asynchronous as usual for streams. `orvano.session.current` (an `AuthSession`: `accessToken`, `accessTokenExpiresAt`, `refreshToken`, `session` as `UserSession`, `user` as `User`) and `orvano.session.user` read the state synchronously. `AuthState` and `AuthSession` have value equality; `AuthSession.toString()` and `AuthState.toString()` show no token.
- **AC-15**: `orvano.session.signOut()` calls `auth.endSession` (`everywhere: true` calls `auth.endSessions`) when a session exists, then deletes the session locally whatever the answer, also when its tokens were refreshed meanwhile (a session someone signed in to meanwhile stays), emits `signedOut` (`signed_out`), and throws only an error that is neither a `401` nor an `OrvanoUserChangedException` (the user is signed out locally either way); a failed `delete()` emits `storageFailed` and then throws `OrvanoSessionStorageException`, after the local sign out. A successful `orvano.auth.endSession()` or `endSessions()` called directly clears the session the same way. `orvano.session.setSession(UserTokens tokens)` adopts tokens obtained elsewhere (such as from your backend's `user.createSession`), stores them and emits `signedIn`; a null `accessToken` or `refreshToken` (a dry run) throws `ArgumentError`. Its local expiry is the time of the `setSession` call plus `tokens.expiresIn`.
- **AC-16**: `orvano.session.handleLink(Uri link)` reads `orvano_token` and `orvano_action` from the link's query (the first value of each when repeated). When either is missing or the token is empty it answers `null` and calls nothing. With `verify_email` it calls `auth.verifyEmail` and answers `AuthLinkResult` with `action` `AuthLinkAction.verifyEmail` and the `user`. With `reset_password` it calls nothing and answers `action` `AuthLinkAction.resetPassword` and the `token`, for the app to ask for a new password and call `auth.resetPassword(token: …, password: …)`. Any other action answers `AuthLinkAction.unknown` with the raw `actionName` and the `token`, and calls nothing. Every result carries `cleanLink`: the link with every `orvano_token` and `orvano_action` pair removed from the raw query (split on `&`, the rest kept as written, in order), no `?` when nothing is left, and the fragment kept, for the app to show instead.
- **AC-17**: `orvano.close()` (and `OrvanoServer.close()`) aborts every call in flight with `OrvanoAbortedException`, waits for pending storage writes, closes `session.changes`, and closes the HTTP client when the SDK made it (a client passed in as `httpClient` is left open). It does not wait for the listeners of any stream, so it may be called from inside an `await for` over one (amended 2027-01-01). A call after `close()` throws `StateError`.
- **AC-18**: Every generated Dart model class, `Page<T>` and `DryRunResult<T>` get value equality: `operator ==` is true for the same type and equal fields, and `hashCode` agrees (`Object.hashAll`). `List` and `{}` (`Object?`) fields compare deeply through the seam's `jsonEquals` and `jsonHash`; a `DateTime` field compares the instant (`microsecondsSinceEpoch`), so a UTC and a local value of the same moment are equal. Models still get no `toString` and no `copyWith`. Fixture tests prove equal and unequal pairs for every row of spec 0015's *Type rules*.
- **AC-19**: The generator writes AC-8 and AC-18 for both Dart targets and the fixture; the Dart entry classes become `base class ClientServices` and `base class ServerServices` (so the hand written clients may extend them); `abortTrigger` joins the Dart names that stop the run when a body field, query or header parameter would produce it, and `session`, `close`, `endpoint`, `project`, `hashCode`, `runtimeType`, `toString` and `noSuchMethod` join the group names that stop the run (members of `Orvano` and of `Object`). `generate --check` and `generate --check --fixture` pass after regeneration, and the TypeScript output does not change.
- **AC-20**: `pubspec.yaml` has `environment: sdk: ^3.8.0` and the runtime dependency `http: ^1.5.0` (abortable requests arrived in 1.5.0). Hand written Dart uses no language feature newer than 3.8 (no dot shorthands, nothing behind a 3.9 or later language version). The `dart` CI job runs on the newest stable Dart with the full checks of spec 0015 (the new hand written files added to its format list) and, as a second matrix entry, on Dart 3.8, where it writes a `pubspec_overrides.yaml` with `test: ^1.25.0` (and `lints` relaxed the same way if `6.1.0` does not resolve on 3.8, checked at build time) and runs `dart analyze` (errors and warnings fail; lint rules the 3.8 analyzer does not know are dropped from the override's analysis options only) and `dart test`.
- **AC-21**: `dotnet run --project tools/Orvano.SdkTestServer -- [--out <file>] [--root <dir>] [--no-build] [--exit-on-stdin-close]` starts Postgres 17 and Mailpit with Testcontainers on free ports, starts the real `Orvano.Host` as a child process on a free local port over `http`, waits for `/readyz`, then provisions through the public API exactly as *Test server, step by step* says (claim the instance, wait for the admin member, create a project, register the web platform `http://app.localhost`, save SMTP settings pointing at Mailpit, create a server key holding every scope). It writes the JSON under *Test server file* (default `.sdk-test-server.json` at the repo root, which `.gitignore` lists), prints `Ready: <file>`, and runs until Ctrl+C or `SIGTERM` (or, with `--exit-on-stdin-close`, until its standard input closes), then stops the host and the containers and deletes the file. The host's output goes to `<file>.log`, kept after exit. It references no repo project, needs .NET and Docker only, and a failure at any step prints the step and exits `1` after cleaning up.
- **AC-22**: The Dart integration tests (`test/integration/`, tag `integration`, left out of plain `dart test` by `dart_test.yaml` and run with `dart test -P integration`) read the file named by `ORVANO_TEST_SERVER` (default the repo root file) and fail with a clear message when it is missing. A new CI job, `dart_integration` ("Dart SDK integration tests"), builds the server and the tool, starts the tool in the background, waits for its file, runs them, sends the tool `SIGTERM`, and uploads `<file>.log` with `if: always()`. `.github/scripts/ci-changes.sh` turns it on for changes under `server/`, `contract/`, `tools/Orvano.SdkTestServer/`, `sdks/dart/` and the shared .NET roots. The tests pass and cover: server mode creating a user and starting a session for them without adopting it, reading its own key, a dry run that creates nothing, and an anonymous call; client mode signing up and holding the session in storage, `getSession` with the adopted token, a proactive refresh of a stored session whose local expiry has passed, reuse of an old refresh token signing that client out with `auth.refresh_token_reused`, a wrong password as `OrvanoApiException` `auth.invalid_credentials` with a `requestId`, a repeated explicit idempotency key, sign out, and the password reset and email verification links from Mailpit through `handleLink`.
- **AC-23**: The docs site gains an "SDKs" sidebar group with `/docs/sdks/dart/`, showing compiled samples through `<Sample>`: `dart/client_sign_in.dart` and `dart/server_key.dart` from a new `website/samples/dart/` package (path dependency on `sdks/dart/orvano`), which the `dart` CI job analyzes with `--fatal-infos`; `check-samples.mjs` accepts `dart` samples. `sdks/dart/orvano/README.md` describes the package as it now is, `CONTRIBUTING.md` names the test server command, and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: a hand written core over `package:http` behind spec 0015's seam, with the client and server classes extending the generated service entries, an operation and shape based session rule, a per call abort trigger, and a shared .NET test server tool.

`HttpTransport` implements `Transport` once for both modes; `Orvano` adds a session manager that reads every answer through one rule, so later sign in methods need no core change, and `OrvanoServer` adds only the key.

**Implementation skills**: `dart-add-unit-test` (`dart-lang/skills`, `.claude/skills/dart-add-unit-test/`) · `dart-run-static-analysis` (`dart-lang/skills`, `.claude/skills/dart-run-static-analysis/`) · `dart-write-documentation` (`dart-lang/skills`, `.claude/skills/dart-write-documentation/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `mailpit-integration` (`Aaronontheweb/dotnet-skills`, `.claude/skills/mailpit-integration/`)

**Decisions made with the engineer**:
- **Cancellation**: an optional `abortTrigger` future on every generated method, plus a client wide `timeout`. Runner up: only a timeout and `close()`, which leaves a Flutter screen no way to cancel one request.
- **Value equality on models**: generated `==` and `hashCode`, still no `toString` or `copyWith`. Runner up: none, as spec 0015 had it.
- **Integration tests**: a shared .NET tool, `tools/Orvano.SdkTestServer`, that starts a real Orvano and provisions it. Runner up: the Compose stack of the smoke test, slower and behind Caddy's own certificate.
- **HTTP layer**: `package:http`. Runner up: `dart:io` `HttpClient`, which has no Flutter web support.
- **Lowest Dart SDK**: `^3.8.0` (Flutter 3.32, May 2025), proven by a CI job on 3.8. Runner up: `^3.11.0`, which needs no override in CI but drops Flutter 3.32 to 3.38.

**Decisions made in this spec** (pick, why, runner up):
- **The clients extend the generated entries** (`final class Orvano extends ClientServices`), so a new group in the contract appears on `orvano` with no core change. Runner up: a hand written getter per group, which drifts.
- **Server mode is its own class in `server.dart`** (`OrvanoServer`), not a flag on `Orvano`, so a Flutter app that imports only `orvano.dart` cannot reach server methods, and `server.dart` stays the one import a backend needs. Runner up: `Orvano(apiKey: …)`, which mixes both surfaces in one type.
- **`project` is required in both modes**: anonymous calls such as sign in need `Orvano-Project` even with a key, and the design spec's example already passes it. Runner up: optional in server mode, read from the key, which breaks anonymous calls.
- **`endpoint` is required** and the design spec's example gains it: a self hosted instance has no default host. Runner up: a default of `http://localhost`, a trap in production.
- **Plain `http` only on a loopback host** unless `allowInsecureHttp: true`, because tokens over plain HTTP leak on any shared network; the flag covers an Android emulator's `10.0.2.2` and a LAN test box. Runner up: allow any `http`.
- **Which answers become the session**: any client mode answer, not a dry run, whose body has both tokens, `expires_in`, `session` and `user` (AC-9), the same rule as the TypeScript core. Features 23 and 24 then sign in through the core unchanged. Runner up: a hand written list of operations, which every sign in feature must edit.
- **Stale answers never touch a newer session**: a refresh result is adopted only when the token it sent is still current, and a `401` is acted on only when the access token the call sent is still current (AC-9, AC-12, AC-13). Runner up: last answer wins, which lets a slow refresh overwrite a new sign in.
- **A storage failure never hides a server change**: a sign in or refresh that succeeded returns normally and the failure is an `AuthEvent.storageFailed`; only `setSession`, `restore` and `signOut` throw it (AC-10). Runner up: throw from the adopting call, which hides a user the server already created.
- **Server mode never adopts tokens**, because `user.createSession` makes a session for someone else. Runner up: adopt in both modes, which would make a backend act as its last user.
- **Refresh on `auth.token_invalid` too**, once: spec 0016 says a `revoke_previous` rotation makes access tokens answer `token_invalid` while refresh still works. Runner up: refresh only on `token_expired`, which signs nobody out but fails every call until the next proactive refresh.
- **The access token's expiry is measured on the device's own clock** (arrival time plus `expires_in`), so a phone with a wrong clock still refreshes on time; `access_token_expires_at` is kept only for display. Runner up: the server's timestamp, which breaks on skewed clocks.
- **A 60 second refresh margin**, the same as the TypeScript core and the Next.js middleware (spec 0016), measured from when the adopting request was sent. Runner up: 30 seconds, a little fewer refreshes, but one more number that differs between SDKs.
- **The refresh retries only inside 8 seconds, with 4 second attempts**, inside the server's 10 second grace, so a retried refresh gets the same new token instead of ending the session as reused, and a lost answer (a timeout) is still retried in time. Runner up: never retry a refresh, which signs users out on one dropped packet.
- **Retry safety** comes from the method or the idempotency key, never from guessing (AC-6); a dry run counts as safe since it changes nothing. Runner up: retry every call on a network error, which can sign a user up twice.
- **Retry timing**: 3 attempts, equal jitter backoff from 500 ms capped at 5 seconds, `Retry-After` obeyed up to 10 seconds, the same as the TypeScript core. Runner up: a fixed one second wait, which herds clients after an outage.
- **Generated idempotency keys** are 32 hex characters from `Random.secure()`, made once per call. Runner up: a UUID package, a dependency for 128 random bits.
- **One sealed exception family** with `OrvanoApiException.code` compared to the generated `OrvanoErrorCodes`. Runner up: one exception class per code, hundreds of types that change with the contract.
- **No body text in any exception**, even a short excerpt, so a secret answer can never reach a crash report. Runner up: a 200 character excerpt for debugging.
- **`SessionStorage` holds one string** (`read`, `write`, `delete`) with `MemorySessionStorage` as the default, so Flutter's secure storage (feature 26) and a file on a Dart server are ten line adapters. Runner up: a typed storage of each token, which every adapter must map.
- **The stored session keeps the raw wire JSON** of `session` and `user`, because generated response models have no `toJson`. Runner up: generate `toJson` on every model, more template change for one reader.
- **Auth state is an `AuthState` with an `AuthEvent` and an optional `AuthSession`**, replayed to each new listener. Runner up: sealed subclasses per event, more types for the same switch.
- **`handleLink` posts only what needs no input** (email verification) and hands back the reset token; an unknown action is passed through, so feature 23's link actions do not break older SDKs. Runner up: a callback per action.
- **No logging in the core** at all: nothing to leak and no logger to configure. Runner up: an optional log hook, kept for a later need.
- **Redirects are never followed**, so a bearer token cannot be carried to another host. Runner up: follow same host redirects, which no Orvano endpoint sends.
- **Test seams**: `HttpTransport`, `Orvano` and `OrvanoServer` have an internal constructor in `lib/src/` (not exported) that takes a clock, a random source, a delay function and the web flag, which tests use. Runner up: public optional parameters, which users would find and misuse.
- **Wiring**: `Orvano`'s public constructor builds the transport and delegates to a private constructor `Orvano._(HttpTransport transport, …) : super(transport)`; the session manager gets the transport after it exists (a `late final` field), and the transport asks the session manager through a small credentials interface. Runner up: a two step `init()`, which callers forget.
- **`User-Agent` on the VM only**, since a browser refuses it and the CORS allow list (spec 0012) has no custom client header. Runner up: a new `Orvano-Client` header, which needs a server CORS change.
- **The test server runs the host as a child process** with `dotnet run --no-launch-profile` (or `--no-build` after a build), so the tool references no repo project, like `Orvano.SdkGen`. Runner up: host it in process through `WebApplicationFactory` with Kestrel, which couples the tool to test only packages.
- **The test server turns off what would make tests flaky or reach the internet**: rate limits (`Api__RateLimits__Enabled=false`), the breached password check (`Auth__BreachedPasswords__Enabled=false`), and the refresh grace (`Auth__UserSessions__RefreshReuseGrace=00:00:00`, so reuse is testable without waiting). Retries and `429` are proven by unit tests. Runner up: production settings, with tests that sleep through the grace.
- **The test server stops on a signal by default**; stopping when standard input closes is opt in (`--exit-on-stdin-close`), because a background job in CI has no standard input and would stop at once. Runner up: stdin by default, which breaks `&` in a CI step.
- **References**: none.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0015, *The seam* (Dart) | `ApiCall` has no cancellation | `ApiCall` gains `final Future<void>? abortTrigger` (default null); `core.dart` also exports `jsonEquals` and `jsonHash` |
| Spec 0015, *Decisions made in this spec* | Dart models get no `==`, `hashCode`, `toString` or `copyWith` | Models, `Page<T>` and `DryRunResult<T>` get `==` and `hashCode` (AC-18); still no `toString` or `copyWith` |
| Spec 0015, *Method shape* (Dart) | Named parameters end with `idempotencyKey` | Then `abortTrigger` on every method, dry run method and walker |
| Spec 0015, *Entry file of a target* (Dart) | `final class ClientServices` | `base class ClientServices` and `base class ServerServices` |
| Spec 0015, *Naming rules*, reserved names | Types `Page`, `Transport`, … | Also the Dart parameter `abortTrigger`, the group names `session`, `close`, `endpoint`, `project`, `hashCode`, `runtimeType`, `toString`, `noSuchMethod`, and the hand written type names `Orvano`, `OrvanoServer`, `HttpTransport`, `OrvanoException` and its subclasses, `OrvanoFieldError`, `AuthState`, `AuthEvent`, `AuthSession`, `SessionStorage`, `MemorySessionStorage`, `OrvanoSession`, `AuthLinkResult`, `AuthLinkAction` |
| Spec 0015, *The packages* and *CI* | Dart `^3.10.0`, no dependency, CI on Dart `3.13` | `^3.8.0`, `http: ^1.5.0`; CI on the newest stable and on 3.8 (AC-20); a new integration job (AC-22) |
| Spec 0015, *Handed to later specs*, row 22 | Implements `Transport`, decides cancellation, equality and the lowest SDK | Done here |
| Spec 0016, *Handed to later specs*, row 21, 22 | Keep both tokens; refresh; sign out locally; serialize refreshes; persist first; always send `Orvano-Project` | Done for Dart (AC-9 to AC-13) |
| Spec 0018, *Handed to later specs*, row 21, 22 | A helper that reads `orvano_token` and `orvano_action` | Done for Dart as `handleLink` (AC-16); clearing the address bar is the Flutter app's |
| Design spec, *Shape of the API* | `Orvano(project: 'prj_123')` | `Orvano(endpoint: 'https://orvano.example.com', project: 'prj_123')` |
| Scope, feature 26 | Wraps the Dart SDK | Builds on `SessionStorage`, `session.changes`, `handleLink` and the `httpClient` parameter of this spec |
| `CONTRIBUTING.md`, `.gitignore` | | The test server command; `.sdk-test-server.json` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `sdks/dart/orvano/lib/src/core/transport.dart` | `ApiCall.abortTrigger` |
| `sdks/dart/orvano/lib/src/core/equality.dart` (new) | `jsonEquals`, `jsonHash` |
| `sdks/dart/orvano/lib/src/core/core.dart` | Exports the above |
| `sdks/dart/orvano/lib/src/client/` (new, hand written) | `http_transport.dart` (`HttpTransport`, retries, aborts, problem reading), `errors.dart` (the exception family), `credentials.dart` (how a mode signs a call), `orvano.dart` (`Orvano`), `orvano_server.dart` (`OrvanoServer`), `session.dart` (`OrvanoSession`, `AuthSession`, `AuthState`, `AuthEvent`), `session_storage.dart` (`SessionStorage`, `MemorySessionStorage`), `auth_link.dart` (`AuthLinkResult`, `AuthLinkAction`), `version.dart` (`orvanoSdkVersion`), `platform.dart` (the web check) |
| `sdks/dart/orvano/lib/orvano.dart`, `lib/server.dart` | Also export the client, the errors and the session types (`server.dart`: `OrvanoServer` and the errors, not `Orvano`) |
| `sdks/dart/orvano/pubspec.yaml`, `dart_test.yaml` (new), `README.md` | SDK floor, `http`, the `integration` preset |
| `sdks/dart/orvano/test/` | Unit tests on a fake `http.Client` (`test/support/fake_http.dart`), `test/integration/` and its reader of the test server file |
| `tools/Orvano.SdkGen/Templates/dart/*.sbn`, `Targets/DartTarget.cs`, `Model/` names | AC-8, AC-18, AC-19 |
| `tools/Orvano.SdkGen.Tests/` | Reserved names, the new Dart shapes |
| `sdks/dart/orvano/lib/src/generated/`, `test/fixture/generated/` | Regenerated |
| `tools/Orvano.SdkTestServer/` (new) | `Program.cs`, `Containers.cs`, `HostProcess.cs`, `Provisioner.cs`, `README.md`; in `Orvano.slnx` under `/tools/` |
| `server/tests/Orvano.ArchitectureTests/` | The tool references no repo project and none references it |
| `Directory.Packages.props` | Nothing new: `Testcontainers` and `Testcontainers.PostgreSql` are pinned already |
| `.github/workflows/ci.yml`, `.github/scripts/ci-changes.sh` | The SDK floor in the `dart` job, the sample analysis, the new `dart_integration` job and its inputs |
| `website/samples/dart/` (new) | `pubspec.yaml`, `analysis_options.yaml`, `client_sign_in.dart`, `server_key.dart` |
| `website/src/content/docs/docs/sdks/dart.mdx`, `astro.config.mjs`, `scripts/check-samples.mjs`, `src/components/Sample.astro` | The page, the sidebar group, `dart` samples, the language by file ending |
| `CONTRIBUTING.md`, `.gitignore`, `docs/design/spec.md`, specs 0015, 0016, 0018, `docs/scope/sdks.md` | The amendments above |

### Classes and their members

```dart
// package:orvano/orvano.dart
final class Orvano extends ClientServices {
  Orvano({
    required String endpoint,
    required String project,
    SessionStorage? sessionStorage,   // default MemorySessionStorage()
    http.Client? httpClient,          // default http.Client(), closed by close()
    Duration timeout = const Duration(seconds: 30),
    int maxAttempts = 3,
    bool allowInsecureHttp = false,
  });
  String get endpoint;
  String get project;
  OrvanoSession get session;
  Future<void> close();
}

final class OrvanoSession {
  Stream<AuthState> get changes;
  AuthSession? get current;
  User? get user;
  Future<AuthState> restore();
  Future<void> setSession(UserTokens tokens);
  Future<void> signOut({bool everywhere = false});
  Future<AuthLinkResult?> handleLink(Uri link, {Future<void>? abortTrigger});
}

enum AuthEvent { initial, signedIn, tokenRefreshed, userUpdated, signedOut, storageFailed }
final class AuthState { AuthEvent event; AuthSession? session; String? reason; Object? error; }
final class AuthSession { String accessToken; DateTime accessTokenExpiresAt; String refreshToken; UserSession session; User user; }

abstract interface class SessionStorage {
  Future<String?> read();
  Future<void> write(String value);
  Future<void> delete();
}

enum AuthLinkAction { verifyEmail, resetPassword, unknown }
final class AuthLinkResult { AuthLinkAction action; String actionName; String token; User? user; Uri cleanLink; }

// package:orvano/server.dart
final class OrvanoServer extends ServerServices {
  OrvanoServer({
    required String endpoint,
    required String project,
    required String apiKey,
    http.Client? httpClient,
    Duration timeout = const Duration(seconds: 30),
    int maxAttempts = 3,
    bool allowInsecureHttp = false,
  });
  Future<void> close();
}

// both
sealed class OrvanoException implements Exception {}
final class OrvanoApiException extends OrvanoException { … AC-5 … }
final class OrvanoFieldError { String inValue; String field; String code; String detail; }
final class OrvanoResponseException extends OrvanoException { int status; String? requestId; }
final class OrvanoNetworkException extends OrvanoException { bool isTimeout; Object cause; }
final class OrvanoAbortedException extends OrvanoException {}
final class OrvanoUserChangedException extends OrvanoException { String code; }
final class OrvanoSessionStorageException extends OrvanoException { Object cause; }
```

`HttpTransport` is public (for advanced use such as a custom client), takes the endpoint, project, `http.Client`, timeout, attempts and a `Credentials` object; `Orvano` and `OrvanoServer` each give it theirs. The member names above are the contract; private structure is the builder's.

### Request flow (one call)

1. After `close()`: `StateError`. When `abortTrigger` already completed: `OrvanoAbortedException`, nothing sent.
2. Client mode: wait for the storage read (once). When the call is `authenticated` and a session exists whose local expiry is under 60 seconds away, run (or join) the refresh (AC-12). Remember the access token this attempt sends.
3. Build the request (AC-3, AC-4), signed by the mode's credentials (AC-2, AC-11), as an `http.AbortableRequest` whose trigger completes on the caller's trigger, the attempt's timeout or `close()`.
4. Send. On an answer: `2xx` goes to step 6; an error goes to step 5. With no answer: `OrvanoNetworkException` (or `OrvanoAbortedException` when the caller's trigger or `close()` fired).
5. Client mode: `401` `auth.token_expired` or `auth.token_invalid` on an authenticated call that has not been repeated: when the token sent is no longer current, back to step 3 with the current one; else refresh, then back to step 3 with the new token (same idempotency key). `401` `auth.session_ended`: AC-13. Otherwise AC-6 decides: wait and go to step 3, or throw.
6. Decode (AC-3). Client mode: apply AC-9 (adopt, then write the storage) or AC-15 (clear after `end_session` and `end_sessions`). Return the JSON.

### Stored session

```json
{"version":1,"access_token":"…","access_token_expires_at":"<local expiry, ISO 8601 UTC>","refresh_token":"…","session":{…wire JSON…},"user":{…wire JSON…}}
```

`access_token_expires_at` here is the local expiry of AC-11, not the server's field. The value is written whole on every change.

### Test server file

```json
{"url":"http://127.0.0.1:<port>","project":"prj_…","server_key":"ork_…","mailpit_url":"http://127.0.0.1:<port>","redirect_url":"http://app.localhost/auth"}
```

`redirect_url` matches the registered platform by origin (spec 0018 AC-8; `.localhost` is a loopback host under spec 0012's rule). Mailpit's `/api/v1/messages` and `/api/v1/message/<id>` serve the tests' link reading.

### Test server, step by step

1. Find the repo root (`--root`, default the current folder; it must hold `Orvano.slnx`).
2. Start `postgres:17` (the image the server tests use) and Mailpit (`axllent/mailpit:v1.34.1`, the tag the smoke test and the tests pin) with Testcontainers, each on a free host port.
3. Unless `--no-build`, `dotnet build server/src/Orvano.Host -c Release`. Start `dotnet run --project server/src/Orvano.Host --no-build -c Release --no-launch-profile` with these environment variables: `ASPNETCORE_URLS=http://127.0.0.1:<free port>`, `ConnectionStrings__orvano` (the container's), `Secrets__MasterKey` (base64 of 32 fresh random bytes), `Auth__SetupToken` (a fresh token in the pinned format, Crockford base32 upper case in 8 groups of 4 joined by `-`, as `SetupTokenFormat` checks), `Executor__BaseUrl=http://orvano-executor:8080` (the integration tests' value; the builder checks that nothing in sign in, sessions or email calls it, and that `/readyz` does not probe it), `Api__RateLimits__Enabled=false`, `Auth__BreachedPasswords__Enabled=false` and `Auth__UserSessions__RefreshReuseGrace=00:00:00`. Its output goes to `<file>.log`.
4. Poll `/readyz` up to 120 seconds; the host exiting first is a failure.
5. Provision with the calls the smoke test makes (`deploy/smoke-test.sh`), every change carrying `Origin: http://127.0.0.1:<port>` (the host's own origin):
   1. `POST /v1/setup/claim` with `setup_token`, `email` (`admin@sdk-tests.localhost`), `name`, `password` (24 fresh random characters) and `organization_name`. Read the `__Host-orvano_session` value from `Set-Cookie` by hand and send it as `Cookie:` on later calls (a .NET cookie container drops a `Secure` cookie over `http`; the server accepts loopback `http`).
   2. Poll `GET /v1/account/session` (up to 30 seconds) until `access` is `member` and `role` is `admin` (the admin member is made from an event), and keep its `csrf_token` for `Orvano-Csrf` on every change.
   3. `POST /v1/projects` (`{"name":"sdk-tests"}`), then with `Orvano-Project`: `POST /v1/platforms` (`{"type":"web","name":"SDK tests","identifier":"http://app.localhost"}`), `PATCH /v1/email/smtp` (`{"host":"127.0.0.1","port":<Mailpit's mapped SMTP port>,"security":"none","from_address":"auth@sdk-tests.localhost","from_name":"Orvano SDK tests"}`; the builder confirms spec 0017 accepts a loopback SMTP host and changes only the host to the container network alias if not), `POST /v1/api_keys` (`{"name":"SDK tests","scopes":[every value of the scopes enum]}`).
6. Write the file, print `Ready: <file>`, wait for Ctrl+C or `SIGTERM` (or end of standard input with `--exit-on-stdin-close`); then stop the host (kill its process tree), dispose the containers and delete the file. The log file stays.

### API surface

No server endpoint changes; this feature calls the existing operations.

| Package surface | Signature | Key outputs | Key errors |
|---|---|---|---|
| `Orvano(...)` | AC-1 | a client with every client group | `ArgumentError` |
| `OrvanoServer(...)` | AC-2 | a client with every client and server group | `ArgumentError`, `UnsupportedError` on the web |
| Every generated method | spec 0015 plus `abortTrigger` | the decoded model | `OrvanoException` family |
| `orvano.session.restore()` | | the current `AuthState` | `OrvanoSessionStorageException` when `read()` throws (a bad stored value counts as signed out) |
| `orvano.session.signOut({everywhere})` | | | errors other than `401` and `OrvanoUserChangedException`, after the local sign out |
| `orvano.session.setSession(tokens)` | `UserTokens` | `signedIn` | `ArgumentError` on null tokens, `OrvanoSessionStorageException` |
| `orvano.session.handleLink(link)` | `Uri` | `AuthLinkResult?` | `OrvanoApiException` `auth.email_token_invalid` |
| `close()` | | | |

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| Every request | URL | `endpoint` (constructor, trailing `/` dropped) plus `ApiCall.path` and `ApiCall.query` |
| Every request | `Orvano-Project` | The constructor's `project`, when `ApiCall.projectScope` is not `none` |
| Every request | `Authorization` | Client: `AuthSession.accessToken` of the current session. Server: the constructor's `apiKey`. Only when `ApiCall.authenticated` |
| Every request | `Idempotency-Key` | `ApiCall.idempotencyKey`, else 16 bytes of `Random.secure()` as hex, made once per call |
| Every request | `Orvano-Dry-Run` | `ApiCall.dryRun` |
| Every request | `User-Agent` | `orvano-dart/` plus `orvanoSdkVersion`, a constant a unit test keeps equal to `pubspec.yaml`'s `version` |
| Every attempt | Time limit | The constructor's `timeout` |
| A retry | Wait | `Retry-After` (whole seconds, AC-5) of the answer, else the equal jitter formula of AC-6 with `n` the retry number and `Random()` |
| A retry | Attempts left | The constructor's `maxAttempts` |
| `OrvanoApiException` | Its fields | The problem body (spec 0006, AC-1) and the `Retry-After` header |
| `OrvanoResponseException` | `requestId` | The `Orvano-Request-Id` header |
| Session adopt | `AuthSession` fields | The answer's `access_token`, `refresh_token`, `session`, `user`; `accessTokenExpiresAt` = the local clock when the adopting request was sent plus `expires_in` seconds (`setSession`: when it was called) |
| Refresh decision | "Still current" | The refresh token or access token the call sent, compared with the session in memory at answer time |
| `storageFailed` | `error` | The exception `SessionStorage` threw |
| Refresh | The refresh token sent | `AuthSession.refreshToken` |
| `signedOut` | `reason` | `signed_out`, or the error `code` of AC-13 |
| `handleLink` | `token`, `actionName`, `cleanLink` | The link's `orvano_token` and `orvano_action` query parameters; the link without them |
| Web check | Running on the web | `const bool.fromEnvironment('dart.library.js_interop')` |
| Test server | Ports, master key, setup token, admin email and password | Free ports from the OS; 32 random bytes; random values made per run, never printed |
| Test server | Scopes of the key | The `scopes` enum of the create key request in `contract/openapi.json` |
| Integration tests | URL, project, key, Mailpit, redirect | The test server file |
| Integration tests | Reset and verification tokens | The newest Mailpit message to the test's address, its link's `orvano_token` |

### Key invariants

- A change is never sent twice without the same `Idempotency-Key`: a call is retried only when AC-6 says it is safe.
- The client's session lives in one place; every adopt, refresh and sign out goes through the session manager, and the storage holds what memory holds once each write finishes.
- At most one refresh per client is in flight.
- A call repeats after a refresh at most once.
- No token, key, password or body text appears in any `toString`, exception or output of the SDK.
- Server mode never holds an end user session; client mode never holds a server key.
- Generated code still knows nothing about HTTP: everything here sits behind `Transport`.

### Security model

- Tokens: the access token goes only in `Authorization` on authenticated calls to the configured endpoint; the refresh token only in the refresh body. Neither is sent on an anonymous call, logged or shown by `toString`.
- Storage: `MemorySessionStorage` forgets on exit. The docs say a Dart server that persists sessions must use a file only it can read, and Flutter apps use secure storage (feature 26).
- Plain HTTP is refused outside loopback unless the app opts in (AC-1), so a token does not cross a network in clear text by accident.
- A server key in a web build is refused at construction (AC-2). The docs say a server key never ships in any app.
- Retry safety rests on the server's idempotency (spec 0006): the SDK never retries a change without a key.
- The test server binds only to `127.0.0.1`, makes fresh secrets per run, and deletes its file on exit; the file holds a full scope key and is git ignored.
- New dependency: `http` (the Dart team's package). No compliance scope applies.

### Configuration required

None for the package. The test server takes `--out`, `--root` and `--no-build`; the integration tests read `ORVANO_TEST_SERVER` (the file's path, optional).

### Observability

The package writes no logs. The test server prints one line per step, `Ready: <file>`, and the host's output to `<file>.log`.

### Critical test scenarios

- Construction: bad endpoints, `http` on and off loopback, `allowInsecureHttp`, a bad project and a bad key each throw `ArgumentError`; `OrvanoServer` on the web throws (a test run with `-p chrome` is not required: the check is a constant, tested through a seam), verifies **AC-1**, **AC-2**
- Request shape on a fake `http.Client`: URL, query, every header in each case, body, `204` and `202` as `null`, verifies **AC-3**
- Idempotency: the caller's key; a made key reused across three attempts and across a refresh repeat; none on a dry run, verifies **AC-4**
- Errors: a problem body with field errors and `Retry-After`; `Retry-After` as a date, negative or huge; a problem media type with parameters; an HTML `502`; a `302` not followed; a non JSON `200`; a Latin 1 charset header on a UTF-8 body; a socket error; `toString` holds no token, verifies **AC-3**, **AC-5**
- Retries: each passing failure on a safe call retried with the right wait; an unsafe `POST` not retried; `Retry-After: 31` not retried; attempts capped, verifies **AC-6**, **AC-7**
- Cancellation: a trigger mid request, a trigger before the call, a trigger during a backoff wait, `close()` with calls in flight; a walker cancelled after one page fetches no second page, verifies **AC-8**, **AC-17**
- Session: adopt from each sign in shape; a dry run not adopted; storage written before return; a failing write (the call returns, `storageFailed`), a failing read (thrown, read again next time); a corrupt or mistyped stored value; ordered writes, verifies **AC-9**, **AC-10**
- Refresh: proactive at 59 seconds left, not at 61; ten parallel calls and one refresh, every waiter gets the same failure; `token_expired` and `token_invalid` repeat once; a `401` for a token that is no longer current repeats with the current one and refreshes nothing; a second `401` thrown; a timed out refresh attempt retried inside 8 seconds and none after; a failed proactive refresh with time left goes ahead; `orvano.auth.refreshSession()` joins the flight, verifies **AC-11**, **AC-12**
- Sign out: each of the three refresh codes and `session_ended` on a call clear the session and emit the reason; a network error keeps it; a slow refresh finishing after a new sign in does not replace it; a stale `session_ended` leaves the new session, verifies **AC-9**, **AC-13**
- State: replay to a late listener, every event, equality, verifies **AC-14**
- `signOut` online, offline and after the session ended; `setSession` with real and null tokens, verifies **AC-15**
- Links: no parameters, only one of the two, an empty token, repeated parameters, each action, an unknown action, `cleanLink` keeps other parameters as written and the fragment and drops an empty `?`, verifies **AC-16**
- Equality on the fixture for every type rule, `List`, `{}`, `DateTime` in two zones, `DryRunResult`, `Page`, verifies **AC-18**
- Generator: the reserved names stop the run; TypeScript output unchanged; both checks pass, verifies **AC-19**
- CI: both Dart versions green; the samples analyze, verifies **AC-20**, **AC-23**
- Test server: start, file, provision, clean stop on `SIGTERM` and (opt in) on closed input, started with `&` in a script it keeps running, a failing step cleans up and keeps the log, verifies **AC-21**
- Integration: the list of AC-22 against the real server, verifies **AC-22**

### Handed to later specs

| Feature | What it takes over |
|---|---|
| 21. TypeScript SDK core | May use `tools/Orvano.SdkTestServer` and its file for its integration tests |
| 23. Magic link and passcode | Its sign in answers are adopted with no core change when they keep the `UserTokens` shape on an `auth.` operation with `secretResponse`; its link action is a new `AuthLinkAction` value in `handleLink` (until then it reads as `unknown`) |
| 24. Google and Apple sign in | The same adopt rule |
| 26. Flutter SDK | A secure storage `SessionStorage`, `AuthStateBuilder` over `session.changes`, deep links through `handleLink`, native HTTP clients through `httpClient` |
| 40. Release pipeline | Removes `publish_to: none`; the README's install line moves from a path or git dependency to pub.dev |
| 49, 50. Realtime | The socket reuses `Orvano`'s session and refresh |

## Build plan

Tracer Bullet: first one thin thread from a real Orvano started by the new tool to a Dart test that signs up through `Orvano` and reads its session, with CI running it; then each strand thickened.

1. The thread: `http` and the SDK floor in `pubspec.yaml`; `base class` entries in the templates and regenerated output; a minimal `HttpTransport` (URL, headers, JSON, problem to `OrvanoApiException`); `Orvano` and `OrvanoServer` with their credentials; memory only session adopt; `tools/Orvano.SdkTestServer` with Postgres, the host, setup, project, platform and key, and its reference rule; `dart_test.yaml` and one integration test per mode; the `dart_integration` CI job and its `ci-changes.sh` inputs, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-21**, **AC-22** (first cases)
2. Errors, idempotency keys, retries and timeouts on a fake `http.Client`, satisfies **AC-4**, **AC-5**, **AC-6**, **AC-7**
3. Cancellation: `ApiCall.abortTrigger`, the template parameter on methods, dry runs and walkers, the abortable request, `close()`, satisfies **AC-8**, **AC-17**, part of **AC-19**
4. Sessions: `SessionStorage`, the stored format, restore, proactive and reactive refresh with one flight, the sign out rules, `changes`, `signOut`, `setSession`, the remaining integration cases, satisfies **AC-9** to **AC-15**, **AC-22**
5. Links: Mailpit and SMTP in the test server, `handleLink`, the reset and verification integration cases, satisfies **AC-16**, **AC-21**, **AC-22**
6. Equality: `jsonEquals` and `jsonHash`, the model, `Page` and `DryRunResult` templates, reserved names, fixture tests, satisfies **AC-18**, **AC-19**
7. CI: the Dart 3.8 job with its override, the format list, the sample analysis, satisfies **AC-20**
8. Docs and close: the docs page and both samples, the package README, `CONTRIBUTING.md`, the tool README, the amendments to the design spec and specs 0015, 0016 and 0018, the scope notes of feature 26, satisfies **AC-23**

## Consequences

**Positive**:
- A Dart or Flutter app signs in, stays signed in and signs out with no token code of its own, and the Flutter SDK becomes a thin layer of native pieces.
- New groups and new sign in methods reach Dart users by regenerating, with no core change.
- Every SDK now has a real server to test against with one command, in CI and locally.
- Retries can never double a change, and every error has one shape to catch.

**Negative / tradeoffs**:
- The package gets its first runtime dependency (`http`).
- Every generated Dart method grows one parameter, and every model grows equality code, so the generated files get longer.
- The session rule reads answers by shape: a future auth operation that returns tokens in another shape needs a core change.
- CI gains a second Dart run and an integration job that builds the server, starts containers and runs the host; it is the slowest job after the images.
- The test server's settings (no rate limits, no grace) differ from production, so those paths are proven only by unit tests.
- Supporting Dart 3.8 means the core cannot use newer language features, and the floor job needs an older `test` through an override.
- Two `Orvano` clients sharing one storage (two isolates) can still race on a refresh; the server's grace covers a near tie, the rest is out of scope.

**Neutral**:
- The design spec's example gains `endpoint`.
- `OrvanoServer` and `Orvano` are separate types in separate imports.
- A Dart user compares `e.code` with `OrvanoErrorCodes` constants; the codes stay strings.

## Follow-up

- [ ] Feature 21 (TypeScript SDK core): use the test server tool, or say why not in spec 0019.
- [ ] Feature 26 (Flutter SDK): build on the hand over above.
- [ ] Wrap a wrong answer shape (`TypeError` from a generated `fromJson`) in `OrvanoResponseException` if users report confusing crashes; today it reaches the caller as `TypeError`, which means the SDK and the server versions disagree.
