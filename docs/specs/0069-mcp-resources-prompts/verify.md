# Verify: MCP resources and prompts · spec 0069

You can run these against a real Orvano. The SDK test server gives you one with Postgres and Mailpit (`dotnet run --project tools/Orvano.SdkTestServer`); its file holds the URL, the project and a CLI token (`cli_token`, the admin) that issues agent tokens. Drive `/mcp` with a real MCP client: the official TypeScript client (`website/samples/typescript/mcp-resources-prompts.ts` is one) or the MCP Inspector CLI.

## Connect

- [x] `initialize` with an agent token holding every read scope → capabilities are `{"logging":{},"prompts":{},"resources":{"subscribe":false},"tools":{}}` (no `listChanged`, so no change notices); the instructions name `orvano://project/config` and `search_docs` → AC-1, AC-25

## Resources

- [x] `resources/list` → `orvano://project/config`, `orvano://schema`, `orvano://events`, then one `orvano://docs/…` entry per docs page (72); `resources/templates/list` → `orvano://docs/{slug}` → AC-2
- [x] Read `orvano://project/config` → JSON with `project`, `auth`, `database` (table names and `details: "orvano://schema"`), `storage`, `functions`, `secrets` (names only), `realtime`, `webhooks` (origin only), `topics`, `templates` → AC-4
- [x] Read `orvano://schema` → the same tables `describe_schema` answers → AC-3
- [x] Read `orvano://events` → `db.row.created` is listed, `account.created` is not, `receive` explains the three ways → AC-5
- [x] Read `orvano://docs/start/mcp` and `orvano://docs/start%2Fmcp` → the same Markdown, starting `# MCP server`, no `<Sample` left → AC-6, AC-8
- [x] Read `orvano://docs/start/nope` → `-32002` "No docs page start/nope. Call search_docs to find one."; `orvano://schema?x=1` → `-32002` "Unknown resource…" → AC-6, AC-7

## Docs tools

- [x] `search_docs` with `q` "row level security permissions" → `database/permissions` first, with a section, a snippet and its `uri`; "kubernetes helm" → no results → AC-11, AC-12
- [x] `get_doc` with `slug` `storage/s3` → the page's Markdown; `start/nope` → `docs.page_not_found` with the `search_docs` hint → AC-10

## Prompts

- [x] `prompts/list` → `add_auth`, `debug_request`, `design_schema`, `scaffold_app` with their arguments → AC-13
- [x] `prompts/get` `scaffold_app` with `framework` `flutter` → one user message naming `sdks/flutter`; `framework` `rails` → `-32602` naming the allowed values, not `rails` → AC-14, AC-18
- [x] `prompts/get` `design_schema` with a token holding only `storage.read` → the text ends "This token lacks database.read and database.write, …" → AC-19

## Safety

- [x] A token with only `storage.read` → no `orvano://schema` in the list, its read answers `auth.scope_required` with a request ID, the config lists the other sections under `omitted` with their scopes → AC-20
- [x] Remove the token's issuer from the organization → every `POST /mcp` answers `401` `agent_token.issuer_inactive` → AC-20 (proven by `McpResourcePromptTests` against real Postgres; the live run had one admin and no second member to remove)
- [x] Search the server's log for the agent token, a planted secret value and a bad URI sent above → none found; the MCP lines show `MCP resource … answered …` with kinds, codes and request IDs only → AC-21, AC-22

## Commands

- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` → the contract is current
- [x] `dotnet run --project tools/Orvano.SdkGen -- generate --check` → the SDKs are current

Last run: 2026-12-13 against the SDK test server with the official TypeScript MCP client 1.x: 23 of 24 checks passed at once; the one difference was the capabilities' wire form, which AC-1 now pins as above.
