# 0011. Members and roles: invite links, a role on every endpoint and always one admin

**Date**: 2026-12-01
**Status**: Accepted

> Amended 2026-12-02 by [spec 0012](../0012-projects-platforms/index.md): the role matrix adds the ten operations of spec 0012: the project and platform reads need `viewer`, creating and renaming a project and every platform change need `developer`, and deleting a project needs `admin`.

> Amended 2026-12-02 by [spec 0013](../0013-api-keys/index.md): `client` and `server` endpoints take no role mark; they take exactly one scope mark instead. The role matrix adds the six `/v1/api_keys` operations: reads `viewer`, changes `developer`.

> Amended 2026-12-06 by [spec 0017](../0017-smtp-auth-emails/index.md): emailing the invite link, and the canonical public URL setting it needs, move from feature 19 to feature 102, Console account emails. The SMTP operations are instance settings (admin); the template and email list operations follow the project rule (reads viewer, changes developer).

> Amended 2026-12-07 by [spec 0024](../0024-console-account-emails/index.md): the handoff row 102 is done. `accept_url` is built from `Api:PublicUrl`, never the request's scheme and host, so the accepted risk about a forwarded host is gone. `POST /v1/invitations` takes `send_email` (default `true`) and answers `email_delivery` and `email_skipped`; list and get answer `email_delivery`; `auth.invitations` gains `email_id`; `invitation.created` gains `emailed`. The console Members page gains the "Email the link to them" checkbox, a confirm with the same box on "Copy new link", and an Email column.

> Amended 2026-12-08 by [spec 0031](../0031-cli-core/index.md): the handoff row 36 is done. The CLI login `Identify` branch sets `CallerRole` from the membership, read on each request.

## Summary

This spec decides how more people join an Orvano instance and how the three roles (Admin, Developer, Viewer) are enforced. An admin invites someone by email and role, and the console shows a one time link to copy and share (email delivery arrives with feature 19). The person opens the link, picks a name and a password, and joins with that role. Every console endpoint now declares the role it needs, and the server checks it on every request, so hiding a button is never the only guard. For building, this means a new `auth.invitations` table, nine endpoints, a role check in the `Authorize` stage with a test that fails when an endpoint forgets its role, a last admin guard, account deletion when a member is removed, and a real Members page plus an invite page in the console.

## Requirements

**User stories**:
- As an admin, I want to invite a teammate by email with a role and get a link to share, so that they can join without me ever knowing their password.
- As an invited person, I want to open the link, set my name and password and land in the console, so that joining takes one step.
- As an admin, I want to change someone's role or remove them, so that access follows what each person does today.
- As a developer or viewer, I want to see who else is on the instance and what role they hold, so that I know who to ask.
- As a self hoster, I want the server to refuse what a role may not do on every endpoint, so that a hidden button is never the only guard.

**Acceptance criteria** (the contract, each criterion is IDed and independently checkable):

