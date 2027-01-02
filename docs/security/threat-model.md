# Orvano threat model

This is the living threat model for Orvano (spec [0097](../specs/0097-security-review-threat-model/index.md)). It says what Orvano defends, against whom, where the trust boundaries are, and for each boundary which control stops each threat and which test proves the control. A change that adds a trust boundary or widens one (a new credential kind, a new outbound path, a new place tenant code runs, a new cookie, a new public host) updates this file in the same pull request.

The self hoster's short version is the docs page [`/docs/operate/security/`](../../website/src/content/docs/docs/operate/security.mdx). How to report a vulnerability is in [`SECURITY.md`](../../SECURITY.md).

## Scope and assumptions

- **In scope**: the `orvano` server and every module, `orvano-executor` and the sandbox it runs, the Compose and Caddy setup in `deploy/`, `deploy/install.sh`, the console, the CLI, the SDKs (as clients), the release workflow and what it publishes.
- **Out of scope**: the operator (T7) and the server's own OS, Docker engine and kernel (the operator's job, see *Operator duties*); the SMTP server, S3 service, DNS provider and GitHub themselves; a tenant's own app logic and the rules a tenant writes (a project that marks a table public gets a public table).
- **Assumptions**: Postgres, Caddy and the Docker engine behave as documented; the master key never leaves the server and its secret store; TLS terminates at Caddy and the only published ports are Caddy's.

## Assets

| ID | Asset | Where it lives |
|---|---|---|
| A1 | Tenant data | project schemas (one per database), file blobs (disk or S3), `core.events` |
| A2 | Platform state | `core`, `auth`, `ai`, `functions`, `sites` and the other module schemas: members, roles, keys, approvals, deployments |
| A3 | Secrets at rest | the master key, the database password, function and site secrets (sealed with `ISecretProtector`), webhook signing secrets, the GitHub App key, SMTP and S3 passwords, backup data keys |
| A4 | Credentials in flight | console session cookies, user access and refresh tokens, API keys, agent tokens, function keys, signed links, OAuth codes and verifiers, CLI login codes, resume cursors |
| A5 | The host | the `orvano`, `orvano-executor`, Postgres and Caddy containers, the Docker socket, the server |
| A6 | Availability | request capacity, the job queue, disk, executor capacity |
| A7 | Audit trail | `core.audit_events` (append only) |
| A8 | Release integrity | images, CLI archives, `deploy/install.sh`, SDK packages |

## Attackers

| ID | Attacker | Holds | Trusted for |
|---|---|---|---|
| T0 | Anyone on the internet | nothing | nothing |
| T1 | An end user of some project, or a guest | a user session, or none | their own rows and files, by that project's rules |
| T2 | A holder of one project's API key | a `client` or `server` key with scopes | that project, within the key's scopes |
| T3 | An agent | an agent token (`ora_`), by hand or through MCP OAuth | that project, within its scopes, capped by its issuer's live role, never a destructive or rules change without a person's approval |
| T4 | A console member | a member session with a role (`viewer`, `developer`, `admin`) | the instance's projects at that role; an `admin` is trusted inside the projects, never over the host |
| T5 | Tenant code | a function or a Next.js site running in the sandbox, with the function key of its call | its own project's API through that key; nothing on the host or other networks |
| T6 | A tenant chosen address | a webhook URL, a custom domain, an OAuth client's metadata URL, a GitHub delivery | nothing |
| T7 | The operator | the server shell, the Compose environment, the master key | everything (outside the model) |

## Severity

| Level | Means |
|---|---|
| Critical | A T0 caller (no credential) can cross a project boundary, take over an account or the instance, run code outside the sandbox, or read an A3 secret. |
| High | The same impacts reachable by a T1 to T6 attacker, or a bypass of a root `AGENTS.md` rule that guards a boundary (role, scope, agent mark, approval, RLS, sandbox wall, outbound guard, secret redaction, cookie rule) with real impact. A credential or secret reaching a log, event, audit row or answer that a less trusted party reads is High. |
| Medium | Needs an unlikely precondition (an `admin` acting against their own instance, a non default operator setting, a narrow race), leaks only metadata of another project (existence, counts, IDs), or lets one tenant degrade the instance beyond its limits. |
| Low | Defense in depth or hardening with no direct impact. |

A high finding (Critical or High) is fixed before the change that finds it merges, with a test that fails first. A finding that cannot be fixed at once is reported privately and recorded publicly only by its ID, severity, boundary and the invariant it weakens, never by what is weak or where.

## Coverage of the security critical areas

| Area | Boundaries |
|---|---|
| Auth (members, end users, keys) | B3, B4, B5, B6 |
| Tenant isolation and RLS | B4, B9, B10, B15 |
| The function sandbox | B8, B11, B12 |
| Agent tokens and the approval queue | B7 |
| Cookies | B3, B13 |
| Uploaded files | B12, B15 |
| Outbound requests (SSRF) | B14 |
| Operating it (backups, upgrades, release) | B1, B2, B16, B17 |
| Email and anonymous signed links | B18 |
| Logs, telemetry and secrets | B19, B20 |
| The CLI on a person's computer | B21 |

## Trust boundaries

