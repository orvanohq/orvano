# Verify: Dart SDK core · spec 0020 · updated 2026-12-06

_Steps derived from spec 0020 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones. The package has no screen: the unit steps run on a fake `http.Client` or a fake transport, the integration steps against a real Orvano started by `tools/Orvano.SdkTestServer`._

Set up once: from the repo root, `cd sdks/dart/orvano && dart pub get`. For the integration steps, start `dotnet run --project tools/Orvano.SdkTestServer` in a second terminal (it needs Docker) and wait for `Ready: <file>`.

## Package

- [x] `dart analyze --fatal-infos` → no issues; `dart format --output=none --set-exit-if-changed lib/orvano.dart lib/server.dart lib/src/core lib/src/client test/*.dart test/support test/integration ../../../website/samples/dart` → nothing changed → AC-20
- [x] `dart test` → every unit test passes and the `integration` tests are reported skipped → AC-1 to AC-20
- [x] `dart test test/transport_test.dart` → construction (bad endpoint, path, query, user info, `http` off loopback, `allowInsecureHttp`, bad project, bad key, timeout, attempts each throw `ArgumentError` naming the parameter; `OrvanoServer` on the web seam throws `UnsupportedError`) → AC-1, AC-2
- [x] Same file → request shape: URL and query, `Accept`, `Content-Type: application/json` with no charset, `Orvano-Project`, the core's headers win over `call.headers`, `Orvano-Dry-Run`, `User-Agent: orvano-dart/0.0.0` on the VM only, a `302` not followed, a Latin 1 header on a UTF-8 body, `204` and `202` as `null` → AC-3
- [x] Same file → the caller's idempotency key; a made key (32 lowercase hex) reused on every attempt and on the repeat after a refresh; none on a dry run or a call that is not idempotent → AC-4
- [x] Same file → every exception type and field; `Retry-After` as a date, empty, negative or too large reads as null; a problem media type with parameters; an HTML `502`; a non JSON `200`; `toString` holds no token, key or body → AC-5
- [x] Same file → each passing failure retried on a safe call with the equal jitter wait; an unsafe `POST` not retried; `Retry-After: 0` at once, `Retry-After: 11` not retried; attempts capped at `maxAttempts`; a timeout is `isTimeout` and retried → AC-6, AC-7
- [x] `dart test test/cancel_test.dart` → a trigger mid request, with an error, on a client that ignores aborts, before the call (nothing sent), during a retry wait; `close()` aborts calls in flight, closes only a client the SDK made, and a later call throws `StateError`; a walker passes the trigger to every page → AC-8, AC-17
- [x] `dart test test/session_test.dart` → adopt by shape (dry run not adopted), storage written before return, ordered writes, a failing write (call returns, `storageFailed`), a failing read (thrown, read again), a corrupt stored value deleted, the stored JSON matches `UserBody` and `UserSessionBody` in `contract/openapi.json` → AC-9, AC-10
- [x] Same file → proactive refresh at 59 seconds left and not at 61; ten parallel calls share one refresh and its failure; `token_expired` and `token_invalid` repeat once; a stale token repeats with the current one; a second `401` is thrown; the 8 second refresh window; a failed proactive refresh with time left goes ahead; `auth.refreshSession()` joins the flight → AC-11, AC-12
- [x] Same file → the three ending refresh codes and `session_ended` clear the session with the reason; a network error keeps it; a slow refresh after a new sign in does not replace it; a stale `session_ended` keeps the new session → AC-9, AC-13
- [x] Same file → `changes` gives a late listener `initial`, then each event; `AuthState` and `AuthSession` equality; their `toString` shows no token; `signOut` online, offline and after the session ended; `setSession` with real and null tokens → AC-14, AC-15
- [x] `dart test test/auth_link_test.dart` → no parameters, one of two, an empty token, repeated parameters, each action, an unknown action, `cleanLink` keeps other parameters as written and the fragment and drops an empty `?` → AC-16
- [x] `dart test test/equality_test.dart` → equal and unequal pairs for every type rule, deep `List` and `{}`, `DateTime` in UTC and local, `Page`, `DryRunResult` → AC-18

## Generator

- [x] `dotnet test --project tools/Orvano.SdkGen.Tests` → passes, including the reserved group names, an `abort_trigger` body field, the hand written type names and every Dart method taking `abortTrigger` → AC-19
- [x] `dotnet run --project tools/Orvano.SdkGen -- generate --check` and `generate --check --fixture` → both current; `git diff main -- sdks/ts` shows no TypeScript change → AC-19

