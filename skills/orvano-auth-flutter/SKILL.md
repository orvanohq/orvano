---
name: orvano-auth-flutter
description: Use when you add sign up, sign in, sign out or the user's session to a Flutter app on iOS or Android with Orvano. Starts orvano_flutter with the session in secure storage, follows the user with OrvanoProvider and AuthStateBuilder, signs in with a password, a code, a magic link, Google or Apple, and handles emailed links and app schemes.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Sign users in to a Flutter app

The `orvano_flutter` package wraps the `orvano` Dart SDK for a Flutter app on iOS 13 or later and Android API 24 or later, with Flutter 3.44 or later. It keeps the session in the iOS keychain or Android's encrypted storage and restores it before the first frame, signs in with Google's and Apple's native sheets, hands emailed links to Orvano as they open the app, and gives you `OrvanoProvider` and `AuthStateBuilder` so screens follow the sign in state.

## When to use

- A Flutter app needs sign up, sign in, sign out, password reset, a passcode or magic link, or Google or Apple sign in.
- A screen must show the signed in user, or rebuild when the user signs in or out.
- Use `orvano-auth-nextjs` for a Next.js app and `orvano-quickstart` if the project is not set up yet. A plain Dart program or a Dart server uses the `orvano` package directly: read `get_doc sdks/dart`.

## Before you write code

1. Add the package at the server's release, and always name the version: pub.dev also holds an older `0.2.0` from before the alpha, which a plain `flutter pub add orvano_flutter` picks. Replace `0.3.0-alpha.1` with the release (`orvano --version` prints the CLI's):

```bash
flutter pub add "orvano_flutter:^0.3.0-alpha.1"
```

Add only `orvano_flutter`: it exports everything `package:orvano/orvano.dart` does and never the server library, since an app holds no key.

2. Read which sign in methods are on with the MCP tool `get_auth_config`, or `orvano auth methods get`. Turn on what the app needs with `configure_auth` (an agent token needs the admin scope; without it, ask the person and name the switches). Codes, magic links and reset emails also need SMTP (`auth.email_not_configured` otherwise; see `orvano-email`).
3. Platforms. Ask the person to register them in the console under the project's **Platforms**, or with their go ahead run the commands below while the CLI is signed in as a developer (an agent token cannot add platforms):
   - an `ios` platform whose identifier is the bundle ID and an `android` platform whose identifier is the package name. That makes `<bundle ID>://auth` a redirect Orvano accepts for Google and Apple in a browser tab;
   - a `web` platform for the `https` origin the emailed links open (your Universal Links and App Links domain). An emailed link may never point at an app scheme.

```bash
orvano platforms list
orvano platforms create --type ios --name ios --identifier com.example.app
orvano platforms create --type android --name android --identifier com.example.app
orvano platforms create --type web --name links --identifier https://app.example.com
```

4. Google and Apple keys are set by a person in the console, or by a developer with `orvano auth providers update` and the secret read from a file; never ask for a client secret or `.p8` key in chat. For native sign in the provider also needs `native_client_ids`: Google's iOS client ID (Android needs nothing here), and for Apple the app's bundle ID. Read `orvano auth providers list` to see what is set; the person adds missing IDs.

## SDK calls

### Start Orvano and follow the user

<!-- sample: flutter/app.dart -->
```dart
// Starts Orvano when the app starts, hands it to every screen, and shows the
// sign in screen or the home screen from the user's state. Run it with
// flutter run --dart-define=ORVANO_URL=https://orvano.example.com --dart-define=ORVANO_PROJECT=prj_...
import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

import 'native_sign_in.dart';

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();

  // Restores the session kept in the keychain (iOS) or encrypted storage
  // (Android) before the first frame, and starts handling emailed links.
  final orvano = await OrvanoFlutter.initialize(
    endpoint: const String.fromEnvironment('ORVANO_URL'),
    project: const String.fromEnvironment('ORVANO_PROJECT'),
    google: const OrvanoGoogleOptions(
      iosClientId: '1234-ios.apps.googleusercontent.com',
      serverClientId: '1234-web.apps.googleusercontent.com',
    ),
    // Your bundle ID; the browser sign in returns to com.example.app://auth.
    appScheme: 'com.example.app',
  );

  runApp(OrvanoProvider(orvano: orvano, child: const App()));
}

class App extends StatelessWidget {
  const App({super.key});

  @override
  Widget build(BuildContext context) => MaterialApp(
    // The first frame already shows the restored user. It rebuilds when the
    // person signs in or out, not when a token is refreshed.
    home: AuthStateBuilder(
      builder: (context, state) {
        final user = state.session?.user;
        if (user == null) {
          return const SignInScreen();
        }
        return Scaffold(
          body: Center(child: Text('Signed in as ${user.email}')),
          floatingActionButton: FloatingActionButton.extended(
            onPressed: () =>
                OrvanoProvider.of(context).client.session.signOut(),
            label: const Text('Sign out'),
          ),
        );
      },
    ),
  );
}
```

