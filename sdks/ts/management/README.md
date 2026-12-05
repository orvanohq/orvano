# @orvano/management

The `management` operations of the Orvano API, for the console only. **Private: it is never published**, so no app bundle can hold admin methods (spec 0015).

| Path                      | What it is                                                                                                                        |
| ------------------------- | --------------------------------------------------------------------------------------------------------------------------------- |
| `src/generated/`          | Generated. The management services, from `createManagementServices`. A call that acts in a project takes `project` in its options |
| `test/`                   | Hand written tests on the fixture output, through a fake transport                                                                |
| `test/fixture/generated/` | Generated from the fixture contract in `tools/fixtures/sdk-contract/`                                                             |

It imports the seam from `orvano`. The console builds the services on its own transport in `console/src/lib/api/transport.ts`.

Never edit a generated folder. Change the contract or a template, then run `dotnet run --project tools/Orvano.SdkGen -- generate` from the repo root (see [`tools/Orvano.SdkGen/README.md`](../../../tools/Orvano.SdkGen/README.md)).

```bash
pnpm --filter @orvano/management typecheck
pnpm --filter @orvano/management test
```

MIT licensed.
