# 0097. Security review and threat model: rationale

## Context

Orvano is about to leave the private alpha. From the public beta (feature 100) on, people who are not its authors will run it on their own servers, put real users' data in it, and point agents and tenant code at it. Each of the 96 specs so far wrote its own security rules, and the root `AGENTS.md` collects them as invariants, but nothing yet says which boundary each rule guards, which attacker it stops, or whether the code really enforces it everywhere. A rule that is written down and enforced on nine endpoints of ten is the most dangerous kind.

The forces: the product is multi tenant by design (one Postgres, one process, many projects), it runs code it did not write (functions and Next.js sites), it hands out many credential kinds (seven at last count), it talks to addresses tenants choose (webhooks, OAuth client metadata, custom domains), and it lets AI agents act with real privileges. Each of those is a boundary where a small bug becomes a cross tenant leak or a host escape. The repo is public, so any unfixed finding written down in it is a public disclosure.

Not deciding leaves the first public users to find the gaps, and leaves contributors without a yardstick for a change that widens a boundary.

## Options considered

### Option 1: STRIDE per trust boundary

List every trust boundary, and for each, walk the six STRIDE kinds (spoofing, tampering, repudiation, information disclosure, denial of service, elevation of privilege). Each threat row names its control and the test that proves it.

**Pros**:
- Maps one to one onto the code's structure: each boundary has an owner module and a set of root `AGENTS.md` rules, so the review splits cleanly into milestones and parallel reviewers.
- Systematic coverage: the six kinds are a checklist that catches the threat nobody thought of (repudiation and denial of service are easy to forget).
- Easy to keep current: a new boundary is a new section; a widened one is a new row.

**Cons**:
- Can be shallow on a multi step attack that crosses several boundaries (a chain).
- Produces many rows that say "enforced, see test X", which is noise if not kept tight.

### Option 2: Attack trees per asset

