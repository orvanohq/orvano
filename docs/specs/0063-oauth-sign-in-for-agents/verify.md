# Verify: OAuth sign in for agents · spec 0063

You can run these against a real Orvano from `tools/Orvano.SdkTestServer`, started with the console build served:

```bash
pnpm --filter @orvano/console build
Console__RootPath=$PWD/console/out dotnet run --project tools/Orvano.SdkTestServer -- --out /tmp/sdk.json
```

The server answers on `http://127.0.0.1:<port>`, a loopback origin, so plain HTTP passes the HTTPS guard and `Api:PublicUrl` is that origin. `M` below is a request with the file's `cli_token` (an admin). The console steps sign in as a developer you invite through Mailpit (`mailpit_url` in the file), with a test password you make up. Each step names the acceptance criteria it exercises. A script of the API steps ran 31 checks, all passing (the revoked list needs `?status=all`, since the list shows live tokens by default); the browser steps ran in a real browser against the same server. Steps the automated suites prove (a clock, a held lock, two requests at the same moment, a CIMD host with a trusted certificate) are listed at the end.

## Discovery

- [x] `GET /.well-known/oauth-protected-resource/mcp` and `GET /.well-known/oauth-protected-resource` → `200`, `Cache-Control: public, max-age=300`, `resource` `<origin>/mcp`, `authorization_servers` `[<origin>]`, the seventeen scopes, `resource_documentation` `<origin>/docs/start/mcp-oauth/` → AC-1
- [x] `GET /.well-known/oauth-authorization-server` → `200`, issuer `<origin>`, the three endpoints, `S256` only, `client_id_metadata_document_supported: true`; `/.well-known/openid-configuration` → `404` → AC-2
- [x] `POST /mcp` with no token → `401` and `WWW-Authenticate: Bearer realm="orvano", resource_metadata="<origin>/.well-known/oauth-protected-resource/mcp", scope="database.read database.write"`; with a revoked token the same with `error="invalid_token"` first → AC-3

## Registration and authorize

- [x] `POST /oauth/register` with a loopback redirect → `201`, `Cache-Control: no-store`, `client_id` `oac_…`, `token_endpoint_auth_method` `none`, a `refresh_token` grant asked for is not registered → AC-5
- [x] A redirect of `javascript:alert(1)`, `http://example.com/cb` or one with a fragment → `400` `invalid_redirect_uri` → AC-6
- [x] `GET /oauth/authorize` with an unknown client → `302` to `<origin>/console/authorize/#error=invalid_client`; a redirect not registered → `#error=invalid_redirect_uri`, never to the client → AC-8
- [x] With no `code_challenge`, or `code_challenge_method=plain` → `302` to the client's redirect with `error=invalid_request`, `state` and `iss` → AC-8
- [x] A good request → `302` to `<origin>/console/authorize/`, `Cache-Control: no-store`, a `__Host-orvano_agent_auth` cookie (`HttpOnly`, `SameSite=Lax`, path `/`); the loopback redirect matches on another port → AC-6, AC-9

## Consent

- [x] The cookie with the developer's session: `GET /v1/agent_authorization` → `200` with the client, `redirect_origin`, `redirect_loopback: true`, the kept scopes; `M` (a CLI login) → `403` `auth.forbidden` → AC-10
- [x] Deny with the session → `200` `{status: denied, redirect_to}` with `error=access_denied`, `state` and `iss`; a second deny → `404` (the cookie is cleared) or `409` `agent_authorization.decided` with the old cookie → AC-12, AC-13
- [x] Approve in project `P` with `database.read` → `200` `{status: approved, redirect_to}` with `code`, `state` and `iss`; a replayed approve → `409` → AC-11, AC-13

## Token

- [x] `POST /oauth/token` with the code and verifier → `200`, `Cache-Control: no-store`, `Pragma: no-cache`, an `ora_` token, `token_type` `Bearer`, `scope` `database.read`, no `refresh_token` → AC-14
- [x] A wrong verifier → `400` `invalid_grant`; a JSON body → `400` `invalid_request` → AC-15
- [x] The same code again → `400` `invalid_grant`, and the first token now answers `401` `agent_token.revoked` with `revoked_reason` `oauth_code_reused` → AC-16
- [x] The token on `/mcp` (`tools/list`) and on `/v1` (`GET /v1/agent_token`) → `200`; its body has `oauth_client` with the client's ID and name → AC-19
- [x] `M` revokes it (`DELETE /v1/agent_tokens/{id}`) → the next `POST /mcp` → `401` with the AC-3 challenge and `error="invalid_token"` → AC-3, AC-19

