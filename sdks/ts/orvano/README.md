# orvano

The Orvano TypeScript SDK. **Not published yet**: the core that sends requests, keeps sessions and retries arrives with feature 21. Today the package holds the seam and the generated services.

| Path                      | What it is                                                                                                                            |
| ------------------------- | ------------------------------------------------------------------------------------------------------------------------------------- |
| `src/core/`               | Hand written. The seam every generated method calls: `Transport`, `ApiCall`, `CallOptions`, `WriteOptions`, `Page<T>` and `walkPages` |
| `src/generated/client/`   | Generated. The `client` operations, from `createClientServices`                                                                       |
| `src/generated/server/`   | Generated. The `server` operations, which extend the client ones, from `createServerServices`                                         |
| `test/`                   | Hand written tests on the fixture output, through a fake transport                                                                    |
| `test/fixture/generated/` | Generated from the fixture contract in `tools/fixtures/sdk-contract/`                                                                 |

`orvano` exports the seam and the client services; `orvano/server` the seam and the server services.

Never edit a generated folder. Change the contract or a template, then run `dotnet run --project tools/Orvano.SdkGen -- generate` from the repo root (see [`tools/Orvano.SdkGen/README.md`](../../../tools/Orvano.SdkGen/README.md)).

```bash
pnpm --filter orvano typecheck
pnpm --filter orvano test
```

MIT licensed.