For each asset (another project's data, the host, the master key), draw the tree of ways to reach it, with the controls on each branch.

**Pros**:
- Good at chains: it shows that a weak link two steps away matters.
- Prioritises by asset value.

**Cons**:
- Trees for eight assets across twenty boundaries get large and repetitive (most branches pass through the same boundaries).
- Harder to keep current: a change to one boundary touches many trees.
- Harder to split into review milestones.

### Option 3: Checklist review against OWASP ASVS only

Use the OWASP Application Security Verification Standard as the checklist and skip a product specific model.

**Pros**:
- Industry standard, quick to start.

**Cons**:
- Generic: says nothing about Orvano's own boundaries (the sandbox, agents, approvals, RLS per project, custom domains), which is where the real risk is.
- Produces a pass or fail list, not a model contributors can extend.

## Rationale

Option 1 fits a modular monolith whose security rules are already written per boundary: the root `AGENTS.md` rules become the controls column, and the review becomes "is each control really there, on every path". The weakness of STRIDE per boundary (chains) is covered by the asset register and the severity scale: a finding is rated by the asset it finally reaches, so a link in a chain to A3 or A5 is rated as such. ASVS (Option 3) stays useful as a reviewer's prompt for classic web bugs inside a boundary (session handling, input validation), but not as the model. Attack trees (Option 2) are the right tool for a deep dive on one asset, and an external pen test (Deferred on the scope) is the right place for that.

The severity scale ties "high" to the scope's done line in one sentence: anything that crosses a project, an account, the sandbox or a secret, reachable by an attacker the model admits, is high and must be fixed here. An `admin` member is trusted inside the instance's projects, because the console already lets an `admin` do almost anything there; counting that as a finding would drown the real ones.

The cross check (Sonnet, 2026-12-16) added boundaries B18 to B20 (email and signed anonymous links, logs and telemetry, secrets and the database connection), the row and finding ID formats, the review process, the drift test, the rule that unfixed findings of any severity carry no exploit detail, and the severity wording for roles and denial of service.

The threat model lives in `docs/security/`, not in this spec, because it outlives the review: later specs update it (AC-9). The findings stay in the spec, because they are this review's record. The public page is short and plain, because a self hoster needs "what is my job", not STRIDE tables.

## Review coverage

Six reviewers with fresh context each took a group of boundaries, read the code against the root `AGENTS.md` rules and the model, and reported findings plus the invariants they found enforced. Per boundary, each rule that touches it, the code that enforces it, and `enforced` or the finding ID. Paths are under `server/src/` unless they start with `deploy/`, `cli/` or `.github/`.

### B1 and B2. Caddy, and Caddy to `orvano`

| Invariant | Enforced by | Result |
|---|---|---|
| Only Caddy publishes ports; data, executor and Docker networks are internal | `deploy/compose.yaml` | enforced |
| `Orvano-Custom-Domain` set only by the catch all block, stripped on the instance and sites blocks | `deploy/Caddyfile` | enforced |
| The TLS ask never answers the public address | `deploy/Caddyfile`, `Sites/Serving/TlsAskEndpoint.cs` | SR-09 (fixed) |
| `/metrics` only on its own port | `Orvano.Host/Telemetry/MetricsPort.cs` | enforced |
| Per address limits see the real client address | the edge and `Api:` settings | open, SR-06, SR-22 |
| The shipped stack runs least privilege on pinned images | `deploy/` | open, SR-21 |

### B3. The console session

| Invariant | Enforced by | Result |
|---|---|---|
| Every `__Host-` cookie, `Secure`, `HttpOnly`, `SameSite=Strict`, stored as a hash | `Auth/Sessions/SessionTokens.cs` | enforced |
| CSRF: `Orvano-Csrf` compared in fixed time, plus `Origin` and `Sec-Fetch-Site` | `Auth/Sessions/AuthStages.cs` | enforced |
| Exactly one access mark per `management` endpoint, the role read on every request | `AuthStages.cs`, `AccessCoverage` | enforced |
| A CLI login is single use, refused where `.RefusesCliLogin()`, ended with the account's sessions | `Auth/CliLogins/`, `Sessions/SessionIssuer.cs` | enforced |
| Console reset links from `Api:PublicUrl`, setup token compared in fixed time | `Auth/AccountReset/`, `Auth/Setup/SetupToken.cs` | enforced |
| Console sign in resists guessing | `Auth/SignIn/` | enforced per email; open, SR-13 |

### B4. The API surfaces and `Orvano-Project`

| Invariant | Enforced by | Result |
|---|---|---|
| `Orvano-Project` never moves a credential to another project | `Projects/Resolution/ProjectStages.cs` | enforced |
| One scope mark per `client` and `server` endpoint | `ScopeCoverage` | enforced |
| An untagged `/v1` route refuses every credential | `AuthStages.cs` | SR-10 (fixed) |
| An idempotent answer is keyed by actor and project, withheld when secret | `Api/Idempotency/` | enforced; open, SR-14 |
| Refused credential lookups are bounded per address | `Api/Access/` | enforced; open, SR-03 |

### B5 and B6. End users, guests and API keys

| Invariant | Enforced by | Result |
|---|---|---|
| ES256 only, exact claims, session and user read on every request | `Auth/UserSessions/Tokens/AccessTokenReader.cs`, `Identify/AccessTokenCheck.cs` | enforced |
| Refresh rotation with grace and reuse detection under a row lock | `Auth/UserSessions/SessionRefresher.cs` | enforced |
| OAuth state hashed, PKCE `S256`, nonce per flow, join only by verified email | `Auth/OAuth/` | enforced |
| Native ID tokens: audience, hashed nonce, single use | `Auth/OAuth/IdTokenCheck.cs` | enforced |
| Emailed links only to registered origins or app schemes | `Auth/EmailLinks/RedirectLink.cs` | enforced |
| Passcode miss counter under a row lock, per address and per email limits | `Auth/Passwordless/` | enforced |
| A forwarding key holds `auth.forward_client_ip` alone; the sandbox strips `Orvano-Client-Ip` | `Projects/ApiKeys/Forwarding/`, `Orvano.Executor/.../ApiRoute.cs` | enforced |
| Keys stored as hashes, checked on every request, refused on `management` | `Projects/ApiKeys/` | enforced |
| `ICredentialCheck` shared by REST and the socket | `ApiKeyCredentialCheck.cs`, `UserCredentialCheck.cs` | enforced |

### B7. Agent tokens, MCP, agent OAuth and approvals

| Invariant | Enforced by | Result |
|---|---|---|
| An agent reaches `management` only through `.AllowsAgents`, capped by its issuer's live role | `AuthStages.cs`, `Ai/AgentTokens/Identify/AgentTokenCheck.cs` | enforced |
| An answer to an agent never carries a secret value, nor a way to sign in as a user | `McpTools.Lint`, `AgentCoverage`, the user handlers | SR-01 and SR-25 (fixed): `user.create_session` answered an agent a user's tokens, `user.update` let it set a user's password or email, and `user.create` and `user.update` let an agent without `admin` give a user labels; open, SR-26 |
| A change marked for agents takes a write scope | `AgentCoverage` | SR-11 (fixed) |
| Every tool call runs the in process `/v1` pipeline; `mcp_tool` only from `McpToolCallFeature` | `Ai/Mcp/McpToolRunner.cs`, `Api/InProcess/` | enforced |
| Only a person decides an approval; `AgentCap` and the digest recheck under the target's locks | `Ai/Approvals/`, each `IApprovalTarget` | enforced; open, SR-12 |
| PKCE `S256`, exact redirect URIs, single use codes, the approver's role checked at exchange | `Ai/OAuth/` | enforced |
| Consent only from a signed in member, for the request they saw | `Ai/OAuth/AgentAuthorizationEndpoints.cs` | SR-02 (fixed) |
| `orvano mcp` relays unchanged, holds its token in memory and revokes it at exit | `cli/Orvano.Cli/Commands/Mcp/` | enforced |

### B8, B11 and B12. Function calls, the sandbox and builds

| Invariant | Enforced by | Result |
|---|---|---|
| Every create body from `SandboxPolicy`, checked against the canonical one | `Orvano.Executor/Sandbox/SandboxPolicy.cs` | enforced; open, SR-20 |
| Docker only through the socket proxy; the executor refuses a mounted socket | `Orvano.Executor/Program.cs`, `deploy/compose.yaml` | enforced |
| Egress only through the proxy: allowlist, one lookup, denied ranges, checked addresses only | `Orvano.Executor/Egress/` | enforced |
| The executor API: token in fixed time, pool addresses refused | `Orvano.Executor/Api/AccessGuard.cs` | enforced |
| Sources checked by the shared `SourcePaths` on both sides | `Functions/Builds/SourcePackage.cs`, `Orvano.Executor/Sandbox/SourceArchive.cs` | enforced |
| A build stays within its caps | `Orvano.Executor/Sandbox/` | open, SR-07 |
| Function keys: keyed hash, own project only, refused on `management` | `Functions/CallKeys/` | enforced |
| The invoke rule before any secret opens; closed, missing and unknown answer the same `404` | `Functions/Calls/FunctionCalls.cs` | enforced |
| `/fn` answers carry `CSP: sandbox`, `nosniff` and no `Set-Cookie` on the API host | `Functions/Calls/CallAnswers.cs` | enforced |
| A GitHub delivery: HMAC in fixed time, caps before parsing, fork pull requests never build | `GitHub/Webhooks/` | enforced; open, SR-23 |

### B9. Realtime

| Invariant | Enforced by | Result |
|---|---|---|
| A credential only from the first `auth` message, never a cookie | `Realtime/Connect/ConnectEndpoint.cs`, `RealtimeConnection.cs` | enforced |
| Every row and file event checked with `CanRead` per subscriber | `Realtime/Dispatch/EventDelivery.cs` | enforced |
| A channel answers like its REST twin | `Realtime/Dispatch/` | open, SR-17 |
| Rooms: join and send by the longest prefix rule; the sender from the caller | `Realtime/Rooms/` | enforced |
| A resume cursor bound to project and credential, replayed with the rules of now | `Realtime/Resume/` | enforced |
| The inspector: developer and up, audit row first, cursor bound to project and account | `Realtime/Inspector/` | enforced |

### B10. Tenant SQL, RLS and the SQL console

| Invariant | Enforced by | Result |
|---|---|---|
| Claims, role and search path only from a verified caller, as parameters | `Permissions/CallerDatabase.cs`, `Database/TenantDatabase.cs` | enforced |
| Only `MigrationApplier` and `CallerDatabase` open `ITenantDatabase` | `TenantAccessAllowListTests` | enforced |
| No SQL from caller text: identifiers from the schema document, values as parameters | `Database/Rows/RowSql.cs`, `Changes/SqlText.cs` | enforced |
| Rules change only through `set_rules` | `Permissions/RuleCompiler.cs` | enforced (an agent with `admin` may apply a rules plan that drops nothing; the root rule's wording is looser than specs 0033 and 0061) |
| The SQL console: no memberships, `SELECT` on its own tables, a cursor in a read only transaction | `Database/Sql/` | enforced; open, SR-04; SR-15 accepted |
| Another project's database cannot be named | `Database/Databases/DatabaseDirectory.cs` | enforced |
| Constraint errors under RLS | `Database/Rows/RowErrors.cs` | SR-16 |

### B13. Site and custom domain hosts

| Invariant | Enforced by | Result |
|---|---|---|
| `Sites:BaseUrl` never shares a host with `Api:PublicUrl`; the branch runs stages 2 to 4 only | `Sites/SitesOptions.cs`, `Api/HostBranches.cs` | enforced |
| A route found only through `sites.find_route`; files named only by `SiteFiles` | `Sites/Serving/RouteCache.cs`, `Sites/Files/SiteFiles.cs` | enforced |
| SSR drops `__Host-orvano*` cookies and reserved env names | `Sites/Serving/SsrHeaders.cs`, `SsrForwarder.cs` | enforced |
| TXT values compared in constant time, instance names reserved | `Sites/Domains/` | enforced |

### B14, B18, B19 and B20. Outbound, email, logs and secrets

| Invariant | Enforced by | Result |
|---|---|---|
| Every tenant URL through `GuardedConnector`: one lookup, checked addresses, no proxy or redirect | `Outbound/` | enforced; open, SR-05 |
| SMTP's private host check | `Email/Smtp/` | enforced; open, SR-19 |
| Webhook signatures and `LogRedaction`; answers from lifted ranges withheld | `Webhooks/Delivery/` | enforced |
| Variables rendered once and encoded; `RecipientRedaction`; the unsubscribe token keyed and compared in fixed time | `Email/` | enforced |
| Spans, metrics and exported logs only through the scrubbers | `ServiceDefaults/SpanScrubber.cs`, `LogScrubber.cs`, `MetricViews.cs` | enforced |
| Every `[SecretPrefix]` has a `CredentialPatterns` entry | `Redaction/CredentialPatterns.cs` | enforced |
| AES-256-GCM with bound additional data, keys by HKDF | `Secrets/` | enforced |

### B15. Storage

| Invariant | Enforced by | Result |
|---|---|---|
| `StorageAccess` decides every file action | `Storage/Access/StorageAccess.cs` | enforced |
| Signed links: keyed hash over stored values, fixed time compare | `Storage/Files/SignedLinks.cs` | enforced |
| Downloads always `attachment`, `nosniff` and a sandbox CSP | `Storage/Files/FileEndpoints.cs` (`DownloadHeaders`) | enforced; SR-18 |
| Store keys only from typed IDs | `Storage/Blobs/BlobKey.cs`, `UploadKey.cs` | enforced |
| A tus upload bound to its creator; every chunk rechecked | `Storage/Uploads/` | enforced |
| Transform caps before any decode | `Storage/Transforms/ImageTransformer.cs` | enforced; open, SR-08 |
| A file column write only after `StorageAccess` | `Storage/References/FileReferences.cs` | enforced |

### B16 and B17. Backups, upgrades and the release

| Invariant | Enforced by | Result |
|---|---|---|
| Backups encrypted as they stream; the manifest MAC checked before any name is used | `Backups/Engine/`, `Backups/Restore/BackupVerifier.cs` | enforced |
| A project restore: admin people only, no agent mark | `Backups/Endpoints/` | enforced |
| Actions pinned by SHA, no `pull_request_target`, release secrets only in `Publish` | `.github/workflows/` | enforced |
| `install.sh` checks `SHA256SUMS` | `deploy/install.sh` | enforced |
| Dependency audits: `dotnet list package --vulnerable` clean; `pnpm audit --prod` flags development tools only | `pnpm-lock.yaml` | open, SR-24 |

Every reported finding held up when checked. Where two reviewers reported the same weakness (the TLS ask from the operations and sandbox reviews), it is one finding. The fresh model review (`/check review`) found SR-25, a sibling of SR-01, and held the open findings' detail out of the public tree. One rating was raised: the consent binding was reported as Medium and rounded up to High (SR-02) under the severity rule, because the missing binding lets someone else's client get a token in the victim's project.

## References

**Project sources**:
- Root `AGENTS.md` (the Rules section) and the area `AGENTS.md` files.
- Specs 0010 to 0096, each for its own boundary.
- `SECURITY.md`.

**Practices & standards**:
- STRIDE threat modelling per trust boundary (Microsoft's threat modelling method).
- OWASP Application Security Verification Standard, as the reviewer's prompt for classic web bugs.
- Coordinated disclosure: no public exploit detail before a fix.
