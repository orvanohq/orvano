# 0024. Console account emails: emailed invite links, console password reset by email, and one canonical public URL

**Date**: 2026-12-06
**Status**: Accepted

> Amended 2026-12-31 by [spec 0105](../0105-console-address/index.md): with a console address set, `PublicUrl.Console` builds every emailed link from `Api:ConsoleUrl` instead of `Api:PublicUrl`. The unsubscribe link keeps the API address.

## Summary

This spec adds the emails that the people who run an instance need. An invitation can now email its link to the invitee (a checkbox, on by default when SMTP is set up), and the link can still be copied as before. A console account that forgot its password asks for a reset link from the sign in page, gets it by email, and is signed in once it chooses a new password. Every link points at one canonical public URL that the self hoster sets once (`ORVANO_PUBLIC_URL`, which Compose fills from the domain), never at the host a request happened to use. For building, this means one required setting, one new `auth` table and column, one new `email` table with its own send job, three new endpoints, two new console screens, and changes to the Members page, the sign in page and Instance settings.

## Requirements

**User stories**:
- As an admin, I want an invitation to email its link to the person I invite, so that I do not have to find another channel to send it.
- As an admin, I want to see whether an invite email was sent or why it failed, and still copy the link, so that a broken mail setup never blocks a teammate.
- As a console account who forgot my password, I want a reset link by email from the sign in page, so that I do not need shell access to the server.
- As a self hoster, I want every emailed and copied link to use the address I set, so that a link never points at an internal host name or a spoofed `Host` header.
- As an admin, I want to see which account emails went out and which failed, so that I can answer "I never got the email".

**Acceptance criteria** (the contract, each criterion is IDed and independently checkable):

