Use the `orvano-auth-flutter` skill.

This folder holds a Flutter app made by `flutter create`. Add email and password sign in with Orvano:

- A sign in screen with fields labelled `Email` and `Password` and a button `Sign in`, and a way to sign up with a button `Sign up`.
- A signed in screen that shows the user's email and a button `Sign out`.
- Start Orvano with `orvano_flutter`, hand it to the screens with `OrvanoProvider`, and switch between the screens with `AuthStateBuilder`.

The app takes the server's address and the project's ID with `--dart-define=ORVANO_URL=...` and `--dart-define=ORVANO_PROJECT=...`; the environment variables of the same names hold their values for this server. The app holds no key or token.

Keep `flutter analyze --fatal-infos` clean, and replace the counter test in `test/` with a test of your own that passes.

Everything is ready for you: `ORVANO_TOKEN` is your agent token for the `orvano` CLI (it is not for app code), the `orvano` CLI is on your PATH and the `orvano` MCP server is connected. `flutter pub add "orvano_flutter:any"` adds the Flutter package of this server's release. There is no phone or emulator here, so do not try to run the app.

No person will answer questions during this run, and an approval request is answered for you. When `flutter pub get`, `flutter analyze --fatal-infos` and `flutter test` pass, stop.
