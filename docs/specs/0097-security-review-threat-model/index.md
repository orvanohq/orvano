# 0097. Security review and threat model

**Date**: 2026-12-16
**Status**: Accepted

## Summary

Before strangers run Orvano on their own servers, this spec writes down what Orvano defends and against whom (a threat model), then checks the code against it. The model goes boundary by boundary (each place where data or control passes from a less trusted party to a more trusted one, such as the internet to Caddy, or tenant code to the executor) and lists, for each, the threats in six classic kinds (STRIDE: spoofing, tampering, repudiation, information disclosure, denial of service, elevation of privilege), the control that stops each one and the test that proves the control. Every area named in the scope (auth, tenant isolation, row level security, the function sandbox, agent tokens and the approval queue, cookies and uploaded files) gets reviewed against that model. Every high or critical finding is fixed in this change with a test that failed before the fix; medium and low findings become follow ups.

## Requirements

**User stories**:
- As a self hoster, I want to read what Orvano defends and what stays my job, so that I can run it safely and know which settings matter.
- As a contributor, I want one model that names every trust boundary, its threats, its controls and the tests that prove them, so that a change that widens a boundary is visible and reviewed.
- As the maintainer, I want every security critical area checked against that model before the public beta, with every high finding fixed and tested, so that the first strangers do not find them for me.
- As a security researcher, I want a clear reporting policy and a statement of scope, so that I know how to report and what counts.

