# Verify: Flutter SDK · spec 0025 · updated 2026-12-06

_Steps derived from spec 0025 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones. The server steps run against the SDK test server and the integration suite; no real Google or Apple credentials exist, so tokens come from the stub provider (`tools/Orvano.OidcStub`). The app steps run the sample (`examples/flutter`) on the iOS Simulator and, when one is available, an Android emulator._

Set up once: start the SDK test server (`dotnet run --project tools/Orvano.SdkTestServer`, needs Docker). It registers the `ios` and `android` platforms `com.orvano.example`, saves `native_client_ids` (`stub-ios-client.apps.example.com` for Google, `com.orvano.example` for Apple) and writes `.sdk-test-server.json` with `url`, `project`, `oidc_url`, `app_scheme` and `mailpit_url`. Mint a native token with `POST <oidc_url>/<provider>/native_token` (form `aud`, `nonce` as the hex SHA-256 of your raw nonce, optional `sub`, `email`, `email_verified`, `name`).

## Server

- [x] `POST /v1/auth/oauth/google/id_token` with a stub token for `aud` `stub-ios-client.apps.example.com` and its raw nonce → `201`, `Location: /v1/auth/session`, both tokens, session `sign_in_method: google`, a new user with one identity; the same subject again with a new token → `201`, the same user → AC-1
- [x] Apple with `aud` `com.orvano.example` and `name: "Grace Hopper"` → `201`, the identity's name is `Grace Hopper`; a token whose email matches a verified password user → joins that user → AC-1
- [x] Each check in turn (a token that is not a JWT, `HS256`, a wrong key, a wrong `iss`, an `aud` not saved, `COM.ORVANO.EXAMPLE`, expired over a minute, `iat` a minute and more ahead, no `sub`, a wrong nonce) → `400` `auth.id_token_invalid` with that check as `detail`, never a claim → AC-2
- [x] A malformed body (no `id_token`, a 31 character `nonce`, `name: ""`, `create_user: "yes"`) → `400` `request.validation_failed` on the field; 61 bad tokens from one address → `429` `auth.token_lookups_limited`; the provider turned off → `409` `auth.oauth_provider_disabled`; discovery unreachable → `503` → AC-2
- [x] The same accepted token twice → `201` then `400` (`used`); two at once → one `201`, one `400`; a refused token (`create_user: false`, unknown email → `403`) records nothing and answers `403` again; a dry run → `201` with `null` tokens and the token still works → AC-3
- [x] `PATCH /v1/oauth_providers/google` with `native_client_ids` → replaced; absent → kept; `null`, 11 entries, a duplicate, `"a b"` → `400` on `native_client_ids`; `oauth_provider.updated` and its audit diff carry the list → AC-4
- [x] `POST /v1/auth/oauth/google` with `redirect_url` `com.orvano.example://auth` → `200`; the callback → `303` to `com.orvano.example://auth/?orvano_token=…&orvano_action=oauth`; `com.other.app://auth`, `:/auth`, `javascript://auth`, `intent://auth` → `400`; an emailed link to an app scheme (`redirect_url` of a password sign up) → `400` `invalid_format` → AC-5
- [x] Delete the `ios` platform while a flow runs → the callback answers `400` with no redirect; `WebOriginsAllowListTests` pass → AC-6
- [x] `contract export --check` and `generate --check` → current; `ReaderTests` counts 82 operations; `ContractCaseTests`, `RoleCoverageTests` and `ScopeCoverageTests` pass → AC-7
- [x] Logs at `Debug`, problem bodies, outbox, events, audit rows, jobs and idempotency keys hold no ID token, nonce, token hash, email or subject after every outcome; `ProjectWallTests` pass; deleting the project removes its `auth.used_id_tokens` rows; the trim removes rows a minute after `expires_at` → AC-3, AC-8
- [x] `dart test -P integration` in `sdks/dart/orvano` against the SDK test server → native Google and Apple sign ins, a reused token refused, and `startOAuth` to the app scheme ending in `handleLink` → AC-9

## Package

- [x] `flutter analyze --fatal-infos` and `flutter test` in `sdks/dart/orvano_flutter` → no issues, every test passes (initialize, secure storage, Google, Apple, the browser flow, links, one sign in at a time, `AuthStateBuilder`, `OrvanoProvider`) → AC-10 to AC-19
- [x] `package:orvano_flutter/orvano_flutter.dart` exports the Dart client library and never `server.dart` → AC-10