## Test server and integration

- [x] `dotnet run --project tools/Orvano.SdkTestServer` → prints one line per step and `Ready: .sdk-test-server.json`; the file holds `url`, `project`, `server_key`, `mailpit_url`, `redirect_url`; `.sdk-test-server.json.log` holds the host's output; `git status` shows neither file → AC-21
- [x] `kill -TERM <pid>` (started with `&`) → the host stops, both containers are gone, the file is deleted and the log stays; started with `--exit-on-stdin-close`, closing its input stops it the same way → AC-21
- [x] A failing step (for example Docker stopped, or `--root` pointing at a folder without `Orvano.slnx`) → prints the step, cleans up, exits `1` → AC-21
- [x] `dotnet test --project server/tests/Orvano.ArchitectureTests` → the `Orvano.SdkTestServer` reference rule holds → AC-21
- [x] With the test server running, `dart test -P integration` → all 11 pass: server user and session not adopted, its own key, dry run, idempotency key, anonymous call; client sign up and storage, `getSession`, proactive refresh, reuse signs out with `auth.refresh_token_reused`, wrong password with `requestId`, sign out and `session_ended`, the verification and reset links through `handleLink` → AC-22
- [x] With no test server file, `dart test -P integration` → fails with a message naming the file and the command to start the server → AC-22
- [x] `printf 'server/src/a.cs\n' | .github/scripts/ci-changes.sh` → `sdk_integration=true`; the same for `contract/x`, `tools/Orvano.SdkTestServer/x`, `sdks/dart/x`, `sdks/ts/x`, `global.json`; `website/x.ts` → `false` → AC-22

## CI and docs

- [ ] On the pull request, "Dart SDK analyze and test", "Dart SDK on Dart 3.8" and "SDK integration tests" (its Dart and TypeScript steps) pass → AC-20, AC-22
- [x] `cd website/samples/dart && dart pub get && dart analyze --fatal-infos` → no issues → AC-23
- [x] `pnpm --filter @orvano/website lint && pnpm --filter @orvano/website test && pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` → the sample rules pass with Dart samples, `/docs/sdks/dart/` builds under an "SDKs" sidebar group, shows both samples highlighted as Dart, is in the sitemap, and axe finds no violation on it in either theme → AC-23
- [x] Run both samples against the test server (`ORVANO_URL`, `ORVANO_PROJECT`, and `ORVANO_KEY` for the server sample) → each prints its lines and exits `0` → AC-23
- [x] `sdks/dart/orvano/README.md` maps `lib/src/client/` and the integration tests; `CONTRIBUTING.md` names the test server command; specs 0015, 0016 and 0018 and the design spec's *Shape of the API* carry the spec 0020 change; the scope's feature 26 names what it builds on → AC-23

## Value sourcing

- [x] `User-Agent` version → `orvanoSdkVersion`, which a unit test keeps equal to `pubspec.yaml`'s `version`
- [x] Local access token expiry → the send time of the adopting request plus `expires_in` (`setSession`: the call time)
- [x] The key's scopes in the test server → the `scopes` enum of the create key request in `contract/openapi.json`
- [x] Reset and verification tokens in the integration tests → the newest Mailpit message to the test's address

## Deviations from the spec, recorded for review

- AC-20 asks for the Dart 3.8 run as a second matrix entry of the `dart` job. It is a separate job, "Dart SDK on Dart 3.8", because a matrix renames the job and "Dart SDK analyze and test" is a required check by that exact name (the same reason the image jobs are two jobs). The checks it runs are the ones AC-20 lists.
- AC-22 names the integration job `dart_integration` ("Dart SDK integration tests"). It is `sdk-integration`, "SDK integration tests", with the `ci-changes.sh` output `sdk_integration`: feature 21 (spec 0019) merged first and asked, in the shared notes, for its TypeScript suite to run as a step of the job that starts the test server, so the job now runs both suites and also turns on for `sdks/ts/` and the Node roots. Its Dart step keeps the name "Dart SDK integration tests".
- `HttpTransport`'s public constructor takes `apiKey` (a key sending transport, for a custom setup); the `Credentials` seam that switches key and session stays internal, so no public type exposes token handling.
