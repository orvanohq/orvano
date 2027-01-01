# 0063. OAuth sign in for agents: Orvano as the OAuth 2.1 authorization server for its own `/mcp`, where a person's consent mints an ordinary agent token

**Date**: 2026-12-12
**Status**: Accepted

> Amended 2026-12-31 by [spec 0105](../0105-console-address/index.md): with a console address set, `GET /oauth/authorize` on the API host sends the browser to the same path and query on the console host, where the request is stored and approved. The issuer, the endpoints clients see and the resource stay on the API address.

> Amended 2026-12-31: the cap (AC-7) and the trim (AC-21) lock a client before they delete it and look for a live sign in again under the lock, so a sign in that has started is never deleted with its client; one that starts while its client is being deleted answers the console error `invalid_client` (AC-8, step 3). A metadata document whose body is cut off, or whose text cannot be read, answers `client_metadata_unavailable` like any failed fetch (AC-4).

## Summary

Today a person issues an agent token (`ora_…`, spec 0033) by hand and pastes it into an MCP client. This spec lets a remote MCP client (Claude, Cursor, VS Code, any client that follows the MCP authorization spec) sign itself in instead: it finds Orvano's OAuth endpoints from the `/mcp` answer, identifies itself (by a client metadata document URL, or by registering), and sends the person's browser to a consent page in the console. There a signed in developer or admin picks the project, the scopes, the lifetime and the dry run switch, and approves. The client then swaps a one minute, single use code (protected by PKCE, a proof that the same client started the flow) for an agent token that is exactly the kind a person issues by hand: bound to one project, expiring, capped by the approver's live role, listed and revocable in the console, and audited. Building it means a small OAuth server in the Ai module (five routes outside `/v1` plus three console API operations), three tables, one console page and a few changes to the agent token, the `/mcp` gate, the console and the docs.

## Requirements

**User stories**:
- As a developer, I want to add my Orvano's `/mcp` URL to Claude or Cursor and approve it once in my browser, so that I never copy a token by hand.
- As a developer approving a client, I want to see which app asks, where it sends me back to, and to choose the project, scopes, lifetime and dry run switch myself, so that a client never gets more than I chose.
- As an admin, I want every OAuth approval, denial, issued token and revocation in the audit log, and the tokens in the same list as hand issued ones, so that one place answers which agents can act and who allowed them.
- As a developer, I want revoking a token in the console to stop the client on its very next call, so that I can cut a misbehaving agent off at once.
- As a self hoster, I want the OAuth server to need no setup beyond `Api:PublicUrl` and to be off whenever MCP is off, so that I run nothing new.

**Acceptance criteria** (the contract, each one checkable on its own):

*Discovery*

- **AC-1**: `GET /.well-known/oauth-protected-resource/mcp` and `GET /.well-known/oauth-protected-resource` answer `200` `application/json` with `Cache-Control: public, max-age=300` and the protected resource metadata (RFC 9728): `resource` (`<origin>/mcp`, where `<origin>` is `PublicUrl.Origin`, which never ends in `/`), `authorization_servers` (`[<origin>]`), `scopes_supported` (the seventeen `AgentScopes.All`, in that order), `bearer_methods_supported` (`["header"]`), `resource_name` (`"Orvano"`) and `resource_documentation` (`<origin>/docs/start/mcp-oauth/`). Any other path under `/.well-known/oauth-protected-resource/` answers `404`. A client must reach Orvano at `Api:PublicUrl`: the issuer and the resource are built from it, never from the request's host.
- **AC-2**: `GET /.well-known/oauth-authorization-server` answers `200` with the authorization server metadata (RFC 8414): `issuer` (`<origin>`), `authorization_endpoint` (`<origin>/oauth/authorize`), `token_endpoint` (`<origin>/oauth/token`), `registration_endpoint` (`<origin>/oauth/register`), `scopes_supported`, `response_types_supported` (`["code"]`), `response_modes_supported` (`["query"]`), `grant_types_supported` (`["authorization_code"]`), `token_endpoint_auth_methods_supported` (`["none"]`), `code_challenge_methods_supported` (`["S256"]`), `client_id_metadata_document_supported` (`true`), `authorization_response_iss_parameter_supported` (`true`) and `service_documentation`. `/.well-known/openid-configuration`, `/.well-known/openid-configuration/mcp` and `/.well-known/oauth-authorization-server/mcp` answer `404` (Orvano is not an OpenID provider, and its issuer has no path). The three metadata routes, `/oauth/register` and `/oauth/token` answer CORS for any origin without credentials (`Access-Control-Allow-Origin: *`; a preflight `OPTIONS` answers `204` allowing `GET`, `POST`, `OPTIONS` and the headers `Content-Type`, `Authorization`, `MCP-Protocol-Version`). `/oauth/authorize` answers no CORS (a browser navigates to it). With `Ai:OAuth:Enabled` or `Ai:Mcp:Enabled` set to `false`, every route of this spec outside `/v1` answers `404` and the `/v1` operations answer `404` `route.not_found`.
- **AC-3**: When OAuth is enabled, the `/mcp` gate writes its own challenge on every `401` it answers: `WWW-Authenticate: Bearer realm="orvano", resource_metadata="<origin>/.well-known/oauth-protected-resource/mcp", scope="database.read database.write"`, and for a `401` from the token check (an invalid, revoked, expired or issuer inactive token) the same with `error="invalid_token"` first; the relayed check's own `WWW-Authenticate` is replaced, never merged, so no parameter appears twice. A `403`, `429` or `503` from `/mcp` carries no challenge. With OAuth disabled the challenge stays `Bearer realm="orvano"` as in spec 0035 (and `Bearer error="invalid_token"` relayed as today).

*Clients*