Each section names what crosses the boundary, then one row per threat, `Kind | Threat | Control | Proof`: the STRIDE kind (S spoofing, T tampering, R repudiation, I information disclosure, D denial of service, E elevation of privilege), the threat and who tries it, the control (the rule and the code that enforces it) and the test class that would fail if the control went away. A kind with no real threat at a boundary is left out. A finding ID (`SR-NN`, see spec 0097's *Findings*) marks a control that was missing or weak when reviewed: `SR-NN, fixed` names the fix, and `open, SR-NN` marks one not yet fixed, whose detail stays out of the public tree until the fix ships. A control with no test is itself a finding. `ThreatModelDriftTests` fails when a test class named here does not exist.

### B1. The internet to Caddy

What crosses: every request, on the instance host (`Api:PublicUrl`), the console's own host when one is set (`Api:ConsoleUrl`, spec 0105), the sites wildcard (`Sites:BaseUrl`), function domains and custom domains.

| | Threat | Control | Proof |
|---|---|---|---|
| S | A request claims to come from a custom domain host by sending `Orvano-Custom-Domain` itself | the instance and sites blocks strip the header; only the catch all block sets it (spec 0083) | `deploy/smoke-test.sh`, `DomainRoutingTests` |
| I | Traffic read in transit | TLS on every block, HSTS on the instance host, certificates only for verified names (TLS ask) | `DomainTests`, `deploy/smoke-test.sh` |
| I | Metrics scraped from the public port | Prometheus answers only on its own port, which no Caddy block forwards and Compose never publishes (spec 0093) | `TelemetryPortTests` |
| D | Flooding the instance | Caddy limits, the API rate limiter (spec 0013), body size caps per endpoint | `ApiRateLimitTests` |
| S | A console address that is not this server collects invitation and reset links | links take their address from the settings, never from a request; startup refuses a console address that is the API host or a sites name, and the setup check probes the console host too (spec 0105) | `ConsoleHostTests`, `ConsoleAddressTests`, `SetupCheckTests` |
| E | The TLS ask reached from the public address by a path variant | Caddy refuses every path under `/sites/tls/ask` on public blocks, and `orvano` answers it only to a private caller (spec 0083; SR-09, fixed) | `deploy/smoke-test.sh`, `DomainRoutingTests` |
| E | The shipped stack runs with more privilege or less pinning than it needs | Caddy runs as uid 1654 with no capability and a read only root, every image has a digest, and startup refuses `Webhooks:AllowHttp` on a public server (spec 0101) (SR-21, fixed) | `deploy/smoke-test.sh`, `release-test.sh`, `WebhooksOptionsTests` |

### B2. Caddy to `orvano`

What crosses: the forwarded request, with the client address and the original host.

| | Threat | Control | Proof |
|---|---|---|---|
| S | A forged `X-Forwarded-For` picks someone else's rate limit or throttle bucket | forwarded headers are believed only from the hosts named in `Api:ProxyHosts` (spec 0101) | `ForwardingTests` |
| E | A request on a site or custom host reaches an API, console or MCP route | the host branches run only stages 2 to 4 and their own handler (`AddApiHostBranch`, specs 0076, 0083) | `SiteIsolationTests`, `DomainRoutingTests` |
| E | A route meant for apps answers on the console host, or signing in answers on the API host | `ConsoleHostMiddleware` picks the host by the `Host` header alone and refuses by default on the console host; only marked routes answer there (spec 0105) | `HostMarkTests`, `ConsoleAddressTests`, `ConsoleHostTests` |
| S | Many clients counted as one by the per address limits | the `client` network Caddy publishes its ports on has IPv6, so a client keeps its own address on both; `ORVANO_IPV6=false` only where Docker cannot (spec 0101) (SR-06, fixed) | `deploy/smoke-test.sh` |
| S | A forwarded address set by something other than Caddy | forwarded headers are dropped unless the peer is a host named in `Api:ProxyHosts`, `caddy` under Compose (spec 0101) (SR-22, fixed) | `CallerAddressTests`, `ForwardingTests` |

### B3. The console session

What crosses: a member's sign in, their `__Host-` session cookie, CLI logins. When the console has a host of its own (spec 0105), signing in happens only there.

| | Threat | Control | Proof |
|---|---|---|---|
| S | Password guessing | sign in throttle, breached password check, hashing with upgrade on sign in (specs 0010, 0018) | `SignInTests`, `BreachedPasswordTests`, `AuthLimitTests` |
| S | A stolen session cookie used from elsewhere | `__Host-` cookies, `Secure`, `HttpOnly`, `SameSite`; sessions end on password change and sign out | `HostOnlyCookieTests`, `SessionTests`, `ChangePasswordTests` |
| T | Cross site request forgery with the member's cookie | cookie authenticated changes require the console's own origin and a non simple request | `CorsTests`, `WebOriginsAllowListTests` |
| E | Tenant content on the API host (a function's answer) uses the member's session | with a console host set, the session cookie is kept host only by the browser, is not read on the API host, and a change needs the console's own origin (spec 0105) | `ConsoleAddressTests`, `HostOnlyCookieTests`, `deploy/smoke-test.sh` |
| E | A member acts above their role | every `management` endpoint has exactly one access mark, and the role is checked on every request (spec 0011) | `RoleCoverageTests`, `RoleMatrixTests`, `MemberRulesTests` |
| E | A CLI login approved by the wrong person, or reused | single use codes, the approving member's own session, ended with the account's sessions (spec 0031) | `CliLoginTests` |
| R | A member denies a change | every event writes its audit row in the same transaction; `core.audit_events` is append only (spec 0014) | `AuditCoverageTests`, `AuditImmutabilityTests`, `AuditTableAllowListTests` |
| S | Password guessing against console accounts | the sign in throttle per email (spec 0010) and a failure limit per address (spec 0101) (SR-13, fixed) | `SignInTests`, `CallerAddressTests` |

### B4. The API surfaces and `Orvano-Project`

What crosses: every `/v1` request on `client`, `server` and `management`, with the project named by the `Orvano-Project` header.

| | Threat | Control | Proof |
|---|---|---|---|
| E | A credential of project A acts in project B by naming B in the header | `.RequiresProject()` binds the header to the caller's project for keys, users, agents and function keys; members are checked against the instance role (spec 0012) | `ProjectWallTests`, `TenancyTests`, `PipelineAccessTests` |
| E | An endpoint without an access or scope mark | `AccessCoverage` and `ScopeCoverage` fail the build | `RoleCoverageTests`, `ScopeCoverageTests` |
| T | A replayed `Idempotency-Key` returns another caller's stored answer | the stored answer is keyed by caller and project as well as the key (spec 0007) | `PasswordIdempotencyTests`, `ApiPipelineTests` |
| I | Error answers leak internals | problem+json with a stable `code` and `hint`, no exception text | `ApiPipelineTests` |
| E | An agent token on a `/v1` route with no surface tag | `Authorize` refuses an agent there as it refuses every other credential (SR-10, fixed) | `AgentMarkRuleTests` |
| D | Refused credential lookups flood the database or lock other callers out | per address refusal limits (`RejectionLimiter`), which a credential that worked before passes; a project's sandboxes count under a source the executor signs (spec 0101); a count holds for its whole window (SR-03, SR-28, fixed) | `ApiKeyEndpointsTests`, `CallerAddressTests`, `CallerAddressUnitTests`, `LimitWindowTests` |
| I | One caller sees another's stored idempotent answer | answers keyed by actor and project, an anonymous one by its whole request, withheld when secret (specs 0006, 0101) (SR-14, fixed) | `ApiPipelineTests`, `ApiDatabaseTests` |
| D | An answer, event or frame far larger than the JSON that was stored | a number in a stored `json` value, a `json` default or file metadata has at most 1,000 digits, its exponent written out, and a whole row write, a default or metadata takes at most four times its own limit with every number written out; a function's log, which is never refused, keeps its long numbers as strings (`JsonText.NumbersFit`, `JsonText.WrittenFits`, specs 0028, 0032, 0041, 0062) (SR-38, fixed) | `NumberSizeTests`, `RowsHardeningTests`, `FunctionCallTests` |
| T | A value an app passes on from its own users makes an SDK or CLI call reach another operation | each SDK's transport and the CLI's client refuse an empty, `.` or `..` part of a path before sending (SR-39, fixed) | `TransportTests`, `OperationRuntimeTests` |
| T | A value an app passes on from its own users adds to a request's headers | the C# SDK and the CLI refuse a header value that is not printable ASCII before sending (SR-44, fixed) | `TransportTests`, `OperationRuntimeTests` |

### B5. End users and guests

What crosses: a project's users signing in (password, magic link, passcode, OAuth, native ID tokens), their access and refresh tokens, and guests.

| | Threat | Control | Proof |
|---|---|---|---|
| S | Account takeover by guessing a passcode or replaying a magic link | single use tokens, passcode failure counter, expiry (specs 0021, 0018) | `PasscodeTests`, `MagicLinkTests`, `PasswordlessRaceTests` |
| S | An ID token from another app, or a replayed one, signs in | audience and issuer checks, used ID token rows (spec 0025) | `IdTokenSignInTests` |
| S | OAuth login CSRF or code injection | `auth.oauth_flows` state bound to the browser, PKCE, single use (spec 0022) | `OAuthCallbackTests`, `OAuthRaceTests` |
| S | A stolen refresh token used after rotation | rotation with reuse detection ends the family (spec 0016) | `RefreshTests` |
| I | Sign in answers tell whether an email has an account | the same answer for unknown and wrong (spec 0018) | `AuthLimitLeakTests`, `PasswordLeakTests`, `PasswordlessLeakTests` |
| E | A user reads or writes rows or files the rules deny | `PermissionRules` and RLS (B10), `StorageAccess` (B15) | `PermissionIsolationTests`, `StoragePermissionsTests` |
| S | A call one user started is sent as the next user of the same app | the TypeScript and Dart SDKs bind a call, its retries and every part of a large upload to the user who started it (specs 0019, 0020, 0045) (SR-42, fixed) | `session.test.ts`, `resumable.test.ts`, `session_test.dart`, `resumable_test.dart` |
| S | A session goes on after the app signed out | a sign out or a clear in an SDK outlives every refresh and sign in still being stored (SR-43, fixed) | `session.test.ts`, `session_test.dart` |

### B6. API keys

What crosses: `client` and `server` keys on the `client` and `server` surfaces.

| | Threat | Control | Proof |
|---|---|---|---|
| S | A key guessed or read from the database | 240 bit secrets, stored only as a hash, looked up by hash (spec 0013) | `ApiKeyEndpointsTests`, `FindApiKeyAllowListTests` |
| E | A key does more than its scopes | `.RequiresScope(...)` on every endpoint, `403` `auth.scope_required` (spec 0013) | `ScopeCoverageTests`, `ApiKeyEndpointsTests` |
| E | A key reaches `management` | keys are refused on `management` | `PipelineAccessTests` |

### B7. Agent tokens, MCP, agent OAuth and the approval queue

What crosses: agent tokens (`ora_`) on `/v1` and `/mcp`, the agent OAuth flow, and approvals.

| | Threat | Control | Proof |
|---|---|---|---|
| E | An agent reaches a `management` endpoint without `.AllowsAgents` | `AgentCoverage.Check` (spec 0033) | `AgentTokenScenarioTests`, `AgentTokenRefusalTests` |
| E | An agent outlives its issuer's role | `AgentCap` checks the issuer's live role on every call and at approval (specs 0033, 0061) | `AgentTokenThreadTests`, `ApprovalScenarioTests` |
| E | An agent runs a destructive change itself | the owning module answers `pending_approval`; only a person approves; the plan digest is checked inside the target's locks (spec 0061) | `ApprovalQueueTests`, `ApprovalLifecycleTests`, `McpDeleteApprovalTests` |
| E | An MCP tool takes a second code path | each tool call runs the `/v1` pipeline in process (`McpToolRunner`), `mcp_tool` set only from `McpToolCallFeature` (specs 0035, 0080) | `McpAccessTests`, `McpToolMatrixTests`, `McpToolFeatureAllowListTests`, `InProcessApiAllowListTests` |
| I | An agent reads a secret shown once | `.WithholdsSecretFromAgents()` answers `null`, enforced by `McpTools.Lint` (spec 0067); from spec 0097 `AgentCoverage` also refuses any endpoint an agent can reach that answers such a secret without `.WithholdsSecretFromAgents()` or `.RefusesAgents()` (SR-01, fixed) | `McpToolTests`, `SecretLeakTests`, `AgentMarkRuleTests` |
| E | An agent gets or sets an end user's credentials (a session, a password, an email) and acts as that user after its own token ends | `user.create_session` carries `.RefusesAgents()`; `user.update` refuses an agent's password, email and verified state (SR-01, fixed) | `AgentEndUserCredentialTests` |
| E | An agent gives a user rule privileges its own scopes lack (a label), then a person signs in as that user | an agent without `admin` may remove a user's labels but never add one (SR-25, fixed) | `AgentEndUserCredentialTests`, `McpAppToolTests` |
| E | An agent lets in a person the project would not let sign up | `user.create` refuses an agent without `admin` while sign up is off (spec 0101) (SR-26, fixed) | `AgentEndUserCredentialTests` |
| E | An agent makes a Next.js site's code live, which runs with the project's secrets | a deploy to a Next.js site, and a promote or rollback on one or to a Next.js deployment, refuse an agent without `admin`, decided on the site's framework and the deployment's kind from the locked rows (spec 0090) (SR-37, fixed) | `SiteAgentTests` |
| E | A change marked for agents takes no write scope | `AgentCoverage` refuses a scopeless agent mark on a change (SR-11, fixed) | `AgentMarkRuleTests` |
| E | A person approves a sign in other than the one the consent page showed | approve must send the `request_tag` `agent_authorization.get` answered, else `409` `agent_authorization.changed` (SR-02, fixed) | `AgentOAuthConsentTests` |
| E | A revoked agent's approved plan still runs | `AgentCap` rechecks the token before the run (spec 0061) and holds it and its issuer's membership until the run commits (spec 0101) (SR-12, fixed) | `ApprovalScenarioTests` |
| S | An OAuth client steals a code by a lookalike redirect | redirect URIs matched exactly (only a loopback port may differ), PKCE `S256` only (spec 0063) | `AgentOAuthAuthorizeTests`, `AgentOAuthTokenTests` |
| S | The hop from the API host to the consent page on the console host leads elsewhere, or loses the binding to the browser | the target is the console address from the settings with the query as sent; the request is stored and its `__Host-` handle cookie set only on the console host; the issuer stays the API address (spec 0105) | `ConsoleAddressTests` |
| S | A code replayed | single use, a second exchange revokes the token (spec 0063) | `AgentOAuthTokenTests`, `AgentOAuthLifecycleTests` |
| E | Consent given by a CLI login | `.RefusesCliLogin()` on consent (spec 0063) | `AgentOAuthConsentTests` |
| S | A session token of `orvano mcp` outlives it | revoked at exit, and when the stop comes while it is being issued (spec 0072) (SR-50, fixed) | `McpCommandTests` |
| I | An agent reads a secret inside other text | `McpRedaction` hides known shapes and every address with a password, however short (spec 0069) (SR-52, fixed) | `McpResourcePromptUnitTests` |

### B8. `/fn`, function calls and function keys

What crosses: calls to functions over `/fn` and `function.invoke`, and the function key (`orf_`) a call hands its code.

| | Threat | Control | Proof |
|---|---|---|---|
| S | A caller picks its identity by a header | the caller comes only from a verified credential (`ICredentialCheck`, spec 0062) | `FunctionKeyCallerTests`, `CredentialCheckParityTests` |
| E | A function key used in another project, after its call, or on `management` | an `IKeyedHash` over project, function, run, depth and expiry; refused on `management` (spec 0062) | `FunctionKeyCallerTests`, `FunctionCallTests` |
| I | A secret opened for a caller who may not invoke | the `invoke` rule is checked before any secret opens (spec 0062) | `FunctionCallTests` |
| I | A key or token reaches a run's logs or answer | redacted from the answer and the logs (spec 0062) | `FunctionCallLeakTests` |
| D | Callers use up the call bodies the process may hold | a call holds only the bytes it has sent, for a bounded time, after its function's rule passed, and one project at most a quarter of the whole (spec 0062) (SR-32, fixed) | `FunctionCallBodyTests`, `FunctionCallUnitTests` |
| D | One function exhausts the executor | run limits lowered to `Functions:Runs` on every call, enforced by the executor (spec 0060) | `FunctionRunLimitsTests`, `ConcurrencyTests` |

### B9. Realtime

What crosses: WebSocket connections, row and file events, presence, broadcast and resume cursors.

| | Threat | Control | Proof |
|---|---|---|---|
| S | A socket identifies differently from REST | one check method per credential kind (`ICredentialCheck`) | `CredentialCheckParityTests`, `RealtimeAuthTests` |
| I | A subscriber receives a row it may not read | `PermissionRules.CanRead` per subscriber at the event's place in the log (spec 0042) | `RealtimeIsolationTests`, `RealtimeStoragePermissionsTests` |
| I | A resume crosses a rules change or a revoked key | `ResumeCursor` binds project and credential, and stops at changes (spec 0046) | `RealtimeResumeIsolationTests`, `ResumeCursorTests` |
| E | Joining or sending to a room the rules deny | room rules, longest prefix (spec 0044) | `RealtimeRoomsTests`, `RoomRuleEndpointTests` |
| I | The inspector reached by an agent or viewer | `management` only, developer and up, no agent mark, audit row per open (spec 0050) | `RealtimeInspectorAccessTests` |
| I | A channel tells a subscriber more than its REST twin would | each row checked with `PermissionRules.CanRead` (spec 0042); a table closed to the caller answers like a missing one (spec 0101) (SR-17, fixed) | `RealtimeIsolationTests`, `RealtimeProtocolTests` |
| I | An event from before a connection was judged reaches it | a dispatcher that takes its place at the head of the log closes who joined before it and keeps no rules from that time (spec 0042) (SR-40, fixed) | `RealtimeResilienceTests` |

### B10. Tenant SQL, RLS, migrations and the SQL console

What crosses: every row read and write, each run under the project's role with RLS and the caller's claims; migrations; the read only SQL console.

| | Threat | Control | Proof |
|---|---|---|---|
| E | A request runs tenant SQL outside the caller's role | `ICallerDatabase` only, `MigrationApplier` the only direct `ITenantDatabase` user (spec 0030) | `TenantAccessAllowListTests`, `PermissionCallerTests` |
| T | SQL injection through filters, ordering or names | parameterised SQL, quoted identifiers checked against the schema document | `RowsHardeningTests`, `RowsQueryTests`, `RowQueryUnitTests` |
| E | Rules changed outside `set_rules` | rules change only through the migration operation (spec 0030) | `PermissionRulesTests`, `DdlAllowListTests` |
| E | The SQL console writes, or reads another project | its own read only login `prj_<s>_sql`, the project's schemas only (spec 0039) | `SqlConsoleAccessTests`, `SqlWallTests`, `SqlLoginCatalogTests`, `ProjectSqlLoginAllowListTests` |
| E | One project names another's database | `DatabaseDirectory` finds a name only in the caller's project (spec 0094) | `DatabaseIsolationTests` |
| I | Platform schemas read from tenant SQL | project roles have no grant on platform schemas | `DbSafetyTests`, `TransactionsIsolationTests` |
| E | The SQL console reaches beyond its own project | its own login with no memberships, a read only cursor (spec 0039), and no Postgres function that reaches every session (`DatabaseGrants`, spec 0101) (SR-04, fixed) | `SqlConsoleTests`, `SqlFunctionCatalogTests` |
| I | The SQL console reads the system catalog | accepted in spec 0039: names only, never rows or values (SR-15, accepted) | `SqlConsoleTests` |
| I | A unique or foreign key error tells that an unreadable row exists | inherent to constraints under RLS (SR-16, accepted) | `RowsAccessTests` |

### B11. The executor and the sandbox

What crosses: `orvano` asks `orvano-executor` to build and run tenant code; that code runs in containers with egress only through the proxy.

| | Threat | Control | Proof |
|---|---|---|---|
| E | Tenant code escapes the container | every create body from `SandboxPolicy` and checked against the canonical one; Docker only through `docker-guard`, then `docker-socket-proxy` (specs 0053, 0101) | `SandboxPolicyTests`, `EscapeTests`, `SocketProxyTests` |
| I | Tenant code reaches `orvano`, Postgres, the executor or another project | each project on its own internal network with no DNS; egress only through the proxy with its allowlist and denied ranges, the same list the outbound guard uses (`SpecialAddresses`); loopback, link local and cloud metadata addresses stay refused whatever range an operator lifts (SR-36, fixed) | `IsolationTests`, `EgressRuleTests` |
| D | Tenant code exhausts the host | memory, CPU, pids and time limits in `SandboxPolicy`; run limits per call | `FunctionRunLimitsTests`, `RunPoolTests` |
| D | Tenant code's answers use up the executor, which every project shares | a readiness check reads an answer's status and headers only; every other answer is read up to a cap or passed on as a stream, its headers capped (SR-27, fixed) | `ReadyCheckTests`, `RunTests` |
| S | Something other than `orvano` drives the executor | the executor's API is on the internal network only, authenticated by its shared token | `ApiRouteTests` |
| E | A container create body differs from the policy | `SandboxPolicy` checks every body (spec 0053), then `docker-guard`, a process of its own, checks every Docker request by its own code (spec 0101) and lets the executor pull only the images this server is set to build with (spec 0102) (SR-20, fixed) | `SandboxPolicyTests`, `DockerGuardTests`, `SocketProxyTests` |
| E | A container joins a network other than its own project's | a container's one network is in its create body, which both checks hold to its project; `docker-guard` lets only the executor itself join a network afterwards (spec 0101) (SR-29, fixed) | `DockerGuardTests`, `IsolationTests` |

### B12. Builds and source archives

What crosses: uploaded function and site sources, and GitHub archives.

| | Threat | Control | Proof |
|---|---|---|---|
| T | Archive slip, links or device files write outside the source folder | `SourcePackage` and `SourceArchive` check every entry through the shared `SourcePaths`; `SiteArchive` for sites (specs 0055, 0076) | `SourceArchiveTests`, `SourcePackageTests`, `SiteArchiveTests` |
| D | Archive bombs | caps on entries, sizes and ratio | `SiteArchiveTests`, `SiteLimitsTests` |
| D | An archive makes its reader hold more than its caps allow | one entry's metadata and a zip's directory are capped before they are read, on the server and the executor alike, by the shared `SourceTarReader` and by `ZipDirectory` (specs 0053, 0055, 0076) (SR-33, fixed) | `SourceArchiveTests`, `SourcePackageTests`, `SiteArchiveTests` |
| E | A build picks its own base image or reads our secrets | base image only from `FunctionRuntimes`; no secret and no environment of ours (spec 0055) | `FunctionBuildSecurityTests` |
| I | Build logs or sources reach logs, events or audit rows | none of them does (spec 0055) | `FunctionBuildTests` |
| D | A build uses more disk or files than its caps | the build caps (spec 0055); open, SR-07 | `BuildTests` |
| T | A GitHub delivery is forged or altered | HMAC in fixed time, caps before parsing (spec 0066); a signed body counts once and its event has to fit it (spec 0101) (SR-23, fixed) | `GitHubLinkTests`, `GitHubWebhookTests` |

### B13. Site hosts and custom domain hosts

What crosses: requests to tenant sites (static and Next.js) and to custom domains.

| | Threat | Control | Proof |
|---|---|---|---|
| E | A tenant site reads or sets an Orvano cookie, or calls the API as a member | sites only on their own host apart from `Api:PublicUrl`; every Orvano cookie is `__Host-`; no site answer sets a cookie (spec 0076) | `SiteIsolationTests`, `HostOnlyCookieTests`, `SsrHeadersTests` |
| S | A domain claimed without proof | verified by the TXT record, through `DomainDns` only, one holder per name (spec 0083) | `DomainTests`, `DomainDnsAllowListTests` |
| D | Certificate requests for unverified names | the TLS ask answers only for verified names, only to Orvano's own network | `DomainTests` |
| S | A tenant claims the console's host as a custom domain | it is one of the instance's own names, refused when added and never routed (spec 0105) | `DomainUnitTests`, `ConsoleAddressTests` |
| I | A site's environment is used for another site | a deployment is only ever sent the environment of its own site and project, on a second try too (SR-35, low, fixed) | `SiteSsrServingTests` |
| I | Site env values or secrets reach an agent or a log | `env_withheld` for agents (spec 0090), no env value in logs (spec 0082) | `SiteAgentTests`, `SiteEnvTests` |

### B14. Outbound requests

What crosses: requests Orvano makes to addresses a tenant chose: webhooks, OAuth client metadata, GitHub, SMTP, the update check, telemetry exporters.

| | Threat | Control | Proof |
|---|---|---|---|
| E | Server side request forgery into the host network or cloud metadata | `GuardedConnector`: one lookup, every address checked by `OutboundAddressRule`, connect only to a checked address, no proxy, no redirect (spec 0057); the metadata addresses of every cloud it knows are refused whatever range an operator lifts (SR-31, fixed) | `WebhookSecurityTests`, `WebhookUnitTests`, `OutboundGuardAllowListTests` |
| I | A webhook secret or signature kept in the delivery log | `LogRedaction` (spec 0058) | `WebhookDeliveryTests` |
| I | Traces carry tenant URLs or secrets | `Orvano.Untraced` on tenant addresses, the span and log scrubbers (spec 0093) | `TelemetrySpanLeakTests`, `TelemetryLogLeakTests` |
| T | A forged GitHub delivery | HMAC checked with a constant time compare before anything is read (spec 0066) | `GitHubWebhookTests` |
| E | A tenant URL reaches the server itself | `GuardedConnector` and `OutboundAddressRule` (spec 0057), with every address of this server from `OwnAddresses` (spec 0101) (SR-05, fixed), the last known ones kept when a read fails (SR-31, fixed), the console host's included (spec 0105) | `WebhookUnitTests`, `OwnAddressesTests`, `WebhookDeliveryTests` |
| E | A project's SMTP host reaches a private address | `SmtpSender` connects through `GuardedConnector` (spec 0101) (SR-19, fixed) | `SmtpSettingsTests`, `WebhookDeliveryTests` |
| E | A connection to an address a tenant, a caller or a DNS record chose leads to another one the guard never saw | `OutboundTls`: the server's certificate is checked with only what the server sent, in every such client (SR-34, high, fixed) | `OutboundCertificateTests`, `OutboundTlsAllowListTests` |
| E | A special purpose range counts as public in part | `SpecialAddresses` refuses each range whole, but for its blocks that are public (SR-53, fixed) | `WebhookUnitTests`, `EgressRuleTests` |

### B15. Storage, uploads, signed links and transforms

What crosses: uploaded files, downloads, signed links, resumable uploads and image transforms.

| | Threat | Control | Proof |
|---|---|---|---|
| E | A caller reads or changes a file the bucket rules deny | `StorageAccess` on every file action (spec 0043) | `StoragePermissionsTests`, `StorageFileTests` |
| S | A forged or extended signed link | `IKeyedHash` over the blob and expiry; replace, delete, expiry or a master key rotation voids it (spec 0043) | `StorageLinkTests`, `SignedLinkUnitTests` |
| E | An uploaded file runs script on an Orvano origin (stored XSS) | answers carry `X-Content-Type-Options: nosniff`, a restrictive CSP and `attachment` for active types | `StorageFileTests` |
| E | Someone else appends to a resumable upload | bound to its creator; others get `404` (spec 0045) | `ResumableUploadSecurityTests` |
| D | A decompression bomb through a transform | header size caps before decode (spec 0049) | `ImageTransformSecurityTests` |
| E | A file column points at a file the writer may not read | `IFileReferences` with `StorageAccess` (spec 0051) | `FileColumnIsolationTests` |
| D | One project starves another's image transforms | transform slots, the queue timeout (spec 0049) and a turn for each project (spec 0101) (SR-08, fixed) | `ImageTransformTests`, `TransformGateTests` |
| T | A file passes the MIME allow list on its declared type when its bytes have no known signature | every download is an attachment with `nosniff` and a sandbox CSP (SR-18, accepted) | `StorageFileTests` |

### B16. Backups, restore and upgrades

What crosses: backup archives to disk or S3, and restores and upgrades run by the operator.

| | Threat | Control | Proof |
|---|---|---|---|
| I | A backup read at rest | streamed encryption under a fresh data key wrapped by the master key (spec 0092) | `BackupCryptoUnitTests`, `BackupEngineTests` |
| T | A tampered backup restored | authenticated encryption, `verify` before restore | `BackupRestoreTests` |
| E | A project restore by an agent or a non admin | admin people only (spec 0092) | `DbBackupTests`, `BackupEndpointTests` |
| T | An upgrade on a database a version does not know | `MigrationPath` refuses (spec 0095) | `UpgradeRuleUnitTests` |
| T | The backup folder takes over the server's own files | `BackupFolder`: every `orvano server` command refuses a path that holds them, before anything runs (spec 0092) (SR-49, fixed) | `ServerBackupCommandTests`, `ServerInitCommandTests` |

### B17. The release and the supply chain

What crosses: source to images, archives and packages, and those to self hosters.

| | Threat | Control | Proof |
|---|---|---|---|
| T | A poisoned image or archive | keyless signatures on promoted digests, attestations, SBOM, digest pinned bases (spec 0096) | `.github/scripts/release-test.sh` |
| E | A pull request reads release secrets | only `Publish` reads the `release` secrets, after approval; untrusted pull requests run no secret job (spec 0029) | `release-check` (`actionlint`), `release-test.sh` |
| T | A leaked token changes `orvano.dev` | the environment `website`, only for `main`: a token for the one Worker, which cannot touch a domain, route, DNS record or redirect; one step reads it, in a job that installs no package; it goes only to Cloudflare's API (spec 0103) | `cloudflare-test.sh` |
| T | A leaked token sends the install command to another script | the environment `install-link`, only for `v*` tags, which only admins create: a token for the redirects of `orvano.dev` alone, read by one step after the release's own checks; the job changes only the version in one rule, never downwards, and checks the script's checksum before and after (spec 0103) | `cloudflare-test.sh`, `release-ready.sh` |
| E | A red commit, a fork or a pull request publishes the site | `Website` takes only a commit of `main` with a green push run of CI, and never checks out what the event names (spec 0103) | `cloudflare-test.sh` |
| T | An unsigned or unreviewed commit | DCO check, Dependabot exception only for verified bot commits | `check-dco-test.sh` |
| T | A dependency carries a published advisory | dependency audits at review and release, weekly updates (spec 0096) (SR-24, fixed) | `release-test.sh` |

### B18. Email and anonymous signed links

What crosses: emails Orvano sends for a project (auth emails, topic sends, app templates) and the anonymous links in them (unsubscribe, magic links, resets).

| | Threat | Control | Proof |
|---|---|---|---|
| T | Header or template injection through a subject, a name or a variable | values rendered once and HTML encoded, never read as a template; header values checked (specs 0054, 0056) | `TemplateSendTests`, `EmailTemplateUnitTests` |
| E | A key, member or agent subscribes an opted out user again | an opt out is the user's alone (spec 0054) | `TopicSubscriptionTests`, `UnsubscribeTests` |
| S | A forged unsubscribe link, or one that acts on a `GET` | `UnsubscribeToken` is an `IKeyedHash` over project, topic and user; the `GET` changes nothing (spec 0054) | `UnsubscribeTests` |
| E | A send outlives its creator's right to send | `SendDispatch` asks `IActorStanding` again at fan out (spec 0056) | `ScheduledSendTests` |
| I | A recipient's address in a stored SMTP error | `RecipientRedaction` (spec 0056) | `EmailSendLeakTests` |
| E | A project's own SMTP host points into the host network | `SmtpSender` connects through `GuardedConnector`; private hosts are refused unless `Email:Smtp:AllowPrivateHosts` (spec 0101) | `ProjectSmtpSettingsTests` |
| I | A sign in link or code read on its way to a project's own mail server | only STARTTLS or TLS, unless `Email:Smtp:AllowPrivateHosts` allows a local one; settings saved before keep working until their next change (spec 0054) (SR-54, fixed) | `ProjectSmtpSettingsTests` |
| I | A user learns of a topic hidden from them | subscribing and opting out answer like an unknown topic, unless the user has a row on it (spec 0054) (SR-55, fixed) | `TopicSubscriptionTests` |

### B19. Logs, telemetry and metrics

What crosses: the tenant log stream a project's members read, and the spans, metrics and logs an operator exports.

| | Threat | Control | Proof |
|---|---|---|---|
| I | A credential in a log entry a member reads | entries only through `TenantLogEntry` builders, every field through `CredentialPatterns` (spec 0065), which hides a credential's whole value (SR-30, fixed) | `CredentialPatternsCasesTests`, `TenantLogUnitTests`, `FunctionCallUnitTests`, `LogStreamTests` |
| I | One project's entries in another's search | `logs.entries` behind the project wall, the project only from `TenantLogProject` (spec 0065) | `LogSearchTests`, `TenantLogProjectAllowListTests` |
| I | A span, metric or exported log carries a secret, a tenant URL or a request ID | `SpanScrubber`, `MetricViews`, `LogScrubber` before every exporter (spec 0093), a caller's trace state dropped from every span (SR-51, fixed) | `TelemetrySpanLeakTests`, `TelemetryMetricLeakTests`, `TelemetryLogLeakTests`, `TelemetryUnitTests` |
| D | One project floods the log stream | per project minute and day shares, drops with a notice (spec 0065), the day's share kept through a quiet time (SR-41, fixed) | `TenantLogUnitTests` |

### B20. Secrets, keys and the database connection

What crosses: every secret Orvano stores, the keys it derives, and the logins it uses for Postgres.

| | Threat | Control | Proof |
|---|---|---|---|
| I | A database dump reveals stored secrets | envelope encryption under data keys wrapped by the master key, `AesGcm` only in `Secrets/` (spec 0009) | `SecretProtectorTests`, `SecretsAllowListTests` |
| I | A dump reveals short codes or tokens | long tokens as SHA-256, short codes as `IKeyedHash`, compared in fixed time (specs 0013, 0021) | `PasscodeTests`, `SecretsUnitTests` |
| T | A rotation leaves data under an old key | `secrets.rewrap`, the startup key check (spec 0009) | `MasterKeyRotationTests`, `DataKeyTests` |
| E | The app login bypasses RLS | `orvano` runs as the `<owner>_app` login; only the files in `OwnerDataSourceAllowListTests` use the owner (spec 0005) | `OwnerDataSourceAllowListTests`, `ProjectWallTests` |
| R | The audit trail edited or truncated | triggers refuse update, truncate and delete for every role (spec 0014) | `AuditImmutabilityTests` |

### B21. The CLI on a person's computer

What crosses: a project folder somebody else may have written, text a tenant's code wrote, and files other users of the same computer could read.

| | Threat | Control | Proof |
|---|---|---|---|
| I | A cloned project makes a deploy upload files from outside it | a source is checked by the place it really names, every link on the way followed (spec 0075) (SR-45, fixed) | `ConfigFileTests` |
| T | A cloned project makes `skills install` or `init` write over another file | each write goes through a new file with a name of its own (spec 0078) (SR-46, fixed). A link at `AGENTS.md` or a skill itself is followed on purpose | `SkillInstallTests` |
| I | Another user of the computer reads a packed source or a private settings file | both are written for their owner only from the first byte (SR-47, fixed) | `FunctionTests`, `FilePlanTests` |
| T | A log line drives the terminal it is printed on | a control character is shown as text in every log, build and run line (SR-48, fixed) | `LogsTests`, `FunctionTests`, `SiteTests`, `InvokeTests` |

## Operator duties

What stays your job when you run Orvano:

- Keep the master key and the backup key off the server's own backups, in a secret store, and never commit them.
- Keep the server, its kernel and Docker patched, SSH locked down, and only Caddy's ports open (Compose publishes only those).
- Run the sandbox under gVisor (`runsc`) where your host supports it.
- Leave `Webhooks:AllowPrivateRanges` off, and put `Sites:BaseUrl` on its own domain, apart from the instance host.
- When you give the console its own address (`ORVANO_CONSOLE_DOMAIN`), keep its DNS name yours: sign in links go there. It separates browsers, it does not hide the console from the network.
- Verify each release before you upgrade (`/docs/operate/verify-a-release/`), and back up before every upgrade.
- Review the audit log, member roles and agent tokens from time to time.
- Report vulnerabilities privately (`SECURITY.md`).
