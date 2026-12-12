# 0063. Rationale: OAuth sign in for agents

## Context

Agent tokens (spec 0033) give a coding agent a project bound, scoped, expiring credential, and `/mcp` (spec 0035) serves tools to them. Today a person creates the token in the console or the CLI and pastes it into the client's configuration. Remote MCP clients (Claude on the web and desktop, Cursor, VS Code, Claude Code) expect something else: the MCP authorization spec has them discover an OAuth 2.1 authorization server from the server's `401`, identify themselves, send the person's browser through a sign in and consent screen, and receive a token. A server without that flow either cannot be added to those clients at all, or forces the person into a copy and paste that leaks tokens into chat logs and screenshots.

The design spec names this feature (feature 74, M7, Beta tier): "OAuth 2.1 sign in ... for remote clients such as Claude, ChatGPT and Cursor. Both produce an agent token bound to one project with an expiry." Feature 75 (spec 0061) already makes an agent's destructive change wait for a person, which assumes an agent's identity (its token ID) stays stable while an approval is pending.

The forces: the flow mints a credential that acts in a project, so every step is security critical (PKCE, exact redirect matching, single use codes, consent capped by a live role, revocation, audit). Orvano is self hosted, so nothing can depend on a hosted identity service or on extra infrastructure. The console is a static Next.js export, so there is no server rendered page to host a consent screen. Every endpoint lives under `/v1` with problem+json, except where a spec says otherwise, and OAuth fixes its own URL shapes and error format. The MCP spec moved during 2026: its 2026-07-28 revision deprecates dynamic client registration in favor of client ID metadata documents (CIMD), while many clients still only register.

## Interview, answered from the project's sources

The session that started this feature asked that the design questions be answered from the design spec, the related specs, `AGENTS.md` and the MCP authorization spec, and that only a product decision the design spec does not settle go to the user. None did. Each answer below names its source.

| Question | Answer | Source |
|---|---|---|
| What credential does the flow produce? | An ordinary agent token (`ora_…`), bound to one project, with an expiry | Design spec, AI layer ("Both produce an agent token bound to one project with an expiry"); spec 0033 follow up for feature 74 |
| Who may consent? | A signed in developer or admin, the same people who may issue a token by hand; the token is capped by that person's live role on every request | Spec 0033 AC-1 and AC-11; the brief ("capped by that member's live role") |
| Where is the consent screen? | A console page, like the CLI device approval page | Spec 0031 AC-6 (the `/console/device/` precedent); `console/AGENTS.md` (static export) |
| How does the person pick the project? | On the consent page; the token is bound to it | Design spec ("bound to one project"); the client does not know Orvano's projects |
| Which scopes? | The agent token scopes; the client's `scope` preselects, the person decides; `admin` never preselected | Spec 0033 AC-3 and AC-22 (the `admin` warning) |
| Lifetime? | The person picks, as in the agent token dialog, 8 hours first, 30 days at most | Design spec ("default 8h"); spec 0033 AC-3 |
| Refresh tokens? | None | MCP spec: the server chooses whether to issue one, clients must not assume one; spec 0033 (`expires_at` never moves); spec 0061 (approvals belong to a token ID) |
| How do clients identify themselves? | CIMD first, dynamic registration kept | MCP spec 2026-07-28 (CIMD SHOULD, DCR deprecated, MAY); design spec (names DCR) |
| Client authentication? | None (public clients), PKCE `S256` required | MCP spec (PKCE MUST, S256); OAuth 2.1 |
| Redirect URI matching? | Exact, with OAuth 2.1's loopback IP port exception | MCP spec (exact match MUST); OAuth 2.1 (loopback port MUST be allowed); the brief |
| Which module? | Ai | Spec 0033 and 0035 put tokens and `/mcp` there; design spec module layout |
| How is revocation done? | The existing agent token revoke, which applies on the next request everywhere | Spec 0033 AC-5 (no cache) |
| What is audited? | Approve, deny, the issued token, every revoke (including a code reuse) | Spec 0014 (every event has its audit row); the brief |
| Rate limits on anonymous steps? | Per address and instance caps, and a miss limiter on codes | Spec 0031 (CLI login throttles), spec 0033 (rejection limiter) |
| Outbound fetch safety? | `GuardedConnector` only | Root `AGENTS.md` (every outbound request to a URL a tenant or caller chose goes through it) |
| Console accessibility? | WCAG AA, axe tests, keyboard only | Root `AGENTS.md`; the brief |

