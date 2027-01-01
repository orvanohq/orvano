# 0025. Flutter SDK: `orvano_flutter` wraps the Dart SDK with secure token storage, native Google and Apple sign in through a new ID token endpoint, a browser flow back to an app scheme, deep links and `AuthStateBuilder`

**Date**: 2026-12-06
**Status**: Accepted

> Amended 2026-12-08 by [spec 0026](../0026-auth-abuse-protection/index.md): the limits feature 27 adds count the ID token sign in against `sign_in_per_ip`, first, before the `"user_tokens"` limiter (`429` `auth.rate_limited` with `Retry-After`). It does not go through `OAuthGate`, which counts only the Google and Apple starts (`oauth_start_per_ip`).

> Amended 2026-12-08 by [spec 0029](../0029-release-pipeline/index.md): the release stamps the version and removes `private` and `publish_to: none` on copies on the runner, never in the repo, so the committed manifests keep `0.0.0` and stay unpublishable by hand. The npm package is packed with `pnpm pack` (which applies `publishConfig`) and the tarball is published with npm trusted publishing and provenance; the Dart packages publish to pub.dev over OIDC, `orvano_flutter` depending on `orvano: ^<version>`. The README and docs install lines now point to npm (`orvano@next`) and pub.dev.

> Amended 2026-12-09 by [spec 0036](../0036-typed-models-sdk-queries/index.md): the Flutter client exposes `db` through the re exported Dart client, every SDK class it adds starts with `Orvano` or `Row` so `material.dart`'s `Table` and `Column` stay usable, and the sample gains a typed notes screen (`examples/flutter/lib/notes_screen.dart`).

> Amended 2026-12-10 by [spec 0048](../0048-realtime-sdks/index.md): `OrvanoFlutter.initialize` gains `keepRealtimeInBackground` (default false): an `AppLifecycleListener` disconnects `client.realtime` when the app is paused and connects it again on resume. The sample's notes screen reads again on every `db.notes` event.

## Summary

This spec builds `orvano_flutter`, the package a Flutter app adds to use Orvano. It keeps the user's tokens in the phone's secure storage (the iOS keychain, the Android keystore), signs in with Google and Apple through the phone's own sign in sheets, falls back to a browser tab that returns to the app where no native sheet exists (Apple on Android), hands emailed links (magic link, verify, reset) to the Dart SDK, and gives a widget, `AuthStateBuilder`, that rebuilds when the user signs in or out. Native sign in needs one new server endpoint that checks a Google or Apple ID token (a signed statement from the provider saying who the person is) and signs the user in, each token only once; the browser fallback needs the server to accept the app's own URL scheme as a return address. A sample app in `examples/flutter/` signs in on iOS and Android, and a new CI job analyzes, tests and builds it.

## Requirements

**User stories**:
- As a Flutter developer, I want one `OrvanoFlutter.initialize(...)` call that gives me a client whose session survives app restarts in secure storage, so that I never store tokens myself.
- As a Flutter developer, I want `signInWithGoogle()` and `signInWithApple()` to show the native sheets on iOS and Android, so that my users sign in with one tap.
- As an Android user, I want to sign in with Apple through a browser tab that comes back to the app, so that I am not shut out because I use Android.
- As a Flutter developer, I want emailed magic links, verification and reset links to open my app and be handled for me, so that the user lands signed in or on the reset screen.
- As a Flutter developer, I want `AuthStateBuilder` to rebuild my UI when the user signs in or out, so that routing by auth state is one widget.
- As a security reviewer, I want every native ID token checked for signature, issuer, audience, expiry and a nonce, and accepted only once, so that a leaked token cannot sign someone in again.
- As a contributor, I want CI to analyze, test and build the package and the sample on every change, so that a plugin or Gradle break is caught before merge.

**Acceptance criteria** (the contract, each one checkable on its own):

*Server*