- `OrvanoFlutter.initialize` takes `endpoint` and `project` (pass them with `--dart-define`, never hard code a key), plus `google` options and `appScheme`. It restores the session from `SecureSessionStorage` unless you pass your own `sessionStorage`, and refuses a second call for the same endpoint and project until you call `dispose`.
- `appScheme` must be a lowercase URI scheme, such as the bundle ID. Browser sign in (Google without options, Apple on Android) returns to `<appScheme>://auth`.
- `OrvanoProvider` hands the instance to every screen; `OrvanoProvider.of` reads it. Its `client` is the Dart client with every call on the Dart SDK page.
- `AuthStateBuilder` builds first with the restored session, so there is no empty frame, and rebuilds on sign in, sign out and user changes, not on a token refresh. Pass `buildWhen` to decide yourself.
- Sign out with `client.session.signOut`: it ends the session on the server and always signs out locally. `everywhere: true` ends all of the user's sessions.

### Google, Apple and a code

<!-- sample: flutter/native_sign_in.dart -->
```dart
// The sign in screen: Google, Apple, and a code sent by email. Each sign in
// answers the user, or null when the person cancels; AuthStateBuilder then
// shows the signed in screen on its own.
import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

class SignInScreen extends StatefulWidget {
  const SignInScreen({super.key});

  @override
  State<SignInScreen> createState() => _SignInScreenState();
}

class _SignInScreenState extends State<SignInScreen> {
  final _email = TextEditingController();
  final _code = TextEditingController();
  String? _error;

  @override
  void dispose() {
    _email.dispose();
    _code.dispose();
    super.dispose();
  }

  Future<void> _run(Future<void> Function(OrvanoFlutter orvano) action) async {
    final orvano = OrvanoProvider.of(context);
    try {
      await action(orvano);
    } on OrvanoSignInException catch (error) {
      // sdk.sign_in_in_progress, sdk.sign_in_failed, sdk.sign_in_unavailable,
      // sdk.sign_in_not_configured, or the server's code from a browser sign in.
      setState(() => _error = error.code);
    } on OrvanoApiException catch (error) {
      // Orvano refused, for example auth.oauth_no_account or auth.passcode_invalid.
      setState(() => _error = error.hint ?? error.code);
    }
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    body: ListView(
      padding: const EdgeInsets.all(24),
      children: [
        FilledButton(
          // The native sheet on iOS and Android.
          onPressed: () => _run((orvano) => orvano.signInWithGoogle()),
          child: const Text('Continue with Google'),
        ),
        OutlinedButton(
          // Apple's sheet on iOS, a browser tab on Android.
          onPressed: () => _run((orvano) => orvano.signInWithApple()),
          child: const Text('Continue with Apple'),
        ),
        TextField(
          controller: _email,
          decoration: const InputDecoration(labelText: 'Email'),
        ),
        TextButton(
          onPressed: () => _run(
            (orvano) => orvano.client.auth.sendPasscode(email: _email.text),
          ),
          child: const Text('Email me a code'),
        ),
        TextField(
          controller: _code,
          decoration: const InputDecoration(labelText: 'Code'),
        ),
        TextButton(
          onPressed: () => _run(
            (orvano) => orvano.client.auth.signInWithPasscode(
              email: _email.text,
              code: _code.text,
            ),
          ),
          child: const Text('Sign in with the code'),
        ),
        if (_error case final error?) Text(error),
      ],
    ),
  );
}
```