## Options considered

### Option 1: An OAuth server in the Ai module that mints agent tokens (chosen)

Five routes outside `/v1` (two metadata documents, register, authorize, token) plus three `/v1` operations the console consent page calls. The code is single use and PKCE bound; the token is created at exchange through `AgentToken.Issue` with the approver as issuer. CIMD and registration both supported. No refresh token.

**Pros**:
- One credential type: every agent rule, list, revoke and audit path already exists and applies unchanged.
- Works with the static console, the existing session, CSRF and role checks.
- Follows the current MCP spec and still serves older clients.

**Cons**:
- Routes outside `/v1` need their own error shape, CORS and tests.
- People sign in again when the token expires.

### Option 2: Short access tokens with rotating refresh tokens

A grant row holds a refresh token; each refresh mints a new one hour agent token and revokes the old one.

**Pros**:
- Clients stay connected for weeks without asking the person.
- A leaked access token is useful for an hour only.

**Cons**:
- Each refresh makes a new agent token ID: the audit log splits one agent across many actors, `GET /v1/agent_token/audit_events` loses history, and a pending approval (spec 0061) is voided when its token is revoked by rotation.
- A refresh token is a second long lived secret with reuse detection and its own revoke path, roughly doubling the security surface.

### Option 3: Put the OAuth server in the Auth module behind a Contracts interface

Auth owns clients, requests and codes, and asks the Ai module to issue through `IAgentTokenIssuer`.

**Pros**:
- Matches the design spec's wording ("the Auth module acts as authorization server").
- Keeps every sign in flow in one module.

**Cons**:
- The server issues only agent tokens and protects only `/mcp`; splitting it adds a cross module seam, two DbContexts in one exchange (no single transaction for the code and the token) and a second place to keep the agent rules.

### Option 4: Registration only, no CIMD

Support dynamic registration, which the design spec names, and skip the metadata documents.

**Pros**:
- No outbound fetch on an anonymous request.
- Fewer moving parts.

**Cons**:
- Deprecated by the MCP spec of 2026-07-28; clients that prefer CIMD (Claude) fall back only while the server offers registration, which may go away.
- A registered client's name is unverifiable, while a CIMD client is identified by its domain, a far better consent screen.

## Rationale

Option 1 keeps the credential the design spec promised: the token a remote client receives is the very agent token a person issues by hand, so the safety model of specs 0033 and 0061 (scopes, the live role cap, dry run only, the approval queue, the audit trail) needs no second implementation. The refresh token design (Option 2) collides with two settled decisions: an agent token's `expires_at` never moves, and an approval belongs to the requesting token's ID and is voided when that token ends. Signing in again at expiry is the safety trade the design spec already makes ("scoped, expiring tokens"), and the person picks how long, up to 30 days.

The Ai module (over Option 3) because the token, `/mcp` and the approval queue live there, and the exchange must create the token and spend the code in one transaction. The console page (over a server rendered page) because the console is a static export with an existing session, CSRF and role model; the authorize route hands the browser over with an unguessable handle in the URL fragment, which servers and proxies never log.

Both client identity methods (over Option 4) because the MCP spec of 2026-07-28 makes CIMD the recommended path and shows the client's domain on the consent screen, while the design spec and today's clients still need registration. The CIMD fetch is the one new outbound call; it goes through `GuardedConnector` like webhooks, with no redirect, a size cap, a timeout and an hour's cache.

