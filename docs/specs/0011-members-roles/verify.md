# Verify: Members and roles · spec 0011 · updated 2026-12-01 · verified 2026-12-01
_Steps derived from spec 0011 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

## UI / manual
- [x] Start the AppHost, claim a fresh instance, open `/console/members/` → you are listed as Admin with a "You" badge, "Invite member" shows, the rail holds Projects, Members, Audit log, Instance settings → AC-8, AC-16
- [x] Invite `grace@…` as Developer → the dialog shows the link once with "Copy link" (announces "Copied"), the expiry and the "shown once" warning; the invitation appears under Pending invitations → AC-4, AC-16
- [x] Invite the same email again with "Copy new link" → a new link and "The earlier link for this email no longer works"; the old link's page says the link isn't valid → AC-4, AC-17
- [x] Open the link in a private window → `/console/invite/` shows "Join <org> on Orvano", the inviter, the role and the email; the token leaves the address bar; a reload keeps it working → AC-6, AC-17
- [x] Join with a name and a 12+ character password → "Finishing setup", then the Projects page; the rail shows only Projects and Members → AC-7, AC-16, AC-17
- [x] As that developer, open `/console/members/` → table read only, no invite button, no pickers, no Remove, no invitations section; `/console/audit-log/` by URL shows nothing admin only → AC-16, AC-2
- [x] As the admin, change the developer to Viewer → the change is sent at once; the viewer's next request reads the new role (rail and controls follow after a `403`) → AC-9, AC-2, AC-16
- [x] As the only admin, pick Viewer for yourself → confirm dialog, then the "only admin" alert and the picker stays Admin → AC-11, AC-16
- [x] Remove the viewer → confirm dialog naming them; in their browser the next action shows "You no longer have access to this instance" with Sign out → AC-10, AC-16
- [x] Open an expired link (set `expires_at` in the past) → "This invite link has expired. Ask an admin for a new link." → AC-17
- [x] Open the invite page over plain HTTP on another host name → the HTTPS message, no form → AC-17
- [x] Run axe and a keyboard only pass on the Members page, each dialog and the invite page → no violations, every action reachable → AC-16, AC-17

## Commands
- [x] `dotnet test --solution Orvano.slnx` → `RoleCoverageTests`, `AuthorizeRoleTests`, `MemberListTests`, `RoleMatrixTests`, `InvitationTests`, `InvitationAcceptTests`, `MemberAdminTests`, `MemberRemovalTests`, `SecretLeakTests` and the trim test in `OrganizationSetupTests` pass → AC-1 to AC-15
- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` → "The contract is current"; `contract/openapi.json` holds the nine operations with `x-orvano-role` on the seven role marked ones, `errors.yaml` the seven codes, `events.yaml` the six events → AC-1, AC-18
- [x] `pnpm --filter @orvano/console build && pnpm --filter @orvano/console test:e2e` → `members.spec.ts` and `invite.spec.ts` pass → AC-16, AC-17
- [x] `pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` and `pnpm --filter @orvano/website typecheck` → the Members and roles page builds and `list-members.ts` compiles → AC-18
- [x] `deploy/smoke-test.sh` → "POST /v1/invitations -> 201 with a link on this origin, and GET /v1/invitation reads it back" → AC-18
- [x] Remove a member with a running stack, wait a few seconds, then `SELECT count(*) FROM auth.accounts WHERE email_normalized = '<their email>'` → 0, and `auth.invitations` holds none of theirs → AC-10
- [x] Remove the claimant (with a second admin), restart `orvano` → `auth.instance.account_id` is null, `POST /v1/setup/claim` answers `409`, and no member row comes back for the claimant → AC-12
- [x] Read the amended documents (design spec, specs 0003, 0005, 0006, 0007, 0010) → each has a dated note pointing to spec 0011 → AC-19

## Value sourcing
- [x] Caller's role: change `projects.members.role` in SQL between two requests of one session → the second request uses the new role → Value sourcing "The caller's role"
- [x] Endpoint's required role: an endpoint's `x-orvano-role` matches its `.RequiresRole()` (`RoleCoverageTests`) → "The endpoint's required role"
- [x] `invited_by`: invite as admin A, then as admin B for the same email → `invited_by` is B; remove B → `invited_by` becomes null and the list shows "A removed member" → "Invite: invited_by"
- [ ] `expires_at`: set `Auth__Invitations__Lifetime=01:00:00` → a new invitation expires one hour after `created_at`; `00:30:00` stops startup naming the setting → "Invite: expires_at"
- [x] `token`, `token_hash`: `token_hash` equals SHA-256 of the decoded token; the token appears in no log or row → "Invite: token, token_hash"
- [ ] `accept_url`: call through Caddy on another host name → the link uses that scheme and host → "Invite: accept_url"
- [x] `replaced`: first invite `false`, second for the same email in another case `true` → "Invite: replaced"
- [x] `expired`: move `expires_at` to one second ago → the list shows `expired: true` without any write → "Invite list: expired"
- [x] `invited_by.name` and `invited_by_name`: rename the inviter with `PATCH /v1/account` → the list and preview show the new name → "Invite list" and "Preview"
- [x] `organization.name` in the preview: matches `projects.organizations.name` → "Preview: organization.name"
- [x] Accepted account's email: the account takes the invitation's email as the admin typed it, whatever the request sends → "Accept: the account's email"
- [ ] Member's role: invite as viewer, change `auth.accounts.pending_role` to `developer` before the job runs → the member is a developer → "Accept: the member's role"
- [x] Session `access`: `pending` right after accept, `member` after the job, `none` after removal → "Session read: access"
- [x] `organization_id` on Auth rows: every `invitation.*` and `account.deleted` row in `core.audit_events` carries the organization's ID → "Auth events and audit rows: organization_id"
- [x] Startup repair: kill the member job (`state = 'dead'`), restart → a new `projects.add_member` job is queued for that account only → "Startup repair"
- [x] Members list `email`, `name`, `last_seen_at`: sign in on two devices → `last_seen_at` is the newer of the two sessions → "Members list"
- [x] "You" badge and visible controls follow `account.id` and `role` from the session → "Console"
- [x] Last admin count: two admins demote each other at once → exactly one succeeds → "Last admin guard"
- [x] Account deletion target: the deleted account is the `account_id` on `member.removed` and no other → "Account deletion"

## Acceptance-criteria coverage
- AC-1 · coverage test, contract command · AC-2 · role change step, AuthorizeRoleTests · AC-3 · RoleMatrixTests · AC-4 · invite and re-invite steps · AC-5 · list, revoke, InvitationTests · AC-6 · invite page step · AC-7 · join step, InvitationAcceptTests · AC-8 · first UI step · AC-9 · role change step · AC-10 · removal steps · AC-11 · last admin steps · AC-12 · claimant removal command · AC-13 · dry run tests · AC-14 · SecretLeakTests, token sourcing · AC-15 · trim test · AC-16 · console steps · AC-17 · invite page steps · AC-18 · contract, docs and smoke commands · AC-19 · amendments read
