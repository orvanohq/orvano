# Orvano Flutter sample

A small Flutter app for iOS and Android built on `orvano_flutter` ([spec 0025](../../docs/specs/0025-flutter-sdk/index.md)): sign up and sign in with a password, sign in with an emailed code, Google and Apple, a home screen under `AuthStateBuilder` with a sign out button, and a reset password screen reached from a `reset_password` link.

Its bundle ID and application ID are `com.orvano.example`, which is also its `appScheme`: the browser sign in returns to `com.orvano.example://auth`.

## What is set up

- **iOS** (`ios/Runner/`): the URL scheme `com.orvano.example`, the Sign in with Apple capability (`Runner.entitlements`), `FlutterDeepLinkingEnabled` false, and `NSAllowsLocalNetworking` for a local server.
- **Android** (`android/app/`): `compileSdk 36`, `minSdk 24`, flutter_web_auth_2's `CallbackActivity` for the scheme (nothing on `MainActivity` for it), `flutter_deeplinking_enabled` false, and cleartext traffic allowed only in the debug manifest.

For your own app, add the reversed iOS client ID as a URL scheme and an App Links intent filter for your domain; the docs page `/docs/sdks/flutter/` has the steps.

## Run it against a local Orvano

Start the SDK test server from the repository root (it needs Docker). It writes `.sdk-test-server.json` with the address, the project and the OIDC stub, and it registers `com.orvano.example` as an `ios` and an `android` platform:

```bash
dotnet run --project tools/Orvano.SdkTestServer
```

Then, with the values from that file:

```bash
# iOS Simulator: the test server listens on 127.0.0.1, which the simulator shares.
flutter run -d "iPhone 17" --dart-define=ORVANO_URL=http://127.0.0.1:PORT --dart-define=ORVANO_PROJECT=prj_...

# Android emulator: the host's 127.0.0.1 is 10.0.2.2 there.
flutter run -d emulator-5554 --dart-define=ORVANO_URL=http://10.0.2.2:PORT --dart-define=ORVANO_PROJECT=prj_...
```

The app passes `allowInsecureHttp` only when `ORVANO_URL` is `http`. Without Google client IDs, "Continue with Google" runs the browser flow, which against the test server goes to its OIDC stub (on iOS; the emulator cannot reach the stub's `127.0.0.1` address).

The emailed code arrives in the test server's Mailpit; its address is in `.sdk-test-server.json`.

## The native Google sheet

Pass your Google client IDs to use Google's native sheet instead of the browser:

```bash
flutter run --dart-define=ORVANO_URL=https://orvano.example.com --dart-define=ORVANO_PROJECT=prj_... \
  --dart-define=GOOGLE_IOS_CLIENT_ID=1234-ios.apps.googleusercontent.com \
  --dart-define=GOOGLE_SERVER_CLIENT_ID=1234-web.apps.googleusercontent.com
```

This needs a real Google project with an iOS client (and its reversed client ID as a URL scheme) and an Android client for `com.orvano.example` with your debug key's SHA-1, so it is a manual check, not part of CI.

## Commands

```bash
flutter pub get
flutter analyze --fatal-infos
flutter build apk --debug
```

CI runs these in the `flutter` job.
