# orvano_flutter

Orvano for Flutter apps on iOS and Android ([spec 0025](../../../docs/specs/0025-flutter-sdk/index.md)). It wraps the Dart client (`package:orvano`) and adds what a phone app needs:

- the session kept in the iOS keychain or Android's encrypted storage (`SecureSessionStorage`),
- Google sign in with the native sheet, Apple sign in with Apple's sheet on iOS, and a browser tab sign in for the rest,
- emailed links (verify email, magic link, reset password) handled as they open the app,
- `OrvanoProvider` and `AuthStateBuilder`, so screens follow the sign in state.

Add it with `flutter pub add orvano_flutter:<version>`, naming the version your server runs: they share one number, and until the first stable release a plain `flutter pub add` picks an old package. MIT licensed.

## Use it

```dart
final orvano = await OrvanoFlutter.initialize(
  endpoint: 'https://orvano.example.com',
  project: 'prj_01j...',
  google: const OrvanoGoogleOptions(
    iosClientId: '1234-ios.apps.googleusercontent.com',
    serverClientId: '1234-web.apps.googleusercontent.com',
  ),
  appScheme: 'com.example.app',
);

runApp(OrvanoProvider(orvano: orvano, child: const MyApp()));
```

Then `orvano.signInWithGoogle()`, `orvano.signInWithApple()`, `orvano.client.auth.signInWithPassword(...)`, and `AuthStateBuilder(builder: (context, state) => ...)`. Each sign in answers the user, or null when the person cancels.

The full setup for iOS and Android (URL scheme, Sign in with Apple, Google client IDs, App Links, turning off Flutter's own deep linking) is on the docs page `/docs/sdks/flutter/`, and `examples/flutter/` is a working app.

Two rules worth knowing:

- Do not use the `google_sign_in` package's `GoogleSignIn.instance` in the same app: the plugin is one per process, and this package configures it before each sign in.
- Turn off Flutter's deep linking (`FlutterDeepLinkingEnabled` false in `Info.plist`, `flutter_deeplinking_enabled` false in the Android manifest), so a link with its token never reaches your router as a route.

## Folders

| Path | What it is |
|---|---|
| `lib/orvano_flutter.dart` | The library: everything `package:orvano/orvano.dart` exports plus this package's classes, never the server library |
| `lib/src/orvano_flutter.dart` | `OrvanoFlutter` (initialize, Google, Apple, the browser flow, links) and `OrvanoGoogleOptions` |
| `lib/src/secure_session_storage.dart` | `SecureSessionStorage` over `flutter_secure_storage` |
| `lib/src/widgets.dart` | `OrvanoProvider` and `AuthStateBuilder` |
| `lib/src/link_results.dart` | The buffered `linkResults` stream |
| `lib/src/errors.dart` | `OrvanoSignInException` and its codes |
| `lib/src/nonce.dart` | The raw nonce and its SHA-256 hash |
| `lib/src/seams.dart` | Internal seams over the Google, Apple, browser and link plugins, so tests use fakes |
| `test/` | Unit and widget tests with a fake server, fake secure storage and fake plugins; no device needed |

## Commands

```bash
flutter pub get
flutter analyze --fatal-infos
flutter test
```

CI runs these on the pinned Flutter stable (`flutter` job) and on Flutter 3.44 (`flutter-floor` job).
