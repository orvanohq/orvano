# orvano

The pure Dart Orvano SDK, for Dart servers, Dart command line tools and as the base of the Flutter SDK. It runs on the Dart VM, in Flutter and on the web, with Dart 3.8 or later. Add it with `dart pub add orvano` (during the alpha, `dart pub add orvano:^0.3.0-alpha.1`; its version follows Orvano's). How to use it: the [Dart SDK docs page](../../../website/src/content/docs/docs/sdks/dart.mdx) ([spec 0020](../../../docs/specs/0020-dart-sdk-core/index.md)).

`package:orvano/orvano.dart` exports `Orvano`, the client for an app: it signs a user in, keeps and refreshes the session and sends the user's access token. `package:orvano/server.dart` exports `OrvanoServer`, which sends a server key and never adopts a session. Both export the seam, the generated services and the `OrvanoException` family.

| Path | What it is |
|---|---|
| `lib/src/client/` | Hand written. The core: `HttpTransport` (requests, retries, timeouts, cancelling), the session (`SessionManager`, storage, refresh, `handleLink`), `Orvano`, `OrvanoServer` and the exceptions |
| `lib/src/core/` | Hand written. The seam every generated method calls: `Transport`, `ApiCall`, `ProjectScope`, `Page<T>`, `walkPages`, and `jsonEquals` for the models' value equality |
| `lib/src/generated/client/` | Generated. The `client` operations, from `ClientServices` |
| `lib/src/generated/server/` | Generated. The `server` operations, which extend the client ones, from `ServerServices` |
| `test/` | Hand written unit tests, through a fake HTTP client (`test/support/`) or a fake transport, with no server |
| `test/integration/` | Hand written tests against a real Orvano, tagged `integration` and skipped by plain `dart test` |
| `test/fixture/generated/` | Generated from the fixture contract in `tools/fixtures/sdk-contract/` |

Never edit a generated folder. Change the contract or a template, then run `dotnet run --project tools/Orvano.SdkGen -- generate` from the repo root (see [`tools/Orvano.SdkGen/README.md`](../../../tools/Orvano.SdkGen/README.md)). The generated files keep the templates' layout, so `dart format` checks the hand written files only.

```bash
dart pub get
dart analyze --fatal-infos
dart test
```

The integration tests need a running test server. From the repo root, start one with `dotnet run --project tools/Orvano.SdkTestServer` (it needs Docker; see [its README](../../../tools/Orvano.SdkTestServer/README.md)), then run `dart test -P integration` here.

MIT licensed.