- **AC-1**: `POST /v1/auth/oauth/{provider}/id_token` (`auth.sign_in_with_id_token`, `client`, anonymous, `.RequiresProject()`, `.WithSecretResponse()`) with `id_token` (1 to 8,192 characters), `nonce` (32 to 128 characters from `[A-Za-z0-9._~-]`), optional `name` (1 to 255 characters) and optional `create_user` (default `true`) checks the token against the provider's signing keys from its discovery document (the same `ConfigurationManager` as spec 0022, with one `RequestRefresh` and a second try when the token names a key ID the cached key set lacks), in this order: `signature` (a parseable JWT, algorithm `RS256` only, a known key); `issuer` (`iss` equal to the discovery document's issuer, and for Google also `accounts.google.com` when that issuer is `https://accounts.google.com`, spec 0022's rule, so the stub's issuer works); `audience` (`aud` equal, ordinal and case sensitive, to the provider row's `client_id` or one of its `native_client_ids`); `expired` (`exp` present and later than now minus 1 minute); `issued_at` (`iat` present and not more than 60 seconds in the future; no maximum age); `subject` (`sub` of 1 to 255 characters); `nonce` (a `nonce` claim equal to the lowercase hex of `SHA256(UTF8(nonce))`). A passing token ends in spec 0022's find, join or create step with the token's `sub`, `email`, `email_verified` (boolean or the strings `"true"` and `"false"`, absent is `false`) and name (the token's `name` claim, else the request's `name`, cleaned as spec 0022 cleans Apple's name; a sign in with no name keeps the stored identity name, as spec 0022 AC-8), so AC-7 to AC-10 and AC-12 of spec 0022 hold here unchanged: the same events, audit rows, refusals (`409` `auth.oauth_provider_disabled`, `403` `auth.oauth_email_unverified`, `409` `auth.identity_conflict`, `403` `auth.oauth_no_account`), races, metrics (`orvano.auth.oauth_sign_ins` created, linked, signed in) and logs, and session method (`google` or `apple`). The step is shared through one seam, `OAuthIdentityStep.RunAsync(connection, transaction, project, provider, claims, createUser, actorId, now)`, answering `SignedIn`, `Refused(problem)` or `Raced`; spec 0022's code path calls it after locking its flow, this path after inserting its used token (lock order: used token, identity, user), and both pick the actor with the same unlocked read before the transaction. Here `Refused` and `Raced` roll the transaction back (nothing recorded); spec 0022's path keeps deleting its flow on a refusal. Success answers `201` with `Location: /v1/auth/session` and spec 0016's token body.
- **AC-2**: A token that fails any check of AC-1 answers `400` `auth.id_token_invalid` with a `detail` naming the first failed check from the fixed list `signature`, `issuer`, `audience`, `expired`, `issued_at`, `subject`, `nonce`, `used` (a string that is not a JWT, another algorithm or a key ID unknown after the refresh is `signature`; a missing `exp`, `iat`, `sub` or `nonce` claim fails its own check) (never a claim value, the token or the nonce), counted in the `"user_tokens"` limiter (`429` `auth.token_lookups_limited` past 60 a minute per address). A malformed body (a missing or overlong `id_token`, a bad `nonce`, a `name` that is not a string of 1 to 255 characters, a `create_user` that is not a boolean, an unknown `{provider}`) answers `400` `request.validation_failed` on the field before any key is read, not counted. A provider not configured or turned off answers `409` `auth.oauth_provider_disabled` before any check; a discovery document or key set that cannot be read with no last good copy answers `503` `auth.oauth_provider_unavailable` with `Retry-After: 30`. Every call goes through `OAuthGate.CheckAsync` after validation and before the transaction (feature 27 adds its limits there).
- **AC-3**: Each accepted token signs in once. The sign in transaction inserts `SHA256(UTF8(id_token))` into `auth.used_id_tokens` with the project, the provider and `expires_at` = the token's `exp`; a token already recorded for the project answers `400` `auth.id_token_invalid` (`used`) and starts no session. Two parallel sign ins with one token give one `201` and one `400`. A refused sign in (AC-1's refusals) records nothing, so the same token answers the same refusal again. The row writes no event (a named exception, riding on the sign in's `user_session.created`), and the daily `auth.user_sessions.trim` deletes rows whose `expires_at` has passed. A dry run runs every check, records nothing, makes no user, identity, session or signing key, and answers `201` with both tokens `null`. A retry of a sign in whose `201` was lost, with the same `Idempotency-Key`, answers spec 0006's `409` `idempotency.response_unavailable` (the body is secret and never saved); the SDK throws it as `OrvanoApiException` and the person signs in again with a fresh token.
- **AC-4**: `PATCH /v1/oauth_providers/{provider}` accepts `native_client_ids`, a list of 0 to 10 distinct strings (ordinal, case sensitive) of 1 to 255 characters from `\x21` to `\x7E` each (Google: the iOS and Android OAuth client IDs; Apple: the app bundle IDs); anything else answers `400` `request.validation_failed` on `native_client_ids`. A sent list replaces the stored one, absent keeps it, `null` answers `400`. The provider body (`GET` and `PATCH` answers) gains `native_client_ids` (`[]` before any save), and `oauth_provider.updated` and its audit diff carry the list when it changed. A first save may omit it (stored as `[]`).
- **AC-5**: `POST /v1/auth/oauth/{provider}` (`auth.start_oauth`, spec 0022 AC-3) also accepts a `redirect_url` whose scheme is not `http` or `https` when that scheme, compared lowercase, equals the identifier (lowercase) of one of the project's `ios` or `android` platforms, and the URL is absolute in the form `<scheme>://<host>[/path][?query]` (a non empty host, as `RedirectLink` requires; `scheme:/x` answers `invalid_format`), at most 2,048 characters, with no user info, white space, backslash or control character. `RedirectLink.TryCheck`, `TryBuild` and `TryBuildError` take `allowAppScheme`, true only on the start and the callback. Both platform identifier patterns need a dot, so `javascript`, `intent`, `data` and `file` can never match. Any other scheme answers `400` on `redirect_url` with code `origin_not_registered` (hint: register an `ios` or `android` platform whose identifier is the scheme). The callback's `303` goes to that URL with `orvano_token` and `orvano_action=oauth` (or `orvano_error`) added by `RedirectLink`, and a flow whose app scheme platform was removed meanwhile answers spec 0022 AC-6's `400` with no redirect. Emailed links (`verify_email`, `reset_password`, `magic_link`, spec 0018 AC-8) keep accepting only `http` and `https` web origins.
- **AC-6**: The Auth module asks `IProjectDirectory.IsRegisteredAppScheme(projectId, scheme)`, answered from the Projects module's in memory snapshot (filled with the web origins by one more `SECURITY DEFINER` function, `projects.list_app_schemes()`, returning the `project_id` and lowercase `identifier` of every `ios` and `android` platform), refreshed on the same `Projects:OriginsRefreshInterval` and by the `RefreshAfterChangeAsync` that platform create, update and delete already call. The snapshot's copy gains a second frozen set per project of lowercase schemes, loaded in the same refresh and never consulted by the CORS checks (`IsKnown`, `IsAllowed`). An identifier is kept only when it matches `^[a-z][a-z0-9+.-]*$` after lowercasing (filtered in C#), so an Android package with `_` is never matched.
- **AC-7**: `contract/` is regenerated with the new operation, the new error code `auth.id_token_invalid` and `native_client_ids`; `contract export --check` and `generate --check` pass; the operation has a contract case; `RoleCoverageTests`, `ScopeCoverageTests` and the endpoint conventions pass; `ReaderTests` counts one more operation. The generated Dart and TypeScript clients gain `auth.signInWithIdToken`, whose answer both cores adopt as the session with no core change (spec 0020 AC-9, spec 0019).
- **AC-8**: With logs at `Debug`, across every outcome of AC-1 to AC-3, the captured logs, problem bodies, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` and `core.idempotency_keys` hold no ID token, nonce, token hash, email or subject; `auth.used_id_tokens` holds only hashes; `auth.used_id_tokens` sits behind the project wall and `auth.forget_project` removes its rows.

*Test tools*

- **AC-9**: `Orvano.OidcStub` can mint a native ID token: `IssueIdToken(provider, audience, nonceHash, account, lifetime)` in the library, and `POST {issuer}/native_token` (form `aud`, `nonce`, optional `sub`, `email`, `email_verified`, `name`) on its loopback server, both signed `RS256` with the key its JWKS serves. `tools/Orvano.SdkTestServer` also registers an `ios` and an `android` platform `com.orvano.example`, saves `native_client_ids` (`com.orvano.example` for Apple, `stub-ios-client.apps.example.com` for Google), and its file gains `oidc_url` and `app_scheme`. The Dart integration suite signs in with a stub minted token (a new user, then the same subject again), proves a second use answers `auth.id_token_invalid`, and runs `startOAuth` with an app scheme `redirect_url`.

*The package*

- **AC-10**: `sdks/dart/orvano_flutter/` is a Flutter package (`orvano_flutter`, `publish_to: none`, `environment: sdk: ^3.12.0, flutter: ">=3.44.0"`) depending on `orvano` (path), `flutter_secure_storage ^11.2.0`, `google_sign_in ^7.2.0` (it brings the Android and iOS implementations), `google_sign_in_platform_interface ^3.1.0`, `sign_in_with_apple ^8.2.0`, `app_links ^7.2.2`, `flutter_web_auth_2 ^5.1.0`, `crypto ^3.0.6` and `http ^1.5.0`, with dev dependencies `flutter_test` (SDK) and `flutter_lints ^6.0.0`. `package:orvano_flutter/orvano_flutter.dart` exports everything `package:orvano/orvano.dart` exports plus the classes of this spec, never `server.dart`. iOS (13 or later) and Android (API 24 or later) are the supported platforms.
- **AC-11**: `OrvanoFlutter.initialize({required endpoint, required project, OrvanoGoogleOptions? google, String? appScheme, bool handleLinks = true, SessionStorage? sessionStorage, http.Client? httpClient, Duration timeout, int maxAttempts, bool allowInsecureHttp})` builds an `Orvano` (`client`) with spec 0020 AC-1's checks and, unless `sessionStorage` is given, a `SecureSessionStorage`; awaits `client.session.restore()` (an `OrvanoSessionStorageException`, such as a keychain still locked before the first unlock, is caught: `initialize` completes, the client stays unrestored, `AuthStateBuilder` shows signed out, and the next call reads again as spec 0020 AC-10 says; once a read works, a listener that is already there hears `initial` with the session, spec 0020 AC-14); starts link handling when `handleLinks` is true; and answers the `OrvanoFlutter`. A static registry keyed by endpoint plus project makes a second `initialize` for the same pair, while the first is not disposed, throw `StateError`. `appScheme`, when given, must be a valid lowercase URI scheme (`^[a-z][a-z0-9+.-]*$`), else `ArgumentError`. `dispose()` stops link handling and closes the client.
- **AC-12**: `SecureSessionStorage(project)` implements `SessionStorage` over `flutter_secure_storage` under the key `orvano.session.<project>`, with `IOSOptions(accessibility: KeychainAccessibility.first_unlock_this_device, synchronizable: false)` (readable by a refresh in the background after the first unlock, never synced to iCloud or restored to another device) and `AndroidOptions(storageNamespace: 'orvano', resetOnError: true)` (Android's default cipher, in a namespace of its own so a reset never touches the app's own keys). On Android a `PlatformException` from `read()` is tried once more after 300 ms, since a Keystore that fails once may leave the value intact; only when that read fails too is the key deleted and `null` answered (signed out; the plugin already wiped an undecryptable value) (amended 2027-01-01); on iOS a failed read is never a delete and propagates (a locked keychain is not a lost session), so spec 0020 AC-10 applies. No token is written anywhere else (no logs, no shared preferences).
- **AC-13**: `signInWithGoogle({bool createUser = true})`: with `google` options on iOS or Android, it makes a fresh raw nonce (32 bytes from `Random.secure()`, base64url without padding) per call, calls `GoogleSignInPlatform.instance.init(InitParameters(clientId: google.iosClientId (iOS only), serverClientId: google.serverClientId, nonce: <lowercase hex SHA-256 of it>))` before each sign in (both platform implementations only store these fields and reconfigure, checked in `google_sign_in_android` 7.2 and `google_sign_in_ios` 6.3), then `GoogleSignInPlatform.instance.authenticate(AuthenticateParameters())`, posts the answer's `idToken` with the raw nonce to `auth.signInWithIdToken(provider: 'google', …)`, and finally calls `GoogleSignInPlatform.instance.signOut(SignOutParams())` (success or failure) so a later sign in never reuses a cached credential. The package never uses the app facing `GoogleSignIn.instance`, and the docs say the app must not use it either (one process wide plugin). Without `google` options it runs the browser flow (AC-15). It answers the signed in `User` (the `user` of `signInWithIdToken`'s answer), or `null` when the plugin throws `GoogleSignInException` with code `canceled`; a missing `idToken` throws `OrvanoSignInException` `sdk.sign_in_failed`.
- **AC-14**: `signInWithApple({bool createUser = true})`: on iOS it makes a fresh raw nonce (32 bytes from `Random.secure()`, base64url without padding), calls `SignInWithApple.getAppleIDCredential(scopes: [email, fullName], nonce: <hex SHA-256 of it>)` and posts `identityToken`, the raw nonce and the name (`givenName` and `familyName` joined by a space when either is present, cut to 255 characters) to `auth.signInWithIdToken(provider: 'apple', …)`. On Android it runs the browser flow (AC-15). It answers the `User` (the `user` of the answer), or `null` for `SignInWithAppleAuthorizationException` with code `AuthorizationErrorCode.canceled`; a null `identityToken` throws `sdk.sign_in_failed`.
- **AC-15**: The browser flow (Google without `google` options, Apple on Android) needs `appScheme`, else it throws `OrvanoSignInException` `sdk.sign_in_not_configured`. It calls `client.startOAuth(provider: …, redirectUrl: Uri.parse('<appScheme>://auth'), createUser: …)`, opens `authorizationUrl` with `FlutterWebAuth2.authenticate(url: …, callbackUrlScheme: appScheme, options: FlutterWebAuth2Options(preferEphemeral: false))`, passes the returned URL to `client.session.handleLink`, and answers the user (`AuthLinkResult.user`); an `auth.oauth_cancelled` result or the plugin's `PlatformException` code `CANCELED` answers `null`; any other `orvano_error` throws `OrvanoSignInException` with that code. Only this flow handles a return to the app scheme (AC-16 ignores it). When Android kills the app's process while the tab is open, the return reaches no waiting call; the kept verifier is replaced by the next start, and the person taps again.
- **AC-16**: With `handleLinks`, the package listens to `AppLinks().uriLinkStream` (which also delivers the link that opened the app) and passes every link that carries `orvano_action` to `client.session.handleLink`, except a link whose scheme is `appScheme` or whose `orvano_action` is `oauth`, which only the browser flow handles (AC-15), so Android delivering the return twice signs in once; other links are left to the app. Each result is added to `linkResults`, a broadcast `Stream<AuthLinkResult>` that keeps up to 16 results (and errors), oldest dropped first, until its first listener and then delivers to every listener as an ordinary broadcast stream; an `OrvanoException` from `handleLink` is added as a stream error. A `resetPassword` result does nothing else (the app shows its reset screen and calls `auth.resetPassword`). The setup docs and the sample turn off Flutter's own deep linking (`FlutterDeepLinkingEnabled` false in `Info.plist`, `flutter_deeplinking_enabled` false in the Android manifest), so a link with its token is never also pushed to the app's router as a route.
- **AC-17**: A second `signInWithGoogle` or `signInWithApple` while one runs throws `OrvanoSignInException` `sdk.sign_in_in_progress`; a native plugin failure that is not a cancel throws `OrvanoSignInException` `sdk.sign_in_failed` holding the plugin's code (never a token); on a platform other than iOS and Android, native sign in throws `sdk.sign_in_unavailable`. Server problems stay `OrvanoApiException` (spec 0020 AC-5). `OrvanoSignInException.toString()` holds the code and message only.
- **AC-18**: `AuthStateBuilder({OrvanoFlutter? orvano, required Widget Function(BuildContext, AuthState) builder, bool Function(AuthState previous, AuthState next)? buildWhen})` builds first with `AuthState(AuthEvent.initial, client.session.current)` (no empty frame), listens to `client.session.changes`, drops the stream's own first `initial` event, and rebuilds when `buildWhen` answers true; by default when signed in versus signed out changes or the `User` is not `==` the previous one (so a token refresh or a `storageFailed` alone does not rebuild). Without `orvano` it reads the nearest `OrvanoProvider`; with neither it throws a `FlutterError` naming both. It cancels its subscription on dispose and resubscribes when `orvano` changes. `OrvanoProvider(orvano:, child:)` is an `InheritedWidget` with `OrvanoProvider.of(context)` and `maybeOf`.
- **AC-19**: Unit tests (`flutter test`) run every AC-11 to AC-18 path through fakes behind small internal seams for the Google, Apple, browser and link plugins, a fake `FlutterSecureStoragePlatform` installed as the platform instance that records the options it gets and can throw `PlatformException`, and a fake `http.Client` for the server; no test needs a device or a network.

*Sample, CI and docs*

- **AC-20**: `examples/flutter/` (`orvano_example_flutter`, `publish_to: none`) reads `ORVANO_URL`, `ORVANO_PROJECT`, optional `GOOGLE_IOS_CLIENT_ID` and `GOOGLE_SERVER_CLIENT_ID` from `--dart-define`, uses `appScheme: 'com.orvano.example'` (bundle ID and application ID `com.orvano.example`), and offers email and password sign up and sign in, email passcode sign in, Google and Apple, a home screen under `AuthStateBuilder` showing the user's email with a sign out button, and a reset password screen reached from a `reset_password` link. Its iOS project registers the URL scheme, the Apple sign in capability, `FlutterDeepLinkingEnabled` false and `NSAllowsLocalNetworking`; its Android project (`compileSdk 36`, `minSdk 24`, the Android Gradle plugin and Kotlin versions `flutter create` writes on Flutter stable, raised if a plugin asks) registers flutter_web_auth_2's `CallbackActivity` (`android:exported="true"`, `android:taskAffinity=""`) for the scheme and nothing on `MainActivity` for it, sets `flutter_deeplinking_enabled` false, and allows cleartext only in the debug manifest (`usesCleartextTraffic`). It signs up, signs out and signs in with a password and a passcode against the SDK test server on the iOS Simulator and on an Android emulator (the test server binds `127.0.0.1`; the iOS Simulator uses it as is, the emulator reaches it as `10.0.2.2` with `allowInsecureHttp`, which the sample passes only when `ORVANO_URL` is `http`), including a Google sign in, a sign out and a second Google sign in in one process (the browser flow against the stub here; on a real device with real client IDs for the native sheet, a manual check in `verify.md`).
- **AC-21**: A new CI job `flutter` ("Flutter SDK analyze, test and build", on `ubuntu-latest` with `subosito/flutter-action` pinned by commit SHA like the other actions and a pinned Flutter stable version, `actions/setup-java` with Java 17, and the action's pub cache plus a Gradle cache) runs `flutter pub get`, `dart format --set-exit-if-changed` on the package, sample and docs samples, `flutter analyze --fatal-infos` and `flutter test` in `sdks/dart/orvano_flutter`, `flutter analyze --fatal-infos` in `examples/flutter` and `website/samples/flutter`, and `flutter build apk --debug` of the sample. A second job `flutter-floor` ("Flutter SDK on Flutter 3.44") runs `flutter pub get` (no `--enforce-lockfile`, as the Dart floor job), analyze and test of the package on Flutter 3.44. `.github/scripts/ci-changes.sh` gains the output `flutter` (in both `printf` lines and both run everything branches), true for changes under `sdks/dart/`, `examples/flutter/` and `website/samples/flutter/` (also for their `.md` files, since the docs live there), and both jobs run on it; `examples/flutter/` is removed from the `web` and `sdk_integration` inputs that `examples/*` covers today, while `website/samples/flutter/` still sets `web` and `docs_e2e` as every `website/` path does. `.prettierignore` gains `examples/flutter/` and `website/samples/flutter/`, and the pnpm workspace glob `examples/*` does not pick up the Flutter sample (it has no `package.json`).
- **AC-22**: The docs site gains `/docs/sdks/flutter/` in the "SDKs" group with compiled samples from a new `website/samples/flutter/` package (`flutter/app.dart`: initialize, `OrvanoProvider`, `AuthStateBuilder`; `flutter/native_sign_in.dart`: Google, Apple and the passcode), and the setup steps for iOS (URL scheme, Sign in with Apple capability, `GIDClientID` and the reversed client ID scheme) and Android (`CallbackActivity`, the server client ID, the SHA-1 registration, App Links for emailed links), both with Flutter's own deep linking off; the Google page says an iOS token's `aud` may be the iOS client ID or the server client ID, so add the iOS client ID to `native_client_ids`, and that a wrong Android setup shows as a cancel. `startOAuth`'s doc comment says a `redirectUrl` may be a web page or an app scheme. `/docs/start/google-and-apple-sign-in/` gains `native_client_ids` and the app scheme redirect. `sdks/dart/orvano_flutter/README.md`, `examples/flutter/README.md`, `sdks/AGENTS.md` and every change under *Where this spec changes earlier documents* are applied.

## Decision

**Chosen option**: Option 1: a Flutter package that composes the Dart client with secure storage, native Google and Apple through a new ID token endpoint (app nonce, single use), a browser flow back to an app scheme where no native sheet exists, `app_links` for emailed https links, and `AuthStateBuilder`.

Native sheets give ID tokens that Orvano checks itself, recording each one so it works once; everything without a native sheet reuses spec 0022's web flow, now allowed to return to the app's own scheme.

**Implementation skills**: `dart-add-unit-test` (`dart-lang/skills`, `.claude/skills/dart-add-unit-test/`) · `dart-run-static-analysis` (`dart-lang/skills`, `.claude/skills/dart-run-static-analysis/`) · `dart-write-documentation` (`dart-lang/skills`, `.claude/skills/dart-write-documentation/`) · `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`)

**Decisions made with the engineer**:
- **Native plugins**: `orvano_flutter` depends on `google_sign_in` and `sign_in_with_apple` itself, so sign in is one call. Runner up: the app brings the plugins and passes the ID token (lighter, more glue per app).
- **Where no native sheet exists** (Apple on Android, Google without native options): spec 0022's browser flow in an in app browser tab, returning to a custom scheme equal to a registered `ios` or `android` platform identifier. Runner up: return to an https App Link, which needs domain verification files.
- **Emailed links on a phone**: https App Links and universal links on the developer's own domain (a `web` platform, which works today), handled through `app_links`; custom schemes are not accepted in emailed links, since email apps do not make them clickable. Runner up: allow app schemes in emails too.
- **Replay guard**: the app's own nonce (its SHA-256 goes to the provider, the raw value to Orvano) plus single use of every accepted ID token. Runner up: the nonce alone, which lets a leaked token and nonce work again until the token expires.
- **Flutter floor**: 3.44, the lowest the current plugin majors allow, checked by its own CI job. Runner up: 3.47 for `flutter_web_auth_2` 6.
- **CI**: one Linux job that analyzes, tests and builds the sample's debug APK, plus the floor job; iOS is checked locally on the Simulator. Runner up: a macOS runner building for iOS too, about ten times the minutes.
- **Tier**: Beta (it adds a sign in method), so `/test` runs after `/check verify`.

**Decisions made in this spec** (pick, why, runner up):
- **One endpoint per provider for ID tokens**, `POST /v1/auth/oauth/{provider}/id_token`, beside the start, reusing spec 0022's find, join or create step after a token check of its own. Runner up: a field on `auth.sign_in_with_oauth`, which mixes a one time code and a token in one body.
- **Audiences**: the provider row's `client_id` (Google's web client, the `aud` of Android tokens; Apple's Services ID) plus a stored `native_client_ids` list (Google's iOS client IDs, Apple's bundle IDs), set by members like the other provider settings. Runner up: derive Apple's from `ios` platforms, which ties two settings together and still leaves Google's iOS client unset.
- **Nonce format**: the raw nonce is 32 random bytes in base64url, the provider gets the lowercase hex SHA-256, Orvano compares hex to hex. Apple documents hashing the nonce; doing the same for Google keeps one rule. Runner up: the raw nonce to Google, two rules for one check.
- **A fresh Google nonce per sign in** through the platform interface: the app facing `GoogleSignIn.instance.initialize` may run once, but both platform implementations' `init` only store the nonce and reconfigure, so calling `GoogleSignInPlatform.instance.init` before each `authenticate` gives Google the same per call binding as Apple. Runner up: one nonce per process through `initialize`, weaker, and broken when the app or a second client also initializes the plugin. The risk is a future plugin making `init` one shot; the unit tests pin the call order and the docs say the app must not use `GoogleSignIn.instance`.
- **Used tokens are recorded by hash until `exp`** in `auth.used_id_tokens`, inside the sign in transaction, a named outbox exception like spec 0022's flow rows. Runner up: an in memory cache, which a restart or a second instance forgets.
- **One error code for every token check**, `auth.id_token_invalid`, with the failed check named in `detail`, so a wrong audience setting is easy to find without echoing a claim. Runner up: one code per check, six codes nobody branches on.
- **App scheme redirects only for the OAuth start**: the callback's `303` to a custom scheme is what an in app browser tab can catch; emails stay https. Runner up: everywhere a `redirect_url` is taken.
- **App schemes come from the same in memory snapshot as web origins**, through `IsRegisteredAppScheme` on `IProjectDirectory` and a second definer function, so Auth never reads `projects.platforms`. Runner up: a query per start, which breaks the module wall.
- **`OrvanoFlutter` composes `Orvano`** (`client`), because `Orvano` is a `final class`; the native methods sit on `OrvanoFlutter`. Runner up: extension methods on `Orvano` with state in an `Expando`, which hides where the configuration lives.
- **Cancel answers `null`**, not an exception; real failures throw `OrvanoSignInException` (a class of this package, since the Dart SDK's `OrvanoException` is sealed). Runner up: a cancel exception every caller must catch.
- **Keychain accessibility `first_unlock_this_device`**, so a refresh after the first unlock works in the background and a backup never carries the session to another phone. Runner up: the plugin default `unlocked`, which fails background refreshes.
- **A value that cannot be decrypted is a sign out**, not a crash (Android keystore loss after a restore). Runner up: throw, which keeps an app from starting.
- **`AuthStateBuilder` skips token refreshes by default** (`buildWhen`), since a refresh changes nothing the UI shows. Runner up: rebuild on every event, a full rebuild every 15 minutes.
- **`linkResults` holds events until its first listener**, because the link that opened the app arrives before the first frame. Runner up: a plain broadcast stream, which drops it.
- **The link listener ignores returns to the app scheme and `oauth` links**, which only the browser flow handles, so Android delivering the return to both the tab and `app_links` signs in once whatever the order. Runner up: a set of handled tokens, which breaks when `app_links` wins the race (the browser flow then finds no verifier).
- **Default HTTP client**: the Dart SDK's `http.Client()`; an app may pass `cupertino_http` or `cronet_http` through `httpClient`. Runner up: native clients by default, two more heavy dependencies.
- **No new web, macOS or desktop support** in this feature; native calls there throw `sdk.sign_in_unavailable`. Runner up: wire `startOAuth` with a page redirect on Flutter web now, which needs its own link flow.
- **The sample's checks on a simulator** cover password and passcode (and Google's browser flow against the stub on iOS); native Google and Apple sheets need real credentials, so their path is proven by unit tests with fake plugins and by the Dart integration suite with stub minted tokens. Runner up: real test credentials in CI, a secret to manage for little gain.
- **References**: none.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0022, *Handed to later specs*, feature 26 | A `client` endpoint for native ID tokens with extra audiences; custom scheme redirects | Done by AC-1 to AC-5 |
| Spec 0022, provider body and `PATCH` | `client_id`, settings, `has_secret`, `callback_url` | Adds `native_client_ids` (AC-4) |
| Spec 0022, AC-4 (`redirect_url` of the start) | A web origin, `https` or loopback | Also a registered app scheme (AC-5) |
| Spec 0012, `projects.list_web_origins` notes | The snapshot holds web origins only, "never a mobile identifier" | A second function, `projects.list_app_schemes()`, adds `ios` and `android` identifiers to the snapshot for app scheme redirects (AC-6) |
| Spec 0012, *Platform identifiers* | `ios` and `android` identifiers are stored and shown only | They are also app schemes for the OAuth start |
| Spec 0021, *Handed to later specs*, feature 26 | Deep links for the magic link; custom schemes need a redirect rule | Emailed links stay https (App Links); custom schemes only for the OAuth start |
| Spec 0016, *Handed to later specs*, feature 26 | Store the refresh token in secure storage | Done by AC-12 |
| Spec 0020, *Handed to later specs*, feature 26 | Secure storage, `AuthStateBuilder`, deep links, native HTTP clients | Done (AC-11 to AC-18); native HTTP clients stay opt in |
| Spec 0016, `auth.forget_project` and the trim | Through spec 0022 | Also `auth.used_id_tokens` |
| Root `AGENTS.md`, outbox exceptions | Through spec 0024 | Adds the used ID token rows (written by the native sign in, riding on its `user_session.created`, and deleted by the trim) |
| Design spec, `orvano_flutter` row | "realtime `Stream`s" | Realtime streams come with features 49 and 50 |
| Design spec, repo layout | `dart/orvano_flutter/` | As is; the sample lives in `examples/flutter/` |
| Scope, feature 26 | Needs a decision | Links this spec; `· Beta` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Auth/OAuth/` | `IdTokenSignInEndpoint` (AC-1 to AC-3), `IdTokenCheck` (signature, issuer, audience, expiry, subject, nonce), `UsedIdTokenStore`; `OAuthSignIn`'s find, join or create step factored so both sign ins call it with verified claims; `OAuthProviderRules`, `OAuthProviderStore`, `OAuthProviderEndpoints` (`native_client_ids`); `OAuthStartEndpoint` and `OAuthCallbackEndpoint` (app schemes) |
| `…/Auth/EmailLinks/RedirectLink.cs` | Accepts an app scheme URL when the caller allows it (the start and the callback only) |
| `…/Auth/` | `AuthErrors.IdTokenInvalid`, `AuthModule` (the endpoint), `TrimUserSessionsJob`, `SigningKeyJobs` (`forget_project`), `AuthMetrics` (`orvano.auth.id_token_sign_ins` by provider and outcome), `InitialAuth` regenerated |
| `server/src/Modules/Orvano.Modules.Projects/` | `projects.list_app_schemes()` in `InitialProjects` (regenerated), the snapshot gains app schemes |
| `server/src/Orvano.Contracts/IProjectDirectory.cs` | `bool IsRegisteredAppScheme(ProjectId projectId, string scheme)` |
| `server/src/Orvano.Wire/Events/OAuthProviderUpdated.cs` | Doc comment names `native_client_ids` |
| `server/tests/` | The classes in *Critical test scenarios*; the allow list tests name the new function |
| `tools/Orvano.OidcStub/` | `IssueIdToken`, `POST {issuer}/native_token` |
| `tools/Orvano.SdkTestServer/` | The two platforms, `native_client_ids`, `oidc_url` and `app_scheme` in the file |
| `contract/`, `sdks/*/generated/`, `tools/Orvano.SdkGen.Tests` | Regenerated; the operation count |
| `sdks/dart/orvano/test/integration/` | AC-9's cases |
| `sdks/dart/orvano_flutter/` (new) | `pubspec.yaml`, `analysis_options.yaml`, `README.md`, `lib/orvano_flutter.dart`, `lib/src/` (`orvano_flutter.dart`, `secure_session_storage.dart`, `google.dart`, `apple.dart`, `browser_flow.dart`, `links.dart`, `nonce.dart`, `auth_state_builder.dart`, `orvano_provider.dart`, `errors.dart`, `seams.dart`), `test/` |
| `examples/flutter/` (new) | The sample app with `ios/` and `android/`, `README.md` |
| `website/samples/flutter/` (new), `website/src/content/docs/docs/sdks/flutter.mdx`, `astro.config.mjs`, `start/google-and-apple-sign-in.mdx` | The page, the sidebar entry, the samples |
| `.github/workflows/ci.yml`, `.github/scripts/ci-changes.sh` | The `flutter` and `flutter-floor` jobs, the `flutter` output |
| `.gitignore` | Flutter build folders under `examples/flutter/` and the package |
| `docs/design/spec.md`, specs 0012, 0016, 0020, 0021, 0022, root and `sdks/` `AGENTS.md`, `docs/scope/sdks.md` | The amendments above |

### Data model

Schema `auth`; `InitialAuth` regenerated once with the hand written SQL carried across.

**`auth.used_id_tokens`** (new, project wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `project_id` | `uuid` | no | Primary key `(project_id, token_hash)` |
| `token_hash` | `bytea` | no | `SHA256(UTF8(id_token))`, 32 bytes (check) |
| `provider` | `text` | no | Check `IN ('google', 'apple')` |
| `expires_at` | `timestamptz` | no | The token's `exp`. Index `ix_used_id_tokens_expires_at` for the trim |
| `created_at` | `timestamptz` | no | |

The project wall policy and grants are written in `InitialAuth`'s hand written SQL like the other wall tables, carried across the regeneration.

**`auth.oauth_providers`** (changed): `native_client_ids text[] NOT NULL DEFAULT '{}'`, check `cardinality(native_client_ids) <= 10`.

Schema `projects`: no table change; the new function only (`InitialProjects` regenerated).

**Relationships**: a used token belongs to a project and names no user. Nothing references another module's table.

**State**: a used token row exists from the sign in that accepted the token until the trim after its `exp`; it never changes.

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/auth/oauth/{provider}/id_token` (`auth.sign_in_with_id_token`) | POST | `Orvano-Project`; `id_token: SecretValue` (req), `nonce: SecretValue` (req), `name: string` (opt), `create_user: bool` (opt) | `201`, `Location: /v1/auth/session`, token body | anonymous (`client`) | `400` `auth.id_token_invalid`, `400` validation, `409` `auth.oauth_provider_disabled`, `403` `auth.oauth_email_unverified`, `409` `auth.identity_conflict`, `403` `auth.oauth_no_account`, `429`, `503` `auth.oauth_provider_unavailable`, `503` `auth.busy` |
| `/v1/oauth_providers/{provider}` (`oauth_provider.update`) | PATCH | adds `native_client_ids: string[]` (opt) | provider body with `native_client_ids` | developer | `400` on `native_client_ids` |
| `/v1/auth/oauth/{provider}` (`auth.start_oauth`) | POST | `redirect_url` may be an app scheme URL | unchanged | anonymous | `400` `origin_not_registered` |

**Package surface** (`package:orvano_flutter/orvano_flutter.dart`):

```dart
final class OrvanoFlutter {
  static Future<OrvanoFlutter> initialize({
    required String endpoint,
    required String project,
    OrvanoGoogleOptions? google,
    String? appScheme,
    bool handleLinks = true,
    SessionStorage? sessionStorage,   // default SecureSessionStorage(project)
    http.Client? httpClient,
    Duration timeout = const Duration(seconds: 30),
    int maxAttempts = 3,
    bool allowInsecureHttp = false,
  });
  Orvano get client;
  Future<User?> signInWithGoogle({bool createUser = true});
  Future<User?> signInWithApple({bool createUser = true});
  Stream<AuthLinkResult> get linkResults;
  Future<void> dispose();
}

final class OrvanoGoogleOptions {
  const OrvanoGoogleOptions({this.iosClientId, required this.serverClientId});
  final String? iosClientId;      // iOS OAuth client ID (else GIDClientID in Info.plist)
  final String serverClientId;    // the web client ID saved as the provider's client_id
}

final class SecureSessionStorage implements SessionStorage { SecureSessionStorage(String project); }
final class OrvanoSignInException implements Exception { final String code; final String message; }
final class OrvanoProvider extends InheritedWidget { static OrvanoFlutter of(BuildContext c); static OrvanoFlutter? maybeOf(BuildContext c); }
final class AuthStateBuilder extends StatefulWidget { … AC-18 … }
```

### Request flow: native sign in

1. App: make a raw nonce for this sign in; hand `hex(SHA256(raw))` to the plugin (Google: `GoogleSignInPlatform.instance.init` first); get the ID token.
2. App: `client.auth.signInWithIdToken(provider:, idToken:, nonce: raw, name:, createUser:)`; the Dart core adopts the answer as the session and writes it to secure storage.
3. Server: validate the body; provider on (`409` else); `OAuthGate`; limiter allows (`429` else); keys from discovery (`503` else); check signature, issuer, audience, expiry, subject, nonce (`400` `auth.id_token_invalid` else, counted); signing key ensured; transaction: insert the used token (`ON CONFLICT DO NOTHING`; zero rows: `400` `used`, counted), then spec 0022's find, join or create with the claims, the session, the events; commit; `201`.
4. App (Google): `GoogleSignInPlatform.instance.signOut(SignOutParams())`.

### Request flow: browser sign in

1. `client.startOAuth(provider:, redirectUrl: '<appScheme>://auth')` (the verifier is kept in the session storage value, spec 0022).
2. `FlutterWebAuth2.authenticate(url: authorizationUrl, callbackUrlScheme: appScheme)`: the provider, then Orvano's callback, which `303`s to `<appScheme>://auth?orvano_token=…&orvano_action=oauth`.
3. `client.session.handleLink(returned)`: `auth.signInWithOauth` with the verifier; the session is adopted. The token is remembered for AC-16.

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| ID token sign in | Accepted audiences | `auth.oauth_providers.client_id` plus `native_client_ids` |
| ID token sign in | Issuer and signing keys | The provider's discovery document (`Auth:OAuth:<Provider>:DiscoveryUrl`, spec 0022) |
| ID token sign in | Expected nonce claim | Lowercase hex of `SHA256(UTF8(request nonce))` |
| ID token sign in | Subject, email, verified, name | Token claims `sub`, `email`, `email_verified`, `name`; else the request's `name` |
| ID token sign in | `used_id_tokens.expires_at` | The token's `exp` |
| ID token sign in | Session method | The `{provider}` path value |
| ID token sign in | `detail` of `auth.id_token_invalid` | The name of the first failed check |
| App scheme check | Registered schemes | `projects.list_app_schemes()` through the snapshot |
| `signInWithGoogle` | `clientId`, `serverClientId` | `OrvanoGoogleOptions` (from the app's config; `serverClientId` is the provider's `client_id`) |
| `signInWithGoogle` | Raw nonce | 32 bytes from `Random.secure()`, made per call |
| `signInWithGoogle`, `signInWithApple` | The returned `User` | `signInWithIdToken`'s answer `.user`; the browser flow's `AuthLinkResult.user` |
| `signInWithApple` | Raw nonce | 32 bytes from `Random.secure()`, made per call |
| `signInWithApple` | `name` | The credential's `givenName` and `familyName` |
| Browser flow | `redirectUrl`, `callbackUrlScheme` | `appScheme` from `initialize` |
| `SecureSessionStorage` | Key, options | `orvano.session.` plus the project ID; the options of AC-12 |
| `initialize` registry | Key | Endpoint plus project |
| Link handling | Links | `AppLinks().uriLinkStream` |
| `AuthStateBuilder` | First state | `client.session.current` |
| Sample | Endpoint, project, Google IDs | `--dart-define` values |
| SDK test server | `oidc_url`, `app_scheme` | The stub's `BaseUrl`; the constant `com.orvano.example` |

### Key invariants

- An ID token signs in at most once per project; a refused token leaves no record.
- A token is accepted only for an audience the project set, and only with the nonce whose hash it carries.
- An app scheme redirect is only ever the target of the OAuth callback's `303`, never of an email.
- Tokens live only in the Dart client's memory and in secure storage; the Flutter package logs nothing.
- One sign in at a time per `OrvanoFlutter`; a return to the app scheme is handled only by the browser flow that started it.
- Generated code still knows nothing about HTTP; the Flutter package adds no request path of its own beyond the generated `signInWithIdToken` and spec 0022's `startOAuth`.

### Security model

- **Token checks**: `RS256` signature against the provider's published keys, exact issuer, an audience the project's members saved, 1 minute skew, nonce bound to the app's secret raw value, single use by hash until expiry. `none`, `HS*` and every other algorithm are refused.
- **Who may set audiences**: developers and admins through `management`, viewers read (spec 0022's provider rule); a server key cannot.
- **Replay**: a leaked token is useless once used; one never used still needs its raw nonce, made fresh for each sign in and sent only in the sign in body over TLS.
- **App schemes**: only identifiers the project registered; another app can claim the same custom scheme on a phone, so the returned code is still bound to the PKCE verifier the starting app holds (spec 0022), and a code caught by another app is useless.
- **Storage**: keychain `first_unlock_this_device`, Android keystore backed encryption; nothing in shared preferences or logs. On iOS the keychain survives an uninstall, so a reinstalled app may restore the old session (documented).
- **Rate limits**: the shared `"user_tokens"` limiter counts invalid tokens; feature 27 adds its own through `OAuthGate`.
- **No compliance scope** beyond spec 0022's (email addresses already held).

### Configuration required

No new server setting. The developer saves `native_client_ids` on each provider and registers `ios` and `android` platforms whose identifiers are the app scheme. The app passes `OrvanoGoogleOptions` and `appScheme` to `initialize`. The sample reads `ORVANO_URL`, `ORVANO_PROJECT`, `GOOGLE_IOS_CLIENT_ID`, `GOOGLE_SERVER_CLIENT_ID` from `--dart-define`.

### Observability

`orvano.auth.id_token_sign_ins` (counter, tags `provider` and `outcome`: `success`, `invalid`, `refused`, `limited`). A failed check logs at `Information` with the project, the provider and the check name, never a claim or the token. The package writes no logs.

### Critical test scenarios

- ID token sign in (`IdTokenSignInTests`, the stub): new user, same subject again, join by verified email, Apple name from the body, Google name from the claim, each audience source (`client_id`, a native ID), verifies **AC-1**
- Each failing check (wrong key, `HS256`, `none`, wrong issuer, unknown audience, expired, future `iat`, empty `sub`, wrong nonce, nonce hashed raw instead of hex), each body error, disabled provider, discovery down, the limiter at 61, the gate called, verifies **AC-2**
- Single use: the same token twice; two parallel sign ins; a refused token used again gets the same refusal; a dry run records nothing; the trim deletes expired rows; `forget_project`, verifies **AC-3**, **AC-8**
- Provider `PATCH` with `native_client_ids`: valid, 11 entries, a duplicate, an empty string, `null`, absent keeps, the audit diff, verifies **AC-4**
- Start with an app scheme: registered `ios`, registered `android`, unregistered, a package with `_`, an `http` scheme unaffected; the callback `303` to the scheme; the platform removed before the callback; an emailed link with a custom scheme still refused, verifies **AC-5**, **AC-6**
- Logs and tables hold no token, nonce, email or subject; contract cases; coverage tests, verifies **AC-7**, **AC-8**
- Dart integration: stub minted Google and Apple tokens, a reused token, `startOAuth` to the app scheme, verifies **AC-9**
- Flutter unit tests: initialize (storage restored, a second initialize, a bad scheme), secure storage (key, accessibility, an undecryptable value), Google (initialize once, nonce hash, sign out after success and failure, cancel), Apple (fresh nonce per call, name joined, cancel), browser flow (no scheme, cancel, `auth.oauth_cancelled`, another error, success), links (initial link buffered, non Orvano link ignored, duplicate token ignored, error as stream error), concurrency, `AuthStateBuilder` (first frame, rebuilds, no rebuild on refresh, provider lookup, missing provider), verifies **AC-10** to **AC-19**
- Sample on the iOS Simulator and an Android emulator against the SDK test server: sign up, sign out, sign in with password and passcode, Google's browser flow against the stub on iOS, verifies **AC-20**
- CI: both jobs green, the APK builds, `ci-changes.sh` maps the paths, verifies **AC-21**
- Docs: the page builds and the samples analyze, verifies **AC-22**

### Handed to later specs

| Feature | What it takes over |
|---|---|
| 27. Auth abuse protection | Limits for the ID token endpoint through `OAuthGate` |
| 28. User management and sign in methods page | Edits `native_client_ids` on the provider page. Done by spec 0027 (AC-19): on the Google and Apple cards of the Sign in methods page |
| 40. Release pipeline | Publishes `orvano_flutter` (removes `publish_to: none`) |
| 49, 50. Realtime | Realtime `Stream`s on `OrvanoFlutter` |
| A later Flutter web and desktop spec | `startOAuth` with a page redirect on the web, desktop storage and browser flow |

## Build plan

Tracer Bullet: first one thin thread from a stub minted Apple token through the new endpoint to a Flutter package whose `signInWithApple` (on a fake plugin) adopts the session into secure storage, with CI running the package; then each strand thickened.

1. The thread: `auth.used_id_tokens` and `native_client_ids` in a regenerated `InitialAuth`; `IdTokenCheck` and the endpoint with the find, join or create step factored out of `OAuthSignIn`; `PATCH` `native_client_ids`; the stub's `IssueIdToken`; the contract and SDKs regenerated; the package skeleton with `OrvanoFlutter.initialize`, `SecureSessionStorage`, `signInWithApple` on iOS behind a seam; the `flutter` CI job and `ci-changes.sh`, satisfies **AC-1**, **AC-4**, **AC-7**, **AC-10**, **AC-11**, **AC-12**, **AC-14**, **AC-21** (first cases)
2. Token checks in full, single use, the limiter, the gate, the trim, `forget_project`, metrics and the no leak test, satisfies **AC-2**, **AC-3**, **AC-8**
3. App scheme redirects: `projects.list_app_schemes()`, the snapshot, `IsRegisteredAppScheme`, the start and callback rule, the SDK test server platforms and file fields, the stub's `native_token`, the Dart integration cases, satisfies **AC-5**, **AC-6**, **AC-9**
4. The package in full: Google, the browser flow, links and `linkResults`, the sign in rules and errors, `OrvanoProvider` and `AuthStateBuilder`, all unit tests, satisfies **AC-13** to **AC-19**
5. The sample app for iOS and Android, the APK build and the floor job in CI, satisfies **AC-20**, **AC-21**
6. Docs and close: the Flutter page and samples, the Google and Apple page, READMEs, the amendments, the scope, satisfies **AC-22**

## Consequences

**Positive**:
- A Flutter app signs in with Google and Apple natively, stays signed in across restarts with tokens in secure storage, and routes by auth state with one widget.
- Android users can sign in with Apple, and Google works even before a developer sets up native client IDs, through the browser flow.
- The ID token endpoint also serves React Native and any other native client through the generated TypeScript and Dart methods.

**Negative / tradeoffs**:
- Every app pulls the GoogleSignIn and Apple plugins, and Google sign in fails at runtime until the iOS client ID and URL scheme are configured.
- A second definer function widens what the Projects snapshot holds, and the start must check two kinds of redirect.
- `auth.used_id_tokens` grows with sign ins until the daily trim; one more named outbox exception.
- The per call Google nonce leans on the platform interface's `init` staying repeatable, which its documentation does not promise.
- Android Google sign in hides a wrong SHA-1 or server client ID behind a cancel; the docs say so.
- No macOS, web or desktop support yet; the package compiles there but native sign in throws.
- CI gains two jobs with an Android build, the slowest after the images and the integration job; iOS is proven only locally.
- `initialize` (`AuthStateBuilder`'s first frame) waits for one keychain read at startup.
- On iOS, a reinstall can restore the old session from the keychain.

**Neutral**:
- `InitialAuth` and `InitialProjects` are regenerated; recreate dev databases. Feature 27 regenerates `InitialAuth` too; whoever merges second regenerates again.
- The sample lives beside the Next.js one in `examples/`.

## Follow-up

- [ ] Flutter web and desktop: the page redirect flow, storage and the browser flow there (a later spec).
- [ ] Clear a session restored after an iOS reinstall, if users report it (a first run flag).
- [x] A console field for `native_client_ids` on feature 28's Sign in methods page. Done by spec 0027.
