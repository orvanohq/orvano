# 0024. Console account emails: rationale

## Context

Specs 0010 and 0011 left two jobs for email. An admin who invites a teammate gets a one time link and must send it through some other channel, and a console account that forgets its password can only be rescued by someone with shell access running `account reset-password` on the server. Spec 0017 built the SMTP sender, the renderer, the retry plan and the email records for the end user auth emails, and moved these two console emails to feature 102 because they serve a different audience (the people who run the instance, not an app's users) and need something no auth email needs: a trusted address for the console itself.

Today the invite link takes its scheme and host from the request (spec 0011, *Tokens and formats*). That is safe for the copied link only because a session request's `Host` is tied to the browser's `Origin`. A background job has no request at all, and a password reset request is anonymous, so its `Host` header is whatever the caller sends: building an emailed link from it would let an attacker make the instance email a real reset token pointing at the attacker's host (the classic host header reset poisoning). The instance needs one canonical address it trusts.

Several forces pull against each other. Self hosters run behind Caddy with `ORVANO_DOMAIN` already set, so an address can be derived without new work; contributors run through the AppHost with the console on a dev server port; tests run many hosts. A password reset for an admin account is as strong as the admin's password, so the Beta bar applies: single use tokens, short life, no enumeration, every old session ended. An invite email that silently fails must not block onboarding, so the copied link stays. And spec 0017's auth email records live behind the project wall, which instance level emails cannot use.

Not deciding leaves admins sending links by hand, locks out anyone without server access who forgets a password, and keeps a request derived host in the only link the instance makes.

## Options considered

### Option 1: A second Email seam for account emails, links from a required `Api:PublicUrl` (chosen)

Auth decides when an email is due and builds the link from one required setting; it calls a new `IAccountEmails.QueueAsync` inside its own transaction. The Email module seals the link, sends with spec 0017's sender from two fixed built in templates, and records each email in an instance table `email.account_messages`.

**Pros**:
- No request host anywhere in a link; the setting is available to jobs and later features.
- Reuses the sender, renderer, retry plan, message builder and the seal in the job payload.
- Instance data stays out of the project wall; project queries are untouched.
- Auth keeps owning accounts, invitations and tokens; Email keeps owning SMTP and records.

**Cons**:
- A new required setting that every way of running `orvano` must provide.
- A second email table and job beside the auth ones.

### Option 2: Widen `IAuthEmails` and `email.messages` with a nullable project

Add two kinds to `AuthEmailKind`, allow `project_id` null in `email.messages`, and branch the job on it.

**Pros**:
- One seam, one table, one job, one list.

**Cons**:
- `email.messages` sits behind the project wall; null project rows are invisible under it and need a second access path, which weakens the one rule the wall exists to keep simple.
- The auth job holds a project and reads project templates and the project name; every step would branch.
- Project members could be shown instance emails by a single missed filter.

### Option 3: Send in the request, no records

Invite and recovery call `SmtpSender` directly before answering, with the link from the setting.

**Pros**:
- Least code; the admin sees an SMTP error at once.

**Cons**:
- A slow or down relay slows or fails the invite, and an anonymous recovery request would wait on SMTP (a timing oracle and an easy way to tie up workers).
- No retries, so a passing relay hiccup loses the email; no record of what went out.
- The email would be sent even when the transaction then rolls back.

### Option 4: Public URL saved in the console instead of the environment

Same as Option 1, but the address lives in `email` or a new instance settings table, edited in Instance settings.

**Pros**:
- Changes without a restart.

**Cons**:
- A fresh instance has no value until an admin saves it, so the first invite has no trusted link source (and the first admin would have to type the address they are already using).
- The setup check and the install script already know the domain; a second place to set it can drift.

## Rationale

Option 1 wins because it removes the request host from every link while reusing nearly all of spec 0017's strand. The decisive force is that a password reset is anonymous: its link must come from configuration, and a job must be able to build it, so the address is configuration that exists before any request. Making it required (rather than falling back to the request host) means there is no quiet path back to the poisoning risk, and Compose's default from `ORVANO_DOMAIN` means an ordinary self hoster sets nothing new.

Keeping account emails apart from auth emails follows the module and wall rules the project already lives by: auth emails are per project (wall, hold, templates, sender name), account emails are instance data read only by admins. Option 2 would save a table at the price of weakening the wall, which is the one control that keeps one project's data from another. Option 3 fails the Beta bar: no retries, no record, and SMTP latency on an anonymous endpoint. Option 4 is a good later addition (Instance settings will grow a domains section) but cannot be the source on day one.

The reset follows spec 0018's proven shape (single use hashed token in its own table, a resend rule, a lookup limiter, sessions ended, sign in at once) with a console prefix, so tests and reasoning carry over, and the host command stays as the path when email is not set up.

**Calls made in writing, with runners up**:
- `Api:PublicUrl` in `ApiOptions`, not `Auth:PublicUrl`: several modules and later features need it. Runner up: an Auth setting.
- Tokens in the URL fragment for both pages: no server log or `Referer` carries them. Runner up: a query parameter, which reaches Caddy's access log.
- Template values carried in the request: the Email module stays free of Auth and Projects reads at send time. Runner up: the job reads the organization and inviter, adding two seams to the job.
- `GetStatusesAsync` on the seam rather than an event back to Auth: the invitation list reads status in one call per page. Runner up: Auth mirrors status from events, a second copy that can drift.
- No reset preview endpoint: the reset page shows the form at once and an invalid link surfaces on submit. Runner up: a preview read with a header, one more anonymous token lookup to defend.
- The 30 day seam expiry limit: `Auth:Invitations:Lifetime` may be set up to 30 days. Runner up: 7 days like auth emails, which would refuse a long invite.
- Recovery events and audit rows only for real accounts: unknown emails cannot flood the audit log. Runner up: audit every request.
- A new `"account_tokens"` limiter instead of sharing `"user_tokens"`: console and app user guessing are counted apart. Runner up: one shared limiter.
- Account email rows are trimmed after 30 days and not removed when an account is deleted: the list is short lived operational data for admins. Runner up: an `account.deleted` consumer in the Email module.

## Cross check (another model, 2026-12-06)

The cross check found 25 items; all were applied, with one changed. It recommended writing the `email.account_messages` row inside `QueueAsync`, in Auth's transaction, to fix two problems: a trimmed record reading as "Sending", and invite or reset emails still sent after their link was revoked, used or replaced. That would make one transaction write tables of two modules, which `server/AGENTS.md` forbids and spec 0017 avoided on purpose. The spec fixes both another way: the account email trim keeps rows at least 31 days (longer than any invitation), and the send job asks Auth through `IAccountEmailLinks.IsCurrentAsync` before every send, so a stale link is marked "Not sent" instead of mailed. The other fixes: `.IgnoresSession()` for recovery so it works signed in without CSRF; the `Origin` check against the public URL for both new endpoints; the account row lock and hash check in console sign in and the account change, so a racing old password cannot undo a reset; `SecretValue` for the reset token; dropping the unreachable "changed email" case; the lifetime shown as `{{expires_in}}`; a 15 minute rule that never replaces a live link early; the membership source for reset and recovery; the two `sessions_ended` meanings; the organization `null` paths; the lazy `PublicUrl` read for host commands; the full email body on create and the dry run rules; the idempotency behavior of recovery's early answers; `emailed` meaning queued; `Via` required on every writer; the console's SMTP read failure; the `.env.example` note for a domain with a port; the SDK test server, the startup tests, the smoke test and the tests and docs that pinned the request host link; and naming notes for the error constant, the metric tag and the `AGENTS.md` exceptions.
