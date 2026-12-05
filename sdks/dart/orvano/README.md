# orvano

The pure Dart Orvano SDK, for Dart servers and as the base of the Flutter SDK. **Not published yet**: the core that sends requests and keeps sessions arrives with feature 22. Today the package holds the seam and the generated services.

| Path | What it is |
|---|---|
| `lib/src/core/` | Hand written. The seam every generated method calls: `Transport`, `ApiCall`, `ProjectScope`, `Page<T>` and `walkPages` |
| `lib/src/generated/client/` | Generated. The `client` operations, from `ClientServices` |
| `lib/src/generated/server/` | Generated. The `server` operations, which extend the client ones, from `ServerServices` |
| `test/` | Hand written tests on the fixture output, through a fake transport |
| `test/fixture/generated/` | Generated from the fixture contract in `tools/fixtures/sdk-contract/` |

`package:orvano/orvano.dart` exports the seam and the client services; `package:orvano/server.dart` the seam and the server services.

Never edit a generated folder. Change the contract or a template, then run `dotnet run --project tools/Orvano.SdkGen -- generate` from the repo root (see [`tools/Orvano.SdkGen/README.md`](../../../tools/Orvano.SdkGen/README.md)). The generated files keep the templates' layout, so `dart format` checks the hand written files only.

```bash
dart pub get
dart analyze --fatal-infos
dart test
```

MIT licensed.
