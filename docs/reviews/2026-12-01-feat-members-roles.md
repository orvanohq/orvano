# Review, feat/members-roles (range 0f0c013..ea0fd2d on main), 2026-12-01

**Reviewed by**: claude-sonnet-5-5 (author model not stated in the hand-off)
**Scope**: 108 files, range 0f0c013..ea0fd2d (generated Auth migration and `contract/*` only glanced at)
**Verdict**: Approve with nits

## Summary
Spec 0011 is implemented faithfully: a declared role on every management endpoint with a convention test and a runtime backstop, invite links owned by Auth with hash-only token storage, an email advisory lock that closes the invite/accept race, a last admin guard under the organization row lock, and an event-driven account deletion with a startup repair and a backstop. I found no blockers or majors. The findings are narrow windows the spec already half acknowledges, a missing lock on the backstop path, and a few console and convention nits.

## Minor
### 🟡 The `account.deleted` backstop removes a member without the organization lock or the last admin rule, `server/src/Modules/Orvano.Modules.Projects/Members/AddMemberJob.cs:73`
**Problem**: `ProjectsMembersConsumer.RemoveLeftoversAsync` deletes a leftover member row (and writes `member.removed`) through `ManageMembersEndpoints.WriteRemovalAsync` without taking `SELECT ... FOR UPDATE` on the organization and without counting admins. Every other path that can take someone off `admin` goes through that lock (spec 0011, "Key invariants": the lock serializes every change that could break "always one admin").
**Why it matters**: If the leftover row is an admin (a re-added admin for a just deleted account) and another admin is being demoted at the same moment, the organization can end with no admin. The window is very small and needs the retry race the backstop exists for, but it is the one write path that bypasses the invariant, and the result (nobody can administer the instance) is not recoverable through the API.
**Suggested fix**: Take the organization row lock first in the consumer's transaction. Skip the last admin check on purpose (the account is gone), but when the delete would leave zero admins, log an `Error` so it is visible; or leave the member and let the next repair handle it.

### 🟡 An invite created by an admin who is being demoted or removed can outlive the revoke, `server/src/Modules/Orvano.Modules.Auth/Invitations/InvitationEndpoints.cs:149`
**Problem**: The caller's role is read in `Identify` at the start of the request. `CreateAsync` never re-checks it inside its transaction. The demotion consumer (`auth_members`) revokes the inviter's invitations once. An invite that commits after that consumer ran (a request in flight longer than the consumer lag) stays live with `invited_by` pointing at a non-admin, or a removed account's job has already run (then `invited_by` is nulled by the FK and the link stays).
**Why it matters**: Spec invariant "A removed or demoted admin leaves no live invitation behind" is not strictly guaranteed. It needs a slow request racing a role change, so exposure is small, but an admin link is as strong as an admin password.
**Suggested fix**: Either state the window in the spec's accepted risks, or make the create transaction confirm the inviter still holds `admin` (read the member row `FOR SHARE` through `IMembershipDirectory`, or have the revoke job also sweep on a short second pass).

### 🟡 The invite dialog can lose the one time link, `console/src/members/invite-dialog.tsx:96`
**Problem**: Cancel is disabled while submitting, but Escape and an outside click still call `change(false)`, which resets the form and clears `created`. A closed dialog after the server answered `201` loses the token (it was never stored anywhere else).
**Why it matters**: The admin must replace the invite to get a link again; the old one was valid and unseen. Low harm (replace is one click), but the answer was lost silently.
**Suggested fix**: Ignore `onOpenChange(false)` while `isSubmitting`, and keep `created` until the user chooses Done.

### 🟡 The `accept_url` through a proxy on another host name is the one unchecked verify item, `docs/specs/0011-members-roles/verify.md`
**Problem**: The "call through Caddy on another host name" value sourcing step is unchecked, and the smoke test only checks `https://localhost`. Unit tests cover forwarded scheme and untrusted peers.
**Why it matters**: The link is the product of `OriginRules.Of` on the post forwarded request; a wrong `Host` trust setting produces dead links for every self hoster behind a proxy, and nothing but this step would show it end to end.
**Suggested fix**: Run the step once, or add a second `Host` header call to `deploy/smoke-test.sh` and compare `accept_url`.