The security details follow the forces: PKCE `S256` required (MCP and OAuth 2.1); exact redirect matching with only the loopback IP port exception OAuth 2.1 mandates; a one minute single use code whose reuse revokes the token it made (OAuth 2.1's guidance); `iss` in every redirect (RFC 9207, against mix ups); the approver's role checked at approval and again at exchange, and `authorized_at` plus a code burn in the ending job so a sign out everywhere cannot race a code in flight; anti framing headers so the one click consent cannot be clickjacked.

## Cross check

A second model (Sonnet 5.5) read the first draft against specs 0031, 0033 and 0035 and both `AGENTS.md` files. Its three blockers and the fixes made:

| Finding | Fix |
|---|---|
| Approve needs a role and a console session, but an endpoint carries one access mark, and a CLI login passes `.RequiresRole` | A new mark, `.RefusesCliLogin()`, beside the access mark; Auth's `Authorize` refuses a CLI login on it (AC-11) |
| The handle in a link is a bearer value: an attacker starts a sign in and sends the consent link to a developer (consent phishing) | The handle lives only in an HttpOnly `SameSite=Lax` cookie of the browser that started the sign in, so there is no link to send (AC-9, AC-10). This also keeps it out of every URL and request log |
| The CIMD fetch and the client upsert ran before any throttle, so anyone could make Orvano fetch and store without limit | A per address fetch limit, a concurrency cap and the unused client cap before any fetch; unused CIMD rows trimmed like registered ones (AC-4, AC-21) |

Other changes taken from it: the instance caps evict the oldest instead of refusing (AC-7, AC-9); one total order for the token endpoint, with a committed burn on failure (AC-15); a reuse revokes whoever sends it, and the second of two concurrent exchanges revokes the first's token, on purpose (AC-16); the ending job's isolation and the lock order (AC-18); the project hold in approve and the exchange (AC-11, AC-14); how the routes outside `/v1` behave (*Flows*); the dev proxy (AC-25); the loopback port exception extended to `localhost` (AC-6); `resource` accepted as the origin or `/mcp` (AC-8); `redirect_uri` optional at the token endpoint, as OAuth 2.1 has it (AC-15); lenient registration (AC-5); CIMD classification and the startup check of the local switch (AC-4); punycode hosts and a stronger host line on the consent page (AC-10, AC-22); the challenge replaced, never merged (AC-3); the pinned lists named (*Critical test scenarios*).

Weighed and not taken: a sealed self contained handle with no request row (the row is still needed to decide a request once, and the limits bound the write); `Referrer-Policy: no-referrer` and `no-store` on the consent page (its URL now holds no secret); CORS on `/mcp` for browser clients (a follow up, out of this feature's scope).

## References

**Project sources**:
- `docs/design/spec.md`, AI layer and Auth sections
- Specs 0033 (agent tokens), 0035 (MCP server), 0061 (approval queue), 0031 (CLI device approval), 0022 (OAuth flows behind the wall), 0057 (`GuardedConnector`), 0014 (audit)
- Root `AGENTS.md` and `server/AGENTS.md` (routes outside `/v1`, outbox exceptions, outbound rule)

**Practices & standards**:
- OAuth 2.1 (draft-ietf-oauth-v2-1-13), PKCE, RFC 8414 (server metadata), RFC 9728 (resource metadata), RFC 7591 (registration), RFC 8707 (resource indicators), RFC 9207 (`iss`), RFC 8252 (native apps), CIMD (draft-ietf-oauth-client-id-metadata-document-00)

**Links** (web verified 2026-12-12):
- MCP authorization, revision 2026-07-28: https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization
- Authorization server discovery: https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization/authorization-server-discovery.md
- Client registration: https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization/client-registration.md
- Security considerations: https://modelcontextprotocol.io/specification/2026-07-28/basic/authorization/security-considerations.md
