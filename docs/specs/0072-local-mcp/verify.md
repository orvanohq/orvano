# Verify: Local MCP · spec 0072

These steps run the native `orvano` binary against a real Orvano. Start the SDK test server first (`dotnet run --project tools/Orvano.SdkTestServer`, needs Docker), publish the CLI (`dotnet publish cli/Orvano.Cli -c Release -r <rid> -o <out>`), and use an empty config folder (`ORVANO_CONFIG_DIR`) signed in with the server file's `cli_token_mcp` (`orvano login --url <url> --token -`) and a work folder linked with `orvano link --project <project>`. Read every value from `.sdk-test-server.json`; never paste a token into a command line you keep.

## Commands

- [x] `orvano mcp --scope bogus` → exit `2`, `cli.usage`, the detail names `bogus` → AC-1
- [x] `orvano mcp --expires-in 1s` and `--name ""` → exit `2`, `cli.usage` → AC-1
- [x] `ORVANO_TOKEN=<an ora_ token> ORVANO_URL=<url> orvano mcp --scope database.read` → exit `2`, the "You are signed in with an agent token" detail → AC-2
- [x] `orvano mcp` with stdin a terminal → the "orvano mcp talks MCP on standard input and output" line on stderr, and it serves → AC-3
- [x] `orvano mcp --dry-run` → "Dry run: orvano mcp would serve … Nothing was issued.", exit `0`, no new agent token in `GET /v1/agent_tokens?status=all` → AC-17
- [x] `orvano mcp --dry-run --json` → `issued: false`, `agent_token.id: null`, 17 scopes → AC-17
- [x] Run `website/samples/typescript/local-mcp.ts` (the official TypeScript MCP client over stdio) with the binary on `PATH` from the linked folder, signed in under `HOME` (the SDK passes the child only `HOME`, `PATH` and a few more, as editors do, so `ORVANO_CONFIG_DIR` does not reach it) → it lists the tools and prints the project overview; stderr shows "Serving MCP for … as agent token agt_… (17 scopes), until … UTC." → AC-4, AC-5, AC-15
- [x] While that client runs, `GET /v1/agent_tokens` lists one live token named after the client with "(orvano mcp)" and 17 scopes; after it closes, that token is `revoked` → AC-4, AC-10
- [x] Raw stdio: send `not json`, `[1]`, `{"jsonrpc":"2.0","id":null,"method":"x"}` → `-32700` then `-32600` twice, each `id` `null`, nothing relayed and no token issued for them → AC-4, AC-11
- [x] Raw stdio: a `tools/call` with a duplicate in flight `id`, and a `notifications/cancelled` for a request → `-32600` "this id is already in flight", and no answer for the cancelled request → AC-11, AC-14
- [x] Raw stdio: revoke the session token in the API mid session (`DELETE /v1/agent_tokens/<id>`), then send a request → `agent_token.revoked` error, the "Restart orvano mcp in your editor" line, exit `3` → AC-9
- [x] Raw stdio: send `SIGINT` while serving → exit `130`, the session token `revoked` → AC-10
- [x] `--expires-in 5m`: send a message, wait past half the lifetime, send another → stderr "Renewed the session's agent token", both tokens revoked at exit → AC-7, AC-10
- [x] `ORVANO_TOKEN=<ora_ token> ORVANO_URL=<url> orvano mcp` → "with your agent token agt_…", serves, issues nothing and the token is still `live` after exit → AC-2, AC-10
- [x] Start failure (an unlinked folder, or an unreachable `--url` with an `ora_` token): the first request is answered with the error (`cli.not_linked`, exit `2`, or `cli.network`, exit `9`), and the command exits with its exit code → AC-1, AC-6
- [x] Fill the project to 100 live agent tokens, then start `orvano mcp` and send `initialize` and `tools/list` → each answered `agent_token.limit_reached` with the server's hint, a stderr line "Could not issue the session's agent token: agent_token.limit_reached. …", the issue tried again for the second → AC-6
- [x] Relay through a TCP proxy (`ORVANO_URL` the proxy, an `ora_` token), stop the proxy, send a `tools/call` → `cli.network` with "The call may or may not have run: check before you call it again.", sent once → AC-13
- [x] Every stdout line of every run parses as one JSON object, and no stdout or stderr line matches `or[alk]_[0-9a-z]{48}` → AC-5, AC-16
- [x] `dotnet test --project cli/Orvano.Cli.Tests -- --filter-class Orvano.Cli.Tests.Integration.LocalMcpIntegrationTests` with the server file → 3 pass (the C# MCP SDK's stdio client equals HTTP for initialize and every list; `delete_bucket` answers `pending_approval`) → AC-15, AC-9, AC-17

## UI / manual

- [x] `/docs/start/local-mcp/` renders in the sidebar after "MCP resources and prompts", with setup for Claude Code, Cursor, VS Code, Windsurf, Codex and Claude Desktop and the sample → AC-18
- [x] `/docs/cli/reference/` lists `orvano mcp`; `/docs/start/mcp/` links the page; known gaps no longer lists a local MCP server → AC-18

## Acceptance criteria coverage

- AC-1 flags and start errors · AC-2 `ora_` credential · AC-3 terminal notice · AC-4 issue · AC-5 memory only, status line · AC-6 refused issue (unit: `McpCommandTests`) · AC-7 renewal · AC-8 renew on `401` expired (unit only, `McpCommandTests`: a live run needs the CLI's clock behind the server's, and no fake clock tool was at hand) · AC-9 revoked ends the session · AC-10 shutdown and revoke · AC-11 line rules · AC-12 JSON and event stream answers · AC-13 send once, network and timeout (unit) · AC-14 in flight and cancel · AC-15 same as HTTP · AC-16 stdout only frames · AC-17 dry run · AC-18 docs
