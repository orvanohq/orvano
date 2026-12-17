# Review, claude/security-review-366a79, 2026-12-16

**Reviewed by**: Sonnet 5.5 (author on a different model)
**Scope**: 40 files, branch vs main
**Verdict**: Blocked

## Summary
The change adds a threat model with a drift test, fixes SR-01 (agents and end user credentials), SR-02 (consent approve bound by `request_tag`), SR-09, SR-10 and SR-11, and adds a public security page. The code fixes are small, placed before any state change, and tested. The headline issue is not code: the public threat model and the spec describe each unfixed Medium finding in enough detail to point at a weakness, which breaks the repo's own rule and the public-repo constraint. Separately, SR-01 leaves a sibling path to acting as a user (`user.create` with labels and an email the agent chooses).

## Blockers
### 🔴 Unfixed findings were described with exploit relevant detail in the public repo, `docs/security/threat-model.md` (also the spec's *Findings*, *Follow-up*, `rationale.md` and `docs/scope/operations.md`)
**Problem**: The model's own Severity section says an unfixed finding is recorded publicly only by its ID and severity, but the threat rows, the findings table and the follow up lists for the open Medium and Low findings named what was weak and in which file. Two of them sit on a project boundary and the outbound guard.
**Why it matters**: The repo is public. Anyone could read which boundaries are known weak, and where, before the fix ships.
**Suggested fix**: Record open findings only by ID, severity, boundary and the invariant they weaken; show `open, SR-NN` in threat rows; keep the detail in a private place until each fix ships.

## Major
### 🟠 SR-01 leaves another path to act as an end user: `user.create` with labels and an agent chosen email, `server/src/Modules/Orvano.Modules.Auth/Users/UserEndpoints.cs:39`
**Problem**: An agent with `auth.write` can still create a user with any email and any labels (the MCP tool `create_test_user` says labels can be principals in table and bucket rules, `label:staff`) and can set labels on a user. Email sign in (magic link or passcode) then goes to the address the agent chose. A prompt injected agent can give an attacker's own address a user with a privileged label, then sign in at the app and hold a session with those rule privileges, which the agent token's own scopes never allowed.
**Why it matters**: It is the same harm SR-01 names (a session as an end user, beyond the token's scopes), reached through creation instead of update. The docs page claims an agent "never holds a user's credentials", and the test explicitly keeps labels open on update, so the gap is by decision, not noticed.
**Suggested fix**: Either refuse `labels` and `email` from agents on `user.create` (and labels on `user.update` unless they only remove), or record this as a finding with a decision (accepted with a reason, or follow up with the invariant "an agent never gives a person rule privileges its scopes lack"). Add a test either way. Also check other server operations an agent can reach that decide sign in or rule principals.

## Minor
### 🟡 Proof column lists tests for controls that are not implemented, `docs/security/threat-model.md:105,118,119`
**Problem**: Rows for open findings stated a control in the present tense and named an existing test class. The drift test only proves the class exists, so the Proof column read as if the invariant were tested.
**Why it matters**: The model's rule is that every threat row names a control and a test or a finding ID. These rows mislead a reader about what is proven.
**Suggested fix**: For open findings, show "open, SR-NN" in Proof and keep the invariant in the follow up list only. This also helps the blocker above.

### 🟡 Root `AGENTS.md` not updated for the new rules, `AGENTS.md` (not in diff)
**Problem**: `.RefusesAgents()`, `agent_authorization.changed` and the `request_tag` binding, and the new `AgentCoverage` rules (secret shown once, scopeless change) are not in the agent token and OAuth rule lines. The spec lists AC-9 as done through `/sync`.
**Suggested fix**: Add one line to each of the agent token and OAuth rules at `/sync`.

### 🟡 Handler guard untested for null values, `server/src/Modules/Orvano.Modules.Auth/Users/Admin/UserAdminEndpoints.cs:162`
**Problem**: The check relies on `Optional.HasValue` for `password`, `email`, `email_verified`. The tests send values only. `password: null` (remove the password) and `email: null` are meant to be refused as well; confirm that `HasValue` is true for an explicit null and add the cases.

### 🟡 Caddy path variants not fully proven, `deploy/smoke-test.sh:709`
**Problem**: The step covers a trailing slash and a case change. Encoded and double slash variants (`//sites/tls/ask`, `%2e`) are not tried, and I did not confirm Caddy's normalisation. The server side still answers only a private caller, so impact is low.

## Nits
- ⚪ `server/src/Modules/Orvano.Modules.Auth/Users/Admin/UserAdminEndpoints.cs:47`, the summary says "An agent token may change labels and blocking only"; the same text should be on the MCP tool description if one exists.

## Strengths
- `request_tag` is checked after the cookie hash and before the transaction and any write, compared with `FixedTimeEquals` (length mismatch is safe), derived with `IKeyedHash` from the stored hash, so it never exposes the handle. The test proves no decision row, code or event was written on mismatch or missing tag.
- `AgentCoverage` now turns SR-01 into a build time rule (secret shown once reachable by an agent needs a withhold or refusal), with a planted endpoint test covering allowed and refused shapes, so the class of bug is gated, not just the two endpoints.
- SR-10 closes fail open for an untagged `/v1` route at the same place every other credential is refused, with a red before fix test. `RefusesAgents` runs in `Authorize`, so dry run is refused too (tested).
- SECURITY.md and the docs page keep to the invariant: plain defended properties, no unfixed detail. The drift test keeps the Proof column from pointing at nothing.

## Test coverage
Integration tests cover SR-01 (session create refused incl. dry run, password, email, verified and mixed bodies refused, labels allowed, key still works), SR-02 (mismatch 409, missing tag 400, state unchanged, retry succeeds), SR-10 and the `AgentCoverage` rules. Console Playwright covers the changed message. Gaps: explicit null on password and email, `user.create` labels and email from an agent, and the Caddy path variants. I did not run the suite.

## Resolution (by the author, same day)

- Blocker: every open finding is now public only by ID, severity, boundary and invariant (spec *Findings* and *Follow-up*, the threat model's `open, SR-NN` rows, the rationale's coverage tables, the scope). The detail lives in the private hand over to the maintainer. The branch's history was rewritten before its first push, so no commit carries it.
- Major: fixed as SR-25 (High). An agent without `admin` may remove a user's labels but never add one, on create or update, answered `agent.approval_required`; `AgentEndUserCredentialTests.An_agent_without_admin_never_gives_a_user_a_label_but_may_remove_one`, red before fix. An agent creating a plain user is recorded as SR-26 (Low, follow up).
- Minor, Proof column: open rows now show `open, SR-NN` where the named test does not prove the invariant.
- Minor, AGENTS.md: added at `/sync`.
- Minor, explicit null: `AgentEndUserCredentialTests.An_agent_never_removes_an_end_users_password_or_email`.
- Minor, Caddy variants: kept as is. `orvano` answers the TLS ask only to a private caller, so a variant that slips past Caddy still gets `404`.
- Nit: the MCP tool description now says the same as the operation summary.