## Audit and logs

- [x] `/v1/audit_events` holds `agent_authorization.approved` and `agent_authorization.denied` (actor the developer), `agent_token.created` with `oauth_client_id` and `agent_token.revoked` (`oauth_code_reused`, actor system) → AC-11, AC-12, AC-16
- [x] With `Logging__LogLevel__Default=Debug`, the host log (4,306 lines) holds none of the run's tokens, codes, verifiers or the handle cookie, nor their SHA-256 as hex, base64 or base64url; the only match is a `code_challenge` in ASP.NET's own Debug request line, which AC-20 names as not a secret → AC-20

## A real client, consent in a browser

- [x] The official TypeScript MCP client (`@modelcontextprotocol/sdk`, its own `OAuthClientProvider` flow) connects to `/mcp` with no token, gets `401`, discovers, registers and opens the authorization URL; in the browser the consent page shows "Name given by the app", "Returns you to http://127.0.0.1:33418", the loopback warning, the addresses and "registered just now" (the run found "Just now" mid sentence, fixed); `database.read` and `database.write` are preselected, `admin` is not, 8 hours by default; Allow access returns to the client, which gets an 8 hour token with no refresh token, lists the nine tools and calls `describe_schema` → AC-22, AC-24
- [x] `ORVANO_URL=<url> node website/samples/typescript/mcp-oauth.ts` does the same by hand: it prints the link, the consent returns to its loopback listener, and it prints the token's scopes and the nine tools → AC-25

## Console

- [x] Signed out, `/console/authorize/` leads to sign in with `next=%2Fconsole%2Fauthorize%2F` and comes back to the request (the cookie survives) → AC-22
- [x] `/console/authorize/#error=invalid_redirect_uri` shows only the error, also when the fragment changes on an open page (the page follows `hashchange`; the run found it did not, fixed) → AC-22
- [x] After the request ends, the page says "This sign in request has ended. Start again from your app." → AC-22
- [x] Project settings, Agent tokens: the token shows "OAuth: <client name>" with the client ID in a tooltip; one issued by hand shows "Console or CLI"; with revoked shown, the reused code's token reads "Ended because its sign in code was used twice" → AC-23
- [x] `orvano agent-tokens list` shows `SOURCE` `oauth:<name>` and `person` → AC-23
- [x] The response headers of `/console/authorize/` carry `X-Frame-Options: DENY` and `frame-ancestors 'none'` → AC-22

## Proved by the automated suites

- AC-4 (CIMD fetch, cache, limits, the local switch): `AgentOAuthMetadataTests`, and `AgentOAuthClientTests` with a TLS stub
- AC-7 (registration and pending limits, eviction of the oldest): `AgentOAuthAuthorizeTests`
- AC-15 (the whole refusal order, the miss limiter): `AgentOAuthTokenTests`
- AC-17 (the cap at exchange: demoted, removed, project deleted, full, lifetime): `AgentOAuthTokenTests`
- AC-18 (the ending race in both orders): `AgentOAuthLifecycleTests`
- AC-20 (secrets and their hashes in logs, traces and every table): `AgentOAuthHygieneTests`
- AC-21 (the wall and the two functions): `ProjectWallTests`, `DatabaseStartupTests`, `OAuthFunctionAllowListTests`
- AC-24 (the official C# client, registration and CIMD): `AgentOAuthClientTests`
- AC-25 (contract, SDKs, docs sidebar, smoke steps): `ContractCatalogTests`, `ContractDocumentTests`, `contract export --check`, `generate --check`, `website/tests/docs.spec.ts`, the Compose smoke test in CI

## Acceptance criteria coverage

AC-1 · AC-2 · AC-3 · AC-5 · AC-6 · AC-8 · AC-9 · AC-10 · AC-11 · AC-12 · AC-13 · AC-14 · AC-15 · AC-16 · AC-19 · AC-20 · AC-22 · AC-23 · AC-24 · AC-25 live; AC-4 · AC-7 · AC-17 · AC-18 · AC-21 by the suites.