- `orvano.signInWithGoogle` and `orvano.signInWithApple` answer the user, or `null` when the person cancels. `AuthStateBuilder` then switches screens by itself; do not navigate by hand.
- With `OrvanoGoogleOptions`, Google uses the native sheet with a fresh nonce and Orvano checks the ID token's signature, audience, expiry and nonce. Pass `iosClientId` (or set `GIDClientID` in `Info.plist`) and `serverClientId`, the web client ID saved as the Google provider's `client_id`; Android needs it to get an ID token at all.
- Apple uses Apple's sheet on iOS and a browser tab on Android. Apple sends the person's name only on the first sign in; Orvano keeps it.
- `OrvanoSignInException` means the sign in never reached Orvano: `sdk.sign_in_in_progress`, `sdk.sign_in_failed`, `sdk.sign_in_unavailable` (native sign in runs only on iOS and Android) or `sdk.sign_in_not_configured` (a browser sign in needs `appScheme`), or the server's code from a browser sign in such as `auth.oauth_failed`. Orvano's own refusals stay `OrvanoApiException`: `auth.oauth_no_account`, `auth.oauth_email_unverified`, `auth.identity_conflict`, `auth.id_token_invalid`, `auth.passcode_invalid`.
- The code flow is `orvano.client.auth.sendPasscode` then `orvano.client.auth.signInWithPasscode`. The send answers the same whether or not a user has the email; a code lasts 10 minutes, five wrong tries end it, and asking again within 60 seconds sends nothing. The first passwordless sign in creates the user; pass `createUser: false` to sign in existing users only.

### Email and password

The Dart client's calls are the same in Flutter through `orvano.client`. This sample shows sign up, the session, sign out and how to read errors:

<!-- sample: dart/client_sign_in.dart -->
```dart
// Signs a user up with an email and a password, reads the session, then signs out. Run it with Dart 3.8 or later;
// it needs no key, as your app would:
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... dart run client_sign_in.dart
import 'dart:io';

import 'package:orvano/orvano.dart';

Future<void> main() async {
  final endpoint = Platform.environment['ORVANO_URL'];
  final project = Platform.environment['ORVANO_PROJECT'];
  if (endpoint == null || project == null) {
    stderr.writeln(
      "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
    );
    exit(1);
  }

  // Memory storage is the default. A Flutter app passes its own SessionStorage, so the session survives a restart.
  final orvano = Orvano(endpoint: endpoint, project: project);
  final watching = orvano.session.changes.listen((state) {
    print('session: ${state.event.name}');
  });

  final email = 'sample-${DateTime.now().millisecondsSinceEpoch}@example.com';
  try {
    // The answer carries a session, so the client adopts it: later calls send its access token and refresh it.
    await orvano.auth.signUpWithPassword(
      email: email,
      password: 'a long sample password',
    );
    final current = await orvano.auth.getSession();
    print('signed in as ${current.user.email}');

    await orvano.session.signOut();
  } on OrvanoApiException catch (e) {
    // Every API error has a stable code and a hint; field errors name the field to fix.
    stderr.writeln('${e.code}: ${e.hint ?? e.detail}');
    for (final field in e.fieldErrors) {
      stderr.writeln('  ${field.field}: ${field.code}');
    }
    exitCode = 1;
  } on OrvanoNetworkException catch (e) {
    stderr.writeln(
      e.isTimeout ? 'The server took too long.' : 'Cannot reach the server.',
    );
    exitCode = 1;
  } finally {
    await watching.cancel();
    await orvano.close();
  }
}
```

- `orvano.auth.signUpWithPassword` and `signInWithPassword` adopt the session they answer; later calls send and refresh the access token by themselves. Pass `redirectUrl` (an `https` page on a registered web origin) to sign up to email a verification link.
- Read errors from `OrvanoApiException`: `code`, `hint` and `fieldErrors`. A weak or breached password is `request.validation_failed` with a field error on `password` (`too_short`, `too_long`, `invalid` or `breached`). `OrvanoErrorCodes` holds every code as a constant.
- `orvano.session.changes` reports `initial`, `signedIn`, `tokenRefreshed`, `userUpdated`, `signedOut` and `storageFailed`; a `signedOut` carries the server's code in `reason`.
- In a Flutter app use the client from `OrvanoFlutter.initialize` rather than creating `Orvano` yourself; the sample's own client, kept in memory, is for a plain Dart program.

### Emailed links

