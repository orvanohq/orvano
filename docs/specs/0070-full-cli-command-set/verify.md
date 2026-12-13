# Verify: Full CLI command set · spec 0070 · updated 2026-12-13

_Steps derived from spec 0070 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): start a real Orvano with `dotnet run --project tools/Orvano.SdkTestServer -- --out <file>` and wait for `Ready:`. Build the native CLI with `dotnet publish cli/Orvano.Cli -c Release -r <rid> -o <dir>`, then point it at the server with a config folder of its own, so your real CLI login stays as it is:

```bash
export ORVANO_CONFIG_DIR="$(mktemp -d)" ORVANO_URL="$(jq -r .url <file>)" ORVANO_PROJECT="$(jq -r .project <file>)"
jq -r .cli_token <file> | orvano login --token -
```

## Generated commands

- [x] `orvano projects list`, `orvano projects overview`, `orvano platforms list`, `orvano members list --all --json` → tables, lines and the server's JSON as it is → AC-5, AC-7, AC-10, AC-13
- [x] `orvano keys create --name ci --scopes storage.read` → a warning on stderr and the key once; `orvano keys roll <id>` without `--yes` and no terminal → exit `8`; with `--yes` → a new key → AC-11, AC-14
- [x] `orvano storage buckets create --data @website/samples/cli/bodies/bucket.json --name verify70` → `201`; `orvano storage buckets update verify70 --no-public --max-file-size 1048576` → changed → AC-5
- [x] `orvano email smtp update --password-file <file>` changes the password with no value printed; `--data '{"password":"x"}'` → exit `6`, nothing sent → AC-6
- [x] `orvano webhooks create --endpoint-url https://example.com/hook --events storage.file.created --dry-run` → the dry run envelope, nothing made → AC-9
- [x] An agent token (`agent_token_cli` with storage scopes, or one issued for the check): `orvano storage buckets delete verify70 --reason "verify"` → exit `10`, `approval.id` set, the bucket still there; the approval shows in `orvano approvals list` → AC-12

## Storage

- [x] `orvano storage cp <small file> verify70:` then `orvano storage ls verify70:` → the file; `orvano storage cp <25 MiB file> verify70:big/` → a tus upload, the file's size matches → AC-15, AC-16, AC-17
- [x] `orvano storage cp verify70:big/<name> <dir>` → the same SHA-256 as the original, no `.part` left; `orvano storage cp verify70:<id> -` → the bytes → AC-18
- [x] `orvano storage sign verify70:<name> --expires-in 60 --width 50 --format webp` → a URL that answers `200` → AC-19
- [x] `orvano storage rm verify70:<name> --yes` → deleted; `ls` no longer shows it → AC-15

## Logs and context

- [x] `orvano logs --service api --since 10m` → the requests above, oldest first; `--function` with a name resolves → AC-20
- [x] `orvano logs --follow --json` while another shell calls the API → new entries, each once, as JSON Lines; Ctrl+C exits `130` → AC-21
- [x] `orvano context` → tables, buckets, functions and sign in methods, no key, token or URL of a webhook; with an agent token lacking a scope, that section says "Not shown" and the exit is `0` → AC-22

## Commands

- [x] `dotnet test --project cli/Orvano.Cli.Tests` and `dotnet test --project tools/Orvano.SdkGen.Tests` → all pass → AC-1 to AC-24
- [x] `dotnet run --project tools/Orvano.SdkGen -- generate --check` and `generate --fixture --check` → current → AC-3
- [x] `dotnet publish cli/Orvano.Cli -c Release -r <rid>` → no IL or AOT warning; `orvano --version` stays fast → AC-24
- [x] `pnpm --filter @orvano/website lint`, build and `test:e2e` → pass with the new pages in the sidebar → AC-25
