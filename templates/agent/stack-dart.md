### Stack

- Dart command line app on the `orvano` package.
- `lib/orvano_options.dart` holds the instance URL and project (overridden by `ORVANO_URL` and `ORVANO_PROJECT`); `lib/app.dart` parses the arguments and makes the calls; `bin/main.dart` is the entry point.
- Run it with `dart pub get` then `dart run bin/main.dart sign-up you@example.com`.