- **AC-4**: A `client_id` that starts with `https://` (any case) is a client metadata document URL (CIMD); one that starts with `http://` is one only when `Ai:OAuth:AllowLocalClientMetadata` is `true`. It must be at most 512 characters, parse as an absolute URL with a path other than `/`, and hold no query, no fragment, no user info and no `.` or `..` path segment; otherwise it is unknown (AC-8). Before any fetch (a cached row within its lifetime needs none) two limits apply: one client address (an IPv4 address, or the `/64` of an IPv6 one) may cause at most `Ai:OAuth:MetadataFetchesPerAddressPerHour` (20) fetches per hour, and at most `Ai:OAuth:MaxConcurrentFetches` (4) run at once in a process; past either, the console error `temporarily_unavailable`. A new URL is also refused that way while the instance holds `Ai:OAuth:Clients:MaxUnused` unused clients (AC-7). Orvano fetches with `GET` through a named `HttpClient` built on `GuardedConnector` (no proxy, no redirect, no trace headers, every resolved address checked by `OutboundAddressRule`), `Accept: application/json`, a timeout of `Ai:OAuth:MetadataTimeout` (5 seconds) and a body cap of 32 KiB. The answer must be `200` with a JSON object whose `client_id` equals the URL exactly, whose `client_name` is a string of 1 to 200 characters after trimming with no character of the Unicode categories `Cc`, `Cf`, `Zl` or `Zp`, whose `redirect_uris` holds 1 to 20 strings that each pass AC-6, whose `token_endpoint_auth_method` is absent or `none`, whose `grant_types` is absent or contains `authorization_code`, and whose `response_types` is absent or contains `code`. A valid document is upserted (`ON CONFLICT (client_id)`) as an `ai.oauth_clients` row of kind `metadata_document` with `metadata_fetched_at`, and reused without a fetch until `Ai:OAuth:MetadataCacheLifetime` (1 hour) has passed. Any failure (a limit, address refused, timeout, status, size, JSON, a rule above) refuses the authorization (AC-8, `client_metadata_unavailable`, or `temporarily_unavailable` for a limit) and leaves a cached row unchanged; a stale cached copy is never used. `AllowLocalClientMetadata` `true` also lets the fetch reach loopback and private addresses; startup refuses it unless `Api:PublicUrl` is a loopback origin, and logs a warning when it is on.
- **AC-5**: `POST /oauth/register` (dynamic client registration, RFC 7591; kept for clients without CIMD) with a JSON body of at most 16 KiB (read with that cap; a larger body answers `400` `invalid_client_metadata`) answers `201` with `Cache-Control: no-store`, `client_id` (`oac_…`), `client_id_issued_at`, `client_name`, `redirect_uris`, `grant_types` (`["authorization_code"]`), `response_types` (`["code"]`) and `token_endpoint_auth_method` (`"none"`), and stores an `ai.oauth_clients` row of kind `registered` with the caller's address. `redirect_uris` is required (1 to 10 strings, each passing AC-6, else `400` `invalid_redirect_uri`); `client_name` is optional (the AC-4 rule; absent or failing it means `"Unnamed MCP client"`); `grant_types`, when sent, must contain `authorization_code`, and `response_types`, when sent, must contain `code`, else `400` `invalid_client_metadata`. As RFC 7591 allows, Orvano registers its own values whatever else is asked: a requested `token_endpoint_auth_method`, a `refresh_token` grant, `application_type` and every other member are ignored, never stored, and the answer says what was registered. A body that is not a JSON object answers `400` `invalid_client_metadata`. Errors are `{"error", "error_description"}`. No secret and no registration access token is issued, and no event is written (a named outbox exception).
- **AC-6**: A redirect URI is valid when it is an absolute URI of at most 2,000 characters with no fragment and no user info, and either `https` with any host, `http` with the host `localhost`, `127.0.0.1` or `[::1]`, or a private use scheme (RFC 8252) matching `^[a-z][a-z0-9+.-]*$` that is not one of `javascript`, `data`, `vbscript`, `file`, `about`, `blob`, `filesystem`, `view-source`, `ftp`, `ws`, `wss`, `mailto`, `tel`, `sms`, `intent`, `http` or `https`. At authorize the sent `redirect_uri` must equal one of the client's URIs exactly (ordinal string comparison, nothing normalized), with one exception for loopback (RFC 8252 section 7.3, and what MCP clients do): when both are `http` on the same loopback host (`localhost`, `127.0.0.1` or `[::1]`), they match when scheme, host, path and query are equal as text and the sent one names a port from 1 to 65535, whatever port (or none) the registered one names. Hosts are never interchanged (`localhost` does not match `127.0.0.1`).
- **AC-7**: Registration is limited: one client address may register at most `Ai:OAuth:Registrations:MaxPerAddressPerHour` (20) clients per rolling hour, else `429` with `Retry-After` and `{"error": "temporarily_unavailable"}`. The instance holds at most `Ai:OAuth:Clients:MaxUnused` (10,000) clients of either kind that never got a token; at that cap a register first deletes the oldest unused registered client created over an hour ago with no pending request and no unused code, and refuses as above only when there is none. Both counts are taken under the advisory lock `ai.oauth_clients`. Over plain HTTP to a host that is not loopback, `/oauth/register` and `/oauth/token` answer `400` `{"error": "invalid_request", "error_description": "HTTPS is required."}` and `/oauth/authorize` the console error `https_required`, through `HttpsGuard` (moved to `Orvano.Infrastructure/Api/`). Hosted clients share a few egress addresses; the per address limits count only registrations, fetches and failed codes, never a sign in that works.

*Authorization*

- **AC-8**: `GET /oauth/authorize` answers with `Cache-Control: no-store` and checks in this order. (1) HTTPS guard. (2) Every parameter appears at most once and `request`, `request_uri` are absent, else the console error `invalid_request`. (3) `client_id` names a registered client or passes AC-4's form, else `invalid_client`. (4) `redirect_uri` is present and passes AC-6's form, else `invalid_redirect_uri`. (5) For a registered client, `redirect_uri` matches one of its URIs (AC-6), else `invalid_redirect_uri`. (6) For a CIMD client, the cached document or a fetch (AC-4), else `client_metadata_unavailable` or `temporarily_unavailable`; then the match, else `invalid_redirect_uri`. A console error is a `302` to `<origin>/console/authorize/#error=<code>` and never goes to the client. From here every refusal is a `302` to the redirect URI with `error`, `error_description`, `state` (when sent and valid) and `iss` (`<origin>`), appended with `&` when the URI already holds a query, else `?`: (7) `response_type` is exactly `code`, else `unsupported_response_type`; (8) `code_challenge` is 43 to 128 characters of `[A-Za-z0-9-._~]` and `code_challenge_method` is exactly `S256` (absent or `plain` refused), else `invalid_request`; (9) `state`, when sent, is 1 to 2,048 characters of `0x21` to `0x7E`, else `invalid_request` (sent back without `state`); (10) `scope`, when sent, is at most 1,024 characters, else `invalid_scope`; its space separated values are matched case sensitively, values not in `AgentScopes.All` (`openid`, `offline_access` and the like) are dropped and repeats removed; (11) `resource`, when sent, is `<origin>`, `<origin>/`, `<origin>/mcp` or `<origin>/mcp/` (scheme and host compared ignoring case), else `invalid_target`; it is stored as `<origin>/mcp`; (12) the pending limits (AC-9), else `temporarily_unavailable`. Other parameters (`prompt`, `login_hint`, `nonce`, …) are ignored. Steps 1 to 5 and 7 to 11 touch nothing; step 6 is the only one that may fetch, and it is limited.
- **AC-9**: An authorization that passes stores one `ai.oauth_requests` row holding the SHA-256 of a new handle (32 random bytes, base64url without padding, 43 characters), the client, the exact `redirect_uri`, `code_challenge`, `state`, the kept scopes, `resource`, the caller's address and `User-Agent` (cut to 512 characters), `status` `pending` and `expires_at` (now plus `Ai:OAuth:RequestLifetime`, 10 minutes), with no event (a named outbox exception), and answers `302` to `<origin>/console/authorize/` with the handle only in the cookie `__Host-orvano_agent_auth` (`Path=/; Secure; HttpOnly; SameSite=Lax; Max-Age=` the request lifetime). The handle never appears in a URL, a page or a script, so the consent link cannot be sent to someone else, and a request can be decided only in the browser that started it; a second authorization in the same browser replaces the first. One client address may hold at most `Ai:OAuth:MaxPendingPerAddress` (10) pending unexpired requests, refused past it; the instance holds at most `Ai:OAuth:MaxPending` (1,000), and at that cap the oldest pending request is deleted to make room. Both are counted under the advisory lock `ai.oauth_requests`.
- **AC-10**: `GET /v1/agent_authorization` (`agent_authorization.get`, `management`, `.RequiresSession()`, so a CLI login gets `403` `auth.forbidden`) reads the handle from the `__Host-orvano_agent_auth` cookie and answers the pending unexpired request: `client` (`{id, client_id, name, kind}`, `kind` `registered` or `metadata_document`, `client_id` in ASCII), `client_host` (the CIMD URL's host in ASCII, punycode for an international name, else `null`), `client_created_at` (when a registered client registered, else `null`), `redirect_uri`, `redirect_origin` (`scheme://host[:port]` in ASCII for `http` and `https`, `scheme:` for a private use scheme), `redirect_loopback` (`true` for a loopback `http` redirect), `requested_scopes` (in `AgentScopes.All` order), `suggested_name` (the client name cut to 63 characters, or `"MCP client"` when that fails the agent token name rule), `resource`, `client_ip`, `approver_ip` (the caller's `ClientIp`), `created_at`, `expires_at` and `status` (`pending`). No cookie, a cookie that is not 43 base64url characters (no lookup), an unknown, expired or decided request all answer `404` `agent_authorization.not_found`.
- **AC-11**: `POST /v1/agent_authorization/approve` (`agent_authorization.approve`, `management`, `.RequiresRole(ApiRole.Developer)`, `.RefusesCliLogin()`, `.RequiresProject()`, `Orvano-Csrf`, `.WithSecretResponse()`) with `name`, `scopes`, an optional `expires_in_seconds` and an optional `dry_run_only` validates them exactly as `agent_token.create` does (spec 0033 AC-3, the same field errors). Then, in one transaction: hold the project (`IProjectDirectory.HoldAsync`), lock the request row `FOR UPDATE` by the cookie's handle hash (missing or expired `404`, decided `409`), take the agent token advisory lock and count live tokens (at `Ai:AgentTokens:MaxLivePerProject`, `409` `agent_token.limit_reached`, nothing changes); set `status` `approved`, `decided_by`, `decided_at`; insert one `ai.oauth_codes` row in the chosen project (the code's SHA-256, a code of 32 random bytes in base64url, `expires_at` now plus `Ai:OAuth:CodeLifetime`, 60 seconds, and the granted name, scopes, lifetime, dry run flag, approver, client, redirect URI, challenge and resource); write `agent_authorization.approved` and its audit row (actor the person, target the client, the project) in the same transaction; commit; clear the cookie; answer `200` with `{status: "approved", redirect_to}`, where `redirect_to` is the redirect URI plus `code`, `state` (when sent) and `iss`, appended as in AC-8. `.RefusesCliLogin()` is a new mark in `Orvano.Infrastructure/Api/Access/` beside the access mark (not an access mark itself): Auth's `Authorize` stage answers a CLI login on it with `403` `auth.forbidden` "Approve this in the console in your browser."; `RoleCoverageTests` is unchanged and `AccessCoverage` refuses the mark on a surface other than `management`.
- **AC-12**: `POST /v1/agent_authorization/deny` (`agent_authorization.deny`, `management`, `.RequiresSession()`, `Orvano-Csrf`) locks the cookie's pending unexpired request, sets `status` `denied`, `decided_by` and `decided_at`, writes `agent_authorization.denied` and its audit row (actor the person, the person's organization, no project, so project scoped consumers such as webhooks and realtime never see it), clears the cookie, and answers `200` with `{status: "denied", redirect_to}` where `redirect_to` carries `error=access_denied`, `error_description=The person denied access.`, `state` and `iss`. Any signed in account may deny, whatever its role.
- **AC-13**: An approve or deny of a decided request answers `409` `agent_authorization.decided` (the `detail` says which; get answers `404` for it, on purpose, since the page cannot act on it); of a missing or expired one `404` `agent_authorization.not_found`. A viewer's approve answers `403` `auth.role_required`; a key, an agent token or a user token gets `403` `auth.forbidden` from all three operations (none carries an agent mark). Both changes honor `Orvano-Dry-Run`: every check runs, the row locks are taken and released, nothing is written, the cookie stays, and the answer is the standard dry run envelope (spec 0006) whose `result` has `redirect_to: null`. Both honor `Idempotency-Key`: a replayed approve answers `409` `idempotency.response_unavailable` (a secret response; its hint says to start the sign in again from the client, since the request is now decided), a replayed deny replays its answer. `RoleCoverageTests`, `AgentCoverageTests` and `RoleMatrixTests` pass.