## Nits
- ⚪ `server/src/Modules/Orvano.Modules.Projects/Members/ManageMembersEndpoints.cs:77`, the spec says "one `ProjectsDbContext` transaction"; the code uses raw Npgsql plus `ChangeCommitter`. It matches `AddMemberJob` and the setup job, so it is consistent inside Projects, but the spec text or the code should agree.
- ⚪ `console/src/app/(entry)/invite/invite-form.tsx:155`, the stored token is cleared on `invalid` and `expired` but not on `taken`; the dead link then sits in `sessionStorage` until the tab closes. Harmless (the link is useless), but clearing it matches the "leaving by its own links" rule.
- ⚪ `server/src/Modules/Orvano.Modules.Auth/Sessions/AuthStages.cs:94`, an unparseable role logs at `Error` on every request from that member; a corrupt row would flood logs (the DB check constraint makes it near impossible). Consider logging once per member per minute.
- ⚪ `server/src/Modules/Orvano.Modules.Auth/Invitations/AcceptEndpoints.cs:86`, a missing `Orvano-Invitation-Token` answers `request.invalid` rather than `invitation.invalid`. This is a known intended deviation; the console never sends it without a token, so only API users see it. Document it on the endpoint.

## Strengths
- The access mark design is hard to misuse: `MarksOf` plus `AccessCoverage.Check` run on the real endpoint list, the runtime backstop denies an unmarked management endpoint, the viewer floor reuses `ApiPaths.IsMutating`, and `RoleCoverageTests` also tests the checker itself (unmarked, doubly marked, viewer change).
- Invite and accept both take the same email advisory lock and re-read the row `FOR UPDATE` by token hash, so the invite/accept race, double accept and replace-while-accepting all resolve cleanly; the cheap token check runs before any password hash, and only SHA-256 is stored.
- The pending role design makes the member job idempotent and removal-safe (role read from Auth, never from the event), with a startup repair and a backstop, and each of those paths has a test (event twice, job twice, dead job redone, retry after removal, claimant removal).
- Token hygiene is thorough: fragment plus header, zeroed raw bytes, `WithSecretResponse` on create and accept, no tokens in events or audit diffs, and `SecretLeakTests` covering create, replace, preview, accept and revoke.

## Test coverage
Strong. Integration tests (Testcontainers Postgres) cover every acceptance criterion path named in the spec: `RoleCoverageTests`, `AuthorizeRoleTests`, `MemberListTests`, `RoleMatrixTests` (every operation by role), `InvitationTests` (including concurrent creates and invite racing accept), `InvitationAcceptTests` (two accepts at once, dead job, HTTPS and Origin, busy hash gate, dry run), `MemberAdminTests` (two admins demoting each other), `MemberRemovalTests` (once only deletion, backstop, unknown role, claimant), plus unit tests for the role rules and Playwright and axe specs for the Members and invite pages. Gaps, all minor: nothing exercises the backstop under the organization lock race, and no test covers an invite committing after a demotion revoke (finding 2).

## Resolution (2026-12-01, commit 2be05e2)

The three code minors and one nit are fixed, each with a test that fails without the fix. The server suite (936 tests) and the console suite (121) pass, and the contract is unchanged.

- 🟡 Backstop without the lock: `ProjectsMembersConsumer` now takes the organization row lock before it removes a deleted account's leftover member, like every other change that can take someone off `admin`. It still skips the last admin rule on purpose (the account is gone, so the row grants nobody anything), and logs an `Error` that says how to restore an admin when the removal leaves none. A test holds the lock and proves the backstop waits, then checks the row is gone and the error is logged.
- 🟡 Invite outliving a demotion or removal: invite creation, the demotion revoke in `auth_members` and the `auth.delete_account` job now share an advisory lock per inviter (`orvano.inviter:<account id>`). Under it, creation reads the inviter's membership again: a demotion answers `403` `auth.role_required`, a removal `403` `auth.forbidden`, and nothing is written. So an invite either commits before the revoke (and is revoked) or sees the new role, which closes the window instead of narrowing it. The deletion job takes the inviter lock before the account row lock, because creation holds it and then needs a key share lock on that row for its foreign key. Two tests hold the lock while an invite waits on it, change the role or remove the member, then release.
- 🟡 Invite dialog losing the link: the dialog ignores Escape and outside clicks while the link is being made. A Playwright test presses Escape and clicks outside during a held answer and still gets the link.
- ⚪ Stored token after "email taken": the invite page now clears the stored token on every dead link message, not only invalid and expired; the existing test checks `sessionStorage`.

Left open: the `accept_url` through a proxy on another host name (a verify step, not code; the in process trusted proxy tests cover the same logic), and three nits (spec wording on the `ProjectsDbContext` transaction, the `Error` line per request for an unparseable role, and a note on the missing header answer).
