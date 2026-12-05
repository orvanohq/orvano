# contract

The API contract: the one source of truth for the SDKs, the CLI, the MCP tools and the docs (spec 0007).

| File | What it holds |
|---|---|
| `openapi.json` | An OpenAPI 3.1 document with every `/v1` endpoint of the `orvano` host, and the `x-orvano-sdk` hint block on each operation |
| `events.yaml` | Every registered event, with the JSON Schema of its payload and of the event envelope |
| `errors.yaml` | Every registered error code, with its status, title, description, default hint and docs path |

The server code writes these files. Never edit them by hand.

## Regenerate

After you add or change an endpoint, an event or an error code, run this from the repo root and commit what it writes:

```bash
dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export
```

It needs no database, no setting and no network. Add `--check` to compare without writing; CI runs it that way and fails when a file is out of date. `--output <dir>` writes somewhere else.

Then bring the SDKs up to date, and commit what this writes too:

```bash
dotnet run --project tools/Orvano.SdkGen -- generate
```

CI runs it with `--check` right after the contract check, so a change to `contract/` without the regenerated SDKs fails. See [`tools/Orvano.SdkGen/README.md`](../tools/Orvano.SdkGen/README.md).

A running instance serves the same data at `GET /v1/contract/openapi`, `/v1/contract/events` and `/v1/contract/errors`. Every integration test response is checked against the contract, so an endpoint that does not match it fails its test. The docs page is [Contract](https://orvano.dev/docs/api/contract/).