- **AC-1**: `Api:PublicUrl` (Compose `ORVANO_PUBLIC_URL`, defaulting to `https://${ORVANO_DOMAIN}`) is required and checked at startup: an absolute `https` URL, or `http` only for a loopback host (`localhost`, a `*.localhost` name or a loopback address: `127.0.0.0/8`, `::1` or its IPv4 mapped form; 2026-12-31); no user info, no query, no fragment, and no path other than `/`. A missing or bad value stops startup with a message naming `Api:PublicUrl` (and its Compose variable `ORVANO_PUBLIC_URL`) and the rule it broke. The value is used normalized: lowercase scheme and host (punycode), default port removed, no trailing slash. The host commands (`contract export`, `account list`, `account reset-password`) do not need it: the `PublicUrl` service reads `IOptions<ApiOptions>` only when a link is built, never in its constructor or while endpoints are mapped.
- **AC-2**: `POST /v1/invitations` answers `accept_url` as `<Api:PublicUrl>/console/invite/#<token>` whatever the request's `Host` or `X-Forwarded-Host`; no code path builds a console link from the request any more.
- **AC-3**: `POST /v1/invitations` takes an optional `send_email` (boolean, default `true`). When it is `true` and SMTP settings exist, the invitation's transaction also queues one invite email through `IAccountEmails.QueueAsync`, stores its ID in `auth.invitations.email_id`, and the `201` answer carries `email_delivery: { id, status: "queued", error: null, sent_at: null }` and `email_skipped: null`. When it is `false`, nothing is queued, `email_id` is set to `null`, and the answer carries `email_delivery: null`, `email_skipped: "not_requested"`. When it is `true` and no SMTP settings exist, the invitation is still made, nothing is queued, `email_id` is `null`, and the answer carries `email_delivery: null`, `email_skipped: "smtp_not_configured"`. A replaced invitation follows the same rules for its new link, so an email for the old link is never shown as the current one. `invitation.created` gains `emailed` (boolean), which means "queued", not "delivered": SMTP settings deleted between the check and the send make the job fail with "SMTP is not configured", which the invitation's `email_delivery` then shows. A dry run queues nothing that commits, keeps `token` and `accept_url` `null` as today, and answers `email_delivery` as it would be, with a fresh `EmailId` that is never stored.
- **AC-4**: The queued invite email arrives (in Mailpit in tests) from the instance `from_name <from_address>` (the address alone when `from_name` is null) to the invited address, with the subject "<inviter> invited you to <organization> on Orvano" ("You're invited to <organization> on Orvano" when the inviter is unknown), a text and an HTML part, the role, the expiry in words, the exact `accept_url`, and the line that anyone with the link can join with that role. It follows spec 0017's message rules (AC-11 there): `multipart/alternative`, `Message-ID` `<eml_…@domain of from_address>` stable across retries, `Auto-Submitted: auto-generated`.
- **AC-5**: `GET /v1/invitations` and `GET /v1/invitations/{invitation_id}` answer each invitation with `email_delivery` (the invitation's `email` stays the invited address): `null` when `email_id` is null; else `{ id, status, error, sent_at }` from the email's record, where `status` is `queued`, `sent` or `failed`; when no record exists yet (the job has not run its first step) it answers `{ id, status: "queued", error: null, sent_at: null }` while the invitation has not expired, and `email_delivery: null` once it has. A record of an unexpired invitation is never trimmed (AC-9), so "no record" before expiry always means "not run yet".
- **AC-6**: `IAccountEmails.QueueAsync(connection, transaction, request)` in `Orvano.Contracts` enqueues one `email.send_account` job in the caller's open transaction and returns its `EmailId`. The `link` is never stored in plain text: the payload holds it only as `ISecretProtector` output (instance scope, purpose `email.account.variables`, context the email ID). A request whose recipient breaks spec 0010's email rule, whose `link` is not an absolute `http` or `https` URL of at most 2,048 characters, whose `expires_at` is not in the next 30 days, or whose kind lacks its fields (an invitation needs `invitation_id`, `organization_name` and `role`; a reset needs `account_id`) throws `ArgumentException` and enqueues nothing. The seam writes only the `core.jobs` row (through `IJobQueue`), never an `email` table, so no transaction spans two modules (spec 0017's rule). `IAccountEmails.IsConfiguredAsync` answers whether SMTP settings exist, and `GetStatusesAsync(ids)` answers the record of each ID that has one.
- **AC-7**: The `email.send_account` job records the email in `email.account_messages` as `queued`, renders the built in template of its kind, sends it, and marks it `sent` with `sent_at`, or retries and fails exactly as spec 0017's AC-14 does for auth emails (same retry plan, `Email:Send:MaxAttempts`, permanent `5xx` refusals, no settings, `expires_at` passing, the job's last try), with no project wall and no project hold. A job that runs after its row is final sends nothing. Before it sends, the job asks Auth through `IAccountEmailLinks.IsCurrentAsync(email id)` (in `Orvano.Contracts`, implemented by Auth) whether the email's link is still the live one: the invitation still exists with this `email_id`, or the account's reset row still has this `email_id` and has not expired. When it is not (the invitation was revoked, accepted or replaced; the reset was used, replaced or cleared by a password change), the row is marked `failed` with "Not sent: the link was replaced, used or revoked." and nothing is sent.
- **AC-8**: `GET /v1/email/account_messages` by an admin answers the account emails newest first, paged (spec 0006), with the optional filters `status` and `kind` (`invitation`, `password_reset`). Each has `id`, `kind`, `to`, `account_id`, `invitation_id`, `status`, `attempts`, `error`, `created_at`, `updated_at` and `sent_at`. No row or answer holds a link or a token. A developer or viewer gets `403` `auth.role_required`, an API key or user token `403` `auth.forbidden`, no caller `401`.
- **AC-9**: The daily `email.messages.trim` job also deletes `email.account_messages` rows older than `Email:Messages:Retention` or 31 days, whichever is longer, so a record outlives any invitation (whose lifetime is at most 30 days). Recording, updating and trimming these rows write no event and no audit row (spec 0017's named exception, widened).
- **AC-10**: `POST /v1/account/password/recovery` (anonymous, `.IgnoresSession()`) with `email` answers `202` with no body whether or not an account has that email. For an account with that email it makes a reset token (`orc_` and 48 lowercase Crockford base32 characters), stores only its SHA-256 and the email's ID in `auth.account_password_resets` (replacing the account's earlier one), queues the reset email with the link `<Api:PublicUrl>/console/reset-password/#<token>` expiring at now plus `Auth:AccountEmails:PasswordResetLifetime` (1 hour), and writes `account.password_reset_requested` (actor `system`) and its audit row (actor `anonymous`, target the account). For an unknown email, or before the instance has an organization, it writes nothing but a log line and the metric. While the account's reset row has not expired and was made less than 15 minutes ago it answers the same `202` and makes, queues and writes nothing, so a stranger can neither fill the inbox nor keep voiding a link the owner has not opened yet. Both early answers mark the idempotency key committed and commit their (empty) transaction. Every path sets the actor to `system` first, so a retried `Idempotency-Key` replays the stored `202` alike for known and unknown emails. A bad `email` answers `400` `request.validation_failed`; no SMTP settings answers `409` `account.email_not_configured` (hint: ask an admin, or run `account reset-password` on the server) before any lookup. A dry run answers `202` and commits nothing.
- **AC-11**: The reset email arrives from the instance sender to the account's stored email with the subject "Reset your Orvano password", the account's email, the organization name, the link, "This link expires in {{expires_in}}." ("60 minutes" at the default, by spec 0017's `expires_in` rule), and "If you didn't ask for this, you can ignore this email. Your password is unchanged."
- **AC-12**: `POST /v1/account/password/reset` (anonymous, `.SignsIn()`) with a current `token` and `password` (both `SecretValue`) answers `201` with `Location: /v1/account/session`, the session body and the session cookie of spec 0010. In one transaction it replaces the password hash and `password_changed_at`, deletes the reset row, ends every session of the account, starts a new one, and writes `account.password_reset` (`via: "email"`, `sessions_ended` the account's own sessions) and `account.signed_in` (`sessions_ended` 1 when a valid session cookie of another account in the same browser was ended in the same transaction, else 0) with their audit rows (actor the account, organization from its membership). After the commit it clears the account's sign in lock (spec 0010, AC-7). The old sessions then answer `401`. A console sign in or a password change (`PATCH /v1/account`) that verified the old password while a reset was committing cannot undo it: both now lock the account row (`FOR UPDATE`) in their transaction and check that `password_hash` is still the hash they verified, else sign in answers `401` `auth.invalid_credentials` and the change `403` `account.current_password_wrong`, as spec 0018 does for users. The HTTPS guard, the `Origin` check, the hash limit (`503` `auth.busy`) and the console password rules (`PasswordPolicy` with 12 and the breached check) apply; a password that breaks them answers `400` on `password` and leaves the token usable.
- **AC-13**: A reset token that does not match `^orc_[0-9a-hjkmnp-tv-z]{48}$` answers `400` `account.reset_token_invalid` with no read and no count; one that is unknown, used, replaced or expired answers the same code, and each such lookup counts in the `"account_tokens"` limiter (60 a minute per address, then `429` `auth.token_lookups_limited` with `Retry-After`; the limiter is asked before the read and counts only lookups that fail, as refresh does). Two resets with one token give one `201` and one `400`. A dry run checks everything, writes nothing, keeps the token and answers the session body with a `csrf_token` of `null` and no cookie.
- **AC-14**: A password change (`PATCH /v1/account`) and the `account reset-password` host command (`via: "command"` on its `account.password_reset`; `Via` is a required positional field of the payload, so every writer sets it) also delete the account's reset row in their existing transaction, after locking the account row, so an older emailed link stops working. Deleting an account removes its reset row (cascade). The daily Auth trim job deletes reset rows whose `expires_at` passed, writing no event.
- **AC-15**: With logs at `Debug`, across an invite with and without email, a sent and a failed invite email, a recovery for a known and an unknown email, a reset, and a bad token, the captured logs, every problem body, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` (outside the sealed part), `core.idempotency_keys`, `email.account_messages` and `auth.account_password_resets` hold no invite or reset token and no link with a token. The reset request types its `token` and `password` as `SecretValue` and carries `.WithSecretResponse()` (its answer holds the CSRF token); recovery answers no body. No audit row or log line holds the requested email of an unknown account.
- **AC-16**: Every new operation carries its marks: `account.send_password_reset` and `account.reset_password` are `management` and `.AllowAnonymous()` and join the anonymous list of spec 0010's convention test. Reset carries `.SignsIn()` and recovery a new `.IgnoresSession()` mark: for both, `Identify` does not turn the cookie into a caller, `Authorize` runs the `Origin` and `Sec-Fetch-Site` check and never asks for `Orvano-Csrf`, so the pages work signed in and signed out. For these two, a present `Origin` must equal the `Api:PublicUrl` origin or be in `Auth:AllowedOrigins` (not merely the request's own origin), else `403` `auth.csrf_failed`; `account_email.list` is `.RequiresRole(admin)`. Every new `POST` honors `Idempotency-Key` and `Orvano-Dry-Run`. `RoleCoverageTests`, `RoleMatrixTests` and the contract cases pass.
- **AC-17**: The console Members page's invite dialog has a checkbox "Email the link to them", checked when SMTP is set up; when it is not, the box is unchecked and disabled with "Email isn't set up on this instance" and a link to Instance settings (only admins see the dialog). When the SMTP read itself fails, the box is enabled and checked and the server decides through `email_skipped`. After an invite the link dialog still shows the link with "Copy link", plus "We emailed this link to <email>." or "Email isn't set up, so share the link yourself." "Copy new link" on a pending invitation opens a confirm dialog with the same checkbox before it makes the new link. The pending invitations table gains an "Email" column: "Sent", "Sending", "Failed" (with its error under the row) or "Not emailed". It works by keyboard and passes axe in light and dark.
- **AC-18**: The sign in page gains "Forgot your password?" leading to `/console/forgot-password/`: an email field and "Send reset link"; success says "If an account uses <email>, we sent a link to reset its password. The link works for a limited time."; a `409` `account.email_not_configured` shows its hint and the docs link for the host command. `/console/reset-password/#<token>` keeps the token as the invite page does (moved to `sessionStorage`, the hash removed), asks for the new password twice (the 12 character rule as help text), and on success goes into the console through the session gate. An invalid or expired link says so and links to the forgot password page; a `409` `idempotency.response_unavailable` also says "If you already reset your password, sign in". Both pages are reachable signed in and signed out, show spec 0010's HTTPS message outside a secure context, work by keyboard and pass axe in light and dark.
- **AC-19**: Instance settings, Email gains "Recent account emails": Time, Kind ("Invitation" or "Password reset"), To, Status in words, Attempts, a failed row's error under it, newest first, "Load more", and an empty state.
- **AC-20**: The `Orvano.Email` meter counts account emails in `orvano.email.sends` with `kind` `invitation` or `account_password_reset` (the prefix keeps it apart from the auth email `password_reset` series; the job maps the row's `password_reset` to it); the `Orvano.Auth` meter gains `orvano.auth.account_password_resets` (tag `outcome`: `requested`, `unknown_email`, `suppressed`, `reset`, `invalid_token`). `Auth:AccountEmails:PasswordResetLifetime` (5 minutes to 24 hours) and `Api:PublicUrl` are validated at startup.
- **AC-21**: `contract/` is regenerated with the three operations, the two error codes, the new event, the changed invitation bodies and event payloads; `contract export --check` passes; each operation has a contract case; the SDKs are regenerated (`generate --check` passes) and the SDK generator's real contract operation count rises by 3. The AppHost sets `Api__PublicUrl` to the console dev server's origin, and `tools/Orvano.SdkTestServer` to the loopback address it listens on. `deploy/smoke-test.sh` adds `ORVANO_PUBLIC_URL` to its `env -u` line, then invites with email and finds the link in Mailpit starting with the stack's public URL, then asks for a console reset, reads the link from Mailpit, resets and reads the session, all through Caddy. The docs site gains `/docs/start/account-emails/` with one compiled sample, and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: a second Email module seam for instance level account emails, called by Auth inside its own transactions, with links built from one required `Api:PublicUrl` setting.

Auth decides when an invite or reset email is due and builds its link from `Api:PublicUrl`; it calls `IAccountEmails.QueueAsync` in the transaction that writes the invitation or the reset token; the Email module seals the link, sends it with spec 0017's sender and retry plan from fixed built in templates, and records each email in an instance table that the Members page and Instance settings read.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `mailpit-integration` (`Aaronontheweb/dotnet-skills`, `.claude/skills/mailpit-integration/`) · `aspire` (`microsoft/aspire-skills`, `.claude/skills/aspire/`) · `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Chosen with the engineer in the design conversation:

- **Public URL source**: an environment setting, `ORVANO_PUBLIC_URL`, which Compose fills from `ORVANO_DOMAIN`, read at startup and available to jobs. Runner up: a setting saved in the console, which a fresh instance would not have for its first invite.
- **Unset public URL**: required at startup, like the master key; Compose, the AppHost and every test host set it, so nothing falls back to the request's host. Runner up: fall back to the request host for the copied link and refuse emails.
- **Invite email**: a `send_email` flag, default `true`, shown as a checkbox ticked when SMTP is set up, also on "Copy new link". Runner up: always email.
- **Where status shows**: a record per account email, shown on the pending invitation row and in a Recent account emails list on Instance settings. Runner up: the invitation row only.
- **After a reset**: signed in at once, every other session ended, like invite accept and spec 0018's reset. Runner up: back to the sign in page.
- **Reset link life**: 1 hour. Runner up: 30 minutes.
- **No SMTP on the forgot password page**: always show the link; submitting answers `409` with the host command hint. Runner up: hide the link behind a new anonymous status read.
- **Templates**: built in and fixed, editable later with feature 65. Runner up: an editor in Instance settings.
- **Data model**: `auth.account_password_resets`, `auth.invitations.email_id` and `email.account_messages`, as below.
- **References**: none.

Calls made here (the reasoning and the runner up for each are in `rationale.md`):

- **Setting name**: `Api:PublicUrl` in `ApiOptions` (Orvano.Infrastructure), read through a small `PublicUrl` service (`PublicUrl.Console(path)`), because both modules and later features (OAuth callbacks, webhooks, the GitHub App) need it. Runner up: `Auth:PublicUrl`, which hides an instance fact inside one module.
- **A second seam, not a wider `IAuthEmails`**: `IAccountEmails` with its own kinds, table and job, because auth emails are per project (wall, project hold, project templates, project sender name) and account emails are instance data. Runner up: widen `IAuthEmails` and make `email.messages.project_id` nullable, which breaks its wall and every project only query.
- **Links in the fragment**: `/console/invite/#<token>` (unchanged) and `/console/reset-password/#<token>`, so the token never reaches a server log or a `Referer`.
- **Reset token**: spec 0018's email token shape with its own prefix `orc_` (console), 30 random bytes as 48 lowercase Crockford base32 characters, hashed `SHA256(UTF8(token))`; one row per account.
- **Resend rule**: while the account's reset row is unexpired and younger than 15 minutes, a new request answers `202` and sends nothing, so a stranger cannot fill an inbox or keep voiding a link before a slow mailbox delivers it. Runner up: spec 0018's 5 minutes, which lets a stranger replace the owner's link every 5 minutes.
- **Stale links are not sent**: the send job asks `IAccountEmailLinks.IsCurrentAsync` (Auth) before sending, so an invite revoked or replaced, or a reset used or replaced, while its email still waits for a retry never reaches the inbox. Runner up: the Email row written in Auth's transaction and cancelled there, which would make one transaction span two modules.
- **Anonymous marks**: reset carries `.SignsIn()` (its handler reads the cookie itself, as accept does); recovery carries a new `.IgnoresSession()`, which makes `Identify` skip the cookie and `Authorize` run the `Origin` check without CSRF; for both, the allowed `Origin` is the public URL's (or `Auth:AllowedOrigins`), not the request's own.
- **Lookup limiter**: a new keyed `RejectionLimiter` singleton `"account_tokens"`, 60 a minute per address (`CallerKeys.ForAddress`), reusing `auth.token_lookups_limited`.
- **Sender**: the instance `from_name` and `from_address` for both kinds (spec 0017 handed this here); the organization name goes in the subject and body.
- **Template variables**: fixed per kind and passed in the request (`organization_name`, `inviter_name`, `role`), so the Email module reads nothing from Auth or Projects at send time.
- **Expiry limit in the seam**: 30 days, because `Auth:Invitations:Lifetime` may be set up to 30 days.
- **Errors**: two new codes, `account.email_not_configured` (409) and `account.reset_token_invalid` (400). `auth.email_not_configured` exists for end users; the console one is a second code because its hint points to the host command and an admin, and its constant is `AuthErrors.AccountEmailNotConfigured`.
- **Races with a reset**: console sign in and `PATCH /v1/account` lock the account row and check the verified hash is still stored, as spec 0018's user flows do. Runner up: compare `password_changed_at`.
- **Events**: one new, `account.password_reset_requested`; `account.password_reset` gains `via`; `invitation.created` gains `emailed`.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0006, *Configuration required* | `Api` settings all have defaults | `Api:PublicUrl` is required and validated (AC-1) |
| Spec 0010, AC-10 and AC-11 | The `Origin` check covers the claim and sign in; the anonymous list has six operations | Both also cover `account.send_password_reset` and `account.reset_password`; `.IgnoresSession()` joins `.SignsIn()` in the stages; for the two new operations the allowed `Origin` is the public URL's |
| Spec 0010, sign in and update account flows | The old hash is verified, then written or a session made, with no row lock | Both lock the account row in their transaction and refuse when `password_hash` is no longer the verified one |
| Spec 0010, *Events* | `account.password_reset` holds `account_id`, `sessions_ended` | Adds `via` (`command` or `email`); adds `account.password_reset_requested` |
| Spec 0010, *Flows* (update account, host command) and *Console* (sign in screen) | A lost password is reset on the server | The account change and the host command also delete the reset row; the sign in screen links to the forgot password page and keeps the server line there |
| Spec 0010, *Handed to later specs*, row 102 | Password reset by email for console accounts | Done here |
| Spec 0011, *Tokens and formats* and *Accepted risks* | `accept_url` from the request's scheme and host | From `Api:PublicUrl` (AC-2); the accepted risk about the request host is gone |
| Spec 0011, invite flow, bodies, `invitation.created`, console Members page | No email | `send_email`, `email_delivery`, `email_skipped`, `email_id`, `emailed`, the checkbox, the confirm on "Copy new link", the Email column |
| Spec 0011, *Handed to later specs*, row 102 | Emails the invite link, needs a public URL | Done here |
| Spec 0017, AC-16 and the root `AGENTS.md` named exceptions | Recording, updating and trimming `email.messages` rows | Also `email.account_messages` rows; the trim job covers both |
| Spec 0017, *Handed to later specs*, row 102 | Console account emails | Done here |
| Spec 0018, *Handed to later specs*, row 102 | Reuse `PasswordPolicy` with 12 and the token shape | Done here |
| Root `AGENTS.md`, named exceptions | Spec 0021's list | Adds recording, updating and trimming `email.account_messages` rows and the trim of expired `auth.account_password_resets`. Deleting a reset row inside a reset, a password change or the host command needs no exception, since those transactions write `account.password_reset` or `account.password_changed`. For `/sync` |
| Design spec, roles line | New members join through an invite link an admin shares | ... that an admin shares or has emailed |
| `deploy/.env.example`, `deploy/compose.yaml` | `ORVANO_DOMAIN` only | `ORVANO_PUBLIC_URL`, defaulting to `https://${ORVANO_DOMAIN}` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Infrastructure/Api/ApiOptions.cs`, `Api/PublicUrl.cs` | `PublicUrl` setting, its validation, and the `PublicUrl` service (normalized origin, `Console(path)`) |
| `server/src/Orvano.Contracts/IAccountEmails.cs`, `IAccountEmailLinks.cs` | `IAccountEmails`, `AccountEmailRequest`, `AccountEmailKind`, `AccountEmailStatus`; `IAccountEmailLinks` (implemented by Auth) |
| `server/src/Modules/Orvano.Modules.Email/AccountEmails/` | `AccountEmails` (the seam), `SendAccountEmailJob`, `AccountTemplates` (the two built in templates), `AccountMessageStore`, `AccountMessageEndpoints` (list) |
| `…/Email/AuthEmails/EmailJobs.cs`, `EmailCleanup.cs`, `Persistence/` | The `email.send_account` job definition and payload, the trim of the new table, `InitialEmail` regenerated with `email.account_messages` |
| `server/src/Modules/Orvano.Modules.Auth/AccountReset/` | `ResetToken` (`orc_`), `AccountResetStore`, `RecoveryEndpoint`, `ResetEndpoint` |
| `…/Auth/Invitations/InvitationEndpoints.cs`, `Invitation.cs` | `send_email`, `email_id`, the queue call, `accept_url` from `PublicUrl`, `email_delivery` in the bodies |
| `…/Auth/Accounts/UpdateAccountEndpoint.cs`, `Commands/AccountCommands.cs`, `Sessions/` (sign in, trim, `AuthStages.cs`) | Delete the reset row; `via`; the account row lock and hash check in sign in and update; trim expired reset rows; `.IgnoresSession()` and the public URL `Origin` rule in the stages |
| `…/Auth/AccountReset/AccountEmailLinks.cs` | `IAccountEmailLinks` |
| `…/Auth/Persistence/` | `InitialAuth` regenerated with `account_password_resets` and `invitations.email_id` |
| `server/src/Orvano.Infrastructure/Api/Access/RejectionLimiter.cs` | The `"account_tokens"` keyed singleton |
| `server/src/Orvano.Wire/Events/AccountEvents.cs`, `InvitationEvents` | `AccountPasswordResetRequested`; `via`; `emailed` |
| `server/src/Orvano.AppHost/AppHost.cs` | `Api__PublicUrl` set to the console endpoint |
| `server/tests/` | The test hosts set `Api:PublicUrl` (`https://orvano.test`), including `StartupValidationTests` and `StartupFailureTests`, which build their own configuration; the classes in *Critical test scenarios*; contract cases; the anonymous list; the operation count in `ReaderTests`; `InvitationTests` and `MemberRulesTests`, which pin the request host `accept_url` (changed in step 1) |
| `tools/Orvano.SdkTestServer/HostProcess.cs` | Passes `Api__PublicUrl` (its loopback address) to the host it starts |
| `console/src/members/` | Invite dialog checkbox, the "Copy new link" confirm, the Email column |
| `console/src/auth/` and `console/src/app/(entry)/forgot-password/`, `reset-password/` | The two entry pages, the sign in link, the gate's allowed paths |
| `console/src/instance-settings/` | Recent account emails |
| `console/tests/` | Route mocks, Playwright and axe tests; `members.spec.ts` pins the old `accept_url` (changed in step 1) |
| `contract/`, `sdks/*/generated/` | Regenerated |
| `deploy/compose.yaml`, `deploy/.env.example`, `deploy/smoke-test.sh`, `deploy/README.md` | `ORVANO_PUBLIC_URL` (the `.env.example` says to set it whenever `ORVANO_DOMAIN` is not a bare host name), `-u ORVANO_PUBLIC_URL` in the smoke test's `env -u` line, and the smoke steps |
| `website/src/content/docs/docs/start/members-and-roles.mdx` | The `accept_url` now comes from `ORVANO_PUBLIC_URL` |
| `website/src/content/docs/docs/start/account-emails.mdx`, `website/samples/typescript/invite-by-email.ts` | The docs page and its sample |

### Data model

Schema `auth` (Auth module, `InitialAuth` regenerated per the one baseline rule):

| Table | Columns | Keys and rules |
|---|---|---|
| `auth.account_password_resets` (new) | `account_id uuid`, `token_hash bytea` (32 bytes), `email_id uuid`, `created_at timestamptz`, `expires_at timestamptz`, all not null | PK `account_id` (one live link per account); FK to `accounts`, on delete cascade. Unique index on `token_hash`. Index on `expires_at` for the trim. `email_id` is the reset email's `eml` ID (no FK). No email column: an account's email never changes in v1, and the spec that adds email change deletes the row there |
| `auth.invitations` (changed) | Adds `email_id uuid` null | The `eml` ID of the invite email for the current link, or null. No FK (it crosses modules) |

Schema `email` (Email module, `InitialEmail` regenerated):

| Table | Columns | Keys and rules |
|---|---|---|
| `email.account_messages` (new, instance data, no `project_id`, no wall) | `id uuid` (`eml`), `kind text`, `to_address text`, `account_id uuid` null, `invitation_id uuid` null, `status text`, `attempts integer`, `error text` null, `created_at`, `updated_at timestamptz`, `sent_at timestamptz` null | PK `id`. Check `kind IN ('invitation', 'password_reset')`, `status IN ('queued', 'sent', 'failed')`, `attempts >= 0`, `(status = 'sent') = (sent_at IS NOT NULL)`, `error` at most 1,000 characters. Index `(created_at DESC, id DESC)` for the list and the trim. No FK to `auth`. Written only by the send job (first step), never in the caller's transaction |

No table holds a token, a link, a rendered body or a password.

**Relationships**: an account has 0 or 1 reset row. An invitation points at 0 or 1 account email by ID only. An account email names its account or invitation by ID only.

**State transitions**:
- Reset row: absent → `pending` (recovery) → absent (used by a reset, deleted by a password change or the host command, cascaded with the account, or trimmed after `expires_at`); `pending` → `pending` with a new token when a recovery comes after 15 minutes or after expiry. An expired row stays unusable until the trim.
- Account email: `queued` (its job has run at least once) → `sent` or `failed`, both final.
- Invitation `email_id`: set by a create or replace that queued an email, set to null by one that did not.

### Contracts seam

```csharp
namespace Orvano.Contracts;

/// <summary>Sends the instance's account emails (spec 0024). Implemented by the Email module.</summary>
public interface IAccountEmails
{
    /// <summary>Queues one account email in the caller's open transaction and returns its ID. Sent only if it commits.</summary>
    Task<EmailId> QueueAsync(DbConnection connection, DbTransaction transaction, AccountEmailRequest request, CancellationToken cancellationToken);

    /// <summary>Whether the instance has SMTP settings.</summary>
    Task<bool> IsConfiguredAsync(CancellationToken cancellationToken);

    /// <summary>The record of each email that has one; an ID with no record is missing from the answer.</summary>
    Task<IReadOnlyDictionary<EmailId, AccountEmailStatus>> GetStatusesAsync(IReadOnlyCollection<EmailId> ids, CancellationToken cancellationToken);
}

/// <summary>Answers whether an account email's link is still the live one (spec 0024). Implemented by the Auth module.</summary>
public interface IAccountEmailLinks
{
    /// <summary>
    /// True when an invitation still carries this email ID, or an unexpired reset row does. The send job asks before
    /// every send, so a revoked, used or replaced link is never emailed.
    /// </summary>
    Task<bool> IsCurrentAsync(EmailId emailId, CancellationToken cancellationToken);
}

/// <summary>One account email. <paramref name="Link"/> is a secret: never log it.</summary>
public sealed record AccountEmailRequest(
    AccountEmailKind Kind, string To, string Link, DateTimeOffset ExpiresAt, string OrganizationName,
    AccountId? AccountId, InvitationId? InvitationId, string? InviterName, string? Role);

public enum AccountEmailKind { Invitation, PasswordReset }

/// <summary>Where one account email stands: <c>queued</c>, <c>sent</c> or <c>failed</c>.</summary>
public sealed record AccountEmailStatus(EmailId Id, string Status, string? Error, DateTimeOffset? SentAt);
```

`ToString()` leaves out `Link`. The implementation reads the clock once (`requested_at`), makes the `EmailId`, protects `{"link": …}` under `SecretScope.Instance`, purpose `email.account.variables`, context the email ID, and enqueues `email.send_account` (`JobOptions { MaxAttempts = 100, Timeout = 5 minutes }`, no project, no organization, no dedupe key) with `{email_id, kind, to, account_id, invitation_id, organization_name, inviter_name, role, requested_at, expires_at, sealed}`. An invitation needs `InvitationId`, `OrganizationName` and `Role`; a reset needs `AccountId`.

### Templates

Fixed, in code (`AccountTemplates`), rendered with spec 0017's `TemplateRenderer` and `ExpiresIn` rules, one table layout with inline styles, no images:

| Kind | Subject | Body |
|---|---|---|
| `invitation` | "{{inviter_name}} invited you to {{organization_name}} on Orvano", or "You're invited to {{organization_name}} on Orvano" with no inviter | "{{inviter_name}} invited {{email}} to join {{organization_name}} on Orvano as {{role}}." (or "You were invited…"), a "Join {{organization_name}}" button to `{{link}}`, the link as text, "This link works for {{expires_in}}.", "Anyone with this link can join as {{role}}, so don't forward it.", "If you weren't expecting this, you can ignore this email." |
| `password_reset` | "Reset your Orvano password" | "Someone asked to reset the password of {{email}} on {{organization_name}}'s Orvano.", a "Reset password" button to `{{link}}`, the link as text, "This link expires in {{expires_in}}.", "If you didn't ask for this, you can ignore this email. Your password is unchanged." |

The role reads "an admin", "a developer" or "a viewer".

### Flows

Every change reads `TimeProvider` once for its rows, events and audit rows.

**Invite** (`invitation.create`, changed): after the existing checks, still inside the transaction and after the invitation row is saved: when `send_email` and `IAccountEmails.IsConfiguredAsync` (read before the transaction), take the organization's name (`IOrganizationDirectory.GetAsync`, read before the transaction; `null` throws `InvalidOperationException`, since an admin caller implies an organization), build `link = PublicUrl.Console("/console/invite/#" + token)`, call `QueueAsync` on the context's connection and transaction with `Invitation`, the invited email, `expires_at` the invitation's, the inviter's name and the role; set `email_id`. Otherwise set `email_id = null`. Write `invitation.created` (with `emailed`) and its audit row; commit. The answer adds `email_delivery` and `email_skipped`. `accept_url` is the same `link`.

**Read invitations** (`invitation.list`, `invitation.get`): read the page as today plus `email_id`, then one `GetStatusesAsync` for the page's IDs; build `email_delivery` by AC-5.

**Recovery** (`account.send_password_reset`, anonymous `POST /v1/account/password/recovery`):
1. Validate `email` (spec 0010's rule; bad: `400`). When `IsConfiguredAsync` is false: `409` `account.email_not_configured`.
2. Set the actor to `Actor.System` (every path, so a replayed key answers alike for known and unknown emails; an anonymous caller's answer would be withheld, server `AGENTS.md`). Read the organization (`IOrganizationDirectory.GetAsync`; `null`, before the claim's job has run, takes the unknown email path). In one `AuthDbContext` transaction: find the account by `email_normalized` with `FOR UPDATE`. None: mark the idempotency key committed, commit, count `unknown_email`, log at `Information` (no address), `202`. A reset row with `expires_at > now` and `created_at > now - 15 minutes`: mark the key committed, commit, count `suppressed`, `202`.
3. Else read the account's membership (`IMembershipDirectory.FindByAccountAsync`, for the organization on the event and audit row; `null` for a pending or removed account), make the token, upsert the reset row (`ON CONFLICT (account_id) DO UPDATE` with the new hash, the new `email_id`, `created_at`, `expires_at = now + PasswordResetLifetime`), call `QueueAsync` (`PasswordReset`, the account's stored email, `PublicUrl.Console("/console/reset-password/#" + token)`, the account ID, the organization name), write `account.password_reset_requested` (`account_id`, `email_id`, `expires_at`) and its audit row (`Anonymous = true`, target the account, no email in the diff), commit, count `requested`, `202`.

**Reset** (`account.reset_password`, anonymous, `.SignsIn()`, `.WithSecretResponse()`, `POST /v1/account/password/reset`):
1. The HTTPS guard. Parse `token` (bad shape: `400` `account.reset_token_invalid`, no read, no count). The `"account_tokens"` limiter (refused: `429` `auth.token_lookups_limited` with `Retry-After`).
2. Read the reset row by hash without a lock, and its account (none or expired: `400`, counted, `invalid_token`). Read the account's membership (`IMembershipDirectory.FindByAccountAsync`) for the session body, the caller's organization and the audit rows.
3. `PasswordPolicy` with 12 and the account's email (refused: `400` on `password`, not counted, the token kept), then the hash under the hash gate (`503` `auth.busy`); this order is deliberate (a weak password never takes a gate slot), and neither counts in the limiter. Run the session lookup on the request's cookie.
4. In one `AuthDbContext` transaction: lock the account (`FOR UPDATE`), then the reset row by hash (`FOR UPDATE`); check again as in step 2 (else `400`, counted). Set the hash and `password_changed_at`; delete the reset row; delete every session of the account (their count is `account.password_reset.sessions_ended`); when the cookie's session belongs to another account, delete it (`account.signed_in.sessions_ended` 1, else 0); insert the new session; set the caller to the account with its membership's organization; write `account.password_reset` (`via: "email"`) and `account.signed_in` with their audit rows; commit.
5. After a real commit: delete the account's `sign_in_failures` row on its own connection (a failure is logged and ignored), set the cookie, count `reset`, answer `201` with `Location: /v1/account/session` and the session body. A dry run rolls back and answers a `csrf_token` of `null`, no cookie.

**Send an account email** (`email.send_account` job): spec 0017's three steps without the wall and the hold. A: insert the row `queued` once (`ON CONFLICT (id) DO NOTHING`), lock it; final: end; no settings or `expires_at` passed: mark `failed`, end; `IAccountEmailLinks.IsCurrentAsync` false: mark `failed` with "Not sent: the link was replaced, used or revoked.", end (it reads Auth's tables through Auth's own code on its own connection, never inside the Email transaction's tables). Outside a transaction: unseal the link (a failure is permanent: mark `failed` with "The link could not be read." in transaction B), unprotect the SMTP password, render the kind's template with `email` (`to`), `link`, `organization_name`, `inviter_name`, `role` in words, `expires_in`, build the message from `from_name <from_address>` with `MessageBuilder` and `Message-ID` `<eml_…@domain>`, send with `SmtpSender`. B: lock the row and write `sent` or the failure by spec 0017's rules, then retry with `RetryPlan`.

**Trim**: `email.messages.trim` also deletes `email.account_messages` rows older than the longer of the retention and 31 days, in batches of 1,000.

**Sign in and update account** (spec 0010, changed): inside their existing transaction, lock the account row (`FOR UPDATE`) and compare `password_hash` with the hash they verified; when it differs, roll back and answer `401` `auth.invalid_credentials` (sign in) or `403` `account.current_password_wrong` (update), counting the attempt as a failure. A hash upgrade writes only `WHERE password_hash = <verified>`. The update also deletes the account's reset row when it changes the password. The host command locks the account row before it writes, and deletes the reset row in the same transaction. `auth.sessions.trim` also deletes `account_password_resets` rows with `expires_at < now`.

### Console

- **Members page**: the invite dialog's form gains "Email the link to them" (a checkbox under the role picker). The page reads `GET /v1/email/smtp` (the caller is an admin) for `configured`; checked when configured, else unchecked and disabled with "Email isn't set up on this instance." and a link to Instance settings. The success view adds one line: "We emailed this link to <email>." (`email_delivery` set), or "Email isn't set up, so share the link yourself." (`email_skipped: "smtp_not_configured"`); nothing for `not_requested`. "Copy new link" opens a confirm dialog "Make a new link for <email>? The current link stops working." with the same checkbox, then shows the link view. The pending invitations table gains "Email": "Sent", "Sending" (`queued`), "Failed" (the error under the row, `text-destructive`, monospace) or "Not emailed" (`null`), each a word with an icon.
- **Sign in**: under the password field, "Forgot your password?" links to `/console/forgot-password/` (keeping `next`). The line about resetting on the server moves to the forgot password page.
- **Forgot password** (`/console/forgot-password/`, `(entry)` group): heading "Reset your password", email (`autocomplete="username"`), "Send reset link". `202`: the form is replaced by a `role="status"` success message and "Back to sign in". `409` `account.email_not_configured`: an alert with the hint and the docs link to the host command. Field errors from `400`. A line at the bottom: "No access to email? An admin can reset it on the server." linking to the docs.
- **Reset password** (`/console/reset-password/`, `(entry)` group): token handling as the invite page (`sessionStorage` key `orvano.reset`, `history.replaceState`, cleared after success, an invalid answer, or leaving by its own links). Heading "Choose a new password", new password and confirm (`new-password`, help text for 12 characters), "Set password". Success: set the session query from the answer; the gate takes over. `400` `account.reset_token_invalid` or no token: "This reset link isn't valid or has expired. Ask for a new one." linking to the forgot password page. `409` `idempotency.response_unavailable`: the same plus "If you already reset your password, sign in." `429`: the wait in words. Signed in already: "You're signed in as <email>. Resetting signs that account out in this browser." Not a secure context: spec 0010's HTTPS message.
- **Session gate**: `/console/forgot-password/` and `/console/reset-password/` are reachable signed out and signed in and never redirect by themselves.
- **Instance settings, Email**: below the SMTP form, "Recent account emails": a table (Time, Kind, To, Status, Attempts), newest first, "Load more", a failed or retrying row shows its error under it, an empty state "No account emails yet."

### API surface

All `management`, under `/v1`, problem+json errors; every `POST` honors `Idempotency-Key` and `Orvano-Dry-Run`.

| Path (name) | Method | Key inputs | Key outputs | Access | Key errors |
|---|---|---|---|---|---|
| `/invitations` (`invitation.create`, changed) | POST | `email`, `role`, `send_email: boolean` (opt, default `true`) | invitation body, `token`, `accept_url`, `replaced`, `email_delivery`, `email_skipped` | admin, CSRF | as spec 0011 |
| `/invitations`, `/invitations/{invitation_id}` (changed) | GET | | invitation body with `email_delivery` | admin | as spec 0011 |
| `/account/password/recovery` (`account.send_password_reset`) | POST | `email: string` (req) | `202` | anonymous, `.IgnoresSession()`, `Origin` check against the public URL | `400`, `409` `account.email_not_configured` |
| `/account/password/reset` (`account.reset_password`) | POST | `token: SecretValue` (req), `password: SecretValue` (req) | `201`, `Location`, session body, cookie | anonymous, `.SignsIn()`, `Origin` check against the public URL, HTTPS | `400` `account.reset_token_invalid`, `400`, `429` `auth.token_lookups_limited`, `503` `auth.busy`, `400` `auth.https_required` |
| `/email/account_messages` (`account_email.list`) | GET | `PageRequest`, `status`, `kind` (opt) | `Page<AccountEmailMessage>` | admin | `400` |

**Bodies**:
- **Invitation email** (`email_delivery`): `id`, `status`, `error`, `sent_at`.
- **Account email message**: `id`, `kind`, `to`, `account_id`, `invitation_id`, `status`, `attempts`, `error`, `created_at`, `updated_at`, `sent_at`.

**Errors** (Auth module):

| Code | Status | Title | Detail and hint |
|---|---|---|---|
| `account.email_not_configured` | 409 | Email is not set up | This instance cannot send email yet. Hint: ask an admin to set up SMTP in Instance settings, or reset the password on the server with `account reset-password` |
| `account.reset_token_invalid` | 400 | Reset link not valid | The link is wrong, used, replaced or expired. Hint: ask for a new reset link from the sign in page |

### Events

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `account.password_reset_requested` (new) | recovery | `account_id`, `email_id`, `expires_at` | `account`, actor `anonymous`; `after` `{expires_at}` |
| `account.password_reset` (changed) | reset, host command | adds `via` (`email`, `command`) | `account`; `after` `{via, sessions_ended}` |
| `invitation.created` (changed) | invite | adds `emailed` | as spec 0011, `after` adds `emailed` |
| `account.signed_in` | reset | unchanged | unchanged |

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| Every link | The origin | `Api:PublicUrl`, normalized by `PublicUrl` |
| Invite | `accept_url`, the emailed link | `PublicUrl.Console("/console/invite/#" + token)` |
| Invite | Whether to queue | `send_email` (default `true`) and `IAccountEmails.IsConfiguredAsync` |
| Invite | `email_delivery.id` | `QueueAsync`'s `EmailId`; `email_skipped` from which rule held |
| Invite email | `inviter_name` | The caller's `SessionCaller.Session.Name` (null for a non session caller) |
| Invite email, reset email | `organization_name` | `IOrganizationDirectory.GetAsync().Name`, read by Auth before the transaction |
| Invite email | `role`, `expires_in` | The invitation's role in words; `ExpiresIn` from the moment of the send to the invitation's `expires_at` (2027-01-01, as spec 0017) |
| Invitation read | `email_delivery` | `invitations.email_id` plus `GetStatusesAsync`; missing record by AC-5 |
| Recovery | The account | `auth.accounts` by `email_normalized` |
| Recovery | The 15 minute rule | `account_password_resets.created_at` and `expires_at` |
| Recovery | `expires_at` | `now + Auth:AccountEmails:PasswordResetLifetime` |
| Reset email | `to`, `email` | The account's stored `email` |
| Reset | The account | The reset row's `account_id` |
| Reset, recovery | Organization and role (session body, caller, audit rows) | `IMembershipDirectory.FindByAccountAsync(account)`, or `null` |
| Send job | Whether to send at all | `IAccountEmailLinks.IsCurrentAsync(email id)`: the invitation's or the reset row's `email_id` |
| Reset | Password rules | `PasswordPolicy` with 12 and the account's email |
| Reset | `sessions_ended` | `account.password_reset`: the account's own deleted sessions; `account.signed_in`: 1 when another account's cookie session was ended, else 0 |
| Reset | The client address for the limiter | `CallerKeys.ForAddress(TenantContextHolder.ClientIp)` |
| Send job | `From` | `from_name` and `from_address` of `email.smtp_settings` |
| Send job | `link` | The sealed payload, `UnprotectAsync(SecretScope.Instance, "email.account.variables", sealed, email id)` |
| Account email list | every field | `email.account_messages` columns |
| AppHost | `Api__PublicUrl` | The console dev server's `http` endpoint |
| Tests | `Api:PublicUrl` | `https://orvano.test` in every test host |

### Key invariants

- No console link is built from a request's `Host`; every one starts with the normalized `Api:PublicUrl`.
- An account has at most one reset row, and only the newest emailed link works; a used, replaced or expired token never resets a password.
- A reset and a password change for one account serialize on the account row; after a reset no session made before it survives.
- An invite or reset email is sent only if its caller's transaction committed.
- No token or link is stored in plain text anywhere, nor logged.
- An invitation's `email_id` always names the email of its current link, or is null.

### Security model

- **Who may do what**: admins invite (with or without email) and read account emails. Anyone may ask for a reset and use a reset link; only the holder of the emailed link can reset.
- **Enumeration**: recovery answers `202` for known and unknown emails alike; timing differs slightly (a known email seals and enqueues), the same accepted tradeoff as spec 0018. The `409` for no SMTP reveals only that email is not set up.
- **Abuse**: at most one reset email per account every 15 minutes while a link is live, a live link is never replaced before then, the anonymous rate limit of spec 0006 per address, and the `"account_tokens"` limiter for guessing. Reset tokens hold 240 random bits.
- **Session safety**: a reset ends every session of the account, clears its sign in lock and needs HTTPS off loopback; a sign in or password change racing it cannot reinstate the old password or keep a session (the row lock and hash check). The `Origin` check, against the public URL rather than the request's host, refuses a cross site form post and a request through a misrouted host name.
- **Link leakage**: tokens ride in the URL fragment, so they reach neither the server's logs nor a `Referer`; the pages move them to `sessionStorage` at once.
- **Host header attacks**: closed by the required public URL.
- **Personal data**: invitee and account addresses in `email.account_messages`, kept 30 days, admins only; never in the audit log (recovery audits the account by ID).
- **Compliance scope**: none beyond holding console account email addresses.

### Configuration required

- `ORVANO_PUBLIC_URL` (Compose) → `Api__PublicUrl`: the address people open the console at, such as `https://orvano.example.com`. Default `https://${ORVANO_DOMAIN:-localhost}`. Required by the host.
- `Auth:AccountEmails:PasswordResetLifetime`: default `01:00:00`, 5 minutes to 24 hours. Not in Compose.
- Constants: the 15 minute resend rule, the 31 day floor of the account email trim, 60 lookups a minute in `"account_tokens"`, the 30 day expiry limit in the seam.

### Observability

- `orvano.email.sends` gains `kind` values `invitation` and `account_password_reset`, with the same `result` tags.
- `orvano.auth.account_password_resets` counter, tag `outcome` (`requested`, `unknown_email`, `suppressed`, `reset`, `invalid_token`).
- Logs at `Information`: a reset requested (account ID), a reset done (account ID, sessions ended), an account email sent (email ID, kind). At `Warning`: a failed attempt (email ID, attempts, step, status code). No log line holds a token, a link or an unknown account's address.

### Docs site

`/docs/start/account-emails/`: setting `ORVANO_PUBLIC_URL` (and why links never use the request host), emailing an invite and reading its status, the forgot password flow, what to do without SMTP (`account reset-password`), the 1 hour lifetime and the 15 minute rule, and the Recent account emails list. One compiled sample through `<Sample>`: `invite-by-email.ts`, which uses `@orvano/management` signed in as an admin to invite with `send_email: true` and prints `email_skipped` or the email's status. The first run and members pages link to it.

### Critical test scenarios

- Public URL (`PublicUrlTests`, unit and `StartupValidationFailure`): each rule of AC-1, normalization, `http` on loopback only; host commands run without it, verifies **AC-1**, **AC-20**
- Invites (`InvitationEmailTests`, Mailpit): `accept_url` ignores a spoofed `Host` and `X-Forwarded-Host`; `send_email` true, false and no SMTP; replace with and without email; the email arrives with subject, role, expiry and exact link; list and get show `queued`, `sent`, `failed` with error, and the missing record rule; dry run, verifies **AC-2**, **AC-3**, **AC-4**, **AC-5**
- The seam and job (`AccountEmailQueueTests`, `AccountEmailRetryTests`, `ManualClock`): rolled back queues nothing; bad requests throw; payload holds no link; retries, permanent refusal, no settings, expiry and the last try; a final row is not sent again; an invite revoked or replaced, and a reset used or replaced, before the job runs is marked "Not sent" and nothing arrives, verifies **AC-6**, **AC-7**
- List and trim (`AccountEmailMessageTests`): order, paging, filters, roles, the trim of both tables, no events, verifies **AC-8**, **AC-9**
- Recovery (`AccountRecoveryTests`): known and unknown email answer alike and the unknown writes nothing; the 15 minute rule and a new link after it; no SMTP `409`; bad email `400`; the email arrives with the link under the public URL; event and anonymous audit row; dry run, verifies **AC-10**, **AC-11**
- Reset (`AccountResetTests`): success signs in, ends old sessions, clears the lock, deletes the row; bad shape, unknown, used, replaced, expired; the limiter `429`; weak and breached passwords keep the token; two resets with one token give one `201`; a reset racing a password change and a sign in with the old password (neither survives); another account's cookie ended with the two `sessions_ended` values; HTTPS guard, the public URL `Origin` rule, and recovery signed in with no CSRF header; dry run, verifies **AC-12**, **AC-13**, **AC-16**
- Other paths delete the row (`AccountResetTests`): `PATCH /v1/account`, the host command with `via: "command"`, account deletion, the trim, verifies **AC-14**
- Leaks (`AccountEmailLeakTests`, logs at `Debug`), verifies **AC-15**
- Marks (`RoleMatrixTests`, `RoleCoverageTests`, the anonymous list, contract cases), verifies **AC-16**
- Console (Playwright and axe, route mocks): the invite checkbox in both SMTP states, the two result lines, the "Copy new link" confirm, the Email column; the forgot password page (success, no SMTP); the reset page (success, invalid, expired, lost answer, weak password, signed in note); Recent account emails, verifies **AC-17**, **AC-18**, **AC-19**
- Metrics (`MeterListener`), verifies **AC-20**
- The contract and SDK checks, `ReaderTests`, the SDK integration server starting with its public URL, the smoke test, the docs build, verifies **AC-21**

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 24. Google & Apple sign in, and any later callback or webhook URL | Read the instance's address from the `PublicUrl` service, never the request |
| 27. Auth abuse protection | Per IP and per email limits on `account.send_password_reset` beside the end user ones. Done by spec 0026 (AC-11): `Auth:Limits:AccountRecoveryPerIp` and `AccountRecoveryPerEmail` |
| 65. Email templates, scheduling & log | May make the two account templates editable and fold `email.account_messages` into the delivery log |
| 93. Install script & server init | Asks for the domain and writes `ORVANO_DOMAIN` (and `ORVANO_PUBLIC_URL` when it differs) |
| 94. Setup check | May check that `Api:PublicUrl` answers `/healthz` from outside |

## Build plan

Tracer Bullet: step 1 runs one thin thread from the Members page's invite through the public URL and a queued, sealed account email to Mailpit; each later step thickens one strand.

1. The thread: `Api:PublicUrl` with its validation and the `PublicUrl` service, set in every test host, the AppHost, `Orvano.SdkTestServer`, Compose, `.env.example` and the smoke test's `env -u` line; the tests that pinned the request host `accept_url`; `accept_url` from it; `IAccountEmails`, `AccountEmails`, `AccountTemplates`, the `email.send_account` job, `email.account_messages` (regenerate `InitialEmail`); `send_email`, `email_id` (regenerate `InitialAuth` with the whole `auth` target, including `account_password_resets`), `email` and `email_skipped` on create, `emailed` on the event; the invite dialog checkbox and result lines; contract cases, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-6**, **AC-7**, **AC-17**
2. Status: `GetStatusesAsync`, `email_delivery` on list and get, the Email column and the "Copy new link" confirm; `account_email.list`, the trim of the new table, Recent account emails, satisfies **AC-5**, **AC-8**, **AC-9**, **AC-17**, **AC-19**
3. Recovery and reset: `ResetToken`, `AccountResetStore`, `IAccountEmailLinks` (and its use in the send job), `.IgnoresSession()` and the public URL `Origin` rule, the two endpoints with the limiter, the events and audit rows, the row lock and hash check in sign in and update, the row deletes in the account change, the host command and the trim; the forgot password and reset password pages, the sign in link and the gate paths, satisfies **AC-10**, **AC-11**, **AC-12**, **AC-13**, **AC-14**, **AC-18**
4. Close: the leak test, the marks and the anonymous list, metrics, contract export and SDK regeneration with the `ReaderTests` count, the smoke test, the docs page and sample, and the changes under *Where this spec changes earlier documents*, satisfies **AC-15**, **AC-16**, **AC-20**, **AC-21**

## Consequences

**Positive**:
- An admin invites by email in one step, still has the link, and sees whether the email arrived.
- A console account recovers a lost password without shell access, and the host command remains for instances without SMTP.
- One trusted public URL closes the request host path for every link, now and for later features.
- Account emails reuse spec 0017's sender, renderer, retry plan and records.

**Negative / tradeoffs**:
- A new required setting: an existing Compose `.env` keeps working through the default, but any other way of running `orvano` must set it, and it must match the address people really use.
- One more table and job in the Email module, a second email list for admins to know about.
- The recovery endpoint is anonymous and can make anyone receive one reset email every 15 minutes per account until feature 27's limits.
- Recovery reveals whether SMTP is set up, and its timing differs slightly between known and unknown emails.
- Built in texts are English only and cannot be edited until feature 65.
- Changing the public URL needs a restart, and links already emailed keep the old address.

**Neutral**:
- `InitialAuth` and `InitialEmail` are regenerated, so dev and test databases are recreated.
- Three operations, two error codes and one event join the contract; two event payloads gain a field.
- The sign in page's lost password line moves to the forgot password page.

## Amendments

- 2026-12-07, during the build: the delivery status of an invite email is `email_delivery`, not `email`, because invitation bodies already use `email` for the invited address (spec 0011). AC-3, AC-5 and the API surface are updated to match; nothing else changes.
- 2026-12-07, during the build: AC-11 said the default reset link reads "1 hour"; spec 0017's shared `expires_in` rule (minutes up to 90, which the console's template preview mirrors) words it "60 minutes", and this spec keeps that rule rather than fork it.
- 2027-01-01: `expires_in` counts from the moment the email goes out, not from `requested_at`, so a delayed email says the time its link has left (spec 0017, "Templates and rendering"). The job's last try and a stop after the server took the email end as spec 0017's AC-14 now says.

## Follow-up

- [ ] Apply the changes under *Where this spec changes earlier documents* (build step 4), each with a dated note.
- [ ] Mark the 102 rows in the *Handed to later specs* tables of specs 0010, 0011, 0017 and 0018 done.
