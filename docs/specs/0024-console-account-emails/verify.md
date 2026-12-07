# Verify: Console account emails · spec 0024 · updated 2026-12-07

_Steps derived from spec 0024 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once: run the stack (`dotnet run --project server/src/Orvano.AppHost`, which sets `Api__PublicUrl` to the console dev server and starts Mailpit on 8025 and 1025), claim the instance, and save SMTP settings pointing at Mailpit (`host` `localhost`, the SMTP endpoint's port, `security` `none`). Keep a second browser profile for the invited person.

## Commands

- [x] Start `orvano` with `Api:PublicUrl` unset, `http://orvano.example.com` and `https://orvano.example.com/console` → each stops startup with a message naming `Api:PublicUrl`, `ORVANO_PUBLIC_URL` and the rule; `HTTPS://Orvano.Example.com:443/` starts and links begin `https://orvano.example.com`; `account list` runs with no public URL → AC-1
- [x] `POST /v1/invitations` with `Host: evil.example` and `X-Forwarded-Host: evil.example` → `accept_url` starts with the public URL → AC-2
- [x] Invite with SMTP saved → `201`, `email_delivery.status` `queued`, `email_skipped` `null`, `invitation.created` with `emailed: true`; with `send_email: false` → `email_delivery` `null`, `email_skipped` `not_requested`; with SMTP removed → `smtp_not_configured`, the invitation still made; `Orvano-Dry-Run: true` → `token` and `accept_url` `null`, an `email_delivery` whose ID is never stored → AC-3
- [x] Mailpit holds the invite email from `from_name <from_address>`, subject "<inviter> invited you to <organization> on Orvano", text and HTML parts, the role, the expiry in words, the exact `accept_url`, the "anyone with the link" line, `Message-ID` `<eml_…@…>` and `Auto-Submitted: auto-generated` → AC-4
- [x] `GET /v1/invitations` and `GET /v1/invitations/{id}` → `email_delivery` `queued` before the job runs, `sent` with `sent_at` after, `failed` with the error when SMTP points at a closed port, `null` for a not emailed invitation → AC-5
- [x] `core.jobs` for an `email.send_account` row holds no link in plain text (only the sealed part) → AC-6
- [x] Revoke an invitation, or replace it with "Copy new link", while its email waits for a retry → the old email's record turns `failed` with "Not sent: the link was replaced, used or revoked." and Mailpit gets nothing for it → AC-7
- [x] `GET /v1/email/account_messages` as an admin → newest first, paged, `status` and `kind` filters work, no link or token anywhere; as a developer or viewer → `403` `auth.role_required`; with an API key → `403` `auth.forbidden`; with nothing → `401` → AC-8
- [x] Age an `email.account_messages` row past 31 days and run `email.messages.trim` → it is gone, no event and no audit row; a 30 day old row stays → AC-9
- [x] `POST /v1/account/password/recovery` for a known email → `202`, no body, one `auth.account_password_resets` row with a 32 byte hash, `account.password_reset_requested` (actor `system`) and its audit row (actor `anonymous`); for an unknown email → the same `202`, nothing written; again within 15 minutes → `202`, no new email; a bad email → `400`; with SMTP removed → `409` `account.email_not_configured` with the host command hint; a dry run → `202`, nothing committed → AC-10
- [x] Mailpit holds the reset email: subject "Reset your Orvano password", the account email, the organization, a link `<public URL>/console/reset-password/#orc_…`, "This link expires in 60 minutes.", and the "ignore this email" line → AC-11
- [x] `POST /v1/account/password/reset` with the link's token and a new password → `201`, `Location: /v1/account/session`, a session cookie; the old sessions answer `401`; `account.password_reset` (`via: email`) and `account.signed_in` with audit rows; the old password fails and the new one signs in; a weak password → `400` on `password` and the token still works → AC-12
- [x] `orc_` plus 47 characters → `400` `account.reset_token_invalid`, not counted; 61 made up well formed tokens from one address → `429` `auth.token_lookups_limited` with `Retry-After`; two resets with one token at once → one `201`, one `400`; a dry run → `201`, `csrf_token` `null`, no cookie, the token still works → AC-13
- [x] After a recovery, change the password in the console, or run `account reset-password` (its event says `via: command`) → the reset row is gone and the emailed link answers `400`; an expired row is gone after the daily Auth trim → AC-14
- [x] `dotnet test --project server/tests/Orvano.IntegrationTests -- --filter-class Orvano.IntegrationTests.AccountEmailLeakTests` → passes: no invite or reset token or link in logs at `Debug`, problem bodies, the pipeline and audit tables, `core.idempotency_keys`, `email.account_messages` or `auth.account_password_resets`; the unknown email in no log line or audit row; the meter series seen → AC-15, AC-20
- [x] Recovery and reset from a signed in browser with no `Orvano-Csrf` → accepted; with `Origin` the request's own origin (not the public URL) or `https://evil.example` → `403` `auth.csrf_failed`; an origin on `Auth:AllowedOrigins` → accepted; `RoleCoverageTests`, `RoleMatrixTests` and `ContractCaseTests` pass → AC-16
- [x] Start with `Auth:AccountEmails:PasswordResetLifetime=00:04:00` or `1.00:01:00` → startup stops naming the setting → AC-20
- [x] `contract export --check` and `generate --check` → both current; `ReaderTests` counts 75 operations; `deploy/smoke-test.sh` → the spec 0024 steps (invite with email, the link from Mailpit on the public URL; a console reset through Caddy) pass; the docs build shows `/docs/start/account-emails/` after Email in the sidebar, and `invite-by-email.ts` compiles; specs 0006, 0010, 0011, 0017 and 0018, root `AGENTS.md` and the design spec carry the spec 0024 change → AC-21 (the smoke steps passed in the "Compose smoke test" check on [PR 44](https://github.com/orvanohq/orvano/pull/44), [run 47747930714](https://github.com/orvanohq/orvano/actions/runs/47747930714/job/146393962977))

## Console

- [x] Members, **Invite member** with SMTP saved → "Email the link to them" is checked; after inviting, the link view shows "Copy link" and "We emailed this link to <email>."; with SMTP removed → the box is unchecked and disabled with "Email isn't set up on this instance" and a link to Instance settings, and the link view says "Email isn't set up, so share the link yourself." → AC-17
- [x] "Copy new link" on a pending invitation → a confirm dialog with the same checkbox, then the link view; the **Email** column reads Sent, Sending, Failed (the error under the row) or Not emailed → AC-17
- [x] Sign in page → "Forgot your password?" opens `/console/forgot-password/`; submit an email → "If an account uses <email>, we sent a link to reset its password. The link works for a limited time."; with SMTP removed → the hint and the docs link for the host command → AC-18
- [x] Open the emailed link → the address loses its `#` part, the page asks for the new password twice with the 12 character rule, and "Set password" lands in the console signed in; the same link again → it says the link is invalid or expired and links to the forgot password page → AC-18
- [x] Both pages signed in and signed out, by keyboard only, and with axe in light and dark (`pnpm --filter @orvano/console test:e2e`); over plain HTTP to a non loopback address both show the HTTPS message → AC-18
- [x] Instance settings, Email → "Recent account emails" lists Time, Kind (Invitation or Password reset), To, Status in words, Attempts, a failed row's error under it, newest first, "Load more", and an empty state on a fresh instance → AC-19

## Value sourcing

- [x] Every link's origin is `Api:PublicUrl` normalized → `PublicUrl.Console`
- [x] An invite email's `expires_at` is the invitation's; a reset's is its `created_at` plus `Auth:AccountEmails:PasswordResetLifetime` → `auth.invitations`, `AuthOptions`
- [x] The reset email goes to the account's stored email, not the address as typed → `auth.accounts`
- [x] The organization name in both emails is the one organization's → `IOrganizationDirectory`
- [x] `sessions_ended` on `account.password_reset` is the account's sessions ended in the reset's transaction; on `account.signed_in` it is 1 only when another account's cookie session in that browser was ended → the deletes in that transaction
- [x] An invitation's `email_delivery` is read from `email.account_messages` by the invitation's `email_id` → `IAccountEmails.GetStatusesAsync`
