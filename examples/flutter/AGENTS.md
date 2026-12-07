# Flutter sample

## Overview

A small Flutter app for iOS and Android on `orvano_flutter` ([spec 0025](../../docs/specs/0025-flutter-sdk/index.md)): password sign up and sign in, the emailed code, Google and Apple, a home screen under `AuthStateBuilder`, and a reset password screen opened from a link. `README.md` maps its setup. It is the real app `/check verify` runs for feature 26 on the iOS Simulator and an Android emulator.

## Commands

```bash
cd examples/flutter && flutter pub get && flutter analyze --fatal-infos && flutter build apk --debug
flutter run -d <simulator> --dart-define=ORVANO_URL=http://127.0.0.1:<port> --dart-define=ORVANO_PROJECT=prj_...   # values from .sdk-test-server.json
flutter run -d emulator-5554 --dart-define=ORVANO_URL=http://10.0.2.2:<port> --dart-define=ORVANO_PROJECT=prj_...  # the host's loopback on the emulator
```

## Conventions

- The bundle ID, the application ID and the `appScheme` are all `com.orvano.example`, the `ios` and `android` platforms the SDK test server registers. Change one and you change all three.
- Settings come only from `--dart-define` (`ORVANO_URL`, `ORVANO_PROJECT`, and optionally `GOOGLE_IOS_CLIENT_ID` and `GOOGLE_SERVER_CLIENT_ID`); `allowInsecureHttp` is passed only when `ORVANO_URL` is `http`. Without Google IDs, Google runs the browser flow.
- Flutter's own deep linking is off on both platforms (`FlutterDeepLinkingEnabled`, `flutter_deeplinking_enabled`), so links reach the package and not the router. On Android the scheme belongs to flutter_web_auth_2's `CallbackActivity`, never `MainActivity`; cleartext traffic is allowed only in the debug manifest.
- The app reaches the package by path (`../../sdks/dart/orvano_flutter`), as the docs samples do.
- CI: `ci-changes.sh` maps `examples/flutter/` to the `flutter` job only (format, analyze, debug APK), never `web` or `sdk_integration`. Signing in on a device needs real Google and Apple client IDs, so that stays a manual check.
- An Android emulator for local checks needs about 4 GB and `-gpu host`; with software rendering it drops typed keys.

## Related specs

- [0025 Flutter SDK](../../docs/specs/0025-flutter-sdk/index.md)
- [0022 Google and Apple sign in](../../docs/specs/0022-google-apple-sign-in/index.md): the browser flow it falls back to

_Drafted by /sync from the introducing change, worth a quick human pass._