## Sample app

- [x] iOS Simulator, against the SDK test server: sign up with a password → the home screen shows the email; sign out → the sign in screen; sign in with the password → home → AC-20
- [x] iOS Simulator: "Email me a sign in code", read the code in Mailpit, sign in with it → home → AC-20
- [x] iOS Simulator: "Continue with Google" (no Google IDs, so the browser flow against the stub) → home; sign out; Google again in the same process → home → AC-20
- [x] iOS Simulator: quit and relaunch the app while signed in → the home screen shows on the first frame (the session came from the keychain) → AC-11, AC-12, AC-18
- [x] Android emulator (`ORVANO_URL=http://10.0.2.2:<port>`): sign up, sign out, sign in with a password and a code → AC-20
- [ ] Manual, on real devices with real Google and Apple client IDs: Google's native sheet on iOS and Android, Apple's sheet on iOS, Apple's browser flow on Android, an emailed link opening the app through App Links → AC-13, AC-14, AC-16

## CI and docs

- [ ] The `flutter` job ("Flutter SDK analyze, test and build") and the `flutter-floor` job ("Flutter SDK on Flutter 3.44") pass, the debug APK builds; `ci-changes.sh` sets `flutter` for `sdks/dart/`, `examples/flutter/` and `website/samples/flutter/` and no longer sets `web` or `sdk_integration` for `examples/flutter/` → AC-21
- [x] `pnpm --filter @orvano/website lint && pnpm --filter @orvano/website build` → `/docs/sdks/flutter/` sits in the SDKs group after Dart, its samples analyze; `/docs/start/google-and-apple-sign-in/` covers `native_client_ids` and the app scheme redirect → AC-22
- [x] Specs 0012, 0016, 0020, 0021 and 0022, the root `AGENTS.md` outbox exceptions, `sdks/AGENTS.md`, the design spec's `orvano_flutter` row, and both READMEs carry the spec 0025 change → AC-22

## Value sourcing

- [x] Accepted audiences are the provider's `client_id` plus `native_client_ids` → `auth.oauth_providers`
- [x] The expected nonce claim is the lowercase hex SHA-256 of the request's nonce; the package sends the raw nonce to Orvano and the hash to the sheet → the request, `nonce.dart`
- [x] `used_id_tokens.expires_at` is the token's `exp` → the token
- [x] Registered schemes come from `projects.list_app_schemes()` through the snapshot → `projects.platforms`
- [x] The secure storage key is `orvano.session.<project>` → the project ID

## Run 2026-12-06

- **Server**: the full suite passed (1946 of 1951 at first; the 5 were two missing list entries, fixed, and one container start flake that passed on rerun). `IdTokenSignInTests` covers AC-1 to AC-3, `OAuthProviderTests` AC-4, `OAuthStartTests` AC-5 and AC-6, `OAuthLeakTests` and `OAuthCleanupTests` AC-8. Live `curl` against the SDK test server agreed: `201` then `used`, `nonce`, `audience`, a bad body, the app scheme start and the refused schemes. `contract export --check` and `generate --check` say current.
- **Dart**: `dart test -P integration` passed 15 of 15 against the SDK test server.
- **Package**: `flutter analyze --fatal-infos` found no issues; `flutter test` passed 43 of 43. The library exports `orvano.dart` and its own five names, never `server.dart`.
- **iOS Simulator** (iPhone 16): sign up, a relaunch showing home at once, sign out, sign in with the password, the emailed code from Mailpit, and Google's browser flow twice in one process (iOS asks once per sign in whether the app may use `127.0.0.1` to sign in; Continue).
- **Android emulator** (API 35, arm64, `ORVANO_URL=http://10.0.2.2:63234`): sign up, a relaunch showing home at once, sign out, sign in with the password, and the emailed code. The emulator needs 4 GB and `-gpu host`; with software rendering it drops typed keys.
- **Docs**: `lint` and `build` pass; `/docs/sdks/flutter/` is built and `/docs/start/google-and-apple-sign-in/` covers `native_client_ids`.
- **Left open**: the CI step waits for the pull request; the real device step needs real Google and Apple client IDs, so it is yours to run.
