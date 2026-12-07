# 0020. Dart SDK core: rationale

## Context

Spec 0015 built the generator and left the Dart package with generated services that call one seam, `Transport.request(ApiCall)`, and nothing behind it. Nothing in the package can send a request yet. Feature 22 owes the real core: the piece that talks HTTP, carries the credential, keeps an end user's session, retries and reports errors. It must work in two modes: client mode for apps acting as a signed in user, and server mode for Dart backends holding a server key. The Flutter SDK (feature 26) will wrap this package, so whatever shape the session and its storage take here, Flutter inherits.

The server side of sessions is settled by spec 0016: a 15 minute access token, a refresh token that rotates on every use, reuse detection with a 10 second grace, four token error codes the SDK must react to, and a hand over list (refresh on expiry, sign out locally on the ending codes, serialize refreshes, persist the new token before using it, always send `Orvano-Project`). Spec 0018 adds email and password sign in and asks the SDK for a helper that reads the token from an emailed link. Spec 0006 settles idempotency and the problem shape, which decide when a retry is safe. Spec 0015 left three decisions open: cancellation, value equality on models and the lowest Dart SDK.

The forces: Dart runs on the VM, on the web (Flutter web) and on phones, and only some HTTP layers cover all three. Phones lose connections, so retries matter, but a retried sign up must never make two users. Generated code may not learn about HTTP, so everything must fit behind the seam, with as few template changes as possible. The SDK holds tokens and server keys, so nothing it prints may leak them. And the scope says the package is done only when it passes integration tests against a real Orvano, which no SDK can do today: there is no way to start a provisioned server from an SDK's test run.

Not deciding leaves every later feature (Flutter, realtime, the reference app, the agent build test) without a Dart client.

## Options considered

### Option 1: hand written core over package:http behind the seam, clients extending the generated entries

`HttpTransport` implements the seam over `package:http`. `Orvano` and `OrvanoServer` extend the generated `ClientServices` and `ServerServices` and give the transport a credential; client mode adds a session manager that reads every answer through one rule (an `auth.` operation with a secret answer holding both tokens becomes the session). Cancellation is an `abortTrigger` future on every generated method (package:http's own idiom since 1.5.0), carried in `ApiCall`. A .NET tool starts a provisioned Orvano for integration tests.

**Pros**:
- Works on the VM, the web and Flutter, and lets Flutter plug in native clients.
- New groups and sign in methods need no core change.
- Retry, refresh and errors live in one place, behind the seam spec 0015 fixed.
- Cancellation matches the TypeScript SDK's per call signal.

**Cons**:
- A first runtime dependency.
- A seam amendment and template changes (the trigger, `base class`, equality).
- The session rule reads answers by shape, which a future auth operation could break.

### Option 2: dio with interceptors

Build on `dio`, whose interceptors handle the bearer header, refresh and retry, and whose `CancelToken` handles cancellation.

**Pros**:
- Interceptors and cancel tokens already exist; less code of our own.
- Familiar to many Flutter developers.

**Cons**:
- A large dependency with its own retry and error model that must be bent to spec 0006's idempotency rules.
- Its `DioException` would leak into or be wrapped by Orvano's errors, two error models for one call.
- A `CancelToken` type in every generated signature ties the templates to dio.

### Option 3: dart:io HttpClient, no dependency

Implement the transport on `dart:io`'s `HttpClient`.

**Pros**:
- No dependency at all; full control.
- `HttpClientRequest.abort` gives cancellation.

**Cons**:
- `dart:io` does not exist on the web, so Flutter web apps could not use the package, and the Flutter SDK would need a second transport.
- No way for Flutter to plug in Cupertino or Cronet clients.

### Option 4: generate the session logic per operation

Have the generator emit session handling into each sign in method (store tokens after `signInWithPassword` and the like), using new `x-orvano-sdk` hints.

**Pros**:
- The behavior is visible in each generated method.

**Cons**:
- New hint fields and template logic for every language, against spec 0015's rule that generated code holds no transport or session logic.
- Every sign in feature must set the hints right in the server.

## Rationale

Option 1 is the only one that keeps spec 0015's line (generated code knows nothing about HTTP or sessions) while covering every platform Dart runs on. `package:http` is the Dart team's own client, the least surprising dependency a Dart package can take, and since 1.5.0 it aborts requests, which is exactly the cancellation the engineer chose. Dio (Option 2) brings a second error and retry model that fights spec 0006's idempotency rules, and its cancel token would leak into every generated signature. `dart:io` (Option 3) would cut off Flutter web, the one platform the design spec names for Flutter sites. Generating session logic (Option 4) spreads one rule across every sign in method and every language.

The session rule by answer shape is a small bet on a stable contract: spec 0016 gives every sign in method one starter and one token body, so features 23 and 24 will answer the same `UserTokens` shape. If a later method breaks that, the core needs a one line change, while a hand kept list would need a change for every method. Extending the generated entries means the client never drifts from the contract.

Retries follow the server's idempotency rather than guessing: only `GET`, keyed changes and dry runs repeat, so a dropped connection can never double a sign up. Refresh is the one unkeyed change; it retries only inside the server's reuse grace, the window spec 0016 built for exactly this. The access token's expiry is measured on the device's clock because phones often have wrong clocks, and a skewed clock against the server's timestamp would refresh too late or in a loop.

The test server tool is shared because both SDK cores need the same thing, a provisioned real server, and a .NET tool needs only what contributors already have (.NET and Docker). Running the host as a child process keeps the tool free of repo project references, as the generator is. The engineer chose it over the Compose stack, which would add image builds and Caddy's certificate to every SDK test run.

Value equality helps Flutter state tools and costs only generated code; `toString` stays out because a model may hold a secret. The SDK floor of 3.8 reaches back to Flutter 3.32 (May 2025), about 18 months, and a CI job on 3.8 keeps the promise honest.
