### Stack

- Flutter app on the `orvano_flutter` package.
- `lib/orvano_options.dart` holds the instance URL and project; `lib/main.dart` calls `OrvanoFlutter.initialize`; `lib/sign_in_screen.dart` and `lib/home_screen.dart` hold the sign in flow.
- Add the platform folders once with `flutter create --platforms=android,ios .`, then run `flutter run`.
