# Verify: security review and threat model · spec 0097

These steps prove the review's output on a real Orvano and in the repository. Run the live steps against the SDK test server (`dotnet run --project tools/Orvano.SdkTestServer`, needs Docker), which writes its address, project, keys and a CLI token to `.sdk-test-server.json`. Use `http` for the requests below; the values in angle brackets come from that file or an earlier step.

## Live: agents and end user credentials (SR-01, SR-10)

- [x] Issue an agent token with `auth.read` and `auth.write` as the CLI login (`POST /v1/agent_tokens` with `Orvano-Project`), and create a user with the server key (`POST /v1/users`) → `201` both → AC-5
- [x] `POST /v1/users/<user>/sessions` with the agent token → `403` `auth.forbidden`, and no `access_token` in the body → AC-5
- [x] The same with the server key → `201` with an `access_token` (keys keep the operation) → AC-5
- [x] `PATCH /v1/users/<user>` with the agent token and `{"password": "…"}`, then `{"email": "…"}` → `403` `auth.forbidden` each → AC-5
- [x] `PATCH /v1/users/<user>` with the agent token and `{"labels": ["vip"]}` → `403` `agent.approval_required` (SR-25); the same with `{"labels": []}` → `200` → AC-5 (proved by `AgentEndUserCredentialTests` on a real host, not run live: the live run predates SR-25)

## Live: the consent binding (SR-02)

- [x] Get a console session for a member: invite a developer as the CLI login (`POST /v1/invitations`), read the link from Mailpit, accept it with a password, sign in (`POST /v1/account/session`) → a `__Host-orvano_session` cookie → AC-5
- [x] Register an OAuth client (`POST /oauth/register`) and start a sign in (`GET /oauth/authorize?...`) → `302` with the `__Host-orvano_agent_auth` cookie (handle A) → AC-5
- [x] `GET /v1/agent_authorization` with the session and handle A → `200` with `request_tag` (43 characters, not the handle) → AC-5
- [x] Start a second sign in in the same browser (handle B), then `POST /v1/agent_authorization/approve` with handle B and the first `request_tag` → `409` `agent_authorization.changed`; both requests still `pending` → AC-5
- [x] Read again with handle B and approve with its own `request_tag` → `200` `approved` with a `redirect_to` holding `code` → AC-5

## Repository

- [x] `docs/security/threat-model.md` has the scope, assets, attackers, severity, the coverage table and sections B1 to B20 with `Kind | Threat | Control | Proof` rows → AC-1, AC-2
- [x] `rationale.md` *Review coverage* has an `Invariant | Enforced by | Result` table for each boundary group, covering B1 to B20 → AC-3
- [x] `dotnet test --project server/tests/Orvano.ArchitectureTests -- --filter-class "*ThreatModelDriftTests"` → 6 passed → AC-3
- [x] The spec's *Findings* has SR-01 to SR-26; every `fixed` row names its test, every High row says `red before fix`, and a row that is not fixed shows only its ID, severity, boundary and invariant → AC-4, AC-5, AC-10
- [x] Every finding not fixed is in the spec's *Follow-up* and on feature 99 in `docs/scope/operations.md`; `accepted` only on Low rows → AC-6
- [x] `dotnet test --project server/tests/Orvano.IntegrationTests -- --filter-class "*AgentEndUserCredentialTests" --filter-class "*AgentMarkRuleTests" --filter-class "*AgentOAuthConsentTests"` → all pass → AC-5
- [x] Build the docs and run `pnpm --filter @orvano/website test:e2e -g "security|Security|sidebar starts"` → the page test, the axe scans in both themes and the sidebar test pass → AC-7
- [x] `SECURITY.md` names the supported versions, links the threat model and the page, and has *In scope* and *Out of scope* in the model's terms → AC-8
- [x] Root `AGENTS.md` has the rule that a new or wider trust boundary updates the threat model in the same pull request (added by `/sync`) → AC-9

## Last run

2026-12-16, on the SDK test server from this branch: every live step answered as written (agent `403` `auth.forbidden` on the session and on password and email, `200` on labels; the key's session `201`; a stale `request_tag` `409` `agent_authorization.changed` with both requests still `pending`, then the right tag `approved` with a code). The host log held no error past startup. The drift test passed 6 of 6, the three regression classes 9 of 9, and the docs tests 7 of 7. The AC-9 step waits for `/sync`.

Later the same day, after the fresh model review: SR-25 red before fix (`201` with the label) and green after; the full solution suite (7,202 tests) had 7,181 pass and 6 fail before that review's changes, the 6 being pinned contract counts and one load timeout, all green when run again on the final build (422 of 422 in the affected classes). `/sync` added the AC-9 rule.

## Acceptance criteria coverage

- AC-1, AC-2: the threat model file · AC-3: review coverage and the drift test · AC-4, AC-6, AC-10: the Findings table and follow ups · AC-5: the live steps and the regression tests · AC-7: the docs page tests · AC-8: `SECURITY.md` · AC-9: the root rule after `/sync`