*Token*

- **AC-14**: `POST /oauth/token` with `application/x-www-form-urlencoded` (read with a cap of 8 KiB), `grant_type=authorization_code`, `code`, `client_id`, `code_verifier` and optionally `redirect_uri` and `resource`, for a live code answers `200` `application/json` with `Cache-Control: no-store` and `Pragma: no-cache`: `access_token` (a new `ora_` token), `token_type` (`"Bearer"`), `expires_in` (the granted lifetime in seconds, counted from the exchange, which is at most `CodeLifetime` after the approval) and `scope` (the granted scopes, space separated, in `AgentScopes.All` order); no `refresh_token`. In one transaction it holds the project, sets the project wall from the code's project (`ai.find_oauth_code`, then `AiSql.UseProjectAsync`, as the ending job does: this is platform data, not tenant SQL), issues the token through `AgentToken.Issue` with the granted name, scopes, lifetime and dry run flag, `issued_by` the approver, `oauth_client_id` the client and `authorized_at` the approval's `decided_at`; marks the code used with the token's ID; sets the client's `last_used_at` (no event, a named outbox exception); and writes `agent_token.created` (actor the approver, the client's address, payload and audit diff with `oauth_client_id`) and its audit row.
- **AC-15**: The token endpoint checks in this order and refuses with RFC 6749 JSON errors and `Cache-Control: no-store`: (1) HTTPS guard (AC-7). (2) A body that is not the form or is over the cap, a parameter sent twice, a missing `grant_type`, `code`, `client_id` or `code_verifier`, or a `code_verifier` that is not 43 to 128 characters of `[A-Za-z0-9-._~]`: `400` `invalid_request`. (3) A `grant_type` other than `authorization_code` (`refresh_token` included): `400` `unsupported_grant_type`. (4) An `Authorization: Basic` header or a non empty `client_secret`: `401` `invalid_client` (another `Authorization` scheme is ignored). (5) An unknown `client_id`: `401` `invalid_client`. (6) The miss limiter: after 60 unknown codes from one client address in one minute, `429` with `Retry-After` and `invalid_request`, without a lookup. (7) A code that matches no row: `400` `invalid_grant`, counted as a miss. (8) Hold the project and lock the code row; a project being deleted: `invalid_grant`. (9) A used code: AC-16. (10) Expired, (11) issued to another client, (12) a `redirect_uri` sent and not equal to the authorization's, (13) `BASE64URL(SHA256(code_verifier))` not the stored challenge (compared in fixed time), each `400` `invalid_grant`; (14) a `resource` sent that does not normalize (AC-8 step 11) to the stored one: `400` `invalid_target`; (15) AC-17. Every refusal from step 10 on marks the code used and commits that before answering, so a code is tried at most once. An `invalid_grant` description names the reason in plain words and never echoes a value. A database outage answers `503` `{"error": "temporarily_unavailable"}` with `Retry-After: 5`.
- **AC-16**: A code is single use. A second exchange of a used code, whoever sends it and whatever its other parameters, answers `400` `invalid_grant` and revokes the token the first exchange issued when it is still live (`revoked_reason` `oauth_code_reused`, `agent_token.revoked` and its audit row, actor `system`), as OAuth 2.1 asks. So two exchanges at the same moment give one token, which the second then revokes, and a client that retries after losing the answer must sign in again; both are intended and tested.
- **AC-17**: The approver caps the issue at exchange time: when the approver no longer has a membership in the project's organization with the developer role or higher, when the project no longer exists, when the project is at `MaxLivePerProject` live tokens (counted under the agent token advisory lock), or when the code's lifetime is now above `Ai:AgentTokens:MaxLifetime`, the exchange answers `400` `invalid_grant` (its `error_description` names the reason) and issues nothing.
- **AC-18**: Issuer ending covers OAuth. `ai.agent_tokens` gains `authorized_at` (equal to `created_at` for a token a person issues by hand); the ending job (spec 0033 AC-18), at `READ COMMITTED`, first marks used every unused code the account approved at or before the event's `occurred_at` (`ai.find_issuer_codes`, then per project under its wall an `UPDATE … SET used_at` that waits for an exchange holding the row), and only then, in later statements, revokes the account's live tokens whose `authorized_at` is at or before that time. So a code approved before a sign out everywhere, a password change or reset, a deletion or a removal never yields a live token, whichever of the job and the exchange runs first. Lock order everywhere: request row, then the agent token advisory lock (approve); project hold, code row, then the advisory lock (exchange); code rows, then token rows (job); so none of them can deadlock another.

*The token afterwards*

- **AC-19**: The issued token is an ordinary agent token: every rule of spec 0033 (scopes, the issuer's live role on every request, dry run only, the project binding, guest level rules without `admin`, the `ai_issuers` ending, the self revoke) and of spec 0061 (approvals) applies, and it works on `/mcp` and on `/v1`. Its body (list, get, get current) gains `oauth_client` (`{id, client_id, name}`, `name` `null` when the client row is gone, or `null` for a token issued by hand). Revoking it in the console (`agent_token.revoke`) makes the very next `POST /mcp` with it answer `401` `agent_token.revoked` with the AC-3 challenge, in any `orvano` process; the client then starts a new sign in, which opens a browser again.
- **AC-20**: With logs at `Debug`, across a CIMD fetch, a registration, authorizations that pass and fail, an approve, a deny, exchanges that pass and fail and a reuse, no handle, code, code verifier or token, and no hash of any of them, appears in an `orvano` log line, a trace attribute, a problem or OAuth error body, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` or `core.idempotency_keys`; `ai.oauth_requests` and `ai.oauth_codes` hold the handle and code only as SHA-256. The handle never reaches a URL. The code reaches only the client's redirect URI and the approve answer (a secret response). Logs name a request only by its client's `oac_` ID. (`state` and `code_challenge` are not secrets; a reverse proxy's access log may hold them in the `/oauth/authorize` query.)

*Lifecycle*

- **AC-21**: `ai.oauth_codes` sits behind the project wall and is found across projects only through `ai.find_oauth_code(bytea)` (answering the project and organization), and the ending job's codes only through `ai.find_issuer_codes(uuid)`; both are `SECURITY DEFINER`, revoked from `PUBLIC`, and named only in `Modules/Orvano.Modules.Ai/OAuth/` (the first), `Modules/Orvano.Modules.Ai/AgentTokens/Ending/` (the second) and `Modules/Orvano.Modules.Ai/Persistence/` (`OAuthFunctionAllowListTests`). `ai.oauth_clients` and `ai.oauth_requests` hold no project. `ai.forget_project` also deletes the project's codes. A daily trim (`ai.oauth.trim`, 04:00 UTC) deletes requests and codes more than one day past `expires_at` (so a request's address and `User-Agent` live at most a day past its end), clients of either kind that never got a token and are older than `Ai:OAuth:UnusedClientLifetime` (1 day) with no pending request and no unused unexpired code, and any client whose `coalesce(last_used_at, created_at)` is older than `Ai:OAuth:KeepIdleClients` (90 days), all with no event (named outbox exceptions). A client's `created_ip` goes with its row.

*Surfaces*

- **AC-22**: The console page `/console/authorize/` (an `(entry)` page) shows a fragment `error` code as an alert, else reads the request with `agent_authorization.get`. Signed out, it asks you to sign in and comes back (`next=/console/authorize/`; the cookie survives the sign in). No request (`404`) says "This sign in request has ended. Start again from your app." Signed in, it shows "Signed in as `<email>` (`<role>`)" (the session's role in the instance's one organization) with "Not you? Sign out"; for a CIMD client, "Published by `<client_host>`" in large type above the name, the name as plain text; for a registered client, the name labelled "Name given by the app" with "Orvano cannot verify this name." and how long ago it registered; in both, "Returns you to `<redirect_origin>`" prominently; for a loopback redirect the warning "This app runs on your own computer. Continue only if you started this sign in yourself."; the request's IP next to yours and how long ago it started. A developer or admin chooses a project (required; preselected when there is exactly one; "Create a project first" with a link when there is none), the name (prefilled with `suggested_name`), the scopes (the agent token dialog's grouped checkboxes, preselected with the requested scopes; `admin` never preselected, shown apart with its warning and "The app asked for admin access." when requested), the lifetime (1 hour, 8 hours chosen first, 24 hours, 7 days, 30 days) and "Dry run only", then "Allow access" or "Deny". A viewer, or an account with no membership, sees "You need the developer role to connect an agent." and only "Deny". After a decision the page says "Returning you to `<redirect_origin>`…" and goes there with `location.assign(redirect_to)`. Errors (the fragment codes, a `404`, a `409`) show as an alert with `role="alert"`. Every console response carries `Content-Security-Policy: frame-ancestors 'none'` and `X-Frame-Options: DENY` (pinned for this page). The page passes the axe checks (WCAG AA) and works with the keyboard alone.
- **AC-23**: The "Agent tokens" section of project settings shows a "Source" column: "Console or CLI" for a token issued by hand, "OAuth: `<client name>`" for one issued through OAuth (with the `client_id` in a tooltip and a "Client removed" note when `name` is `null`), and the revoked reason `oauth_code_reused` reads "Ended because its sign in code was used twice". `orvano agent-tokens list` gains a `source` column (`person` or `oauth:<client name>`).
- **AC-24**: A real MCP client signs in. In the integration tests the official C# client (`ModelContextProtocol` `McpClient` with `HttpClientTransportOptions.OAuth`, dynamic registration, and an authorization redirect delegate that plays the browser: follows `/oauth/authorize` keeping its cookie, approves through the API with a developer's console session and that cookie, and hands back the code) connects to `/mcp` with no token, discovers, registers, signs in, lists the tools and calls `describe_schema`; a second test does the same with a CIMD client served by a local stub. `/check verify` repeats the thread live with a real client (Claude Code or the MCP Inspector) against a running Orvano, with the consent done in a browser.
- **AC-25**: `contract/` is regenerated with the three operations, the two events, `oauth_client_id` on `agent_token.created`, `oauth_client` on the agent token body, `oauth_code_reused` among the revoked reasons and the two error codes; `contract export --check` and `generate --check` pass, each operation has a contract case, `@orvano/management` gains the `agentAuthorization` service and the server SDKs' agent token types gain `oauth_client`. The routes outside `/v1` are not in the contract (`OAuthRouteTests` pins them). The console dev server proxies `/mcp`, `/oauth/` and `/.well-known/` like `/v1`, so the AppHost's public URL serves the whole flow; Caddy already sends every path to `orvano`. The docs site gains `/docs/start/mcp-oauth/` (after "MCP server" in the sidebar) with a compiled sample (`website/samples/typescript/mcp-oauth.ts`: discovery, PKCE and the token request with `fetch`); the MCP and agent token pages link it. `deploy/smoke-test.sh` reads both metadata documents through Caddy, registers a client and sees `resource_metadata` in the `/mcp` challenge. `orvano.ai.oauth.*` metrics are recorded as *Observability* says, and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: a small OAuth 2.1 authorization server in the Ai module that mints ordinary agent tokens, with consent on a console page and clients identified by CIMD first and dynamic registration second.

The client finds Orvano through the `/mcp` challenge and the two metadata documents, sends the browser to `/oauth/authorize`, which stores the request and binds it to that browser with an HttpOnly cookie; the person approves on `/console/authorize/` through three `management` operations, and `/oauth/token` swaps the single use PKCE bound code for an `ora_` token issued through `AgentToken.Issue` with the approver as issuer. No refresh token: the client signs in again when the token expires.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Answers fixed as requirements (taken from the design spec, specs 0033, 0035, 0061 and 0031 and the MCP authorization spec of 2026-07-28; the reasoning is in `rationale.md`):
- **What it issues**: the same agent token a person issues, bound to one project with an expiry (design spec: "Both produce an agent token bound to one project with an expiry").
- **Who consents**: a signed in developer or admin of the chosen project's organization, in the console; the token is capped by that person's live role on every request (spec 0033).
- **Client identity**: CIMD (the current MCP spec's preferred way) and dynamic registration (named in the design spec, deprecated by MCP but still used by many clients). Public clients only, PKCE `S256` required.
- **Revocation and audit**: the existing agent token revoke, plus audited approve, deny, issue and reuse.

Calls made while writing, each with its runner up:
- **Ai module, not Auth**: the server issues only agent tokens and serves only `/mcp`, both Ai's; the person's session is already checked by the pipeline. Runner up: Auth hosts it behind an `IAgentTokenIssuer` contract (the design spec's wording), which adds a cross module seam for no gain.
- **No refresh token**: the token is the agent token, whose `expires_at` never moves and whose ID is the audit actor and the owner of its approvals; rotating tokens would void pending approvals and split one agent across many IDs. Runner up: one hour tokens with rotating refresh tokens.
- **Consent on a console page through `/v1` operations**: the console is a static export, so `/oauth/authorize` stores the request and hands the browser to the console. Runner up: a server rendered consent page, a second UI stack.
- **The request rides in an HttpOnly cookie, not the URL**: a link cannot be forwarded to another person (consent phishing), and no URL, log or trace holds the handle. Runner up: the handle in the URL fragment, which a person could be tricked into opening, and which reaches request logs once it is in a `/v1` path. A sealed self contained handle (no request row) was weighed too: it removes the anonymous write, but the row is still needed to decide a request once, and the limits bound the write.
- **The code is issued at approve, the token at exchange**: so the token exists only when the client receives it and is never stored in clear. Runner up: issue at approve and seal it until the exchange.
- **Three tables**: clients and requests hold no project (the project is chosen at consent); codes do, so they sit behind the wall and are found through a `SECURITY DEFINER` function, the spec 0022 pattern. Runner up: one request table with a nullable project column, which breaks the project wall rule.
- **Loopback port exception, `localhost` included**: RFC 8252 asks it for native apps and MCP clients use `http://localhost:<port>/callback`, which a CIMD document cannot list port by port; everything else matches exactly. Runner up: the exception for IP literals only, which breaks those clients.
- **CIMD cache for one hour, failures fail closed**: simple and predictable; `Cache-Control` from the document is not read. Runner up: honor `Cache-Control`.
- **`authorized_at` on agent tokens plus burning unused codes in the ending job**: closes the race between a sign out everywhere and a code still in flight. Runner up: a one minute window accepted as risk.
- **Anti framing on every console response**: the consent page is a one click grant; `ConsoleFiles` already sends both headers on every console answer, and a test pins them for this page. Runner up: a page specific header, which would duplicate what exists. The page's URL holds no secret, so the console's `Referrer-Policy: strict-origin-when-cross-origin` stays.
- **A new `.RefusesCliLogin()` mark for approve**: approve needs both a role and a console session, and an endpoint carries exactly one access mark. Runner up: `.RequiresSession()` with the role checked in the handler, which hides the role from the contract and the role matrix.
- **Lenient registration, strict authorization**: registration ignores what it cannot honor (RFC 7591 lets the server choose), while every authorize and token check stays exact. Runner up: refuse unknown registration values, which breaks clients that ask for `client_secret_post` or a refresh grant by default.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, AI layer and Auth | "OAuth 2.1 sign in (the Auth module acts as authorization server with dynamic client registration)"; "Orvano as an OAuth server: the same module issues console sessions and agent tokens" | The Ai module is the authorization server for `/mcp` (spec 0063): CIMD first, dynamic registration kept for older clients, PKCE `S256`, no refresh token; consent at `/console/authorize/`. Console sessions stay with Auth |
| Spec 0033, data model and AC-18, follow up 74 | `issued_by`, `created_at` compared by the ending job; follow up: issue behind a Contracts interface | Adds `oauth_client_id` and `authorized_at`; the ending job compares `authorized_at` and burns the issuer's unused codes; revoked reason `oauth_code_reused`; `agent_token.created` gains `oauth_client_id`. Follow up done inside the Ai module, no interface |
| Spec 0035, AC-2 and follow up 74 | `WWW-Authenticate: Bearer realm="orvano"` | Adds `resource_metadata` and `scope` when OAuth is enabled (AC-3); follow up done |
| `server/AGENTS.md`, routes outside `/v1` | The OAuth callback and `/mcp` | Also the three `/.well-known/` routes, `/oauth/register`, `/oauth/authorize` and `/oauth/token` (spec 0063) |
| Spec 0010, `HttpsGuard` | Internal to Auth | Moved to `Orvano.Infrastructure/Api/` and shared |
| Root `AGENTS.md`, Rules | Named outbox exceptions | Adds the OAuth client rows (written by a register, a CIMD fetch and an exchange's `last_used_at`), the request rows (authorize, decided by approve and deny, which write events), the code rows (approve, exchange, the ending job's burn) and the `ai.oauth.trim`. For `/sync` |
| Spec 0031 and `server/AGENTS.md`, the CLI login caller | Passes `.RequiresRole` endpoints | Refused on an endpoint marked `.RefusesCliLogin()` (spec 0063) |
| `console/next.config.ts`, dev proxy | Proxies `/v1` | Also `/mcp`, `/oauth/` and `/.well-known/` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Ai/OAuth/` | `OAuthEndpoints` (the five routes outside `/v1`, mapped from `MapAiEndpoints` on the root, with their CORS and JSON errors), `OAuthMetadata` (both documents), `OAuthClients` (lookup by `client_id`, the register, the limits), `ClientMetadataFetcher` (the CIMD fetch on its own `HttpClient` over `GuardedConnector`, with the fetch limits), `AgentAuthCookie` (the `__Host-orvano_agent_auth` cookie), `RedirectUris` (AC-6), `AuthorizeRequest` (parse and check AC-8), `OAuthRequestStore`, `OAuthCodes` (issue, find through `ai.find_oauth_code`, exchange), `Pkce` (S256 check), `AgentAuthorizationEndpoints` (the three `/v1` operations), `OAuthOptions` (`Ai:OAuth:*`), `OAuthTrimJob` |
| `.../Orvano.Modules.Ai/AgentTokens/` | `AgentToken.Issue` takes `oauthClientId` and `authorizedAt`; the body's `oauth_client`; revoked reason `oauth_code_reused`; `Ending/` burns codes through `ai.find_issuer_codes` and compares `authorized_at` |
| `.../Orvano.Modules.Ai/Mcp/McpGate.cs` | The challenge of AC-3 |
| `.../Orvano.Modules.Ai/Persistence/` | `InitialAi` regenerated: the three tables, the two new functions, the two agent token columns, `find_issuer_tokens` answering `authorized_at` |
| `server/src/Orvano.Wire/Ids/OAuthClientId.cs`, `Orvano.Wire/Events/` | `oac`; `AgentAuthorizationApproved`, `AgentAuthorizationDenied`; `oauth_client_id` on `AgentTokenCreated` |
| `server/src/Orvano.Infrastructure/Api/HttpsGuard.cs` | Moved from Auth, public |
| `server/src/Orvano.Infrastructure/Api/Access/AccessMarks.cs`, `Modules/Orvano.Modules.Auth/Sessions/AuthStages.cs` | `.RefusesCliLogin()` and its check in `Authorize`; `AccessCoverage` allows it on `management` only |
| `console/next.config.ts` | The dev proxy rewrites for `/mcp`, `/oauth/` and `/.well-known/` |
| `server/src/Orvano.Host/ConsoleFiles/` | Unchanged: it already sends `frame-ancestors 'none'` and `X-Frame-Options: DENY`; a test now pins them for `/console/authorize/` |
| `server/tests/` | The classes under *Critical test scenarios*; `OAuthRouteTests`, `OAuthFunctionAllowListTests`; `tools/Orvano.OidcStub` or a small test server for the CIMD document |
| `console/src/app/(entry)/authorize/`, `console/src/agent-authorize/` | The consent page, reusing the agent token dialog's scope and lifetime parts (moved to a shared file) |
| `console/src/project-settings/agent-tokens-section.tsx` | The Source column and reason text |
| `cli/Orvano.Cli/Commands/AgentTokens/` | The `source` column |
| `contract/`, `sdks/`, `website/`, `deploy/smoke-test.sh` | Regenerated contract and SDKs; docs page, sample, sidebar test; smoke steps |

### Data model

Schema `ai`, baseline `InitialAi` regenerated (recreate dev databases).

`ai.oauth_clients` (instance level, no project, no wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`oac`) | no | Primary key |
| `kind` | `text` | no | `registered` or `metadata_document` (check) |
| `client_id` | `text` | no | Unique. The `oac_` text for `registered`, the URL for `metadata_document` |
| `name` | `text` | no | 1 to 200 characters |
| `redirect_uris` | `text[]` | no | Check `cardinality` 1 to 20 |
| `created_ip` | `inet` | yes | The registering address (`registered` only) |
| `metadata_fetched_at` | `timestamptz` | yes | Set exactly when `kind = 'metadata_document'` (check) |
| `last_used_at` | `timestamptz` | yes | Written only by a token exchange |
| `created_at`, `updated_at` | `timestamptz` | no | |

Indexes: unique `client_id`; `(created_ip, created_at)` for the per address limit; `(coalesce(last_used_at, created_at))` for the trim.

`ai.oauth_requests` (instance level, no project, no wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `handle_hash` | `bytea` | no | Primary key, SHA-256 of the handle's 32 bytes, check `octet_length = 32` |
| `client_id` | `uuid` | no | `ai.oauth_clients.id`, foreign key `ON DELETE CASCADE` (same module) |
| `redirect_uri` | `text` | no | Exactly as sent |
| `code_challenge` | `text` | no | 43 to 128 characters |
| `state` | `text` | yes | As sent, at most 1,024 |
| `requested_scopes` | `text[]` | no | Known values, `AgentScopes.All` order, may be empty |
| `resource` | `text` | no | `<origin>/mcp` |
| `client_ip` | `inet` | yes | |
| `user_agent` | `text` | yes | At most 512 characters |
| `status` | `text` | no | `pending`, `approved`, `denied` (check) |
| `decided_by` | `uuid` | yes | The account (`acc`); set exactly when `status` is not `pending` |
| `decided_at` | `timestamptz` | yes | Same rule |
| `created_at`, `expires_at` | `timestamptz` | no | |

Indexes: `(client_ip) WHERE status = 'pending'` for the throttle; `(expires_at)` for the trim and the instance count.

`ai.oauth_codes` (behind the project wall, `EnableProjectWall("ai", "oauth_codes")`):

| Column | Type | Null | Rule |
|---|---|---|---|
| `code_hash` | `bytea` | no | Primary key, SHA-256 of the code's 32 bytes |
| `project_id`, `organization_id` | `uuid` | no | The chosen project and its organization |
| `client_id` | `uuid` | no | `ai.oauth_clients.id`, foreign key `ON DELETE CASCADE` |
| `redirect_uri`, `code_challenge`, `resource` | `text` | no | Copied from the request |
| `name` | `text` | no | The granted agent name (`DisplayName`) |
| `scopes` | `text[]` | no | Granted, `AgentScopes.All` order, at least one |
| `lifetime_seconds` | `integer` | no | 300 to `Ai:AgentTokens:MaxLifetime` |
| `dry_run_only` | `boolean` | no | |
| `issued_by` | `uuid` | no | The approver |
| `decided_at` | `timestamptz` | no | The approval time |
| `expires_at` | `timestamptz` | no | `decided_at + CodeLifetime` |
| `used_at` | `timestamptz` | yes | Set once by an exchange (passing or failing), a reuse or the ending job |
| `agent_token_id` | `uuid` | yes | The token a passing exchange issued |

Indexes: `(project_id, expires_at)`; `(issued_by) WHERE used_at IS NULL`.

`ai.agent_tokens` gains `oauth_client_id uuid null` (no foreign key, the client may be trimmed first) and `authorized_at timestamptz not null` (check `authorized_at <= created_at`); `revoked_reason` adds `oauth_code_reused`; `ix_agent_tokens_issued_by` is unchanged.

Two functions, `LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog`, revoked from `PUBLIC` and granted to the app login:

```sql
CREATE FUNCTION ai.find_oauth_code(p_code_hash bytea)
  RETURNS TABLE (project_id uuid, organization_id uuid)
  AS $$ SELECT project_id, organization_id FROM ai.oauth_codes WHERE code_hash = p_code_hash $$;

CREATE FUNCTION ai.find_issuer_codes(p_account_id uuid)
  RETURNS TABLE (code_hash bytea, project_id uuid, decided_at timestamptz)
  AS $$ SELECT code_hash, project_id, decided_at FROM ai.oauth_codes
        WHERE issued_by = p_account_id AND used_at IS NULL $$;
```

`ai.find_issuer_tokens` answers `authorized_at` instead of `created_at`.

**Relationships**: a client has many requests and codes (cascade on trim); a code yields at most one token; a token names at most one client. No foreign key leaves the module.

**State transitions**:
- Request: `pending` → `approved` (approve) or `denied` (deny). Final. Past `expires_at` it reads as not found; trimmed a day later.
- Code: unused → used (an exchange, passing or failing; a reuse; the ending job). Final. Past `expires_at` it is refused; trimmed a day later.
- Client: registered or fetched → refreshed (a CIMD fetch after the cache lifetime) → trimmed (unused for a day, or idle for 90 days).

### Flows

Every change reads `TimeProvider` once.

**Authorize** (`GET /oauth/authorize`): AC-8 checks; for a CIMD `client_id`, the row is used when `metadata_fetched_at` is within `MetadataCacheLifetime`, else (after the fetch limits) fetched outside any transaction and upserted; then, in one transaction under `pg_advisory_xact_lock(hashtext('ai.oauth_requests'))`, count pending for the address (refuse) and the instance (delete the oldest), insert the request, commit, set the cookie, `302` to the console.

**Approve** (`/v1`, developer, `Orvano-Project`): read the cookie's handle, validate the body through `AgentToken`'s rules, then one `AiDbContext` transaction under the project's wall: hold the project; lock the request `FOR UPDATE` by `handle_hash` (missing or expired `404`, decided `409`); the live token count under the agent token advisory lock (`409` `agent_token.limit_reached`); update the request; insert the code; write the event and audit row; commit (a dry run rolls back as every `AiDbContext` change does); clear the cookie; answer.

**Deny**: read the cookie, lock, check, update, event and audit row, commit, clear the cookie, answer.

**Token** (`POST /oauth/token`): the AC-15 order. `ai.find_oauth_code(hash)` on a raw connection (none: count a miss, `invalid_grant`); then one `READ COMMITTED` transaction: `IProjectDirectory.HoldAsync`, `AiSql.UseProjectAsync`, lock the code `FOR UPDATE`; used: when `agent_token_id` names a live token revoke it (AC-16), commit, `invalid_grant`; else the checks of AC-15 and AC-17 (the approver's membership through `IMembershipDirectory.FindByAccountAsync`), marking the code used and committing on any failure; issue the token, mark the code used with its ID, touch the client, write the event and audit row, commit, answer.

**Issuer ending** (`ai.revoke_issuer_tokens`, spec 0033): first `ai.find_issuer_codes(account)`, and for each project with codes whose `decided_at <= before`, in its own transaction under its wall, `UPDATE ai.oauth_codes SET used_at = now WHERE issued_by = $1 AND used_at IS NULL AND decided_at <= $2` (this waits for an exchange holding a row); then the token step as before, comparing `authorized_at`, which a statement after the burn reads with a fresh snapshot.

**Trim** (`ai.oauth.trim`, daily 04:00 UTC, `MaxConcurrency = 1`): requests past `expires_at` by a day; codes past `expires_at` by a day, project by project under the wall; clients by AC-21 (deleting a client cascades to its requests and codes, which is why a client with an unused unexpired code is kept). No event.

**Routes outside `/v1`**: stages 1 to 5 run on them as on `/mcp` (forwarded headers, the request ID and `ClientIp`, the exception handler, status problems, routing); no `/v1` stage acts. Their own handlers read bodies with their caps, answer OAuth JSON errors, and turn a database outage into `503` `temporarily_unavailable` with `Retry-After: 5`. An unexpected exception still answers stage 3's `500` problem, and a wrong method routing's `405` problem; both are logged as today.

### API surface

Outside `/v1` (not in the contract, no `/v1` stage acts on them, errors in the OAuth JSON shape `{error, error_description}`):

| Route | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/.well-known/oauth-protected-resource/mcp`, `/.well-known/oauth-protected-resource` | GET | none | `200` resource metadata | anonymous | `404` when disabled |
| `/.well-known/oauth-authorization-server` | GET | none | `200` server metadata | anonymous | `404` when disabled |
| `/oauth/register` | POST | JSON `redirect_uris` (req), `client_name`, `token_endpoint_auth_method`, `grant_types`, `response_types` | `201` client | anonymous | `400` `invalid_redirect_uri`, `invalid_client_metadata`; `429` |
| `/oauth/authorize` | GET | `response_type`, `client_id`, `redirect_uri`, `code_challenge`, `code_challenge_method`, `state`, `scope`, `resource` | `302` to the console with the request cookie, or to the client with an error | anonymous | console errors; redirected errors (AC-8) |
| `/oauth/token` | POST | form `grant_type`, `code`, `client_id`, `code_verifier`, `redirect_uri` (optional), `resource` (optional) | `200` `access_token`, `token_type`, `expires_in`, `scope` | anonymous (public client) | `400` `invalid_request`, `invalid_grant`, `unsupported_grant_type`, `invalid_target`; `401` `invalid_client`; `429` |

Under `/v1` (`management`, in the contract, Ai module):

| Endpoint (operation) | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/agent_authorization` (`agent_authorization.get`) | GET | the request cookie | `200` `AgentAuthorizationRequest` | `.RequiresSession()` | `404` `agent_authorization.not_found`, `403` `auth.forbidden` |
| `/agent_authorization/approve` (`agent_authorization.approve`) | POST | the request cookie; `name` (req), `scopes` (req), `expires_in_seconds`, `dry_run_only`; `Orvano-Project` | `200` `{status, redirect_to}` | `.RequiresRole(Developer)`, `.RefusesCliLogin()`, `.RequiresProject()`, CSRF, secret response | `400` `request.validation_failed`, `404`, `409` `agent_authorization.decided`, `409` `agent_token.limit_reached`, `403` |
| `/agent_authorization/deny` (`agent_authorization.deny`) | POST | the request cookie | `200` `{status, redirect_to}` | `.RequiresSession()`, CSRF | `404`, `409`, `403` |

**Errors** (in the catalog, docs link `/docs/start/mcp-oauth/`):

| Code | Status | Title | Hint |
|---|---|---|---|
| `agent_authorization.not_found` | 404 | Sign in request not found | The request expired or was already answered. Start the sign in again from your MCP client |
| `agent_authorization.decided` | 409 | Sign in request already answered | This request was approved or denied already, perhaps by an answer that was lost on the way back. Start the sign in again from your MCP client |

**Console errors** (fragment codes the page maps to text): `invalid_request`, `invalid_client`, `client_metadata_unavailable`, `invalid_redirect_uri`, `https_required`, `temporarily_unavailable`.

### Events

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `agent_authorization.approved` | approve | `oauth_client_id`, `client_name`, `redirect_uri`, `project_id`, `name`, `scopes`, `dry_run_only`, `expires_in_seconds` | `oauth_client`; `before` null, `after` `{client_name, redirect_uri, name, scopes, dry_run_only, expires_in_seconds}` |
| `agent_authorization.denied` | deny | `oauth_client_id`, `client_name`, `redirect_uri` | `oauth_client`; `before` null, `after` `{client_name, redirect_uri}` |
| `agent_token.created` (changed) | exchange, create | adds `oauth_client_id` (string or `null`) | `after` adds `oauth_client_id` |
| `agent_token.revoked` (changed) | reuse | `reason` may be `oauth_code_reused` | unchanged shape |

No payload or audit row holds a handle, code, verifier, challenge, `state` or token.

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| metadata | `<origin>`, every URL | `PublicUrl.Origin` |
| metadata | `scopes_supported` | `AgentScopes.All` |
| `/mcp` challenge | `scope` | The constant `OAuthScopes.McpDefault` (`database.read database.write`, the scopes of today's tools) |
| register | `client_id` | `OAuthClientId.New()` |
| register | `client_name` | The body, or `"Unnamed MCP client"` |
| register, authorize, token | Client address | `RequestContextFeature.ClientIp` from stage 2 (stages 1 to 5 run on these routes as on `/mcp`); an IPv6 address counts by its `/64` |
| CIMD | Name, redirect URIs | The fetched document |
| authorize | Handle | 32 bytes of `RandomNumberGenerator`, base64url |
| authorize | Kept scopes | `scope` filtered by `AgentScopes.IsKnown`, deduplicated, ordered |
| authorize | `expires_at` | `now + Ai:OAuth:RequestLifetime` |
| get | `suggested_name` | The client's `name` cut to 63, or `"MCP client"` |
| get | `client_host`, `redirect_origin` | The CIMD URL's and the redirect URI's host, as `Uri.IdnHost` (ASCII) |
| get | `client_created_at` | The registered client's `created_at` |
| all three `/v1` operations | Which request | The `__Host-orvano_agent_auth` cookie, hashed |
| get | `redirect_loopback` | Parsed from the request's `redirect_uri` |
| get, approve | `approver_ip` | The caller's `ClientIp` |
| approve | Project, organization | `ITenantContext` (from `Orvano-Project`) |
| approve | Name, scopes, lifetime, dry run | The body, through `AgentToken`'s rules (default lifetime `Ai:AgentTokens:DefaultLifetime`) |
| approve | Code, its `expires_at` | 32 random bytes; `now + Ai:OAuth:CodeLifetime` |
| approve, deny | `redirect_to` | The request's `redirect_uri`, `state`, and `iss` = `<origin>` |
| token | `access_token` | `AgentTokenSecret.Generate()` inside the issue |
| token | `expires_in`, `scope` | The code's `lifetime_seconds` and `scopes` |
| token | `issued_by`, `authorized_at`, `oauth_client_id` | The code's `issued_by`, `decided_at`, `client_id` |
| token | The approver's role now | `IMembershipDirectory.FindByAccountAsync(issued_by)` |
| token body | `oauth_client` | `ai.oauth_clients` by `oauth_client_id` (same module) |
| ending | Which codes | `ai.find_issuer_codes(account)` with `decided_at <= before` |
| console | The projects to pick | `GET /v1/projects` |
| console | The person's role and email | The session query (`account.get_session`): the role in the instance's one organization |

### Key invariants

- The only credential this server issues is an agent token, so every agent rule applies to it; it never issues a refresh token, an ID token or a secret.
- No token exists before the exchange, and a token is never stored in clear; handles and codes are stored only as SHA-256.
- A code goes only to a redirect URI the client registered, matched exactly (the loopback IP port aside), and works once, within its lifetime, for the client that asked, with the verifier that made its challenge.
- A token never holds more than the approver chose, and never outlives the approver's right: a developer role at approval and at exchange, and the live role cap afterwards.
- Every approval, denial, issue and revocation writes an event and its audit row; anonymous steps (register, authorize, fetch) write none.
- The consent page can never be framed.

### Security model

- **Anonymous**: anyone may read the metadata, register a public client (limited), start an authorization (limited) and present a code (limited by misses). None of these reveals or changes any project.
- **Consent**: only a console session (never a CLI login, key or agent) of a developer or admin, for a project of their organization; any signed in account may deny.
- **Client identity**: a CIMD client is the owner of its `https` URL, shown by host; a registered client's name is unverified and shown so. The redirect origin is always shown, and loopback redirects carry a warning.
- **Mix up, fixation and phishing**: a handle is a 256 bit random value that lives only in an HttpOnly cookie of the browser that started the sign in, so a request cannot be guessed, read by a script, or forwarded to another person to approve; `iss` comes back in every redirect; PKCE binds the code to the client that started.
- **Who may deny**: any signed in account in the browser holding the cookie; Orvano has one organization, and nobody else can name the request.
- **Outbound**: the CIMD fetch goes only through `GuardedConnector` with no redirect, a size cap, a timeout, a per address and a concurrency limit, so a `client_id` can neither reach a private address nor turn Orvano into a fetch amplifier.
- **Spoofing**: a CIMD client is shown by its host (ASCII, punycode for international names) above its self chosen name; a registered client's name is marked unverified, with its age; the redirect origin is always shown.
- **Browser MCP clients**: out of scope here. `/mcp` keeps spec 0035's origin rule; a client that runs in a web page uses `Ai:Mcp:AllowedOrigins` or a proxy (follow up).
- **Clickjacking**: framing headers on every console response.
- **Revocation latency**: as spec 0033: a console revoke applies on the next request in every process.

### Configuration required

One new Compose variable, `ORVANO_MCP_OAUTH_ENABLED` (default `true`), for `Ai:OAuth:Enabled`. Settings under `Ai:OAuth:` (`OAuthOptions`, `ValidateOnStart`):
- `Enabled` (`true`)
- `RequestLifetime` (10 minutes; 2 to 30 minutes)
- `CodeLifetime` (60 seconds; 10 seconds to 10 minutes, and below `RequestLifetime`)
- `MaxPendingPerAddress` (10; 1 to 1,000, and at most `MaxPending`), `MaxPending` (1,000; 10 to 100,000)
- `Registrations:MaxPerAddressPerHour` (20; 1 to 10,000), `Clients:MaxUnused` (10,000; 100 to 1,000,000)
- `MetadataFetchesPerAddressPerHour` (20; 1 to 10,000), `MaxConcurrentFetches` (4; 1 to 64)
- `UnusedClientLifetime` (1 day; 1 hour to 30 days), `KeepIdleClients` (90 days; 31 to 3,650 days)
- `MetadataCacheLifetime` (1 hour; 1 minute to 24 hours), `MetadataTimeout` (5 seconds; 1 to 30 seconds)
- `AllowLocalClientMetadata` (`false`; refused unless `Api:PublicUrl` is a loopback origin; test hosts set `true`)

### Observability

Meter `Orvano.Ai`: `orvano.ai.oauth.registrations` (tag `outcome`: `created`, `invalid`, `limited`), `orvano.ai.oauth.metadata_fetches` (tag `outcome`: `fetched`, `cached`, `failed`), `orvano.ai.oauth.authorizations` (tag `outcome`: `started`, `refused`, `approved`, `denied`), `orvano.ai.oauth.tokens` (tag `outcome`: `issued`, `invalid_client`, `invalid_grant`, `reused`, `limited`). Logs: `Information` per approve, deny, issue and reuse (client `oac_` ID, project, token ID), `Warning` per failed CIMD fetch (the URL's host and the reason) and per reuse, never a secret.

### Critical test scenarios

- Happy path: register, authorize, read, approve as a developer, exchange, call `/mcp` `tools/list` with the token; events and audit rows for approve and issue; the token in the agent token list with its source, verifies **AC-5**, **AC-9**, **AC-10**, **AC-11**, **AC-14**, **AC-19**, **AC-23**
- Discovery: both resource documents, the server document, `openid-configuration` `404`, CORS preflight, the `/mcp` challenge with and without OAuth, disabled `404`s, verifies **AC-1**, **AC-2**, **AC-3**
- Redirect rules: each allowed and refused form; exact match; loopback port for `localhost`, `127.0.0.1` and `[::1]`; hosts never interchanged, verifies **AC-6**
- Authorize matrix: each step of AC-8 in order, console errors never redirect, redirected errors carry `state` and `iss`, every `resource` form, all seventeen scopes asked, the cookie's attributes, verifies **AC-8**, **AC-9**
- Throttles: 11th pending from one address, the instance cap evicting the oldest, 21st registration in an hour, the unused cap evicting then refusing, plain HTTP, verifies **AC-7**, **AC-9**
- Consent access: viewer approve `403`, CLI login `403` on all three, key and agent `403`, no cookie or another browser's session without the cookie `404`, decided `409`, expired `404`, dry run writes nothing, idempotent replays, limit reached, verifies **AC-10** to **AC-13**
- Token failures: each refusal of AC-15 in order, the code burned after one failed try, a missing `redirect_uri` accepted, a Bearer `Authorization` header ignored, the miss limiter at 61, verifies **AC-15**
- Single use: concurrent exchanges give one token which the second revokes; a reuse with a wrong verifier still revokes, verifies **AC-16**
- Cap at exchange: approver demoted to viewer, removed, project deleted, limit reached, verifies **AC-17**
- Ending race: sign out everywhere between approve and exchange gives no live token, in both orders and with the exchange holding the code row while the job runs, verifies **AC-18**
- CIMD: valid document, cache reuse, refetch after the lifetime, mismatched `client_id`, too big, slow, a query in the URL, private address refused without the local switch, the per address fetch limit, the switch refused with a public `Api:PublicUrl`, verifies **AC-4**
- Secret hygiene across every flow, verifies **AC-20**
- Walls and allow lists, trim, forget project, verifies **AC-21**
- Real client: the C# SDK with dynamic registration and with a CIMD stub, verifies **AC-24**
- Console Playwright and axe: signed out, approve, deny, viewer, errors, framing headers; agent tokens Source column, verifies **AC-22**, **AC-23**
- Contract cases for the three operations; smoke test, verifies **AC-25**

Pinned lists this feature changes (read the current values from main before each push): `ContractCatalogTests`, `ContractDocumentTests` (three operations, two events, two codes), `OrvanoIdTests` (`oac`), `SchedulerTests` (`ai.oauth.trim`), `ProjectWallTests` (the `oauth_codes` wall policy), `DatabaseStartupTests` (the two functions), `RoleCoverageTests` and `RoleMatrixTests` (three operations), `AgentTokenScenarioTests`, `McpConventionTests` (no new tool), `OAuthRouteTests` (the routes outside `/v1`), `AuditCoverage` (the two events have audit rows), the console's audit action labels and the docs sidebar test.

## Build plan

Tracer Bullet: one thin thread first (a registered client signs in and calls `/mcp`), then thicken.

1. Data and thread: `OAuthClientId` (`oac`), the three tables, the two functions, the two agent token columns and `InitialAi` regenerated; `AgentToken.Issue` with `oauthClientId` and `authorizedAt`; `/oauth/register`, a minimal `/oauth/authorize` with the request cookie, the three `/v1` operations with `.RefusesCliLogin()`, `/oauth/token`; an integration test that registers, approves through the API and calls `/mcp` with the token, satisfies **AC-5**, **AC-9**, **AC-10**, **AC-11**, **AC-14**, **AC-19**
2. Discovery: both metadata documents, the `/mcp` challenge, CORS, `Ai:OAuth:Enabled`, `OAuthRouteTests`, satisfies **AC-1**, **AC-2**, **AC-3**
3. Authorize and token hardening: `RedirectUris`, the AC-8 order with console and redirected errors, PKCE, `state`, `scope`, `resource`, `HttpsGuard` moved and applied, the token refusal matrix and the miss limiter, satisfies **AC-6**, **AC-7**, **AC-8**, **AC-15**
4. Consent rules: deny, decided and expired, console session only, role and access marks, dry run, idempotency, the limit at approve; single use, reuse revoke and the cap at exchange, satisfies **AC-12**, **AC-13**, **AC-16**, **AC-17**
5. CIMD: `ClientMetadataFetcher` on `GuardedConnector`, the cache, the local switch and a stub, satisfies **AC-4**
6. Lifecycle: registration limits, the pending throttle, the ending job's code burn and `authorized_at`, forget project, the trim and `SchedulerTests`, `OAuthFunctionAllowListTests`, the wall and function counts, satisfies **AC-7**, **AC-9**, **AC-18**, **AC-21**
7. Secret hygiene test and metrics, satisfies **AC-20**, **AC-25**
8. Real client tests with the C# SDK (registration and CIMD), satisfies **AC-24**
9. Contract: operations, events, body changes, codes; regenerate, contract cases; regenerate the SDKs, satisfies **AC-25**
10. Console: the consent page with Playwright and axe tests, the agent tokens Source column; CLI `source` column, satisfies **AC-22**, **AC-23**
11. Close: docs page and sample, MCP and agent token pages, sidebar test, smoke test, earlier document changes, satisfies **AC-25**

## Consequences

**Positive**:
- A person connects Claude, Cursor or VS Code to Orvano with one browser approval, and never handles a token.
- Every OAuth token is a normal agent token: one list, one revoke, one audit story, one set of caps.
- Works with clients on the current MCP spec (CIMD) and older ones (registration).

**Negative / tradeoffs**:
- Five routes outside `/v1` with their own error shape and CORS, which the pipeline's checks do not cover; their tests must.
- No refresh token: a client asks the person again when its token expires (8 hours by default, at most 30 days).
- An outbound fetch on an anonymous request (CIMD), bounded by the guard, the cap, the timeout and the cache.
- Open registration can fill a table; limits and the trim bound it.
- Three more tables and a trim to run; `InitialAi` is regenerated, so dev databases are recreated.

**Neutral**:
- The contract gains three operations, two events and two codes; the OAuth routes stay out of it, like the callback and `/mcp`.
- `agent_token.created` gains a field and `revoked_reason` a value.

## Follow-up

- [ ] Feature 76 (MCP full tool set) widens `OAuthScopes.McpDefault` as tools join, and may answer a missing scope on `/mcp` with a `403` `insufficient_scope` challenge so clients can ask for more.
- [ ] A token revocation endpoint (RFC 7009) for clients that sign out; today the agent uses `DELETE /v1/agent_token`.
- [ ] Refresh tokens, if people find signing in again too frequent; they must keep one agent token ID per grant.
- [ ] Browser based MCP clients: CORS on `/mcp` (with `WWW-Authenticate` exposed) for origins an admin allows, if a web client needs to call Orvano directly.
- [x] `/sync`: the routes outside `/v1`, the named outbox exceptions, `HttpsGuard` in Infrastructure, `.RefusesCliLogin()`, `Ai:OAuth:*` in `server/AGENTS.md`, the consent page and the dev proxy in `console/AGENTS.md`.