**Acceptance criteria**:
- **AC-1**: `docs/security/threat-model.md` exists and holds: the scope and the assumptions, the asset register, the attackers and their trust levels, the severity scale (*Severity*), and one section per trust boundary B1 to B20 (*Trust boundaries*). Each section lists its threats as rows `Kind | Threat | Control | Proof` (*Threat rows*): the STRIDE kind, the threat naming its attacker, the control (the root `AGENTS.md` rule, where one exists, and the code that enforces it), and the test class that proves it, or the finding ID when the control is missing or weak. A control with no test is itself a finding (Low at least).
- **AC-2**: The model covers every area the scope names: auth (B3, B5, B6), tenant isolation and row level security (B4, B9, B10, B15), the function sandbox (B8, B11, B12), agent tokens and the approval queue (B7), cookies (B3, B13) and uploaded files (B12, B15). `docs/security/threat-model.md` has a coverage table that maps each scope area to its boundaries.
- **AC-3**: Each boundary is reviewed against the model (*Review process*). `rationale.md` *Review coverage* records, per boundary, a table `Invariant | Enforced by | Result`: each root `AGENTS.md` rule that touches the boundary, the code that enforces it, and `enforced` or the finding ID. A unit test (`ThreatModelDriftTests`) fails when a test class named in the model's Proof column does not exist, or when a `fixed` finding's test does not exist, so the model cannot point at tests that were renamed or never written.
- **AC-4**: Every finding is recorded in *Findings* below with its ID (`SR-NN`, in the order found, never reused), severity, boundary, location (file), status and evidence. For a `fixed` finding the evidence is its regression test. For any finding not fixed, of any severity, the description names only the invariant that is weak and the file, never steps, inputs or a way to exploit it; a reproduction, if any, stays out of the repo.
- **AC-5**: Every critical and high finding is fixed in this change, and each has a regression test that fails on the code before the fix and passes after it (checked by running it against the fix reverted; the Findings row says `red before fix`). The test's class and method are in *Findings*, and its summary comment names the finding ID. A medium or low finding whose fix is small (under about 30 lines, no contract change) may be fixed here too, with a test, and is then `fixed`.
- **AC-6**: Every medium and low finding not fixed here is a follow up in *Follow-up* and on the scope (feature 99's follow ups, or a new scope feature where it is real work of its own), worded as in AC-4. `accepted` (with the reason) is allowed only for medium and low.
- **AC-7**: A public docs page, `/docs/operate/security/`, tells a self hoster what Orvano defends (in plain words, one line per boundary), what stays the operator's job (*Operator duties*), and how to report a vulnerability. It is in the sidebar under Operate, and the docs Playwright suite checks that the page renders its heading, links `SECURITY.md`, is reachable from the sidebar and has no axe violations.
- **AC-8**: `SECURITY.md` states the supported versions as they are now (pre release, `main` and the newest prerelease tag), links the threat model and the public page, and lists what is in and out of scope in the same terms as the model.
- **AC-9**: The root `AGENTS.md` gets one rule (through `/sync`): a change that adds a trust boundary or widens one (a new credential kind, a new outbound path, a new place tenant code runs, a new cookie, a new public host) updates `docs/security/threat-model.md` in the same pull request. The rule is a prompt for authors and reviewers, not a gate; `ThreatModelDriftTests` (AC-3) is the only mechanical check, and it catches only stale test names.
- **AC-10**: No commit, pull request, spec or docs page describes how to exploit a finding that is not fixed in this change. The branch is pushed only once every high finding on it is fixed, so no intermediate push carries an open high. If a high finding cannot be fixed here, it is reported privately to the session that started this feature and named in the public record only by ID, severity and `reported privately`. Test names describe the invariant they restore, not the attack.

## Decision

**Chosen option**: Option 1: STRIDE per trust boundary, with an asset register, and a review that checks every stated invariant of the root `AGENTS.md` in code.

The threat model is a living document in `docs/security/threat-model.md`, organised by the trust boundaries below (twenty, and from 2027-01-01 B21); each threat row points to the control and the test that proves it. The review is run per boundary group, one milestone each, and every high finding is fixed with a test that fails first.

## Threat model design

### Assets

| Asset | Where it lives | Why it matters |
|---|---|---|
| A1. Tenant data | project schemas (one per database), file blobs (disk or S3), `core.events` | the product's whole promise: one project cannot read another's |
| A2. Platform state | `core`, `auth`, `ai`, `functions`, `sites` and the other module schemas | members, roles, keys, approvals, deployments |
| A3. Secrets at rest | master key (`Secrets:MasterKey` or its file), the database password, function and site secrets (sealed with `ISecretProtector`), webhook signing secrets, GitHub App key, SMTP password, backup data keys, the S3 keys | one leaked secret can undo every other control |
| A4. Credentials in flight | console session cookies, user access and refresh tokens, API keys, agent tokens, function keys, signed links, OAuth codes and verifiers, CLI login codes, resume cursors | each one is a capability; a leak is an impersonation |
| A5. The host | the `orvano`, `orvano-executor`, Postgres and Caddy containers, the Docker socket, the server | an escape here ends every isolation |
| A6. Availability | request capacity, job queue, disk, executor capacity | one tenant must not starve the rest |
| A7. Audit trail | `core.audit_events` | the record of who did what, append only |
| A8. Release integrity | images, CLI archives, `install.sh`, SDK packages | a poisoned release reaches every server |

### Attackers and trust levels

| Attacker | Holds | Trusted for |
|---|---|---|
| T0. Anyone on the internet | nothing | nothing |
| T1. An end user of some project | a user session, maybe only a guest | their own rows and files, by that project's rules |
| T2. A holder of one project's API key | a `client` or `server` key with scopes | that project, within the key's scopes |
| T3. An agent | an agent token (`ora_`) or an MCP OAuth token | that project, within its scopes, capped by its issuer's live role, never a destructive change without a person's approval |
| T4. A console member | a member session with a role | their projects at their role; an `admin` is trusted inside the instance's projects but never over the host |
| T5. Tenant code | a function or a Next.js site running in the sandbox, with a function key | its own project's API through the key it is given; nothing on the host or other networks |
| T6. A tenant chosen address | a webhook URL, a custom domain, an OAuth client's metadata URL, a GitHub delivery | nothing; Orvano talks to it only through the outbound guard or checks its signature |
| T7. The operator | the server shell, the Compose environment, the master key | everything; outside the model |

### Trust boundaries

| ID | Boundary | Main controls (root `AGENTS.md` rules) |
|---|---|---|
| B1 | The internet to Caddy | TLS, the host blocks, the `Orvano-Custom-Domain` strip, no `/metrics` on the public port |
| B2 | Caddy to `orvano` | the host branches (API, console, sites, function domains, custom domains), forwarded headers |
| B3 | The console session | `__Host-` cookies, sign in throttle, `.RequiresSession()`, `.RequiresRole(...)`, CSRF, CLI login |
| B4 | The API surfaces (`client`, `server`, `management`) and `Orvano-Project` | access marks, scope marks, `.RequiresProject()`, idempotency keys, problem+json |
| B5 | End users and guests | user sessions, refresh rotation, magic link and passcode, OAuth and ID tokens, abuse counters, `PermissionRules` |
| B6 | API keys | scopes, `auth.scope_required`, keyed hashes, the touch |
| B7 | Agent tokens, MCP (and `orvano mcp`), agent OAuth and the approval queue | `.AllowsAgents`, `AgentCap`, `McpTools`, `.WithholdsSecretFromAgents()`, PKCE, approvals |
| B8 | `/fn`, function calls and function keys | `FunctionCalls`, `ICredentialCheck`, `orf_` keyed hash, `invoke` rule before secrets |
| B9 | Realtime sockets, presence, broadcast, resume and the live event inspector | `ICredentialCheck` parity, `PermissionRules.CanRead`, room rules, `ResumeCursor`, the inspector's role and audit row |
| B10 | Tenant SQL under RLS, migrations and the SQL console login | `ICallerDatabase`, `ITenantDatabase` allow list, `set_rules`, `prj_<s>_sql`, `DatabaseDirectory` |
| B11 | `orvano` to the executor, the sandbox, its egress proxy and the socket proxy | `SandboxPolicy`, internal networks with no DNS, egress allowlist, `docker-socket-proxy` |
| B12 | Function and site builds, source archives and GitHub deliveries | `SourcePackage`, `SourceArchive`, `SourcePaths`, `SiteArchive`, `FunctionRuntimes`, GitHub webhook signatures, fork pull requests never build |
| B13 | Site hosts and custom domain hosts | the Sites host branch, `Sites:BaseUrl` apart from `Api:PublicUrl`, no cookie, `DomainDns`, TLS ask |
| B14 | Outbound requests (webhooks, OAuth client metadata, GitHub, SMTP, the update check, the setup probe, telemetry) | `GuardedConnector`, `OutboundAddressRule`, `InstanceProbe`, `Orvano.Untraced`, `LogRedaction` |
| B15 | Storage, uploads, signed links and transforms | `StorageAccess`, `IKeyedHash` links, tus binding, transform caps, `IFileReferences` |
| B16 | Backups, restore and upgrades | streamed encryption, `verify` before restore, `IBackupFence`, `MigrationPath` |
| B17 | The release and the supply chain | spec 0096 signatures and attestations, digest pins, `release` environment, DCO |
| B18 | Email and anonymous signed links | topic consent, `UnsubscribeToken`, `RecipientRedaction`, header and template encoding, `SendDispatch` |
| B19 | Logs, telemetry and metrics | `TenantLogEntry`, `CredentialPatterns`, `SpanScrubber`, `LogScrubber`, `MetricViews`, the Prometheus port |
| B20 | Secrets, keys and the database connection | `ISecretProtector`, `IKeyedHash`, master key rotation, the `orvano` login and the per project roles |
| B21 | The CLI on a person's computer (added 2027-01-01) | `ConfigFile`, `SkillInstaller`, private modes on what it writes, no control character on a terminal |

### Severity

| Level | Means |
|---|---|
| Critical | A T0 caller (no credential) can cross a project boundary, take over an account or the instance, or read an A3 secret. Also any attacker T0 to T6 who can run code outside the sandbox or read the master key or the database password. |
| High | The other Critical impacts reachable by a T1 to T6 attacker; a member acting above their role (a `viewer` changing, a `developer` doing an `admin` action); a bypass of a root `AGENTS.md` rule that guards a boundary (role, scope, agent mark, approval, RLS, sandbox wall, outbound guard, secret redaction, cookie rule) with real impact; a credential or secret reaching a log, event, audit row or answer that a party below T7 reads; a T0 caller taking the instance down with a few cheap requests. |
| Medium | Needs an unlikely precondition (an `admin` acting against their own instance, a non default operator setting, a narrow race), leaks only metadata of another project (existence, counts, IDs), or lets an authenticated tenant degrade the instance beyond its limits. |
| Low | Defense in depth or hardening with no direct impact (a missing header, a looser than needed grant that nothing reaches, a missing throttle on a cheap endpoint, a control with no test). |

"A high finding" in the scope means Critical or High. Member roles are instance wide (spec 0011). Only the `admin` role has a carve out: an `admin` is trusted inside every project of the instance, so what an `admin` can do to a project is not a finding unless it reaches the host (A5), the master key or database password (A3) or the audit trail (A7). A `developer` or `viewer` getting past their role is High. When the reviewer and the author disagree, the higher rating stands unless the Findings row gives the reason for lowering it; when in doubt, round up.

### Threat rows

Each boundary section in the model opens with one line on what crosses it, then a table `Kind | Threat | Control | Proof`:

- **Kind**: one STRIDE letter. A kind that has no real threat at a boundary is left out; the six kinds are a prompt, not a quota.
- **Threat**: one sentence naming the attacker (T0 to T6) or what they hold, and what they try.
- **Control**: the root `AGENTS.md` rule or spec that settles it, and the type or file that enforces it.
- **Proof**: the test class that would fail if the control went away, or `SR-NN` while the control is missing or weak. A row with a control and no test gets a Low finding.

### Review process

- One milestone per boundary group (*Build plan*). For each group, a reviewer in a fresh context gets only the model, the root and area `AGENTS.md` files and the code, never the author's notes, and checks every rule of the root `AGENTS.md` that touches the group on every path: a second code path, an endpoint without the check, a check on a caller supplied value, a fail open default, a race, an injection, a timing unsafe compare, a secret reaching a log, event or answer. It also looks for classic web bugs (OWASP ASVS as the prompt), and checks that the allow list and coverage tests are not themselves weakened by an exemption list.
- The group is done when every rule listed for it in *Review coverage* has a result.
- The author confirms each reported finding by reading the code and, for every high, by a test that fails, before it is recorded. A reported finding that does not hold is dropped with one line in *Review coverage*.
- Once: `dotnet list package --vulnerable --include-transitive` and `pnpm audit --prod`; any known vulnerable dependency reachable at runtime is a finding.
- The whole change then gets `/check review` on a model that wrote none of it.

### Operator duties

What the model leaves to you, written on the public page: keep the master key and the backup key off the server's backups and in a secret store; keep the server patched and its SSH locked down; publish only Caddy's ports (Compose does this by default); keep Docker and the kernel current, and turn on gVisor (`runsc`) for the sandbox where you can; keep `Webhooks:AllowPrivateRanges` off; set `Sites:BaseUrl` on its own domain; verify each release before you upgrade (spec 0096); watch the audit log; and report vulnerabilities privately (`SECURITY.md`).

### Files

| File | What |
|---|---|
| `docs/security/threat-model.md` | AC-1, AC-2: the living model (assets, attackers, severity, B1 to B20 with STRIDE rows, controls and tests, the coverage table) |
| `server/tests/Orvano.ArchitectureTests/ThreatModelDriftTests.cs` | AC-3, AC-5: every test class named in the model's Proof column, and every `fixed` finding's test, exists |
| `docs/specs/0097-security-review-threat-model/rationale.md` | AC-3: *Review coverage*, per boundary |
| This spec, *Findings* | AC-4, AC-5, AC-6 |
| Regression tests next to the code they cover (`server/tests/...`) | AC-5 |
| `website/src/content/docs/docs/operate/security.mdx`, `website/sidebar.mjs`, `website/tests/docs.spec.ts` | AC-7 |
| `SECURITY.md` | AC-8 |
| Root `AGENTS.md` (through `/sync`) | AC-9 |

### Value sourcing

| Action | Value | Source |
|---|---|---|
| model | the boundaries and their controls | the root `AGENTS.md` rules, the area `AGENTS.md` files and the code each rule names |
| model | the test that proves a control | an existing test class found in review (named by class), or the regression test this change adds |
| review | a finding's severity | *Severity* above, applied by the reviewer and checked by the author before it is recorded |
| findings | a finding's ID | `SR-NN`, the next free number in *Findings*, in the order confirmed |
| findings | a finding's evidence | the regression test (fixed), or the weak invariant and the file (not fixed); any reproduction stays out of the repo (AC-4, AC-10) |
| public page | what Orvano defends | the B1 to B21 table, rewritten in plain words |
| public page, `SECURITY.md` | how to report | GitHub private vulnerability reporting, as `SECURITY.md` already says |

### Key invariants

- Every threat row in the model names a control and a test, or a finding ID.
- No critical or high finding stays open in the merged change, unless it is reported privately (AC-10).
- The public record of an unfixed finding never carries a way to exploit it.

### Security model

This feature changes code only where a finding needs a fix. Each fix keeps to the rule it restores; a fix that would widen a boundary instead needs its own spec.

### Critical test scenarios

- Each fixed finding: its regression test fails on the parent commit and passes on the fix, AC-5.
- The docs page renders, is in the sidebar and passes axe, AC-7.
- The existing allow list and coverage tests (`RoleCoverageTests`, `ScopeCoverageTests`, `AgentTokenScenarioTests`, `HostOnlyCookieTests`, `OutboundGuardAllowListTests`, `TenantAccessAllowListTests` and the others named in the model) still pass, AC-3.
- `ThreatModelDriftTests` fails when the model names a test class that does not exist, AC-3.

## Findings

Filled in by `/develop`, one row per confirmed finding. A finding not yet fixed shows only its ID, severity, boundary and the invariant it weakens; what is weak and where stays out of the public tree until the fix ships (AC-10). Status is `fixed` (with its test, `red before fix`), `follow up` (medium or low, see *Follow-up*), `accepted` (medium or low only, with the reason) or `reported privately` (AC-10).

| ID | Severity | Boundary | What is weak | Location | Status | Evidence |
|---|---|---|---|---|---|---|
| SR-01 | High | B7 | An agent token could get or set an end user's credentials: `user.create_session` answered it a user's tokens, and `user.update` let it set a user's password, email or verified state, so it could act as that user after its own token ended. Now `.RefusesAgents()` and a handler check; `AgentCoverage` refuses any endpoint an agent can reach that answers a secret shown once without `.WithholdsSecretFromAgents()` or `.RefusesAgents()` | `Users/UserEndpoints.cs`, `Users/Admin/UserAdminEndpoints.cs`, `Access/AgentMarks.cs` | fixed | `AgentEndUserCredentialTests.An_agent_never_starts_a_session_for_an_end_user`, `AgentEndUserCredentialTests.An_agent_never_sets_an_end_users_password_or_email`, `AgentEndUserCredentialTests.An_agent_never_removes_an_end_users_password_or_email`, `AgentMarkRuleTests.A_secret_an_agent_can_reach_a_scopeless_agent_change_and_a_refusal_off_client_and_server_are_reported`, red before fix |
| SR-02 | High (rounded up) | B7 | The consent approve was bound only to the browser's request cookie, which a later sign in in the same browser replaces, so a person could approve a request other than the one the page showed. Now `agent_authorization.get` answers a `request_tag` (an `IKeyedHash` of the request) and approve refuses another with `409` `agent_authorization.changed` | `OAuth/AgentAuthorizationEndpoints.cs` | fixed | `AgentOAuthConsentTests.Approve_takes_only_the_request_the_page_read_even_after_the_browsers_cookie_changed`, red before fix |
| SR-03 | Medium | B4, B11 | Refused credentials from one address could fill the limit for everyone behind it, sandboxed functions included. Now a credential that worked is remembered and passes a full limit, and each project's sandboxes count apart (spec 0101) | `Api/Access/RejectionLimiter.cs`, `Api/Requests/SandboxSourceMiddleware.cs` | fixed | `CallerAddressTests.Wrong_credentials_from_a_shared_address_never_refuse_the_ones_that_work`, `CallerAddressTests.Only_a_source_the_executor_signed_becomes_the_client_address`, red before fix |
| SR-04 | Medium | B10 | The SQL console's login could call Postgres functions that reach every session of the server. Now only Orvano's own logins may, and the console answers `db.sql_unavailable` where that cannot be ensured (spec 0101) | `Database/DatabaseGrants.cs`, `Database/ProjectSqlLogin.cs` | fixed | `SqlFunctionCatalogTests.A_query_cannot_take_a_lock_every_project_shares`, `SqlFunctionCatalogTests.Every_volatile_function_the_login_can_run_was_reviewed`, red before fix |
| SR-05 | Medium | B14 | A tenant URL could name the server's own public address. Now `OwnAddresses` holds every address of this server and the guard refuses them (spec 0101) | `Outbound/OwnAddresses.cs`, `Outbound/GuardedConnector.cs` | fixed | `WebhookDeliveryTests.No_webhook_and_no_project_smtp_server_reaches_this_servers_own_public_address`, `OwnAddressesTests`, red before fix |
| SR-06 | Medium | B1, B2 | Docker hid the address of a client over IPv6, so all of them counted as one. Now Caddy sits on a network with IPv6 and each keeps its own address (spec 0101) | `deploy/compose.yaml` | fixed | `deploy/smoke-test.sh` (the visitor over IPv6 step) |
| SR-07 | Medium | B11, B12 | withheld until fixed | withheld until fixed | follow up | the invariant: a build never uses more than its caps |
| SR-08 | Medium | B15 | One project could hold every place in the transform queue. Now each project waits in a queue of its own and takes its turn (spec 0101) | `Transforms/TransformGate.cs` | fixed | `TransformGateTests.One_project_fills_at_most_half_the_waiting_places`, `TransformGateTests.A_free_slot_goes_to_the_waiting_project_that_holds_the_fewest_in_turn`, red before fix |
| SR-09 | Low | B1, B13 | Caddy refused the TLS ask on the public address by its exact path only, while `orvano`'s routing also takes a trailing slash. Now every path under it | `deploy/Caddyfile` | fixed | `deploy/smoke-test.sh` (the TLS ask paths step) |
| SR-10 | Low | B4 | An agent token passed `Authorize` on a `/v1` route with no surface tag, which every other credential is refused on | `Sessions/AuthStages.cs` | fixed | `AgentMarkRuleTests.An_agent_is_refused_by_a_v1_route_with_no_surface_tag`, red before fix |
| SR-11 | Low | B7 | `AgentCoverage` accepted an agent mark with no scope on a change | `Access/AgentMarks.cs` | fixed | `AgentMarkRuleTests.A_secret_an_agent_can_reach_a_scopeless_agent_change_and_a_refusal_off_client_and_server_are_reported` |
| SR-12 | Low | B7 | An agent token revoked while its approved plan ran could still have the plan finish as if it were live. Now the decision holds the token and the issuer's membership until it commits (spec 0101) | `Approvals/AgentCap.cs`, `Members/MembershipDirectory.cs` | fixed | `ApprovalScenarioTests.What_ends_an_agents_cap_waits_for_a_running_plan_and_voids_the_next_one`, red before fix |
| SR-13 | Low | B3 | Failed console sign ins were counted per email only. Now they count per address too (spec 0101) | `Security/AuthLimiter.cs`, `Sessions/SessionEndpoints.cs` | fixed | `CallerAddressTests.Guesses_across_many_emails_stop_at_the_addresss_own_limit`, red before fix |
| SR-14 | Low | B4 | Anonymous callers at one address shared their idempotency keys. Now a stored answer is bound to the whole request that made it (spec 0101) | `Idempotency/IdempotencyMiddleware.cs` | fixed | `ApiDatabaseTests.Two_people_at_one_address_never_meet_through_an_anonymous_key`, red before fix |
| SR-15 | Low | B10 | The SQL console's login can read the instance's system catalog | `Database/ProjectSqlLogin.cs` | accepted | spec 0039 accepts it: the catalog holds names, never rows or values |
| SR-16 | Low | B10 | A unique or foreign key error can tell a caller that a row they may not read exists | `Rows/RowErrors.cs` | accepted | inherent to constraints under RLS; the same holds in every RLS backend |
| SR-17 | Low | B9 | Joining a table channel answered differently for a table that exists and one that does not. Now a table whose rules can never match the caller answers like a missing one (spec 0101) | `Dispatch/ProjectRules.cs` | fixed | `RealtimeProtocolTests.A_table_whose_rules_never_match_the_caller_answers_like_one_that_does_not_exist`, red before fix |
| SR-18 | Low | B15 | A bucket's MIME allow list trusts the declared type when the bytes have no known signature | `Files/MimeTypes.cs` | accepted | every download is an attachment with `nosniff` and a sandbox CSP, so the declared type never runs |
| SR-19 | Low | B14 | A project's SMTP host was checked against a list of its own. Now SMTP connects through `GuardedConnector` as webhooks do (spec 0101) | `Smtp/SmtpSender.cs` | fixed | `WebhookDeliveryTests.No_webhook_and_no_project_smtp_server_reaches_this_servers_own_public_address`, red before fix |
| SR-20 | Low | B11 | The executor checked its own create bodies, and the socket proxy behind it only routes. Now `docker-guard`, a process of its own, checks every request by its own code (spec 0101) | `Orvano.Executor/Guard/` | fixed | `SocketProxyTests.What_only_a_whole_request_shows_is_refused_by_the_guard_and_makes_nothing`, `SocketProxyTests.The_executor_has_no_way_to_the_proxy_and_the_guard_mounts_nothing`, red before fix |
| SR-21 | Low | B1, B17 | Caddy ran as root with a writable file system, two images were pinned by tag alone, and plain `http` webhooks could be allowed on a public server. Now Caddy has no privilege, every image has a digest and startup refuses that setting (spec 0101) | `deploy/compose.yaml`, `WebhooksOptions.cs` | fixed | `WebhooksOptionsTests.Http_is_allowed_only_on_loopback_or_with_private_ranges`, `deploy/smoke-test.sh` (AC-11), `.github/scripts/release-test.sh` (the Compose image pins), red before fix |
| SR-22 | Low | B2, B8 | Any private address could set a forwarded address. Now only the hosts named in `Api:ProxyHosts` can (spec 0101) | `Requests/ProxyHosts.cs` | fixed | `CallerAddressTests.A_neighbor_on_a_private_address_cannot_name_a_client_when_the_proxy_is_named`, red before fix |
| SR-23 | Low | B12 | A GitHub delivery's ID and event name come from headers its signature does not cover. Now a signed body counts once, and its event has to fit it (spec 0101) | `Webhooks/WebhookEndpoint.cs` | fixed | `GitHubWebhookTests.A_signed_body_is_acted_on_once_whatever_its_unsigned_headers_say`, red before fix |
| SR-24 | Low | B17 | Four packages of the JavaScript workspace had published advisories. Now each is on its fixed version (spec 0101) | `pnpm-lock.yaml`, `pnpm-workspace.yaml` | fixed | `.github/scripts/release-test.sh` (the fixed JavaScript packages) |
| SR-25 | High | B5, B7 | An agent token without `admin` could give a user a label, a principal in table and bucket rules, on create or update, so a person signing in as a user whose email the agent chose held rule privileges the token never had, after the token ended. Found by the fresh model review. Now an agent without `admin` may remove labels but never add one (`agent.approval_required`) | `Users/UserEndpoints.cs`, `Users/Admin/UserAdmin.cs` | fixed | `AgentEndUserCredentialTests.An_agent_without_admin_never_gives_a_user_a_label_but_may_remove_one`, red before fix |
| SR-26 | Low | B5, B7 | An agent without `admin` could create a user in a project whose sign up is off. Now it waits for a person (`agent.approval_required`, spec 0101) | `Users/UserEndpoints.cs` | fixed | `AgentEndUserCredentialTests.An_agent_without_admin_creates_no_user_while_sign_ups_are_closed`, red before fix |
| SR-27 | Medium | B11 | The invariant: the executor reads only a bounded part of what a container answers. A readiness check now reads the status and headers, then ends the connection (added 2026-12-31) | `Sandbox/RunInvoker.cs`, `Sandbox/SiteInvoker.cs` | fixed | `ReadyCheckTests.A_start_reads_only_the_head_of_the_readiness_answer_and_ends_the_connection`, `ReadyCheckTests.The_probe_after_a_head_timeout_reads_only_the_head_and_keeps_an_instance_that_answers`, red before fix |
| SR-28 | Low | B3, B4, B7, B13 | The invariant: a limit counted per window in memory holds for its whole window, whatever else runs at the same moment. Now a request from an earlier window counts in the current one, and clearing old counts removes only the ones it read (added 2026-12-31) | `Api/Access/RejectionLimiter.cs`, `CliLogins/CliSessions.cs`, `OAuth/ClientMetadataFetcher.cs`, `Domains/DomainEndpoints.cs`, `Serving/SiteNoticeGate.cs` | fixed | `LimitWindowTests.A_refusal_from_an_earlier_window_never_resets_the_current_count`, `LimitWindowTests.Clearing_old_fetch_counts_keeps_one_that_just_started_again`, `LimitWindowTests.A_domain_check_from_an_earlier_minute_never_resets_the_current_count`, red before fix |
| SR-29 | Low | B11 | The invariant: a sandbox container is on its own project's network alone. `docker-guard` now lets only the executor itself join a project network, at its own address there (spec 0101, added 2026-12-31) | `Orvano.Executor/Guard/` | fixed | `DockerGuardTests.A_project_network_takes_only_the_executor_itself`, `DockerGuardTests.A_connect_body_that_strays_is_refused`, red before fix |
| SR-30 | Medium | B19 | The invariant: the redaction of logs and exported telemetry hides the whole value of a credential it knows, and names it by what its name ends with. Now it does for quoted values, longer names and the password in a URL (added 2026-12-31) | `Redaction/CredentialPatterns.cs`, `Calls/RunLogShaper.cs`, `Mcp/McpRedaction.cs` | fixed | `CredentialPatternsCasesTests.Each_shared_case_redacts_to_its_expected_text`, `TenantLogUnitTests.A_member_name_that_ends_with_a_sensitive_one_hides_its_value`, `FunctionCallUnitTests.A_json_line_stays_json_when_a_sensitive_value_holds_a_quote_or_is_no_string`, red before fix |
| SR-31 | Low | B14 | The invariant: a request to an address a tenant chose reaches neither this server, a special purpose range nor a cloud's metadata service, also while the server's own addresses cannot be read. Now the lists are complete for the clouds and ranges known today, and a failed read keeps the last answer (added 2026-12-31) | `Outbound/OutboundAddressRule.cs`, `Outbound/OwnAddresses.cs` | fixed | `OwnAddressesTests.A_failed_read_of_the_interfaces_keeps_the_last_list_and_before_the_first_one_nothing_connects`, `WebhookUnitTests`, red before fix |
| SR-32 | High | B8 | The invariant: a caller uses the shared call budget only for bytes it sent, and only for a bounded time. Now the budget grows as a body arrives, one deadline covers the whole body, one project holds at most a quarter, and a direct call is checked before its body is read (spec 0062, added 2026-12-31) | `Calls/CallBudget.cs`, `Calls/FnEndpoint.cs`, `Calls/InvokeEndpoint.cs`, `Requests/BodyReader.cs` | fixed | `FunctionCallBodyTests.A_call_holds_the_budget_only_for_the_bytes_it_has_sent`, `FunctionCallBodyTests.A_body_that_does_not_arrive_in_time_answers_408_and_gives_its_bytes_back`, `FunctionCallBodyTests.A_direct_call_reads_no_body_for_a_function_the_caller_may_not_call`, `FunctionCallBodyTests.One_projects_bodies_never_take_the_room_of_another`, red before fix |
| SR-33 | Medium | B12 | The invariant: reading an untrusted archive never holds more metadata than its caps allow. Now one entry's metadata is at most 1 MiB and a zip's directory at most the entry cap, both refused before they are read, wherever an archive is read (specs 0053, 0055 and 0076, added 2026-12-31) | `Sandbox/SourceTarReader.cs`, `Archives/ZipDirectory.cs`, `Builds/SourcePackage.cs`, `Deployments/SiteArchive.cs`, `Sandbox/SourceArchive.cs` | fixed | `SourceArchiveTests.Metadata_over_the_cap_is_refused_before_it_is_read`, `SourcePackageTests.An_entry_with_more_metadata_than_the_cap_is_refused`, `SiteArchiveTests.An_entry_with_more_metadata_than_the_cap_is_refused`, red before fix |
| SR-34 | High | B14 | The invariant: a request to an address a tenant, a caller or a DNS record chose opens no connection but the one the guard allowed. Now every such client checks a server's certificate with only the certificates that server sent (added 2026-12-31) | `Outbound/OutboundTls.cs`, `Delivery/WebhookSender.cs`, `OAuth/ClientMetadataFetcher.cs`, `Smtp/SmtpSender.cs`, `Setup/InstanceProbe.cs` | fixed | `OutboundCertificateTests`, `OutboundTlsAllowListTests.Every_client_sets_the_shared_policy_or_is_named_with_why_not`, red before fix |
| SR-35 | Low | B13 | The invariant: a deployment is only ever sent the environment of its own site and project. A second try of a request now keeps to the same site and reads the environment of the deployment it runs (added 2026-12-31) | `Serving/SsrForwarder.cs` | fixed | `SiteSsrServingTests.A_second_try_never_reaches_a_site_of_another_project`, `SiteSsrServingTests.A_second_try_runs_the_new_deployment_with_its_own_environment`, red before fix |
| SR-36 | Low | B11 | The invariant: code in a sandbox reaches no special purpose range the operator did not open, and never this machine, its link or a cloud's metadata service, whatever they opened. Now the proxy and the outbound guard share one list (added 2026-12-31) | `Egress/DeniedRanges.cs`, `Network/SpecialAddresses.cs` | fixed | `EgressRuleTests.Allow_private_never_lifts_metadata_credential_link_local_or_unspecified_addresses`, `EgressRuleTests.The_proxy_refuses_what_an_outbound_request_of_orvano_refuses`, red before fix |
| SR-37 | Medium | B7 | The invariant: an agent without `admin` never makes code live that runs with the project's secrets. A promote, a rollback and an upload now decide on the site's framework and the deployment's own kind, both read from the locked rows (added 2026-12-31) | `Deployments/DeploymentEndpoints.cs`, `Sites/SiteEndpoints.cs` | fixed | `SiteAgentTests.An_agent_without_admin_never_moves_production_to_a_nextjs_deployment_whatever_the_sites_framework_is`, `SiteAgentTests.An_agents_upload_that_ends_after_the_site_became_nextjs_is_refused`, red before fix |
| SR-38 | Medium | B4 | The invariant: the size of an answer stays in proportion to the limit on what is stored. Now a number in stored JSON has at most 1,000 digits, its exponent written out, and a whole row write, a json default or file metadata takes at most four times its own limit with every number written out; a function's log keeps such numbers as strings (added 2027-01-01) | `Json/JsonText.cs`, `Rows/RowBody.cs`, `Rows/RowValues.cs`, `Schema/ColumnTypes.cs`, `Files/MetadataRules.cs`, `Calls/RunLogShaper.cs` | fixed | `NumberSizeTests.A_longer_number_is_a_validation_failure_in_every_row_write_and_json_default`, `NumberSizeTests.A_longer_number_is_a_validation_failure_in_every_metadata_write`, `NumberSizeTests.Numbers_that_make_a_body_a_default_or_metadata_over_four_times_its_limit_are_a_validation_failure`, `FunctionCallTests.A_runs_log_reads_back_at_most_four_times_its_limit_with_its_long_numbers_as_strings`, red before fix |
| SR-39 | High | B4 | The invariant: a call through an SDK or the CLI reaches the operation its caller named, and no other. Now every SDK and the CLI refuse an argument that is no part of a path before anything is sent (added 2027-01-01) | `create-transport.ts`, `http_transport.dart`, `HttpTransport.cs`, `ApiClient.cs` | fixed | `TransportTests.An_id_that_is_no_part_of_a_path_is_refused_and_sends_nothing`, `OperationRuntimeTests.An_argument_that_is_no_part_of_a_path_is_refused_and_sends_nothing`, and the same test in `transport.test.ts` and `transport_test.dart`, red before fix |
| SR-40 | Medium | B9 | The invariant: a connection joins only after the place its events start from is known, so no event reaches it unjudged. Now a dispatcher that first takes its place at the head closes who joined before it and keeps no rules from that time (added 2027-01-01) | `Dispatch/RealtimeDispatcher.cs` | fixed | `RealtimeResilienceTests.A_dispatcher_that_takes_its_place_at_the_head_closes_who_joined_before_it_and_keeps_no_rules`, red before fix |
| SR-41 | Medium | B19 | The invariant: a project's daily share of the log stream holds for the whole day. Now a quiet time no longer starts it again (added 2027-01-01) | `Writing/ProjectLogLimits.cs` | fixed | `TenantLogUnitTests.The_day_and_process_caps_drop_and_idle_projects_are_forgotten`, red before fix |
| SR-42 | Medium | B5 | The invariant: an SDK call is only ever sent as the user who started it. Now a retry, and every part of a large upload, checks who is signed in before it is sent (added 2027-01-01) | `create-transport.ts`, `resumable.ts`, `browser-client.ts`, `http_transport.dart`, `resumable.dart` | fixed | `resumable.test.ts` "an upload stays with the user who started it", `browser-client.test.ts` "a call is not sent again as another user (AC-13)", `session_test.dart` "a change is not sent again once another user signed in meanwhile", `resumable_test.dart` "an upload stays with the user who started it", red before fix |
| SR-43 | Medium | B5 | The invariant: once a sign out or a clear ends, the SDK holds and sends no token of that session. Now a refresh or a sign in still being stored cannot bring it back (added 2027-01-01) | `session.ts`, `session.dart` | fixed | `session.test.ts` "clear() while a refresh or a sign in is being stored leaves no session", `session_test.dart` "signOut that refreshed first signs out locally, whatever the answer", red before fix |
| SR-44 | Medium | B4 | The invariant: a value an app passes to the C# SDK or the CLI never adds to a request's headers. Now a header value with anything but printable ASCII is refused before anything is sent (added 2027-01-01) | `HttpTransport.cs`, `Validation.cs`, `ApiClient.cs` | fixed | `TransportTests.A_header_value_that_is_not_printable_ascii_is_refused_and_sends_nothing`, `OperationRuntimeTests.A_project_that_is_not_printable_ascii_is_refused_and_sends_nothing`, red before fix |
| SR-45 | Medium | B21 | The invariant: `orvano apply` uploads only files inside the project. Now a source is checked by the place it really names, every link on the way followed (spec 0075) (added 2027-01-01) | `Config/ConfigFile.cs` | fixed | `ConfigFileTests.A_source_under_a_linked_folder_is_taken_only_when_it_stays_in_the_root`, red before fix |
| SR-46 | Medium | B21 | The invariant: installing skills changes only the files it names. Now each write goes through a new file with a name of its own (spec 0078) (added 2027-01-01) | `Skills/SkillInstaller.cs` | fixed | `SkillInstallTests.A_write_touches_no_file_beside_the_one_it_writes`, red before fix |
| SR-47 | Low | B21 | The invariant: a private file stays private while the CLI packs or replaces it. Now the packed source is its owner's only, and a replacement starts no wider than the file (added 2027-01-01) | `Functions/SourceZip.cs`, `Mcp/FilePlan.cs` | fixed | `FunctionTests.The_packed_source_is_readable_by_its_owner_only`, `FilePlanTests.The_temporary_file_of_a_replace_starts_no_wider_than_the_file`, red before fix |
| SR-48 | Low | B21 | The invariant: text a tenant's code wrote reaches a terminal as text only. Now a control character in a log, build or run line is shown, not sent (added 2027-01-01) | `Logs/LogsCommand.cs`, `Functions/FunctionCommands.cs`, `Functions/FunctionCallCommands.cs`, `Sites/SiteCommands.cs` | fixed | `LogsTests.A_message_reaches_the_terminal_with_no_control_character`, `FunctionTests.A_build_line_reaches_the_terminal_with_no_control_character`, `SiteTests.A_site_build_line_reaches_the_terminal_with_no_control_character`, `InvokeTests.A_run_line_reaches_the_terminal_with_no_control_character`, red before fix |
| SR-49 | Low | B16 | The invariant: setting up backups never changes who may read or write the server's own files. Now the backup folder has to be a folder of its own (spec 0092) (added 2027-01-01) | `Server/BackupFolder.cs`, `Server/ServerBackups.cs`, `Server/ServerInit.cs` | fixed | `ServerBackupCommandTests.A_backup_path_that_holds_the_servers_own_files_is_refused_before_anything_runs`, `ServerInitCommandTests.A_rerun_refuses_a_backup_path_that_holds_the_servers_own_files`, red before fix |
| SR-50 | Low | B7 | The invariant: the token `orvano mcp` issues for itself ends with it. Now a stop while the token is being issued still revokes it, or says that it could not (spec 0072) (added 2027-01-01) | `Mcp/SessionToken.cs` | fixed | `McpCommandTests.A_stop_while_the_token_is_being_issued_still_revokes_it`, `McpCommandTests.A_stop_gives_up_on_an_unanswered_issue_and_says_so`, red before fix |
| SR-51 | Low | B19 | The invariant: an exported span carries nothing a caller sent beyond what the scrubber keeps. Now a child span drops a caller's trace state too (spec 0093) (added 2027-01-01) | `Telemetry/SpanScrubber.cs` | fixed | `TelemetryUnitTests.A_child_span_carries_no_trace_state_of_a_parent_still_open`, red before fix |
| SR-52 | Low | B7 | The invariant: text an agent reads hides every secret it knows, however short. Now a short address with a password is hidden too (added 2027-01-01) | `Mcp/McpRedaction.cs` | fixed | `McpResourcePromptUnitTests.The_scrub_hides_secret_values_and_keeps_switches_and_names`, red before fix |
| SR-53 | Low | B14 | The invariant: a request to an address a tenant chose reaches no special purpose range. Now a range is refused whole, but for its blocks that are public (added 2027-01-01) | `Network/SpecialAddresses.cs` | fixed | `WebhookUnitTests.A_private_loopback_link_local_or_reserved_address_is_refused`, red before fix |
| SR-54 | Medium | B18 | The invariant: an email with a sign in link or code never crosses the internet unencrypted. Now a project's own mail server takes only STARTTLS or TLS, unless an operator allowed a local one; settings saved before keep working until their next change (spec 0054) (added 2027-01-01) | `Smtp/ProjectSmtpSettingsEndpoints.cs` | fixed | `ProjectSmtpSettingsTests.A_projects_own_server_needs_encryption_and_settings_saved_without_it_stay_until_they_change`, red before fix |
| SR-55 | Low | B18 | The invariant: a topic a user may not see looks like one that does not exist. Now an opt out answers so too, while a user who was put on it can still leave it (spec 0054) (added 2027-01-01) | `Topics/SubscriptionEndpoints.cs` | fixed | `TopicSubscriptionTests.A_user_manages_their_own_subscriptions_and_an_opt_out_sticks`, red before fix |

## Build plan

Tracer Bullet: the model first (it is the yardstick), then one review and fix pass per boundary group, each ending in green tests and a commit, then the public page and the rule.

1. Write `docs/security/threat-model.md`: assets, attackers, severity, the B1 to B20 sections and the coverage table, and `ThreatModelDriftTests`, satisfies AC-1, AC-2, AC-3.
2. Review B3 to B6 (console session, API surfaces, end users, keys, cookies); record findings; fix every high with a test that fails first, satisfies AC-3, AC-4, AC-5.
3. Review B10 (tenant SQL, RLS, the SQL console, multiple databases); same, satisfies AC-3, AC-4, AC-5.
4. Review B7 (agent tokens, MCP, agent OAuth, approvals); same, satisfies AC-3, AC-4, AC-5.
5. Review B8, B11, B12, B13 (function calls, the sandbox, builds, sites and custom domains); same, satisfies AC-3, AC-4, AC-5.
6. Review B9, B15 (realtime, storage and uploads); same, satisfies AC-3, AC-4, AC-5.
7. Review B1, B2, B14, B16 to B20 (Caddy, outbound, backups, the release, email, logs and telemetry, secrets and the database connection), and run the dependency audits; same, satisfies AC-3, AC-4, AC-5.
8. Record the medium and low findings as follow ups in this spec and the scope, satisfies AC-6, AC-10.
9. Write the public page, its sidebar entry and test, and update `SECURITY.md`, satisfies AC-7, AC-8.
10. `/sync` adds the root `AGENTS.md` rule, satisfies AC-9.

## Consequences

**Positive**:
- One document answers "what does Orvano defend, and how do we know": every control points to a test.
- The high findings of a full pass are fixed before the public beta.
- A self hoster gets a short, honest list of what stays their job.

**Negative / tradeoffs**:
- The model is only as current as the pull requests that touch it; AC-9's rule and `/sync` are the only keepers.
- An internal review by the same family of tools that wrote the code misses what those tools are blind to; the external pen test stays on the scope's Deferred list.

**Neutral**:
- Medium and low findings ship as follow ups, so the scope grows by a few items.

## Follow-up

- [ ] An external pen test before a hosted cloud launch (already on the scope's Deferred list).
- [x] SR-03: one caller's refused credentials never limit another caller.
- [x] SR-04: a project's SQL console touches only that project.
- [x] SR-05: a tenant URL never reaches the server itself.
- [x] SR-06: per address limits count each client on its own.
- [ ] SR-07: a build never uses more than its caps.
- [x] SR-08: one project cannot starve another's transforms.
- [x] SR-12: a revoked agent's approval never runs.
- [x] SR-13: console sign in resists guessing from any angle.
- [x] SR-14: one caller never sees another's stored answer.
- [x] SR-17: a channel answers like its REST twin.
- [x] SR-19: one list of denied ranges.
- [x] SR-20: two independent checks on every container create.
- [x] SR-21: the shipped stack runs least privilege on pinned images.
- [x] SR-22: only Caddy may set a forwarded address.
- [x] SR-23: every value a delivery acts on is signed.
- [x] SR-24: no known advisory in any dependency.
- [x] SR-26: an agent never lets in a person the project's own sign up rules would refuse.
- [x] SR-27: what a container answers never costs the executor more than a fixed amount of memory.
- [x] SR-28: a limit per window holds for its whole window.
- [x] SR-29: the guard itself keeps every sandbox container on its own network.
- [x] SR-30: a redacted credential is hidden whole.
- [x] SR-31: the outbound guard knows every special address, and keeps what it knew.
- [x] SR-32: the shared call budget is used only by bytes that were sent, for a bounded time.
- [x] SR-33: an archive's metadata is capped before it is read, on the server and the executor.
- [x] SR-34: a guarded request makes no connection but its own.
- [x] SR-35: a site's environment goes only to that site's own deployments.
- [x] SR-36: the egress proxy refuses this machine, its link and every metadata address, whatever an operator lifts.
- [x] SR-37: an agent without `admin` never makes code live that runs with the project's secrets.
- [x] SR-38: an answer stays in proportion to the limit on what is stored.
- [x] SR-39: a call through an SDK or the CLI reaches only the operation its caller named.
- [x] SR-40: a live subscription starts from a known place in the log.
- [x] SR-41: the day limit of the log stream holds for the day.
- [x] SR-42: an SDK call stays with the user who started it.
- [x] SR-43: a sign out in an SDK is final.
- [x] SR-44: a header value is only ever one value.
- [x] SR-45: a deploy takes only files of the project.
- [x] SR-46: installing skills writes only its own files.
- [x] SR-47: a private file stays private while the CLI handles it.
- [x] SR-48: a log line cannot drive the terminal.
- [x] SR-49: the server's own files stay out of the backup folder.
- [x] SR-50: a session token of `orvano mcp` ends with its session.
- [x] SR-51: a caller's trace state leaves with no span.
- [x] SR-52: a short secret is hidden from an agent too.
- [x] SR-53: a special purpose range is refused whole.
- [x] SR-54: a project's own mail server is encrypted.
- [x] SR-55: a hidden topic stays hidden.

## Rationale

See [rationale.md](rationale.md).