- **AC-1**: Every `/v1` endpoint with the `management` surface carries exactly one access mark: `.AllowAnonymous()`, `.RequiresSession()` (self service account endpoints), or `.RequiresRole(viewer | developer | admin)`. `RoleCoverageTests` reads the built endpoint list and fails when an endpoint has none, more than one, or `.RequiresRole(viewer)` on `POST`, `PATCH` or `DELETE`. At runtime, `Authorize` answers `403` `auth.forbidden` to a management endpoint with no mark. Every operation marked with a role carries `x-orvano-role` in `contract/openapi.json`.
- **AC-2**: For a caller whose role is below the endpoint's `.RequiresRole`, `Authorize` answers `403` `auth.role_required`. The `detail` names the role the endpoint needs and the role the caller holds. The `hint` says to ask an admin on the Members page. The handler does not run. A caller with no membership on a role marked endpoint gets `403` `auth.forbidden`. A role change takes effect on the caller's very next request, without signing in again.
- **AC-3**: `RoleMatrixTests` calls every management operation in the contract as an admin, a developer and a viewer. A viewer gets `403` on every `POST`, `PATCH` and `DELETE` except the `.RequiresSession()` account endpoints. A developer gets `403` `auth.role_required` on every `admin` endpoint. An admin never gets `auth.role_required`. A viewer and a developer reach every `viewer` endpoint.
- **AC-4**: `POST /v1/invitations` by an admin with `email` and `role` answers `201` with the invitation body, a `token` and an `accept_url` (`<scheme>://<host>/console/invite/#<token>`). `auth.invitations` stores only the token's SHA-256. It writes `invitation.created` and its audit row. An email that already has an account answers `409` `invitation.email_taken`. An email with an invitation already (pending or expired) replaces it in place: same `id`, new token, role, inviter and expiry, the old link stops working, and the answer and event carry `replaced: true`. Invite and accept for one email run under one email lock, so an invitation never exists for an email that has an account, even when an invite and an accept race.
- **AC-5**: `GET /v1/invitations` (admin) lists every invitation, oldest first, with `expired` true or false, paginated per spec 0006. `GET /v1/invitations/{invitation_id}` (admin) answers one. `DELETE /v1/invitations/{invitation_id}` (admin) answers `204` and writes `invitation.revoked` and its audit row, and the link then answers `404` `invitation.invalid`. An unknown ID answers `404` `invitation.not_found`.
- **AC-6**: `GET /v1/invitation` with no session and the header `Orvano-Invitation-Token` answers `200` with the invited `email`, `role`, `organization` name, `invited_by_name` (or `null`) and `expires_at`. A token that matches nothing answers `404` `invitation.invalid`; an expired one answers `410` `invitation.expired`.
- **AC-7**: `POST /v1/invitation/accept` with `token`, `name` and `password` (no session needed) answers `201` with `Location: /v1/account/session`, the session body and the session cookie of spec 0010. In one transaction it makes the account with the invitation's email, deletes the invitation, makes the session, and writes `invitation.accepted` and `account.signed_in` with their audit rows. The account holds the invited role as `pending_role` until Projects adds the member with that role and `member.added`, exactly once even when the event is delivered twice or a dead job is retried. The session read shows `access: "pending"` and `organization: null` until then, and `access: "member"` with the organization and the role afterwards. When the job died, the next start of `orvano` adds the member. An unknown, revoked or used token answers `404` `invitation.invalid`, an expired one `410` `invitation.expired`, and neither creates anything. Two accepts of one token at the same moment give exactly one `201`. The HTTPS guard, the `Origin` check, the password rules and the hash limit of spec 0010 apply. A valid session cookie of another account in the same browser is ended in the same transaction.
- **AC-8**: `GET /v1/members` answers any member (viewer and up) with every member, ordered by `created_at` then `id`, paginated per spec 0006. Each has `id`, `account_id`, `email`, `name`, `role`, `created_at`, `updated_at` and `last_seen_at` (the newest `last_seen_at` of the account's sessions, or `null`).
- **AC-9**: `PATCH /v1/members/{member_id}` by an admin with `role` answers `200` with the member and writes `member.role_changed` and its audit row (the diff holds the role before and after). Sending the role the member already holds answers `200` and writes nothing. An unknown ID answers `404` `member.not_found`. Moving someone off `admin` revokes every invitation they created (`invitation.revoked` with `reason: "inviter_demoted"`).
- **AC-10**: `DELETE /v1/members/{member_id}` by an admin answers `204` and writes `member.removed` and its audit row. From the removed account's next request on, every endpoint except the `.RequiresSession()` account endpoints answers `403` `auth.forbidden`, and its session read shows `access: "none"`. Auth then deletes the account, all its sessions and every invitation it created (`invitation.revoked` with `reason: "inviter_removed"`), and writes `account.deleted` with its audit row, exactly once even when the event is delivered twice. The same email can then be invited again. No member row ever outlives its account: a member added for an account that no longer exists is removed again.
- **AC-11**: A role change or removal that would leave the organization with no admin answers `409` `member.last_admin` and changes nothing. When two admins try to demote or remove each other at the same moment, exactly one succeeds. An admin may change their own role or remove themselves while another admin remains; removing yourself ends your own access like anyone else's.
- **AC-12**: The account that claimed the instance can be removed like any member. `auth.instance.account_id` then becomes `null`, a new claim is still refused with `409` `setup.already_claimed`, and the next start of `orvano` does not add the removed account back (the startup repair of spec 0010 acts only when the organization has no member at all).
- **AC-13**: Every new mutating endpoint honors `Idempotency-Key` and `Orvano-Dry-Run` per spec 0006. A dry run of any of them creates, changes and deletes nothing (no invitation, account, session, member or event row) and sets no cookie. A dry run of an invite returns `token` and `accept_url` as `null`. The create answer and the accept answer are secret responses (spec 0010), so the idempotency store keeps no token.
- **AC-14**: A raw invite token never appears in any log line, event, audit row, the idempotency store or any response other than the create answer. Only its SHA-256 is stored. `SecretLeakTests` checks this for create, replace, preview, accept and revoke.
- **AC-15**: The daily Auth trim job also deletes invitations whose `expires_at` is more than 30 days in the past, and keeps every other invitation.
- **AC-16**: The console Members page (`/console/members/`) shows the member table to every role. An admin also sees "Invite member", a role picker and "Remove" per row, and a pending invitations section with "Copy new link" and "Revoke". The invite dialog shows the link once, with a copy button and the expiry. A developer or viewer sees the table read only, with no admin controls and no invitations section. The rail hides Instance settings and Audit log from anyone but an admin. A signed in account whose session shows `access: "none"` sees a "You no longer have access" screen with sign out, not "finishing setup". A `403` `auth.role_required` anywhere in the console shows the problem and reads the session again. axe finds no violations on the page and its dialogs, and every action works by keyboard alone.
- **AC-17**: The console page `/console/invite/#<token>` shows the organization, the inviter, the role and the email, then a name and password form. Success goes through "finishing setup" to the Projects page. A missing, invalid or used link and an expired link each show a clear message saying to ask an admin for a new link, and the invalid message also says "If you already joined, sign in" with a link (a lost accept answer lands here). Reloading the page before joining keeps the link working. Over plain HTTP outside `localhost`, the page shows the HTTPS message of spec 0010. axe finds no violations, and the form works by keyboard alone.
- **AC-18**: `contract/` is regenerated with the nine operations, seven error codes, six events and `x-orvano-role`. Each new operation has a `ContractCases` entry. The `Orvano.Auth` meter gains `orvano.auth.invitations` and `orvano.auth.role_denied`. A docs page "Members and roles" explains the roles, invites and the last admin rule, with a TypeScript sample that compiles in CI. `deploy/smoke-test.sh` creates an invitation and reads it back through Caddy.
- **AC-19**: The earlier documents listed in *Where this spec changes earlier documents* are amended, each with a dated note pointing here.

## Decision

**Chosen option**: Option 1: invite links owned by the Auth module, and a declared role on every management endpoint checked by the `Authorize` stage.

Auth holds invitations and makes the account on accept, Projects adds the member from the `invitation.accepted` event, and `Authorize` compares the caller's role (read fresh from the membership on every request) against the role each endpoint declares.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Your answers, fixed as requirements:

- **New members**: an invite link the admin copies and shares. The person sets their own name and password. Feature 19 later emails the same link.
- **On removal**: the account is deleted too, ending every session. Inviting the email again makes a fresh account.
- **Deleting a project**: admin only. Developers create projects and change everything inside them.
- **Role scope**: organization wide. One role covers every project; per project access waits for "teams and roles" after v1.
- **Invite life**: 7 days, as `Auth:Invitations:Lifetime`.
- **Invitation owner**: the Auth module, in the same shape as the first run claim.
- **Declaring roles**: explicit on every management endpoint, a convention test, and a floor that never lets a viewer through on `POST`, `PATCH` or `DELETE`.
- **Who sees the members list**: every member. Pending invitations stay admin only.
- **Self change**: an admin may demote or remove themselves while another admin remains.
- **References**: none.

Calls made here (the reasoning and the runner up for each are in `rationale.md`):

- **Role ladder**: `viewer` < `developer` < `admin`. An endpoint names the lowest role that may call it.
- **Where the marks live**: `ApiRole`, `.RequiresRole()` and `.RequiresSession()` move to `Orvano.Infrastructure/Api/Access/`, so every module and the convention test can see them. `MemberRole` stays the Projects domain type, mapped by name.
- **The caller's role**: `Identify` already reads the membership on every request; it now also puts a `CallerRole` on `HttpContext.Features`. Nothing caches a role, so a change applies on the next request.
- **Link format**: the token rides in the URL fragment (`#<token>`), which browsers never send to a server, so it stays out of Caddy and server logs. The preview reads it from a header, not the query string.
- **One invitation per email**: inviting the same email again replaces the row and kills the old link. No separate "resend" endpoint.
- **Accepted, revoked and expired rows**: accept and revoke delete the row (the event and audit keep the history). Expired rows stay listed as expired until the trim job removes them 30 days later.
- **Last admin guard**: the change transaction takes `SELECT ... FOR UPDATE` on the organization row before counting admins, so two concurrent changes queue instead of both passing.
- **Account deletion**: a Projects removal writes `member.removed`; an Auth consumer enqueues a job that deletes the account. The removed person is locked out at once anyway, because the membership is gone.
- **Organization name for the invite page**: a new `IOrganizationDirectory` contract in `Orvano.Contracts`, implemented by Projects.
- **Account details for the members list**: a new `IAccountDirectory` contract, implemented by Auth (email, name and the newest session activity for a set of account IDs).
- **`accept_url`**: built by the server from the request scheme and `Host` after the forwarded headers stage (the same origin the `Authorize` stage expects), so the console, the CLI and agents all get the same link.
- **Role matrix for later features** (see *Security model*): reads need viewer, changes need developer, and instance settings, members, invitations, deleting a project and reading the audit log need admin.
- **Email lock** (from the cross check): invite and accept both take `pg_advisory_xact_lock(hashtextextended('orvano.invite:' || email_normalized, 0))` first, so "no invitation for an email with an account" holds across the two tables. Runner up: a serializable transaction with retries.
- **Pending role** (from the cross check): `auth.accounts.pending_role` holds the role an account is waiting for (set by accept, and by the claim with `admin`), cleared when `member.added` arrives. It is the durable source the member job reads, the startup repair uses, and the session reads as `access: "pending"`. A removed account never has one, so a retried job cannot bring it back. Runner up: keeping accepted invitation rows until the member exists.
- **Invitations of a removed or demoted admin** (from the cross check): revoked with them, so an admin who expects to be removed cannot leave a live admin link behind. Runner up: keep them and warn in the list.
- **An unknown role string** in a membership row means no `CallerRole` (so `403` `auth.forbidden`) and an `Error` log line, never an exception.
- **Organization on Auth rows**: every `invitation.*` and `account.deleted` outbox and audit row carries the one organization's ID: request handlers have it on the tenant context, and accept and the Auth jobs read it from `IOrganizationDirectory`.
- **Console role changes**: a role picker applies at once for other members and asks to confirm when you change your own role. Removal asks to confirm in a dialog, not by typing a name (typing a name stays for deleting a project).

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, Dashboard roles | "Developer (build, deploy and manage project data; no instance settings or member management)" | Also: deleting a project and reading the instance audit log are admin only. Developers may create projects |
| Spec 0003, nav config | Every rail item shows to everyone | A `NavItem` may carry `minRole`. Instance settings and Audit log carry `admin` and are hidden from others |
| Spec 0005, prefix registry | No invitation prefix | `inv`, `InvitationId`, kind "invitation", owner Auth |
| Spec 0005, target model | `auth` has `accounts`, `instance`, `account_sessions`, `sign_in_failures` | Adds `auth.invitations`. `auth.instance.account_id` becomes nullable, FK on delete set null |
| Spec 0006, stage 8 | Authorize checks a caller exists and the surface | Also checks the endpoint's access mark and the caller's role (this spec, *Request pipeline*) |
| Spec 0007, operations | No role in the contract | `x-orvano-role` on every operation with `.RequiresRole()` |
| Spec 0010, *Request pipeline* step 7 of Authorize | "Pass. Roles are not checked here; feature 13 adds that" | The role steps below, then pass |
| Spec 0010, data model | `auth.instance.account_id` not null, FK delete restricted | Nullable, FK on delete set null. `IInstanceClaim.GetAsync` returns the account ID as nullable |
| Spec 0010, *Repair at start* and the organization job | Repair when the claiming account has no member row; the job inserts the member when the organization exists | Repair only when there is a claim with an account and the organization has no member at all; the job inserts the member only when the organization has none. A removed claimant is never added back |
| Spec 0010, session body and claim | `organization` and `role`, `null` until the member exists | Adds `access`: `member`, `pending` (an account waiting for its member row, from `pending_role`) or `none` (signed in with no membership and nothing pending). The claim sets `pending_role = 'admin'` on the claiming account, and the console shows "finishing setup" only for `pending` |
| Spec 0010, `.RequiresSession()` | Internal to the Auth module | Lives in `Orvano.Infrastructure/Api/Access/` next to `.RequiresRole()` |
| Spec 0010, security model | "Any signed in account reaches every `management` endpoint" | Every management endpoint is checked by role |
| Root `AGENTS.md` and `server/AGENTS.md` | No role rule | "Every management endpoint declares exactly one access mark". For `/sync` |
| Root `AGENTS.md`, outbox exceptions | Three named exceptions | Two more: clearing `auth.accounts.pending_role` when `member.added` arrives (it mirrors an event that already exists), and the trim of invitations expired over 30 days (like the session trim of spec 0010, removing dead rows nobody subscribes to). For `/sync` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Infrastructure/Api/Access/` | `ApiRole` (`Viewer`, `Developer`, `Admin`, ordered), `RequiresRoleMetadata`, `.RequiresRole()`, `RequiresSessionMetadata` and `.RequiresSession()` (moved from Auth), `CallerRole` (the `HttpContext` feature), the `x-orvano-role` OpenAPI transformer |
| `server/src/Orvano.Wire/Ids/` | `InvitationId` (`inv`) and its converters |
| `server/src/Orvano.Wire/Events/` | The payloads in *Events* |
| `server/src/Orvano.Contracts/` | `IAccountDirectory` (`GetManyAsync(ids)`, `GetAsync(id)` with `pending_role`, `ListPendingAsync()`), `AccountSummary`; `IOrganizationDirectory` (`GetAsync()`), `OrganizationSummary`; `IInstanceClaim` with a nullable account ID |
| `server/src/Modules/Orvano.Modules.Auth/` | `Invitations/` (create, list, revoke, preview, accept, `Invitation` aggregate, `InvitationTokens`), `Accounts/` gains `AccountDirectory`, the `auth_members` consumer (`member.added`, `member.role_changed`, `member.removed`) and the `auth.delete_account` job, `Setup/` sets `pending_role` on the claim, `Sessions/SessionBodies.cs` adds `access`, `Sessions/AuthStages.cs` (the role steps, `CallerRole` from the membership), the trim job extended, `AuthOptions.Invitations`, new errors, events and metrics, `InitialAuth` regenerated |
| `server/src/Modules/Orvano.Modules.Projects/` | `Members/` (list, update, remove endpoints, the last admin rule on the `Member` aggregate and the organization lock, `OrganizationDirectory`, the `invitation.accepted` consumer and `projects.add_member` job), `Setup/` (the repair rule change), new errors and events |
| `server/src/Orvano.Host/Program.cs` | Maps the Projects member endpoints (Projects gains its first endpoints, so `ProjectsModule.MapProjectsEndpoints`) |
| `server/tests/` | The classes in *Critical test scenarios*; `X-Test-Role` on the test `Identify` stage (default `admin`); access marks on the probe endpoints |
| `console/src/shell/nav.ts`, `rail.tsx`, `nav-drawer.tsx` | `minRole` and the filter |
| `console/src/auth/` | `useRole()` and `hasRole()`; the gate lets `/console/invite/` through with or without a session |
| `console/src/lib/api/` | The member and invitation types; `auth.role_required` invalidates the `["session"]` query |
| `console/src/app/(console)/(instance)/members/` | The real page, its table, dialogs and pending invitations section, replacing the stub |
| `console/src/app/(entry)/invite/` | The invite page |
| `console/tests/` | Route mocks and the Playwright and axe tests |
| `deploy/smoke-test.sh` | Create an invitation and preview it through Caddy |
| `website/src/content/docs/docs/start/members-and-roles.mdx`, `website/samples/typescript/list-members.ts` | The docs page and its sample |

### Data model

Schema `auth` (Auth module, EF Core, `InitialAuth` regenerated per the one baseline rule):

| Table | Columns | Keys and rules |
|---|---|---|
| `auth.invitations` (new) | `id uuid` (`inv`), `email text`, `email_normalized text`, `role text`, `token_hash bytea` (32 bytes), `created_at`, `updated_at`, `expires_at timestamptz`, all not null; `invited_by uuid` null | PK `id`. Unique index on `email_normalized` (the email rule and normal form of spec 0010). Unique index on `token_hash`. Check `role IN ('admin', 'developer', 'viewer')`. FK `invited_by` to `accounts`, on delete set null. Index on `expires_at` for the trim job |
| `auth.instance` (changed) | `account_id uuid` becomes null | FK to `accounts`, on delete set null (was restrict). Every other column and rule unchanged |
| `auth.accounts` (changed) | Adds `pending_role text` null | Check `pending_role IN ('admin', 'developer', 'viewer')`. Set by accept and by the claim, cleared when `member.added` for the account arrives. Partial index on `pending_role IS NOT NULL` for the startup repair |
| `auth.account_sessions`, `auth.sign_in_failures` | Unchanged | Deleting an account still cascades to its sessions |

Schema `projects`: unchanged. `projects.members` keeps its unique (`organization_id`, `account_id`) and its role check.

**Relationships**: one account has many sessions (cascade) and is the inviter of many invitations (set null). One organization has many members. A member points to one account by ID only, across modules. When `member.removed` arrives, Auth deletes the account's invitations, then the account, which deletes its sessions and nulls `auth.instance.account_id` when it was the claimant.

**State transitions**:
- Invitation: `pending` → `accepted` (row deleted, account made) · `pending` → `revoked` (row deleted) · `pending` → `expired` (by time; still listed; a new invite to the same email replaces it; the trim job deletes it after 30 days) · `pending` or `expired` → `pending` again when the same email is invited again (new token and expiry, same ID).
- Member: `added` → role changed any number of times → `removed` (row deleted). The organization always keeps at least one `admin`.
- Account access (the session's `access`): `pending` (has `pending_role`) → `member` (member row exists, `pending_role` cleared) → `none` (member removed) → deleted (by the Auth job, seconds later).

### Tokens and formats

- **Invite token**: 32 bytes from `RandomNumberGenerator`, base64url without padding (43 characters). Stored as `SHA256(raw bytes)` in `token_hash`. Looked up by that hash (the hash of a 256 bit random value needs no fixed time compare).
- **`accept_url`**: `<scheme>://<host>/console/invite/#<token>`, where scheme and host come from the request after `UseForwardedHeaders`, exactly as `OriginRules.Of` reads them. Since spec 0024 they come from `Api:PublicUrl` instead.
- **Preview header**: `Orvano-Invitation-Token: <token>`. Added to the contract's shared headers and never logged.

### Request pipeline

**Identify** (stage 6, spec 0010): after reading the membership in step 6, put `CallerRole(ApiRole)` on `HttpContext.Features` when the membership exists and its role parses. No membership: no `CallerRole`. A role string that does not parse: no `CallerRole` and an `Error` log line naming the member ID (never an exception). The test `Identify` stage sets `CallerRole` from `X-Test-Role` (`viewer`, `developer` or `admin`; default `admin`).

**Authorize** (stage 8, spec 0010): steps 1 to 6 stay. Step 7 is replaced by:

7. The endpoint is `management` and carries `RequiresRoleMetadata(required)`:
   - no `CallerRole`: `403` `auth.forbidden`, detail "This call needs a member of the organization.";
   - `CallerRole` below `required`, or `CallerRole` is `viewer` and `ApiPaths.IsMutating(method)` (today `POST`, `PATCH` and `DELETE`; `RoleCoverageTests` uses the same function, so a later `PUT` is covered by both): `403` `auth.role_required`, count `orvano.auth.role_denied` (tag `required`), log `Information` with the path, the required and the held role.
8. The endpoint is `management` and carries none of `IAllowAnonymous`, `RequiresSessionMetadata` or `RequiresRoleMetadata`: `403` `auth.forbidden`, and log `Error` naming the route (a build that passes `RoleCoverageTests` never reaches this).
9. Pass.

`client` and `server` endpoints (none exist yet) take no role mark: their callers are end users, API keys and agents, whose own features decide their checks.

### Flows

**Invite** (`invitation.create`, admin, `POST /v1/invitations`):
1. Validate `email` (the email rule of spec 0010) and `role` (`admin`, `developer` or `viewer`). Normalize the email.
2. Make a token and read the clock once.
3. In one `AuthDbContext` transaction: take the email lock (`pg_advisory_xact_lock(hashtextextended('orvano.invite:' || $email_normalized, 0))`). When an account with that `email_normalized` exists, `409` `invitation.email_taken` (hint: they are already a member, or their removal is still finishing, so try again in a minute). Load the invitation for that email. Found: set the new token hash, role, `invited_by` (the caller's account), `updated_at` and `expires_at`, and mark `replaced`. Not found: insert a new row. Two creates for one email queue on the lock, so the second replaces the first. Write `invitation.created` and its audit row (target `invitation`, diff `{"after": {"email": ..., "role": ...}}`). Commit.
4. Answer `201`, `Location: /v1/invitations/<id>`, the invitation body plus `token`, `accept_url` and `replaced`. Marked `.WithSecretResponse()`. In a dry run the transaction rolls back and `token` and `accept_url` are `null`.

**Read one invitation** (`invitation.get`, admin, `GET /v1/invitations/{invitation_id}`): the invitation body, or `404` `invitation.not_found`. It is the target of the create answer's `Location`.

**List invitations** (`invitation.list`, admin): ordered by `created_at` then `id`, cursor paginated. `expired` is `expires_at <= now`. `invited_by` is `{ account_id, name }` from a join on `accounts`, or `null`.

**Revoke** (`invitation.revoke`, admin, `DELETE /v1/invitations/{invitation_id}`): delete the row, write `invitation.revoked` (`reason: "admin"`) and its audit row (diff `{"before": {"email": ..., "role": ...}}`), commit, `204`. Not found: `404` `invitation.not_found`.

**Preview** (`invitation.preview`, anonymous `GET /v1/invitation`): read `Orvano-Invitation-Token`. Not 43 base64url characters or no row with its hash: `404` `invitation.invalid`. Expired: `410` `invitation.expired`. Otherwise `200` with `email`, `role`, `organization` (`{ name }` from `IOrganizationDirectory`), `invited_by_name` and `expires_at`. Writes nothing.

**Accept** (`invitation.accept`, anonymous, `.SignsIn()`, `POST /v1/invitation/accept`):
1. The HTTPS guard of spec 0010. Validate `token` (shape), `name` (1 to 100 characters after trimming, no control characters) and `password` (`PasswordRules`).
2. Hash the token and look the row up without a lock: missing `404` `invitation.invalid`, expired `410` `invitation.expired`. This cheap check runs before any password hash.
3. Run the session lookup on the request's cookie, if any.
4. Hash the password under the hash limit (`503` `auth.busy` as in spec 0010).
5. In one `AuthDbContext` transaction: take the email lock for the `email_normalized` found in step 2, then load the row by `token_hash` with `FOR UPDATE`. Gone (or its email changed, which cannot happen): `404` `invitation.invalid`. Expired: `410` `invitation.expired`. An account with its `email_normalized` exists: `409` `invitation.email_taken` (only reachable if the lock was bypassed; kept as a backstop with the unique index). Read the clock once. Insert the account (the invitation's `email` and `email_normalized`, the typed `name`, the hash, `pending_role` set to the invitation's role). Delete the invitation. When step 3 found a valid session, delete it. Insert the new session. Set the caller to the new account. Write `invitation.accepted` and `account.signed_in` (with `sessions_ended`) and their audit rows. Commit.
6. After a real commit: set the cookie, count the metric (`outcome` `accepted`), answer `201` with `Location: /v1/account/session` and the session body (`access: "pending"`, `organization` and `role` `null` until Projects adds the member). Marked `.WithSecretResponse()`. In a dry run the transaction rolls back, the body carries the would be IDs and a `csrf_token` of `null`, and no cookie or metric follows.

**Add the member** (Projects): the consumer `projects_members` (types `invitation.accepted`) enqueues `projects.add_member` with `{ account_id }` and `dedupe_key` `member:<account id>`. The job, in one raw Npgsql transaction through `ChangeCommitter`: read the account through `IAccountDirectory`; no such account, or no `pending_role`, means there is nothing to add (removed, or already added): finish. When the account already has a member row, finish. Read the one organization; none (impossible after a claim) throws a retryable error. Build the member with `Member.Create` and the account's `pending_role`, insert it, write `member.added` and its audit row (actor `system`). Commit. Failures retry per spec 0008. The role always comes from Auth's `pending_role`, never from the event, so a replayed event or a retried dead job cannot add someone who was removed.

**Clear the pending role** (Auth): the consumer `auth_members` (types `member.added`, `member.role_changed`, `member.removed`) handles `member.added` by setting `pending_role = null` for that account in its own transaction (no event: it is bookkeeping that mirrors `member.added`, like the session touch). The claim's account is covered too, since the claim now sets `pending_role = 'admin'`.

**Backstop** (Projects): the consumer `projects_members` also takes `account.deleted` and deletes any member row for that account, writing `member.removed` and its audit row. This closes the one ordering a retried job could still hit (added between the removal and the account deletion).

**List members** (`member.list`, viewer, `GET /v1/members`): read a page of `projects.members` ordered by `created_at` then `id`, then call `IAccountDirectory.GetManyAsync` once for that page's account IDs. A member whose account is missing (only possible inside a removal) is listed with `email`, `name` and `last_seen_at` `null`. An account that accepted but is still `pending` appears in neither the members nor the invitations list; this is intended, since it shows up as a member within seconds (or after the startup repair).

**Change role** (`member.update`, admin, `PATCH /v1/members/{member_id}`): in one `ProjectsDbContext` transaction: `SELECT ... FROM projects.organizations WHERE id = $1 FOR UPDATE`; load the member (missing: `404` `member.not_found`); same role: answer `200`, write nothing; leaving admin while it is the only admin: `409` `member.last_admin`; else set the role and `updated_at`, write `member.role_changed` and its audit row (diff `{"before": {"role": ...}, "after": {"role": ...}}`), commit, `200` with the member body. When `from` is `admin`, the Auth consumer `auth_members` deletes every invitation whose `invited_by` is that account, writing `invitation.revoked` (`reason: "inviter_demoted"`) and an audit row for each, in one transaction.

**Remove** (`member.remove`, admin, `DELETE /v1/members/{member_id}`): the same lock; missing `404` `member.not_found`; the only admin `409` `member.last_admin`; else delete the row, write `member.removed` and its audit row (diff `{"before": {"account_id": ..., "role": ...}}`), commit, `204`.

**Delete the account** (Auth): the consumer `auth_members` (types `member.removed`) enqueues `auth.delete_account` with `dedupe_key` `account-delete:<account id>`. The job, in one `AuthDbContext` transaction: no account with that ID: finish. Delete every invitation whose `invited_by` is that account, writing `invitation.revoked` (`reason: "inviter_removed"`) and an audit row for each. Count its sessions, delete the account (sessions cascade, FKs set `invited_by` and `auth.instance.account_id` to null), delete its `sign_in_failures` row, write `account.deleted` (`account_id`, `sessions_ended`) and its audit row (actor `system`, target `account`, diff `{"before": {"email": ..., "name": ...}}`). Commit.

**Repair at start** (Projects, changed from spec 0010): when `IInstanceClaim.GetAsync` returns a claim whose account ID is not null, and the organization does not exist or has no member, enqueue `projects.setup_organization` as before. The job inserts the claimant's member only when the organization has no member. Then, for every account from `IAccountDirectory.ListPendingAsync()` (accounts with a `pending_role`) that has no member row, enqueue `projects.add_member` with `dedupe_key` `member:<account id>`, so a dead member job is redone by restarting `orvano`, exactly as the claim's is.

**Trim** (Auth, the existing daily `auth.sessions.trim` job): also `DELETE FROM auth.invitations WHERE expires_at < now - 30 days`. Like the session trim, it removes dead rows and writes no event.

### Console

- **Role helpers**: `useRole()` reads `role` from the session query; `hasRole(role, minimum)` compares on the ladder. Both live in `console/src/auth/`.
- **Rail**: `NavItem` gains an optional `minRole`. `instanceSettingsItem` and `auditLogItem` set `admin`. The rail and the drawer filter by `hasRole`. A non admin who opens such a page by URL sees the page's own `403` problem from the API, shown as an alert with its hint.
- **Members page** (`/console/members/`, the stub replaced), with `PageHeader` "Members":
  - Admin only: a primary "Invite member" button in the header.
  - Member table (the dense table of the design system): Name (with a "You" badge for the signed in account), Email, Role (admin: a `Select` per row; others: a `Badge`), Joined (date), Last active (relative time, or "Never"), and for admins a "Remove" button per row. Paging with "Load more" from `next_cursor`. Loading: skeleton rows with `aria-busy`. Error: an alert with the problem's hint and a retry button.
  - Role change: for another member, the change is sent at once and the row updates; for yourself, a confirm dialog first ("You will lose access to …" when stepping down). `409` `member.last_admin` resets the picker and shows the problem as an alert.
  - Remove: a confirm dialog naming the person: "They lose access at once and their account is deleted. Inviting them again makes a new account." For yourself: "You will be signed out and lose access." On success for yourself, clear the session query so the gate leads to sign in.
  - Pending invitations (admin only, below the table): Email, Role, Invited by (or "A removed member"), Expires (date, or an "Expired" badge), and per row "Copy new link" (sends the invite again for that email and role, then shows the link dialog) and "Revoke" (a confirm dialog). An empty state when there are none.
  - Invite dialog: email and role (default `developer`, with a one line description of each role under the picker), React Hook Form with a Zod schema mirroring the server rules, field errors from `ApiProblem.errors`. On success the same dialog shows the link in a read only field with a "Copy link" button (announces "Copied" through an `aria-live` region), the expiry date, and the warning "This link is shown once. Anyone who has it can join as <role> until it is used or expires." A `replaced` answer adds "The earlier link for this email no longer works."
- **Invite page** (`/console/invite/`, in the `(entry)` group with its centered card):
  - On load, read the token from `location.hash` and keep it in `sessionStorage` (key `orvano.invite`), then remove the hash with `history.replaceState`. With no hash, use the stored token, so a reload before joining still works. Clear the stored token after a successful accept, an invalid or expired answer, or leaving the page by its own links. No token anywhere: the invalid message.
  - Query `GET /v1/invitation` with the header. Show "Join <organization> on Orvano", "<inviter> invited you as <role>" (or "You were invited as <role>"), and the email (read only).
  - Form: your name (`name`), password and confirm password (`new-password`, the 12 character rule as help text). One primary button "Join".
  - `404` `invitation.invalid` (from the preview or the accept), and `409` `idempotency.response_unavailable` from the accept: "This invite link isn't valid. It may have been used or revoked. Ask an admin for a new link. If you already joined, sign in." with a link to sign in (a lost accept answer ends here, since the anonymous replay is withheld by spec 0006). `410` `invitation.expired`: "This invite link has expired. Ask an admin for a new link." A `409` `invitation.email_taken`: "An account with this email already exists. Sign in instead." with a link to sign in.
  - Signed in already: a note "You're signed in as <email>. Joining signs that account out in this browser."
  - Success: set the session query from the answer; the gate shows "finishing setup" until the role appears, then goes to the Projects page.
  - Not a secure context: the HTTPS message of spec 0010 instead of the form.
- **Session gate**: `/console/invite/` is reachable signed out and signed in, and never redirects away by itself. The "finishing setup" state of spec 0010 now shows only for `access: "pending"`. For `access: "none"` the gate shows a "You no longer have access to this instance" card with the account's email, a "Sign out" button and a line to ask an admin to invite you again.
- **Role changes while open**: `apiFetch` invalidates `["session"]` on `403` `auth.role_required` and `auth.forbidden`, so the rail and controls follow the new role.

### API surface

All under `/v1`, all tagged `management` (console only, in no SDK).

| Endpoint (operation) | Method | Key inputs | Key outputs | Access | Key errors |
|---|---|---|---|---|---|
| `/members` (`member.list`) | GET | `limit`, `cursor` | `data: [member]`, `next_cursor` | viewer | `401`, `403` |
| `/members/{member_id}` (`member.update`) | PATCH | `role: string` (req) | `200` member | admin, CSRF | `404` `member.not_found`, `409` `member.last_admin`, `400`, `403` `auth.role_required` |
| `/members/{member_id}` (`member.remove`) | DELETE | none | `204` | admin, CSRF | `404` `member.not_found`, `409` `member.last_admin`, `403` |
| `/invitations` (`invitation.create`) | POST | `email: string` (req), `role: string` (req) | `201`, `Location`, invitation, `token`, `accept_url`, `replaced` | admin, CSRF | `409` `invitation.email_taken`, `400`, `403` |
| `/invitations/{invitation_id}` (`invitation.get`) | GET | none | invitation | admin | `404` `invitation.not_found`, `403` |
| `/invitations` (`invitation.list`) | GET | `limit`, `cursor` | `data: [invitation]`, `next_cursor` | admin | `403` |
| `/invitations/{invitation_id}` (`invitation.revoke`) | DELETE | none | `204` | admin, CSRF | `404` `invitation.not_found`, `403` |
| `/invitation` (`invitation.preview`) | GET | header `Orvano-Invitation-Token` (req) | `email`, `role`, `organization`, `invited_by_name`, `expires_at` | anonymous | `404` `invitation.invalid`, `410` `invitation.expired` |
| `/invitation/accept` (`invitation.accept`) | POST | `token: SecretValue` (req), `name: string` (req), `password: SecretValue` (req) | `201`, `Location`, session body, cookie | anonymous, `.SignsIn()`, HTTPS, Origin check | `404` `invitation.invalid`, `410` `invitation.expired`, `409` `invitation.email_taken`, `400`, `400` `auth.https_required`, `503` `auth.busy` |

Access marks on the existing endpoints: `setup.get_status`, `setup.claim`, `account.create_session` and the three contract endpoints are anonymous; `account.get_session`, `account.delete_session`, `account.delete_sessions` and `account.update` are `.RequiresSession()`.

**Session body** (spec 0010) gains `access`: `member` when the membership exists, `pending` when the account has a `pending_role`, else `none`.

**Member body**: `id`, `account_id`, `email` (or `null`), `name` (or `null`), `role`, `created_at`, `updated_at`, `last_seen_at` (or `null`).

**Invitation body**: `id`, `email`, `role`, `invited_by` (`{ account_id, name }` or `null`), `created_at`, `updated_at`, `expires_at`, `expired`.

**Errors** (each an `ErrorDefinition` with a description, registered with `AddErrors` by the owning module):

| Code | Status | Owner | Title | When |
|---|---|---|---|---|
| `auth.role_required` | 403 | Auth | Your role can't do this | The caller's role is below the endpoint's. Hint: ask an admin to change your role on the Members page |
| `member.not_found` | 404 | Projects | Member not found | No member with that ID |
| `member.last_admin` | 409 | Projects | The last admin can't be removed | The change would leave no admin. Hint: make someone else an admin first |
| `invitation.not_found` | 404 | Auth | Invitation not found | Revoking an ID that does not exist |
| `invitation.invalid` | 404 | Auth | Invite link not valid | The token matches no invitation (used, revoked, replaced or made up). Hint: ask an admin for a new link |
| `invitation.expired` | 410 | Auth | Invite link expired | The invitation's `expires_at` has passed. Hint: ask an admin for a new link |
| `invitation.email_taken` | 409 | Auth | Already a member | An account with this email exists. Hint: they can sign in; if they were just removed, try again in a minute |

### Events

Payloads in `Orvano.Wire/Events/`. As in spec 0010, no payload carries an email, a password or a token.

| Type | Module | Payload |
|---|---|---|
| `invitation.created` | Auth | `invitation_id`, `role`, `replaced` |
| `invitation.revoked` | Auth | `invitation_id`, `reason` (`admin`, `inviter_removed`, `inviter_demoted`) |
| `invitation.accepted` | Auth | `invitation_id`, `account_id`, `role` |
| `account.deleted` | Auth | `account_id`, `sessions_ended` |
| `member.role_changed` | Projects | `member_id`, `organization_id`, `account_id`, `from`, `to` |
| `member.removed` | Projects | `member_id`, `organization_id`, `account_id`, `role` |

`member.added` and `account.signed_in` are reused from spec 0010. Audit actions use the same strings. Targets: `invitation` with the `inv_` ID, `member` with the `mem_` ID, `account` with the `acc_` ID. Audit diffs may hold an email (the audit log is admin only); events never do. Every row these flows write carries the organization's ID (see *Calls made here*).

### Value sourcing

| Action | Value produced or displayed | Source |
|---|---|---|
| Every role marked call | The caller's role | `IMembershipDirectory.FindByAccountAsync`, read by `Identify` on every request |
| Every role marked call | The endpoint's required role | `RequiresRoleMetadata` on the endpoint |
| Invite | `invited_by` | The caller's account ID from the tenant context |
| Invite | `expires_at` | The clock read once plus `Auth:Invitations:Lifetime` |
| Invite | `token`, `token_hash` | `RandomNumberGenerator`; SHA-256 of its bytes |
| Invite | `accept_url` | Request scheme and `Host` after `UseForwardedHeaders`, plus `/console/invite/#` and the token |
| Invite | `replaced` | Whether a row for the `email_normalized` existed |
| Invite list | `expired` | `expires_at <= now` at read time |
| Invite list | `invited_by.name` | Join on `auth.accounts` |
| Preview | `organization.name` | `IOrganizationDirectory.GetAsync` (Projects) |
| Preview | `invited_by_name` | Join on `auth.accounts`, `null` when the inviter was removed |
| Accept | The account's `email` | The invitation row, never the request |
| Accept | The member's role | The invitation's `role`, stored as `auth.accounts.pending_role` and read by the member job through `IAccountDirectory` |
| Session read | `access` | The membership (`member`), else `auth.accounts.pending_role` (`pending`), else `none` |
| Auth events and audit rows | `organization_id` | The tenant context in request handlers; `IOrganizationDirectory` in accept and the Auth jobs |
| Startup repair | Accounts waiting for a member | `IAccountDirectory.ListPendingAsync()` (accounts with a `pending_role`) |
| Accept | Which organization | The one organization (spec 0005: one per instance) |
| Members list | `email`, `name`, `last_seen_at` | `IAccountDirectory.GetManyAsync` (Auth): `accounts` and `max(account_sessions.last_seen_at)` |
| Console | "You" badge | The session's `account.id` equals the member's `account_id` |
| Console | Which controls show | `role` on the session body |
| Last admin guard | The admin count | `count(*)` of `projects.members` with `role = 'admin'` under the organization row lock |
| Account deletion | Which account | `account_id` on `member.removed` |

### Key invariants

- Once the organization exists, it always has at least one `admin` member. The organization row lock serializes every change that could break this.
- An account holds at most one membership (spec 0010).
- At most one invitation exists per normalized email (the unique index), and none for an email that has an account (checked under the email lock in both invite and accept).
- No member row outlives its account, and a member is only ever added for an account holding a `pending_role`.
- A removed or demoted admin leaves no live invitation behind.
- A raw invite token is never stored, logged or sent anywhere but the create answer; only its SHA-256 is kept.
- Every management endpoint carries exactly one access mark.
- A viewer never passes the role check on `POST`, `PATCH` or `DELETE`.
- No role is cached anywhere: the role in force is the membership row at the time of the request.
- Accepting an invitation is all or nothing: account, session, deleted invitation and events commit together.

### Security model

**The role matrix** (the standard every later feature follows when it marks an endpoint):

| Action | Lowest role |
|---|---|
| Read anything in the organization or a project (members list, schema, rows in the console, logs, deployments, settings that hold no secret) | viewer |
| Create or change anything inside a project (tables, rows, buckets, files, functions, deployments, webhooks, email, API keys, platforms), and create a project | developer |
| Instance settings (SMTP, domains, GitHub App, backups, updates), members, invitations, deleting a project, reading the instance audit log | admin |
| Own account (session read, sign out, change name or password) | any signed in account (`.RequiresSession()`) |

- **Who can do what here**: any member reads the members list. Only admins invite, list and revoke invitations, change roles and remove members. Anyone holding a valid invite link may preview it and accept it once.
- **Attacks covered**: privilege by hidden UI (the server checks every endpoint, and a convention test stops an unmarked endpoint), a viewer slipping through a mislabeled endpoint (the floor on unsafe methods), stale roles (read per request), locking everyone out (the last admin guard and its lock), a removed member keeping access (the membership is gone at once, the account and sessions follow), invite link leaks through logs (the token is in the fragment and a header, never a query string, and never logged), token theft from the database (only hashes), token guessing (256 bits plus the IP rate limit of 120 a minute), double accept (the row lock), login CSRF on accept (the `Origin` check of `.SignsIn()`), session fixation (a new session every accept, the old one ended).
- **Accepted risks**: anyone who gets the link before it is used can join with its role, so the console says so next to the link, the link lasts 7 days, and the admin can revoke it. An admin invite link is as strong as an admin password while it lives. A removed member's account lingers for the seconds until the Auth job runs, and in that window it can reach only its own account endpoints (it can still sign in or change its password, but reach nothing else). `accept_url` takes its host from the request; a session caller's `Host` is already tied to the browser's `Origin` by the `Authorize` stage, and a session cannot exist over plain HTTP off loopback (the cookie is `Secure`), so the link is right for every caller that exists in v1 so far. Feature 102 brings a canonical public URL for emails (spec 0017 moved it from feature 19). If that job dies, the account stays (reachable only to itself) until the dead job is retried (spec 0008), and the email cannot be invited again until then. The injected script risk of spec 0010 is unchanged.
- **Compliance**: emails and names are personal data. Removing a member deletes the account, its name and email from `auth`; the audit log keeps the email in diffs as the record of who had access. No regulated data.

### Configuration required

| Setting | Default | Rule |
|---|---|---|
| `Auth:Invitations:Lifetime` | `7.00:00:00` | 1 hour to 30 days. Checked at startup (`ValidateOnStart`) |

No new Compose or `.env` setting.

### Observability

Logs: an invitation created, replaced, revoked or accepted (`Information`, invitation ID, role, no email); a role denial (`Information`, path, required and held role); a member's role changed or removed (`Information`, member ID); an account deleted after removal (`Information`, account ID); a management endpoint with no access mark (`Error`, route). No line carries an email or a token.

Metrics on the `Orvano.Auth` meter: `orvano.auth.invitations` (counter, tag `outcome`: `created`, `replaced`, `revoked`, `accepted`, `invalid`, `expired`) and `orvano.auth.role_denied` (counter, tag `required`).

### Docs site

`website/src/content/docs/docs/start/members-and-roles.mdx`: the three roles and the role matrix in plain words; inviting someone and sharing the link; what the person sees; changing roles; removing someone (and that it deletes their account); the last admin rule; what to do when a link expired. Sample `website/samples/typescript/list-members.ts`: a typed `fetch` of `GET /v1/members` with `credentials: "same-origin"` and the response types, checked by the samples build.

### Critical test scenarios

- `RoleCoverageTests` (architecture style, over the built endpoint list): every management endpoint has exactly one mark; no viewer mark on an unsafe method; `x-orvano-role` matches the mark in the exported contract. Verifies **AC-1**, **AC-18**.
- `AuthorizeRoleTests` (with `X-Test-Role` and real sessions): below the role gives `auth.role_required` with the detail and hint; no membership gives `auth.forbidden`; a role changed between two requests of one session applies to the second. Verifies **AC-2**.
- `RoleMatrixTests`: every management operation in the contract, called as admin, developer and viewer with a valid body or a minimal one; asserts only on the access outcome (`403` `auth.role_required` or not). Verifies **AC-3**.
- `InvitationTests`: create, read one, the `email_taken` case, the replace case (old link dead, `replaced: true`, same ID), two concurrent first creates for one email (one row), an invite racing an accept for the same email (no invitation left for an account), list with an expired row, revoke and the dead link, the not found ID, the dry run with `null` token. Verifies **AC-4**, **AC-5**, **AC-13**.
- `InvitationAcceptTests` (with `PipelineTestHost`): preview fields; invalid, expired and used tokens; accept end to end to a session that goes from `access: "pending"` to `member` with the organization and the invited role, and `pending_role` cleared; the event delivered twice and the job run twice make one member; a job made dead is redone by a new host's startup; a job retried after the member was removed adds nothing; two concurrent accepts give one `201`; an old session in the browser is ended; the HTTPS guard and a foreign `Origin`; the dry run makes nothing. Verifies **AC-6**, **AC-7**, **AC-13**.
- `MemberAdminTests`: list order, paging and fields; role change with event and audit; the no op change; not found; the last admin by demotion and by removal; self demotion and self removal while another admin exists; two concurrent demotions of the last two admins give exactly one success. Verifies **AC-8**, **AC-9**, **AC-11**.
- `MemberRemovalTests` (with `PipelineTestHost`): a removed member's next request is `403` `auth.forbidden` and its session shows `access: "none"`; the Auth job deletes the account, sessions and the invitations it created once even when run twice; demoting an admin revokes their invitations; a member row added for a deleted account is removed by the backstop; an unparseable role in a member row gives `403` and an `Error` line; the email can be invited again; removing the claimant nulls `auth.instance.account_id`, a claim is still refused, and a new host's startup does not add them back. Verifies **AC-10**, **AC-12**.
- `SecretLeakTests` (extended): create, replace, preview, accept and revoke with `Debug` logs captured; search logs, events, audit rows, `core.idempotency_keys` and every response but the create for the token. Verifies **AC-14**.
- `AuthObservabilityTests` (extended): the trim job deletes invitations expired over 30 days and keeps the rest; the two new instruments are seen. Verifies **AC-15**, **AC-18**.
- Console Playwright (`console/tests/members.spec.ts`, `invite.spec.ts`, with route mocks): admin view with invite, copy, role change, the last admin alert, remove and revoke; developer and viewer views without admin controls; the rail per role; the `403` refresh; the "no access" card; the invite page states (valid, invalid, expired, email taken, a lost accept answer, signed in, insecure), a reload keeping the token, and the success path; axe on the page, every dialog and the invite page; keyboard only runs of the invite and accept forms. Verifies **AC-16**, **AC-17**.
- `deploy/smoke-test.sh`: after the claim, create an invitation and preview it through Caddy over HTTPS. The docs build and its sample check. A read of the amended documents. Verifies **AC-18**, **AC-19**.

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 14. Projects & platforms | Mark project endpoints by the role matrix (create: developer; delete: admin). The project Settings page shows the organization's members read only with a link to Members |
| 15. API keys | Creating and revoking keys needs developer. Keys are `server` callers and take no role mark |
| 16. Audit log | Reading it needs admin. Reads the new actions and targets |
| 102. Console account emails (was 19, moved by spec 0017) | Emails the invite link. Needs a canonical public URL setting for the link (no request `Host` to trust in a job); `accept_url` then uses it too. Done in spec 0024 |
| 36. CLI core | A CLI login is a member credential and must set `CallerRole` from the membership in its own `Identify` branch. Done in spec 0031 |
| 38. Agent tokens, 74. OAuth for agents | A token acts with at most its issuing human's role, read fresh like a session |
| 75. Approval queue | Decides the lowest role that may approve; the matrix suggests developer for project changes and admin for instance changes |
| 99. Security review | Reviews the role matrix and the invite link risk |

## Build plan

Tracer Bullet: the first slice proves one role checked endpoint end to end (marks, the role check, the contract, a real page); the next slices thicken invites, admin changes, the console and the hardening.

1. The thread: `Orvano.Infrastructure/Api/Access/` (`ApiRole`, `.RequiresRole()`, `.RequiresSession()` moved, `CallerRole`); `CallerRole` set in `Identify` and from `X-Test-Role` in the test stage; the role steps 7 and 8 in `Authorize` and the `auth.role_required` error; access marks on every existing endpoint and probe; `RoleCoverageTests`; the `x-orvano-role` transformer; `IAccountDirectory` in Auth; Projects' first endpoint `member.list` with `ProjectsModule.MapProjectsEndpoints`; the console Members table read only from the API; contract regenerated and its case, satisfies **AC-1**, **AC-2**, **AC-8**
2. Invitations: `InvitationId` (`inv`); `auth.invitations`, `auth.accounts.pending_role` and the `auth.instance` FK change in a regenerated `InitialAuth`; `IInstanceClaim` with a nullable account; `IOrganizationDirectory`; the email lock; create, read, list, revoke, preview and accept with their errors, events, audit rows, dry runs and secret responses; `access` on the session body and `pending_role` on the claim; the `projects_members` consumer and `projects.add_member` job reading `pending_role`; the `auth_members` consumer clearing it; the startup repair for pending accounts; `Auth:Invitations:Lifetime`, satisfies **AC-4**, **AC-5**, **AC-6**, **AC-7**, **AC-13**, **AC-14**
3. Role changes and removal: `member.update` and `member.remove` with the organization lock and the last admin rule on the aggregate; `member.role_changed` and `member.removed`; `auth_members` handling removal (the `auth.delete_account` job with `account.deleted`) and demotion (revoking invitations); the `account.deleted` backstop in Projects; the claim repair change, satisfies **AC-9**, **AC-10**, **AC-11**, **AC-12**
4. Console: `useRole`, `hasRole` and `minRole` in the rail; the admin controls, invite and link dialogs, role picker, remove and revoke dialogs, pending invitations; the `403` session refresh; the invite page with its stored token and lost answer message; the gate's `pending` and `none` states; Playwright and axe, satisfies **AC-16**, **AC-17**
5. Hardening, docs and close: `RoleMatrixTests`; the leak tests; the trim of old invitations; the two instruments; the smoke test step; the docs page and sample; the amendments, satisfies **AC-3**, **AC-14**, **AC-15**, **AC-18**, **AC-19**

## Consequences

**Positive**:
- Every console endpoint, now and later, states who may call it, and a test stops one that forgets. Agents and the CLI read the same rule from `x-orvano-role`.
- Nobody ever handles another person's password; the invite link works unchanged when email arrives in feature 19.
- A role change or removal takes effect on the next request, with no session to hunt down.
- The instance can never lose its last admin through the API.

**Negative / tradeoffs**:
- An invite link is a bearer secret for up to 7 days; whoever holds it first joins.
- Removing someone deletes their account; there is no "suspend". Bringing them back is a new invite and a new account (their old audit rows keep the old account ID).
- Three consumers and two jobs cross the module line (accept to member, member added to clearing `pending_role`, removal and demotion to Auth, account deletion back to Projects). Each is idempotent and repaired at startup or by a backstop, but the flow takes reading across two modules to follow.
- Cross module hops through the event pipeline leave short windows: a new member waits about a second for access, and a removed account lingers for a moment with access only to itself.
- Every endpoint author must pick a role; the matrix makes the choice quick but it is one more mark per endpoint.
- Each list of members makes one extra query into Auth per page.

**Neutral**:
- `auth.instance.account_id` may now be `null`; code that read it as the admin must not assume it (only the startup repair did).
- Projects gains its first endpoints, so the module now has a `Map…Endpoints` entry point.
- `InitialAuth` is regenerated; dev and test databases are recreated (the one baseline rule).

## Follow-up

- [ ] For `/sync`: add the two new outbox exceptions (clearing `pending_role`, the invitation trim) to the root `AGENTS.md` rule. Add to `server/AGENTS.md` the `Access/` folder, the rule that every management endpoint carries exactly one access mark, the role matrix, `X-Test-Role`, the Auth `Invitations/` folder and the Projects member endpoints; add to `console/AGENTS.md` `useRole`, `hasRole` and `minRole`; add the access mark rule to the root `AGENTS.md` rules.
- [ ] For feature 99: add to the threat model the invite link as a bearer secret and the window between removal and account deletion.
