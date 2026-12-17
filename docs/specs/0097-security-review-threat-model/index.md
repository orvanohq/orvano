# 0097. Security review and threat model

**Date**: 2026-12-16
**Status**: Proposed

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

The threat model is a living document in `docs/security/threat-model.md`, organised by the twenty trust boundaries below; each threat row points to the control and the test that proves it. The review is run per boundary group, one milestone each, and every high finding is fixed with a test that fails first.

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
| public page | what Orvano defends | the B1 to B20 table, rewritten in plain words |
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
| SR-03 | Medium | B4, B11 | withheld until fixed | withheld until fixed | follow up | the invariant: one caller's refused credentials never limit another caller |
| SR-04 | Medium | B10 | withheld until fixed | withheld until fixed | follow up | the invariant: a project's SQL console touches only that project |
| SR-05 | Medium | B14 | withheld until fixed | withheld until fixed | follow up | the invariant: a tenant URL never reaches the server itself |
| SR-06 | Medium | B1, B2 | withheld until fixed | withheld until fixed | follow up | the invariant: per address limits count each client on its own |
| SR-07 | Medium | B11, B12 | withheld until fixed | withheld until fixed | follow up | the invariant: a build never uses more than its caps |
| SR-08 | Medium | B15 | withheld until fixed | withheld until fixed | follow up | the invariant: one project cannot starve another's transforms |
| SR-09 | Low | B1, B13 | Caddy refused the TLS ask on the public address by its exact path only, while `orvano`'s routing also takes a trailing slash. Now every path under it | `deploy/Caddyfile` | fixed | `deploy/smoke-test.sh` (the TLS ask paths step) |
| SR-10 | Low | B4 | An agent token passed `Authorize` on a `/v1` route with no surface tag, which every other credential is refused on | `Sessions/AuthStages.cs` | fixed | `AgentMarkRuleTests.An_agent_is_refused_by_a_v1_route_with_no_surface_tag`, red before fix |
| SR-11 | Low | B7 | `AgentCoverage` accepted an agent mark with no scope on a change | `Access/AgentMarks.cs` | fixed | `AgentMarkRuleTests.A_secret_an_agent_can_reach_a_scopeless_agent_change_and_a_refusal_off_client_and_server_are_reported` |
| SR-12 | Low | B7 | withheld until fixed | withheld until fixed | follow up | the invariant: a revoked agent's approval never runs |
| SR-13 | Low | B3 | withheld until fixed | withheld until fixed | follow up | the invariant: console sign in resists guessing from any angle |
| SR-14 | Low | B4 | withheld until fixed | withheld until fixed | follow up | the invariant: one caller never sees another's stored answer |
| SR-15 | Low | B10 | The SQL console's login can read the instance's system catalog | `Database/ProjectSqlLogin.cs` | accepted | spec 0039 accepts it: the catalog holds names, never rows or values |
| SR-16 | Low | B10 | A unique or foreign key error can tell a caller that a row they may not read exists | `Rows/RowErrors.cs` | accepted | inherent to constraints under RLS; the same holds in every RLS backend |
| SR-17 | Low | B9 | withheld until fixed | withheld until fixed | follow up | the invariant: a channel answers like its REST twin |
| SR-18 | Low | B15 | A bucket's MIME allow list trusts the declared type when the bytes have no known signature | `Files/MimeTypes.cs` | accepted | every download is an attachment with `nosniff` and a sandbox CSP, so the declared type never runs |
| SR-19 | Low | B14 | withheld until fixed | withheld until fixed | follow up | the invariant: one list of denied ranges |
| SR-20 | Low | B11 | withheld until fixed | withheld until fixed | follow up | the invariant: two independent checks on every container create |
| SR-21 | Low | B1, B17 | withheld until fixed | withheld until fixed | follow up | the invariant: the shipped stack runs least privilege on pinned images |
| SR-22 | Low | B2, B8 | withheld until fixed | withheld until fixed | follow up | the invariant: only Caddy may set a forwarded address |
| SR-23 | Low | B12 | withheld until fixed | withheld until fixed | follow up | the invariant: every value a delivery acts on is signed |
| SR-24 | Low | B17 | withheld until fixed | withheld until fixed | follow up | the invariant: no known advisory in any dependency |
| SR-25 | High | B5, B7 | An agent token without `admin` could give a user a label, a principal in table and bucket rules, on create or update, so a person signing in as a user whose email the agent chose held rule privileges the token never had, after the token ended. Found by the fresh model review. Now an agent without `admin` may remove labels but never add one (`agent.approval_required`) | `Users/UserEndpoints.cs`, `Users/Admin/UserAdmin.cs` | fixed | `AgentEndUserCredentialTests.An_agent_without_admin_never_gives_a_user_a_label_but_may_remove_one`, red before fix |
| SR-26 | Low | B5, B7 | withheld until fixed | withheld until fixed | follow up | the invariant: an agent never lets in a person the project's own sign up rules would refuse |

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
- [ ] SR-03: one caller's refused credentials never limit another caller.
- [ ] SR-04: a project's SQL console touches only that project.
- [ ] SR-05: a tenant URL never reaches the server itself.
- [ ] SR-06: per address limits count each client on its own.
- [ ] SR-07: a build never uses more than its caps.
- [ ] SR-08: one project cannot starve another's transforms.
- [ ] SR-12: a revoked agent's approval never runs.
- [ ] SR-13: console sign in resists guessing from any angle.
- [ ] SR-14: one caller never sees another's stored answer.
- [ ] SR-17: a channel answers like its REST twin.
- [ ] SR-19: one list of denied ranges.
- [ ] SR-20: two independent checks on every container create.
- [ ] SR-21: the shipped stack runs least privilege on pinned images.
- [ ] SR-22: only Caddy may set a forwarded address.
- [ ] SR-23: every value a delivery acts on is signed.
- [ ] SR-24: no known advisory in any dependency.
- [ ] SR-26: an agent never lets in a person the project's own sign up rules would refuse.

## Rationale

See [rationale.md](rationale.md).
