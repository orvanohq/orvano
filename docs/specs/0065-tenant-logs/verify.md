# Verify: Tenant logs · spec 0065

These steps run a real Orvano and read its log stream over HTTP. Start one with `dotnet run --project tools/Orvano.SdkTestServer` (needs Docker), then read `url`, `project`, `server_key`, `cli_token` and `agent_token` from `.sdk-test-server.json`. A CLI token acts as the admin on `management` operations, so it can search the logs; the server key and the agent token stand for callers that must not.

In every step, `L` means `curl -s "$url/v1/logs?<query>" -H "Authorization: Bearer $cli_token" -H "Orvano-Project: $project"`.

## Commands

- [x] Read a row that does not exist with the server key: `GET /v1/db/notes/<random uuid>` → `404`; keep its `Orvano-Request-Id` → AC-1
- [x] `L request_id=<that id>` within 2 seconds → one entry: service `api`, route `/v1/db/{table}/{row_id}` (the pattern, not the path), operation `row.get`, status `404`, level `warn`, `error_code` set, `actor_type` `api_key` with the key's `key_` ID, and the message built only from those fields → AC-1, AC-3
- [x] Call `GET /v1/db/notes?filter=password%3Dhunter2` (a query holding a secret) → `L request_id=<id>` holds neither the query nor `hunter2` → AC-3
- [x] `L` (no filters) twice → the second answer holds no `log.list` entry for the first search → AC-1
- [x] The server key on `GET /v1/logs` → `403`; the agent token → `403`; neither answer adds an entry → AC-5
- [x] `L level=warn` → only `warn` and `error` entries; `L service=functions` → none (no function ran) → AC-6
- [x] `L limit=1` → one entry and a `next_cursor`; the cursor with `level=error` added → `400` `pagination.cursor_invalid` → AC-6
- [x] `L since=<2 days ago>` → `422` `logs.range_too_wide`; the same with `request_id` → `200` → AC-7
- [x] `L level=loud` → `400` `request.validation_failed` naming `level` → AC-6
- [x] As the database owner: `\d+ logs.entries` shows `PARTITION BY RANGE (at)` and the day partitions from yesterday through two days ahead; the app login holds `SELECT, INSERT, DELETE` on the parent and nothing on a partition; `logs.entries` has row level security with `project_wall` → AC-10, AC-12
- [x] The host's own log: the Logs module writes only partition names (`Created the log partition entries_YYYYMMDD`), never an entry's text → AC-13

## Covered by tests, not by hand

- Function lines, run ends and redaction of a function key: `LogStreamTests`, and `deploy/smoke-test.sh` through Caddy with the real executor → AC-2, AC-4, AC-14
- The credential patterns, each issuer's real secret, the prefix coverage and the 8 KiB line: `TenantLogUnitTests` → AC-4
- Limits, drop notices and the rate limit collapse: `TenantLogUnitTests` → AC-9
- A locked log table never slows a request: `LogSearchTests` → AC-8
- The `Orvano.Logs` meter is exported: `TelemetryMeterTests` (the SDK test server serves no `/metrics`) → AC-13
- The search timeout, the busy slot and the per caller rate: `LogSearchTests` → AC-7
- Dropping a day after the retention and forgetting a deleted project: `LogSearchTests` → AC-10, AC-11
- The contract, both SDKs and the docs page: `contract export --check`, `generate --check`, `ContractCaseTests`, `website/tests/docs.spec.ts` → AC-14

## Acceptance criteria coverage

AC-1 · AC-3 · AC-5 · AC-6 · AC-7 · AC-10 · AC-12 · AC-13 by hand above; AC-2 · AC-4 · AC-8 · AC-9 · AC-11 · AC-14 by the named tests.
