# 0025. Flutter SDK: rationale

The decision record behind [index.md](index.md). `/develop` builds from the index; this file says why.

## Context

Features 21 to 24 gave Orvano sign in methods and a pure Dart client that keeps a session through a storage it does not own. A Flutter app still has to put the tokens somewhere safe, show Google's and Apple's own sign in sheets, catch the emailed links that open the app, and route its screens by whether someone is signed in. Each app writing that glue gets the security wrong in a different way: tokens in shared preferences, an ID token accepted without its audience checked, a link handled twice.

Native sheets do not run Orvano's web flow. Google's and Apple's mobile SDKs hand the app an ID token (a signed statement of who signed in, issued for the app's own client ID or bundle ID), and spec 0022 left the server side of that to this feature: a `client` endpoint that checks such a token and reuses the find, join or create step. That endpoint is the sharpest edge of the feature. An ID token travels through the app, so whoever holds one could try to post it again; the token's audience is the app's own client, which Orvano does not know unless the project says so; and the plugins constrain how a nonce (a one time value the app asks the provider to sign into the token) can be set: `google_sign_in` 7's app facing API takes it only in an `initialize` that may run once per process, though the platform implementations under it accept a new one before each sign in.

Not every platform has a native sheet. Apple has none on Android, and a developer may not have set up Google's native client yet. Spec 0022's web flow works there, but its return address must today be a web origin, and an in app browser tab can only hand control back to the app through a custom URL scheme or a verified https link. Emailed links have the opposite constraint: email apps do not make custom schemes clickable, so those must stay https.

The package floor and CI cost pull too. The newest plugin majors need Flutter 3.44, and the Dart package already proves a floor (3.8) in its own job. An Android build in CI catches Gradle and plugin breaks; an iOS build needs a macOS runner at about ten times the minutes. Not deciding means every Flutter user writes their own unsafe glue, and the scope's promise (native sign in, secure storage, deep links, `AuthStateBuilder`, a sample on iOS and Android) stays open.

## Options considered

### Option 1: a package that composes the Dart client, with a new ID token endpoint and an app scheme browser flow

`orvano_flutter` depends on the sign in plugins, `flutter_secure_storage`, `app_links` and `flutter_web_auth_2`. Native sheets give ID tokens to a new `POST /v1/auth/oauth/{provider}/id_token`, which checks signature, issuer, the project's saved audiences, expiry and a nonce whose hash the token carries, records each token so it works once, and reuses spec 0022's find, join or create step. Where no sheet exists the package runs spec 0022's web flow in an in app browser tab returning to the app's scheme, which the server accepts when it matches a registered `ios` or `android` platform. Emailed links stay https and arrive through `app_links`.

**Pros**:
- One call per sign in method; every security check lives on the server once and serves any native client.
- Reuses spec 0022's flow, PKCE, find, join or create step and refusals, so behavior matches the web.
- Single use closes replay, and a fresh nonce per sign in (through the platform interface for Google) binds each token to the call that asked for it.

**Cons**:
- A new endpoint, a new table, a new definer function and a widened snapshot on the server.
- Every app pulls both sign in plugins.

### Option 2: browser flow everywhere, no native sheets

The package runs spec 0022's web flow in an in app browser tab on every platform, returning through an app scheme. No ID token endpoint.

**Pros**:
- No new sign in endpoint or table; one flow to test.
- No Google or Apple SDK in the app.

**Cons**:
- Breaks the design spec's "native Sign in with Apple and Google sign in where available".
- Apple's App Review expects the native Sign in with Apple sheet; a browser tab is a worse experience on iOS.
- Every sign in leaves the app for a tab, slower and less trusted by users.

### Option 3: the app brings the plugins and posts the token (thin package)

`orvano_flutter` adds secure storage, links and `AuthStateBuilder` only, plus a documented `signInWithIdToken`; each app wires `google_sign_in` and `sign_in_with_apple` itself and handles the nonce.

**Pros**:
- Lighter dependencies; apps without Google or Apple pull neither.
- The package never chases plugin API changes.

**Cons**:
- Every app writes the nonce and sign out handling, where mistakes are security bugs.
- The scope asks for native sign in in the package.

### Option 4: server issued nonces for native tokens

As Option 1, but the app first asks Orvano for a nonce (a flow row), passes it to the provider, and the sign in consumes the row, so no used token table is needed.

**Pros**:
- The strongest binding: each token answers a nonce Orvano issued minutes before.
- Reuses `auth.oauth_flows`.

**Cons**:
- `google_sign_in` 7's app facing API sets the nonce once per process; reaching a fresh one per sign in means going through the platform interface anyway, and then the server round trip buys little over the app's own fresh nonce plus single use.
- One more round trip before every native sign in, and flow rows for every sheet a person opens and closes.

## Rationale

Option 1 is the only one that meets the scope and the design spec at once: native sheets where they exist, the web flow where they do not, tokens in secure storage, links handled. The forces that shaped it are the token's travel through the app and the plugins' limits. Because an ID token passes through the app, the check must sit on the server, and because `google_sign_in`'s app facing API fixes its nonce for the process, a server issued nonce (Option 4) would need the platform interface anyway and an extra round trip; the app's own fresh nonce per sign in plus recording each accepted token by hash until it expires gives single use for both providers with one small table the daily trim keeps short. The app's own nonce, hashed to the provider, still binds a token to the app instance that asked for it, which is exactly Apple's documented pattern, and using the same hex hash for Google keeps one rule on the server.

The audience is the other sharp edge: Android Google tokens carry the web client ID (the provider's `client_id`), iOS Google tokens carry the iOS client ID, and Apple's native tokens carry the bundle ID. A stored `native_client_ids` list on the provider row, set by members like every other provider setting, covers all three without guessing from platform registrations. Option 3 would push the nonce and audience mistakes into every app, and Option 2 fails App Review expectations and the design spec.

For the browser fallback, a custom scheme equal to a registered mobile platform identifier is the smallest server change that an in app browser tab can catch, and the PKCE verifier the starting app holds (spec 0022) makes a code caught by another app on the phone useless. Emailed links stay https because email apps do not linkify custom schemes, and an https App Link on the developer's domain already passes spec 0018's rule. The Flutter floor follows the plugins (3.44), checked by its own job as the Dart floor is, and CI builds the Android sample on Linux while iOS stays a local Simulator check, trading a gap in CI for a tenth of the minutes.

Smaller calls keep the package predictable: composing `Orvano` (a `final class`) instead of extending it, `null` for a cancelled sheet, a buffered `linkResults` so the link that opened the app is not lost, ignoring a link token already handled so Android's double delivery signs in once, keychain accessibility that lets background refreshes work without leaving the device, and treating an undecryptable stored value as signed out rather than a crash.
