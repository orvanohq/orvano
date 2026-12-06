# Verify: SMTP and auth emails · spec 0017 · updated 2026-12-06

_Steps derived from spec 0017 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

## UI / manual

- [x] Open `/console/settings/` as an admin → the page reads "Email settings for this instance. Domains, GitHub, backups and updates come later." and shows the Email section with Host, Port, Security, Username, Password, From address and From name → AC-19
- [x] Save settings pointing at the AppHost's Mailpit (`localhost`, its SMTP port, `none`) → saved; "Send test email" starts with your account email and is enabled; send → the `role=status` line "Sent. The mail server accepted the test email to …" and the email shows in Mailpit → AC-3, AC-19
- [x] Change a field without saving → "Send test email" is disabled with "Save your changes first: the test uses the saved settings." → AC-19
- [x] Point the port at a closed one and send a test → the `role=alert` box "The test email could not be sent" with "Could not connect to …" in monospace and the hint → AC-4, AC-19
- [x] With a saved password, the field shows "Saved. Leave blank to keep it." and "Remove saved password"; clearing the username alone asks to remove the password too → AC-1, AC-2, AC-19
- [x] "Remove SMTP settings" asks "Remove SMTP settings?" and the section goes back to empty → AC-5, AC-19
- [x] A developer or viewer sees "Only admins can change instance settings." → AC-6
- [x] Open `/console/project/auth/?project=<id>` → "Email templates" with four tabs, the first one's Subject, HTML, Text, its variables with `{{link}}` required, and the preview (subject, sandboxed HTML frame, text) → AC-7, AC-20
- [x] Type in the subject → the preview follows within a moment; Save → the tab shows "Customized"; an unknown `{{nope}}` → the error lands on its field → AC-8, AC-20
- [x] Switch tabs with unsaved changes → a dialog asks first → AC-20
- [x] "Reset to default" asks first and brings the default back; "Send test email" names your account email and the message arrives in Mailpit from the project's name → AC-9, AC-10, AC-20
- [x] Remove the SMTP settings → a notice at the top of the section; an admin gets "Set up SMTP in Instance settings" → AC-20
- [x] As a viewer → every field read only, no Save, Reset or test → AC-20
- [x] "Recent emails" lists queued auth emails newest first with Time, Kind, To, Status (a word and an icon) and Attempts; a failed row shows its error under it; "Load more" pages; with none, "No auth emails have been sent yet." → AC-15, AC-20
- [x] Every control works by keyboard and axe finds nothing in light and dark on both pages → AC-19, AC-20

## Commands

- [x] `GET /v1/email/smtp` before a save → `configured: false`, `has_password: false`, every other field `null`; a first `PATCH` missing `host` → `400` naming it; a full save → `200` without the password; `smtp_settings.updated` and its audit row hold no password → AC-1
- [x] `PATCH` with `security: none` and credentials → `400` on `security`; a password without a username → `400` on `password`; `host: "https://x"` → `400` on `host` → AC-2
- [x] `POST /v1/email/smtp/test` → `200` with `to` and `sent_at`; no settings → `409` `email.smtp_not_configured`; a dry run → `sent_at: null` and nothing in Mailpit; the same `Idempotency-Key` after a `200` → the stored answer and one email; after a `502` → sends again → AC-3, AC-4, AC-18
- [x] Wrong password against Mailpit with `MP_SMTP_AUTH` → `502` with a `535`; a refused recipient → `550`; a server that never answers → "Timed out at …" after `Email:Smtp:Timeout` → AC-4
- [x] `DELETE /v1/email/smtp` → `204` with one `smtp_settings.deleted`; again → `204` and no event → AC-5
- [x] A developer on the SMTP operations → `403` `auth.role_required`; an API key → `403` `auth.forbidden`; no caller → `401` → AC-6
- [x] `GET /v1/email/auth_templates` → four defaults in order with `variables` and `smtp_configured`; `/welcome` → `404` `email.template_not_found` → AC-7
- [x] `PATCH /v1/email/auth_templates/magic_link` with a subject → `customized: true`, the html and text copied from the default; `{{nope}}` → `400` naming it; text without `{{link}}` → `400`; one event and audit row; another project unchanged → AC-8
- [x] `DELETE` the customized kind → `204` with `auth_template.reset`; again → `204` and nothing written → AC-9
- [x] `POST /v1/email/auth_templates/passcode/test` → arrives at the caller's account email from the project's name with `123456` → AC-10
- [x] A sent auth email in Mailpit → `multipart/alternative` text then HTML, `Message-ID` `<eml_…@domain>`, `Auto-Submitted: auto-generated` → AC-11
- [x] Queue each kind through `IAuthEmails` in a committed transaction → each arrives with its subject and link or code; rolled back → nothing; the `core.jobs` payload holds `sealed`, never the link or code; bad requests throw `ArgumentException` → AC-12, AC-13
- [x] Against a closed port → `queued` with `attempts` and the error, retried at 15 s, 1 min, then `failed` at `Email:Send:MaxAttempts`; the expiry stops retries; a run after the expiry sends nothing; a `550` recipient fails at once; no settings → `failed` with "SMTP is not configured on this instance."; a sent email's job run again sends nothing; a deleted project's job sends nothing → AC-14
- [x] `GET /v1/email/messages` → newest first, paged by `cursor`, filtered by `status` and `kind`; a bad filter → `400`; another project's rows invisible to the API and to raw SQL with the project set → AC-15
- [x] Run `email.messages.trim` → rows older than 30 days gone in every project, no event; delete a project → its templates and email rows gone → AC-16
- [x] With logs at `Debug` across saves, tests and auth emails → no password, link or code in logs, problem bodies, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` or `core.idempotency_keys` → AC-17
- [x] `dotnet test --solution Orvano.slnx` → `RoleCoverageTests`, `RoleMatrixTests` and `ContractCaseTests` pass with the ten operations → AC-18, AC-22
- [x] An `Email:` setting out of range, and `Email:Smtp:Timeout` not below `Api:Idempotency:ClaimLock`, stop startup naming the setting; a meter listener sees `orvano.email.sends` and `orvano.email.send.duration` → AC-21
- [x] `contract export --check` and `generate --check` → both current → AC-22
- [x] `pnpm --filter @orvano/website lint && pnpm --filter @orvano/website typecheck && pnpm --filter @orvano/website build` → `/docs/start/email/` builds and `send-test-email.ts` compiles → AC-22
- [x] `deploy/smoke-test.sh` → the spec 0017 step saves SMTP settings pointing at Mailpit on the edge network, sends a test email through Caddy and finds it in Mailpit → AC-22
- [x] Specs 0001, 0003, 0005, 0009, 0010 and 0011 each carry a dated note pointing at spec 0017 → AC-22

## Value sourcing

- [x] The test email's `From` is `from_name <from_address>`; a template test's and an auth email's `From` name is the project's name → the settings row and `IProjectDirectory`
- [x] A template test goes to the caller's account email, not a body field → `IAccountDirectory`
- [x] An auth email's `{{expires_in}}` is the rounded down words of `expires_at - requested_at` → `ExpiresIn`
- [x] A template edited after queueing and before the send applies → the template read at send time
- [x] The email row's `id` is the seam's `eml_…` and its `created_at` the queue time → the job payload