Verification, reset and magic link emails go to an `https` page of yours with `orvano_token` and `orvano_action`. Make that domain open the app with Universal Links (iOS) and App Links (Android, with `assetlinks.json`). With `handleLinks` on (the default) the package hands every Orvano link to the client, including the one that started the app, and leaves other links to your router. Listen to the `linkResults` stream of the `OrvanoFlutter` instance:

- `verifyEmail`: the email is verified and the user updated.
- `magicLink`: the person is signed in.
- `resetPassword`: show your reset screen with the result's `token`, then call the auth client's resetPassword method with the token and the new password, which signs them in.

A refusal arrives as a stream error. Up to 16 results wait for the first listener. Send a magic link with `sendMagicLink` and `redirectUrl` set to that `https` page.

### Native project set up

On iOS add the **Sign in with Apple** capability to the Runner target, register the app scheme and the reversed iOS client ID, and turn off Flutter's own deep linking so a token never reaches your router as a route:

```xml
<key>CFBundleURLTypes</key>
<array>
  <dict>
    <key>CFBundleURLSchemes</key>
    <array>
      <string>com.example.app</string>
      <string>com.googleusercontent.apps.1234-ios</string>
    </array>
  </dict>
</array>
<key>FlutterDeepLinkingEnabled</key>
<false/>
```

On Android register flutter_web_auth_2's activity for the app scheme, and only it (not `MainActivity`), in `AndroidManifest.xml`, and turn off Flutter's deep linking:

```xml
<activity
    android:name="com.linusu.flutter_web_auth_2.CallbackActivity"
    android:exported="true"
    android:taskAffinity="">
    <intent-filter android:label="flutter_web_auth_2">
        <action android:name="android.intent.action.VIEW" />
        <category android:name="android.intent.category.DEFAULT" />
        <category android:name="android.intent.category.BROWSABLE" />
        <data android:scheme="com.example.app" />
    </intent-filter>
</activity>
<meta-data android:name="flutter_deeplinking_enabled" android:value="false" />
```

The person also creates an Android OAuth client in the Google Cloud console with the package name and the signing key's SHA-1, and adds an App Links intent filter with `android:autoVerify="true"`.

Further reading: `get_doc sdks/flutter`, `get_doc sdks/dart`, `get_doc start/google-and-apple-sign-in`, `get_doc start/passwordless-sign-in`.

## Common mistakes

- Adding `orvano_flutter` without a version, which installs the pre alpha `0.2.0`, or adding `orvano` beside it.
- Putting a server key (`ork_`), an agent token (`ora_`), a function secret or a provider secret in the app or its `--dart-define` values. The app holds only the server URL and the project ID.
- Using the `google_sign_in` package's `GoogleSignIn.instance` in the app as well: the plugin is one per process and the package configures it before each sign in.
- Google sign in on Android answering `null` at once: a wrong package name or SHA-1 on the Android client shows up as a cancel. Check that first, and that `serverClientId` is the web client ID.
- A missing iOS client ID in the Google provider's `native_client_ids`, or bundle ID in Apple's: native tokens then fail with `auth.id_token_invalid` (`detail` says `audience`).
- Leaving Flutter's deep linking on, so an emailed link's token lands in the router as a route.
- Pointing an emailed `redirectUrl` at the app scheme, or at an origin that is not a `web` platform: `400` `request.validation_failed`.
- Navigating or storing tokens yourself after sign in. `AuthStateBuilder` follows the session and the package stores it securely.
- Handling a sign in failure by message instead of `code`.

## Before you finish

- [ ] `orvano_flutter` is pinned to the server's release in `pubspec.yaml`, and `flutter analyze` passes.
- [ ] The app holds only the server URL and the project ID; no server key, agent token or secret is in code, `--dart-define` values or committed files.
- [ ] The `ios`, `android` and link `web` platforms exist, the needed sign in methods are on, and you told the person what only they can do (provider keys, `native_client_ids`, SMTP).
- [ ] `Info.plist` and `AndroidManifest.xml` register the app scheme and turn off Flutter's deep linking.
- [ ] Table and bucket rules the screens rely on are set for signed in users, and types were regenerated after the last schema change (`orvano types --lang dart --out <file>`).
- [ ] You signed a test user in and out on a simulator or emulator (`create_test_user` makes one) and the app builds for both platforms.
