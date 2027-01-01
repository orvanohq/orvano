# 0017. SMTP and auth emails: one instance SMTP setting, four built in templates each project can edit, and a queued send that sign in methods call

**Date**: 2026-12-06
**Status**: Accepted

> Amended 2026-12-07 by [spec 0024](../0024-console-account-emails/index.md): the handoff row 102 is done. A second seam, `IAccountEmails`, sends instance level account emails (invitation and console password reset) with this spec's sender, message builder and retry plan, from fixed built in templates, and records each in `email.account_messages` (instance data, no wall). AC-16's named exception widens to recording, updating and trimming those rows; the daily `email.messages.trim` job also trims them, keeping at least 31 days. `orvano.email.sends` gains the kinds `invitation` and `account_password_reset`.

> Amended 2026-12-08 by [spec 0027](../0027-user-management-labels/index.md): the handoff row 28 is done. When `user.deleted` arrives, the Email module deletes the project's `email.messages` rows naming that `user_id` or sent to that address (compared ignoring case); AC-16's named exception widens to that delete.

## Summary

This spec adds the thin email strand that sign in needs. An admin saves one SMTP setting for the whole instance (the SMTP password is encrypted with spec 0009) and checks it with a "Send test email" button that shows the mail server's own error when it fails. Each project gets the four built in auth emails (verification, magic link, passcode, password reset), which a developer can edit, preview, test and reset in the console. Features 20 and 23 send them through one call, `IAuthEmails.QueueAsync`, which queues a background job in the caller's own transaction; the job sends with retries until the link or code expires and records each email, so a failed one shows its SMTP error on the project's Auth page. For building, this means a new Email module with its own `email` schema (three tables), MailKit for SMTP, ten endpoints, two console sections and Mailpit (a mail catcher) for contributors and tests.

## Requirements

**User stories**:
- As an instance admin, I want to save one SMTP setting and send a test email, so that I know auth emails will reach people before any user needs one.
- As an instance admin, I want a failed test to show what the mail server said, so that I can fix the host, port, security or password without reading logs.
- As a developer on a project, I want to edit the wording of the four auth emails, see a preview and send myself a test, so that the emails sound like my app.
- As a developer on a project, I want to see which auth emails went out and why one failed, so that I can answer "I never got the email".
- As a contributor building sign in (features 20 and 23), I want one call that queues an auth email in my own transaction, so that I never touch SMTP, templates or retries.
- As a self hoster, I want the SMTP password, sign in links and passcodes never stored or logged in plain text, so that a database dump or a log file gives none of them away.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `GET /v1/email/smtp` by an admin answers `200` with `configured: false`, `has_password: false` and every other field `null` before any save. `PATCH /v1/email/smtp` by an admin with `host`, `port`, `security`, `from_address` and optionally `username`, `password` and `from_name` creates the one settings row and answers `200` with the settings body: `configured: true`, the fields, `has_password` and `updated_at`, never the password. A first save missing `host`, `port`, `security` or `from_address` answers `400` `request.validation_failed` naming each missing field. A later `PATCH` changes only the fields it sends; for `password`, absent keeps it, `null` removes it, a value replaces it. A `PATCH` with no field answers `400` `request.validation_failed` ("Send at least one field."); a `PATCH` that changes nothing answers `200` with the body and writes no event. The password is stored only as `ISecretProtector` output (instance scope, purpose `email.smtp.password`, context `smtp`). Each save writes one `smtp_settings.updated` event and its audit row, neither holding the password.
- **AC-2**: The settings are checked on every save: `host` is a DNS name or an IP literal, 1 to 253 characters, with no scheme, path, port or space; `port` is 1 to 65,535; `security` is `none`, `starttls` or `tls`; `username` and `password` come as a pair, both or neither (a `password` without a `username` answers `400` on `password`, a `username` without a `password` on `username`), and the server authenticates exactly when they are set; `security` `none` with credentials answers `400` on `security` (credentials never cross the network in clear; a project's own settings, spec 0054 AC-21, refuse `none` altogether, 2027-01-01); `from_address` follows spec 0010's email rule; `from_name` and `username` are 1 to 100 and 1 to 256 characters with no control characters; `password` is 1 to 1,024 characters. Each failure answers `400` `request.validation_failed` on its field, and the result after the change is checked as a whole (removing both `username` and `password` from `starttls` settings is fine; removing only the password, or switching to `none` while credentials remain, is not).
- **AC-3**: `POST /v1/email/smtp/test` by an admin with `to` sends one email through the saved settings and answers `200` with `to` and `sent_at` once the SMTP server accepted it. The message is from `from_name <from_address>` (the address alone when `from_name` is null), has the subject "Orvano test email", a text and an HTML part, and arrives in Mailpit. With no saved settings it answers `409` `email.smtp_not_configured`.
- **AC-4**: When a test send fails, the answer is `502` `email.send_failed` whose `detail` is the SMTP error: for a refused reply, the server's status code and text (a `535` for wrong credentials, a `550` for a refused recipient); otherwise what failed and where (connection refused or timed out at `host:port`, the server does not offer STARTTLS, the certificate was not trusted). The text is at most 1,000 characters with control characters removed, never holds the password, and the `hint` says to check the settings and try again. The send gives up after `Email:Smtp:Timeout`. A dry run checks and validates, sends nothing and answers `200` with `to` and `sent_at: null`. The test send never marks its idempotency key committed itself: a `200` is stored and replayed by the idempotency middleware, and a `502` frees the key so the same key may send again.
- **AC-5**: `DELETE /v1/email/smtp` by an admin removes the settings row (and so the protected password) and answers `204` with one `smtp_settings.deleted` event and its audit row; `GET` then answers `configured: false`. Deleting when nothing is saved answers `204` and writes nothing.
- **AC-6**: The four `/v1/email/smtp` operations are `management` and admin only: a developer or viewer gets `403` `auth.role_required`, an API key or user token `403` `auth.forbidden`, and no caller `401`.
- **AC-7**: `GET /v1/email/auth_templates` by any member of the project answers `200` with the four templates in the order `verification`, `magic_link`, `passcode`, `password_reset`, each with `kind`, `subject`, `html`, `text`, `customized`, `updated_at` (`null` when not customized) and `variables` (each `name` and `required`), plus `smtp_configured`. A kind the project has not edited answers the built in default. `GET /v1/email/auth_templates/{kind}` answers one; an unknown kind answers `404` `email.template_not_found`.
- **AC-8**: `PATCH /v1/email/auth_templates/{kind}` by a developer or admin with any of `subject`, `html` and `text` stores the project's version and answers the template with `customized: true`. On the first edit, a field not sent is copied from the built in default. Every `{{ name }}` in the three fields must be one of the kind's variables, and the kind's required variable (`link`, or `code` for `passcode`) must appear in both `html` and `text`; `subject` is 1 to 200 characters with no line break, `html` 1 to 100,000, `text` 1 to 50,000, and none holds the character U+0000 (2027-01-01; Postgres cannot store it). Each failure answers `400` `request.validation_failed` on its field, naming the unknown or missing variable. Each save writes one `auth_template.updated` event and its audit row. Another project's templates are unchanged.
- **AC-9**: `DELETE /v1/email/auth_templates/{kind}` by a developer or admin removes the project's version and answers `204` with one `auth_template.reset` event and its audit row; the kind answers the built in default again. Resetting a kind that is not customized answers `204` and writes nothing.
- **AC-10**: `POST /v1/email/auth_templates/{kind}/test` by a developer or admin (no body) renders the project's current version of the kind with the sample values in *Value sourcing* and sends it at once through the saved settings, from `"<project name>" <from_address>`, to the caller's own account email only (`IAccountDirectory`), so a developer cannot send arbitrary HTML to any address. It answers `200` with `to` and `sent_at`, `409` `email.smtp_not_configured` with no settings, and `502` `email.send_failed` with the SMTP error as in AC-4.
- **AC-11**: Rendering replaces each `{{ name }}` (spaces inside the braces optional) with its value: HTML encoded in `html`, as is in `text`, and in `subject` with line breaks replaced by spaces. Every message is `multipart/alternative` with the text part first and the HTML part second, both `UTF-8`, and carries `From`, `To`, `Subject`, `Date`, a `Message-ID` of `<eml_…@domain of from_address>` (the same on every retry of one email, so servers that dedupe on it drop a second copy) and `Auto-Submitted: auto-generated`. Test sends use a fresh `Message-ID` each time.
- **AC-12**: `IAuthEmails.QueueAsync(connection, transaction, request)` in `Orvano.Contracts` enqueues one `email.send_auth` job in the caller's open transaction and returns its `EmailId` (`eml_`). The job commits or rolls back with the caller's change. The `link` and `code` are never stored in plain text: the job payload holds them only as `ISecretProtector` output (project scope, purpose `email.auth.variables`, context the email ID). A request with a recipient that breaks spec 0010's email rule, a `link` on a link kind that is missing, not an absolute `http` or `https` URL, or longer than 2,048 characters, a `code` not 4 to 12 of `A` to `Z` and `0` to `9` on `passcode`, a `link` on `passcode` or a `code` on a link kind, or an `expires_at` not in the next 7 days throws `ArgumentException` and enqueues nothing. In a dry run nothing is committed and an ID is still returned. The job is enqueued with `ProjectId` the request's project, no organization and no dedupe key. `IAuthEmails.IsConfiguredAsync` answers whether SMTP settings exist.
- **AC-13**: When the job runs, it records the email in `email.messages` as `queued`, renders the project's current version of the kind with `app_name` (the project's name), `email` (the recipient), `link` or `code`, `expires_in_minutes` and `expires_in`, and sends it from `"<project name>" <from_address>`. On success the row becomes `sent` with `sent_at`, and its `error` is cleared. Each of the four kinds, queued through the seam, arrives in Mailpit with its subject and its link or code.
- **AC-14**: A failed attempt with a temporary cause (no connection, a timeout, a `4xx` reply, failed authentication, an untrusted certificate, a `5xx` to the sender, a saved password that can no longer be read) leaves the row `queued` with `attempts` and `error` updated and retries after 15 seconds, 1, 2, 5 and then every 10 minutes. A `5xx` reply to the recipient or to the message, SMTP settings that do not exist, `expires_at` passing, `Email:Send:MaxAttempts` SMTP attempts, or the job's last try (`email.send_auth` allows 100), mark the row `failed` with the error and stop. The last try marks it `failed` whatever ended it: one that ends in an unexpected error leaves "The email could not be finished on its last try." (2027-01-01). The row's `attempts` counts SMTP attempts only; a try that ends before the SMTP conversation (a database error, a lost lease, shutdown) counts none and takes the job queue's default backoff. A job that runs after `expires_at` sends nothing. A deleted project's job ends with no row and no send. A job that runs again after its email is `sent` sends nothing.
- **AC-15**: `GET /v1/email/messages` by any member of the project answers its emails newest first, paged (spec 0006), with the optional filters `status` and `kind`. Each has `id`, `kind`, `to`, `user_id`, `status`, `attempts`, `error`, `created_at`, `updated_at` and `sent_at`. No row or answer holds a link or a code. Another project's emails are never visible, also not to raw SQL with the project set (the wall).
- **AC-16**: The daily `email.messages.trim` job deletes rows of `email.messages` older than `Email:Messages:Retention` (default 30 days), project by project under each project's wall. When `project.deleted` arrives, the project's templates and emails are removed. Recording, updating and trimming email rows write no event and no audit row (named exceptions to the outbox rule).
- **AC-17**: With logs at `Debug`, across a settings save, a test send, a failed test send, a queued auth email sent and failed, the captured logs, every problem body, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` and `core.idempotency_keys` contain neither the SMTP password nor any `link` or `code` value.
- **AC-18**: The two template reads and the email list are `viewer`, the template update, reset and test are `developer`; all six carry `.RequiresProject()` and are `management`. Every `POST`, `PATCH` and `DELETE` of this spec honors `Idempotency-Key` (a replayed test send answers the stored answer and sends nothing) and `Orvano-Dry-Run`. `RoleCoverageTests`, `RoleMatrixTests` (in `RoleTests.cs`, which needs a `{kind}` placeholder) and the contract cases pass.
- **AC-19**: `/console/settings/` (admins only, as today) gains an "Email" section: the SMTP form (password write only, with "Leave blank to keep the saved password" and a remove control), Save, and "Send test email" to an address that starts as the signed in account's email, enabled only when settings are saved and the form has no unsaved change. Success and the SMTP error of a failure show in the page and are announced to screen readers; "Remove SMTP settings" asks first. It works by keyboard and passes axe in light and dark.
- **AC-20**: `/console/project/auth/?project=<id>` gains an "Email templates" section: the four kinds, and for the chosen one the subject, HTML and text fields, the kind's variables with the required one marked, a live preview with sample values (the HTML in a sandboxed frame that runs no script and loads nothing from the network, and the text), Save, "Reset to default" (asks first, only when customized) and "Send test email" (to the signed in account's email, shown beside the button). When `smtp_configured` is false a notice says auth emails cannot send until an admin sets up SMTP, linking admins to Instance settings. A "Recent emails" section lists the project's emails with status in words and the error of a failed one. A viewer sees everything read only. Both sections work by keyboard and pass axe in light and dark.
- **AC-21**: The Email settings under `Email:` are validated at startup and the `Orvano.Email` meter records the instruments under *Observability*.
- **AC-22**: `contract/` is regenerated with the ten operations, the three error codes and the four events, `contract export --check` passes, every operation has a contract case, and the SDKs are regenerated (`generate --check` passes). The AppHost runs Mailpit; `deploy/smoke-test.sh` saves SMTP settings pointing at a Mailpit container on the stack's network, sends a test email through Caddy and finds it in Mailpit. The docs site gains `/docs/start/email/` with one compiled sample, and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: a new Email module that owns the SMTP setting, the templates and the sending, reached by Auth through a Contracts seam that queues a job in Auth's own transaction.

The instance SMTP setting and each project's template edits live in the `email` schema; sign in methods call `IAuthEmails.QueueAsync` inside their own transaction, which enqueues a job carrying the link or code encrypted; the job renders and sends through MailKit, records the email in `email.messages`, and retries until the link or code expires.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `mailpit-integration` (`Aaronontheweb/dotnet-skills`, `.claude/skills/mailpit-integration/`) · `aspire` (`microsoft/aspire-skills`, `.claude/skills/aspire/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`) · `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`)

Where the `mailpit-integration` skill and this spec differ, this spec wins: SMTP settings come from the database, not `Smtp__*` environment variables, so the AppHost only runs the container.

Chosen with the engineer in the design conversation:

- **Send path**: a background job queued in the caller's transaction, retried until the link or code expires. Runner up: sending inside the sign in request, which is slow, has no retries and shows SMTP trouble to app users.
- **Where a failed auth email shows**: a record of each auth email (kind, recipient, status, SMTP error), kept 30 days and listed on the project's Auth page; feature 65 grows it into the delivery log. Runner up: only the latest failure on the instance SMTP page.
- **Template level**: built in defaults in code, overridden per project. Runner up: one set per instance.
- **Sender name**: the project's name with the instance address. Runner up: the instance `from_name` for every project.
- **SMTP library**: MailKit (MIT). Runner up: `System.Net.Mail.SmtpClient`, which Microsoft marks as not recommended.
- **Email records and the outbox rule**: a named exception, no event and no audit row, which keeps end user addresses out of the append only audit log (spec 0016's rule). Runner up: events and audit rows without the address.
- **Test button**: tests the saved settings. Runner up: the form's unsaved values.
- **Mail catcher**: Mailpit, in the AppHost and as a Testcontainers container. Runner up: an in process SMTP server package.
- **Console account emails** (invite emails and console password reset, handed here by specs 0010 and 0011, plus the public URL setting their links need): moved to a new scope feature, 102 "Console account emails", built on this spec's sender. Runner up: build them here.
- **Agent skills**: `mailpit-integration` installed; no MailKit skill exists; the Mailpit MCP servers declined (community, unvetted).
- **References**: none.

Calls made here (the reasoning and the runner up for each are in `rationale.md`):

- **Module**: `Orvano.Modules.Email` (spec 0001's module list), schema `email`. Auth reaches it only through `IAuthEmails` in `Orvano.Contracts`.
- **Seam transaction**: the seam writes only a `core.jobs` row (through `IJobQueue`) in the caller's transaction, never an `email` table, so no transaction spans two modules. The `email.messages` row appears when the job first runs.
- **Secrets in the queue**: `link` and `code` travel sealed with `ISecretProtector` (project scope, purpose `email.auth.variables`, context the email ID). The recipient address travels plain, as event payloads already may (spec 0016).
- **Templates**: our own small renderer for `{{ name }}` with a fixed variable list per kind, no logic. Runner up: Scriban (already in the repo for the SDK generator), whose loops and functions an auth email does not need and which would widen what a template can do.
- **Preview**: rendered in the browser by the console with the same rules; the server validates on save, and "Send test email" proves the real render. Runner up: a preview endpoint.
- **Synchronous test sends**: both test buttons send inside the request with the timeout, so the error comes back in the answer.
- **One SMTP connection per email**: connect, authenticate, send, disconnect. Runner up: a pooled connection, not worth its failure modes at auth volumes.
- **TLS**: `starttls` requires STARTTLS, `tls` connects with TLS (usually port 465), certificates are always checked against the system's trust store, with only the certificates the server sent (amended 2026-12-31, SR-34 in spec 0097). No "skip certificate check" in v1.
- **Retry plan**: 15 seconds, 1, 2, 5, then every 10 minutes, until `expires_at` or `Email:Send:MaxAttempts` (default 8).
- **IDs**: one new prefix, `eml` (`EmailId`, kind "email", owner Email). Settings and templates need no ID of their own.
- **Errors**: three new codes, `email.smtp_not_configured` (409), `email.send_failed` (502), `email.template_not_found` (404); everything else is `request.validation_failed`.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0010, *Handed to later specs*, feature 19 | "Password reset by email for console accounts can reuse `PasswordRules` and the session ending code" | Handed to feature 102, Console account emails |
| Spec 0011, *Handed to later specs* and *Accepted risks*, feature 19 | "Emails the invite link. Needs a canonical public URL setting"; "Feature 19 brings a canonical public URL for emails" | Handed to feature 102, which also owns the public URL setting |
| Spec 0009, *Handed to later specs*, feature 19 | "Instance scope. Its request type takes the password as a `SecretValue` and no response returns it" | Done (AC-1), plus the project scope purpose `email.auth.variables` (AC-12) |
| Spec 0005, prefix registry | Lists the ID types | Adds `eml` (`EmailId`, kind "email", owner Email) |
| Spec 0001, modules | `Orvano.Modules.Email` named, not built | Built; `MailKit` joins `Directory.Packages.props` |
| Spec 0003, nav | `/settings/` and `/project/auth/` are stubs (M2, feature 19) | Real pages: Instance settings holds the Email section (other sections come later); Auth holds Email templates and Recent emails (feature 28 adds Users and Sign in methods) |
| Spec 0011, role table | Instance settings admin; project reads viewer, changes developer | The SMTP operations are instance settings (admin); templates and the email list follow the project rule |
| Root `AGENTS.md`, Rules | Named exceptions to the outbox rule | Adds recording, updating and trimming `email.messages` rows. For `/sync` |
| Scope, email area | Feature 19 only | Feature 19 links this spec; feature 102 "Console account emails" is enrolled (M2, Beta, needs a decision) |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Email/` | New module: `EmailModule` (`AddEmailModule`, `MapEmailEndpoints`), `EmailOptions`, `EmailErrors`, `EmailMetrics`, `Persistence/` (`EmailDbContext`, `InitialEmail`, `EmailSql` with `UseProjectAsync`, the wall for every transaction) |
| `…/Smtp/` | `SmtpSettings` (aggregate), `SmtpHost`, `SmtpSecurity`, `SmtpSettingsEndpoints` (get, update, delete, test), `SmtpSender` (MailKit: connect, authenticate, send; turns every failure into an `SmtpFailure` with its text and whether it is temporary), `SmtpSettingsReader` (the settings with the unprotected password, for one send) |
| `…/Templates/` | `AuthEmailKind` mapping, `BuiltInTemplates` (the four defaults), `TemplateRules` (variables per kind, required ones, validation), `TemplateRenderer`, `AuthTemplateStore` (the project's version), `AuthTemplateEndpoints` (list, get, update, reset, test), `SampleValues` |
| `…/Messages/` | `EmailMessageStore` (the email rows and their status changes), `MessageBuilder` (MimeKit message from a rendered template), `EmailMessageEndpoints` (list) |
| `…/AuthEmails/` | `AuthEmails` (implements `IAuthEmails`), `EmailJobs` (the payloads, the three job kinds and `RetryPlan`), `SendAuthEmailJob`, and `EmailCleanup.cs`: the `email_projects` consumer and the `email.forget_project` job on `project.deleted`, and `TrimMessagesJob` (`email.messages.trim`) |
| `server/src/Orvano.Contracts/IAuthEmails.cs` | `IAuthEmails`, `AuthEmailRequest`, `AuthEmailKind` |
| `server/src/Orvano.Wire/Ids/EmailId.cs` | The `eml` ID |
| `server/src/Orvano.Wire/Events/EmailEvents.cs` | `SmtpSettingsUpdated`, `SmtpSettingsDeleted`, `AuthTemplateUpdated`, `AuthTemplateReset` |
| `server/src/Orvano.Wire/Api/` or the module | The request and response types, with XML docs |
| `server/src/Orvano.Host/Program.cs` | Registers and maps the module |
| `server/src/Orvano.AppHost/AppHost.cs` | The `mailpit` container (SMTP and web UI endpoints), not wired into `orvano` |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | `Orvano.Email` in `OrvanoMeters` |
| `server/tests/Orvano.IntegrationTests/` | `MailpitContainer` (Testcontainers) and `MailpitClient` (its HTTP API), the probe that calls the seam, the classes in *Critical test scenarios*, `ContractCases`, `ProjectWallTests`, the `{kind}` placeholder in `RoleTests.cs` |
| `server/tests/Orvano.UnitTests/` or the module's tests | `TemplateRenderer`, `TemplateRules`, `SmtpHost`, `RetryPlan`, failure classification |
| `Directory.Packages.props`, Email `.csproj` | `MailKit` |
| `console/src/instance-settings/` | `instance-settings-page.tsx`, `email-section.tsx` (with the inline test form), `smtp.ts` (queries, changes, the Zod form schema) |
| `console/src/auth-email/` | `auth-page.tsx`, `email-templates-section.tsx` (tabs, editor and preview), `templates.ts`, `render.ts` (the browser renderer and sample values), `recent-emails-section.tsx`, `emails.ts` |
| `console/src/app/(console)/(instance)/settings/page.tsx`, `console/src/app/(console)/project/auth/page.tsx`, `console/src/shell/nav.ts` | The two pages; their nav descriptions |
| `console/tests/` | Route mocks for the six paths, Playwright and axe tests |
| `contract/`, `sdks/*/generated/` | Regenerated |
| `deploy/smoke-test.sh` | The Mailpit container on the stack's network, the settings save and the test send |
| `website/src/content/docs/docs/start/email.mdx`, `website/samples/typescript/send-test-email.ts` | The docs page and its sample |

### Data model

Schema `email` (Email module), one baseline migration `InitialEmail` with the whole target below.

**`email.smtp_settings`** (new; instance data, no `project_id`, no wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `singleton` | `boolean` | no | Primary key, default `true`, check `singleton`, so there is at most one row |
| `host` | `text` | no | The `SmtpHost` rule (AC-2) |
| `port` | `integer` | no | Check 1 to 65,535 |
| `security` | `text` | no | Check `IN ('none', 'starttls', 'tls')` |
| `username` | `text` | yes | 1 to 256 characters |
| `password` | `bytea` | yes | `ISecretProtector` output only. Checks: `(username IS NULL) = (password IS NULL)` and `security <> 'none' OR username IS NULL` |
| `from_address` | `text` | no | Spec 0010's email rule |
| `from_name` | `text` | yes | 1 to 100 characters |
| `created_at`, `updated_at` | `timestamptz` | no | From `TimeProvider` |

**`email.auth_templates`** (new, project wall): a row exists only for a kind the project edited.

| Column | Type | Null | Rule |
|---|---|---|---|
| `project_id` | `uuid` | no | Part of the primary key `(project_id, kind)`; the project by ID only |
| `kind` | `text` | no | Check `IN ('verification', 'magic_link', 'passcode', 'password_reset')` |
| `subject` | `text` | no | 1 to 200 characters |
| `html` | `text` | no | 1 to 100,000 characters |
| `text` | `text` | no | 1 to 50,000 characters |
| `created_at`, `updated_at` | `timestamptz` | no | |

**`email.messages`** (new, project wall): one row per auth email.

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`eml`) | no | Primary key; made by the seam, so it is known before the row exists |
| `project_id` | `uuid` | no | Index `(project_id, created_at DESC, id DESC)` for the list |
| `kind` | `text` | no | The four kinds (check) |
| `to_address` | `text` | no | The recipient as given to the seam |
| `user_id` | `uuid` | yes | The user, when the caller named one |
| `status` | `text` | no | Check `IN ('queued', 'sent', 'failed')` |
| `attempts` | `integer` | no | Default 0, check `>= 0` |
| `error` | `text` | yes | The last SMTP error, at most 1,000 characters |
| `created_at`, `updated_at` | `timestamptz` | no | `created_at` is the seam's `requested_at`. Index `(created_at)` for the trim |
| `sent_at` | `timestamptz` | yes | Set exactly when `status = 'sent'` (check) |

No table holds a link, a code, a rendered body or a password in plain text. Built in templates live in code, not rows.

**Relationships**: the instance has 0 or 1 SMTP settings row. A project has 0 to 4 template rows and any number of email rows. None references another module's table.

**State transitions**: an email row is `queued` (its job has run at least once and may retry), then `sent` or `failed`; both end states are final. A template kind is `default` (no row) or `customized` (a row); update moves it to customized, reset back to default. SMTP settings are `absent` or `saved`.

### Contracts seam

```csharp
namespace Orvano.Contracts;

/// <summary>Sends the built in auth emails (spec 0017). Implemented by the Email module.</summary>
public interface IAuthEmails
{
    /// <summary>
    /// Queues one auth email in the caller's open transaction and returns its ID. It is sent only if the
    /// transaction commits. Throws ArgumentException for a request that breaks the rules of spec 0017, AC-12.
    /// </summary>
    Task<EmailId> QueueAsync(DbConnection connection, DbTransaction transaction, AuthEmailRequest request, CancellationToken cancellationToken);

    /// <summary>Whether the instance has SMTP settings, so a caller can refuse early.</summary>
    Task<bool> IsConfiguredAsync(CancellationToken cancellationToken);
}

/// <summary>One auth email. <paramref name="Link"/> and <paramref name="Code"/> are secrets: never log them.</summary>
public sealed record AuthEmailRequest(ProjectId ProjectId, AuthEmailKind Kind, string To, UserId? UserId, string? Link, string? Code, DateTimeOffset ExpiresAt);

/// <summary>The four built in auth emails.</summary>
public enum AuthEmailKind { Verification, MagicLink, Passcode, PasswordReset }
```

`AuthEmailRequest.ToString()` is overridden to leave out `Link` and `Code`. `To` is a `string` because no `Email` value object exists in `Orvano.Contracts` or `Orvano.Wire` yet; the seam checks it with spec 0010's email rule. The implementation reads the clock once (`requested_at`), makes the `EmailId`, protects `{"link": …, "code": …}` as one `SecretValue`, and enqueues `email.send_auth` (`EnqueueOptions { ProjectId = request.ProjectId }`, no organization, no dedupe key: each call is a new email) with the payload `{email_id, project_id, kind, to, user_id, requested_at, expires_at, sealed}` (`sealed` is base64). `JobDefinition` payloads are "never a secret"; sealed `ISecretProtector` output is the sanctioned exception, since only the project's data key opens it. It requires the connection and transaction to be Npgsql's, as every writer does.

The first `ProtectAsync` for a project makes its data key in its own short transaction on a second connection while the caller's transaction is open. That is safe (spec 0009), and the key stays when the caller rolls back.

### Templates and rendering

**Variables per kind** (required ones in bold; any may appear in any field):

| Kind | Variables |
|---|---|
| `verification` | `app_name`, `email`, **`link`**, `expires_in`, `expires_in_minutes` |
| `magic_link` | `app_name`, `email`, **`link`**, `expires_in`, `expires_in_minutes` |
| `passcode` | `app_name`, `email`, **`code`**, `expires_in`, `expires_in_minutes` |
| `password_reset` | `app_name`, `email`, **`link`**, `expires_in`, `expires_in_minutes` |

`expires_in` is the time the link or code has left when the email goes out, in words (2027-01-01; before, its whole lifetime, which a delayed email overstated), rounded down: up to 90 minutes "N minutes" ("1 minute"), below 48 hours "N hours" ("1 hour"), else "N days" ("1 day"). The server renderer and the console's `render.ts` share these rules and their unit cases.

**Syntax**: `{{`, optional spaces, a name of `[a-z_]+`, optional spaces, `}}`. Nothing else is special: no logic, no filters, no partials, and no escape form. Any other `{{` sequence that does not match is plain text. Validation scans with the same pattern the renderer uses.

**Built in defaults** (in code, English, short and plain):
- `verification`: subject "Confirm your email for {{app_name}}"; a heading, one sentence, a button link to `{{link}}`, the link again as text, "This link expires in {{expires_in}}.", "If you didn't sign up, you can ignore this email."
- `magic_link`: subject "Your sign in link for {{app_name}}"; the same shape with "Sign in".
- `passcode`: subject "Your {{app_name}} code: {{code}}"; the code large and spaced, the expiry, the ignore line.
- `password_reset`: subject "Reset your {{app_name}} password"; the same shape with "Reset password", and "If you didn't ask for this, your password is unchanged."
- HTML: one table layout, inline styles only, no images, no external CSS or fonts, readable without HTML; text parts say the same in plain words.

**Sample values** (preview and test sends): `app_name` the project's name, `email` the test's `to` (the preview uses the signed in account's email), `link` `https://example.com/auth/sample?token=sample`, `code` `123456`, `expires_in_minutes` `15`, `expires_in` `15 minutes`.

**Message**: MimeKit `multipart/alternative` (text, then HTML), `From` built with `MailboxAddress(name, address)` so a name with quotes or non ASCII characters is encoded, never concatenated. The SMTP test email uses fixed text: "This is a test email from your Orvano instance. If you can read it, auth emails will reach your users."

### Flows

Every change reads `TimeProvider` once and uses that time for its row, event and audit row. Settings and template changes run in one `EmailDbContext` transaction and commit through the EF Core commit path (spec 0008). The `smtp_settings.*` events and audit rows carry no organization and no project (instance data); the `auth_template.*` ones carry the tenant's organization and the project, as platform changes do.

**Save SMTP settings** (`smtp_settings.update`, admin): bind the `PATCH` body (`Optional<T>` fields; none sent answers `400`); take a transaction scoped advisory lock on the settings (`pg_advisory_xact_lock`), so two first saves cannot both insert; load the row (or start a new one); apply the sent fields; check the whole result (AC-2); when `password` was sent with a value, `ProtectAsync(SecretScope.Instance, "email.smtp.password", value, "smtp")`; when nothing changed, mark the idempotency key committed and answer the body with no event; else save; write `smtp_settings.updated` (payload `host`, `port`, `security`, `from_address`, `has_password`, `changed`, the list of sent field names) and its audit row; commit; answer the body.

**Delete SMTP settings** (`smtp_settings.delete`, admin): delete the row; when a row went, write `smtp_settings.deleted` and its audit row; when none, mark the idempotency key committed with no event; answer `204`.

**Test SMTP** (`smtp_settings.test`, admin): validate `to` (spec 0010's email rule); read the settings (`409` when none); in a dry run, answer `200` with `sent_at: null` now; otherwise unprotect the password (a failure, such as a lost data key, answers `502` `email.send_failed` "The saved SMTP password can no longer be read. Save it again."), build the test message from `from_name <from_address>`, send with `SmtpSender` under `Email:Smtp:Timeout`; a failure answers `502` `email.send_failed` with the error as `detail`; success answers `200` with `to` and `sent_at`. No transaction is open, so nothing calls `MarkCommittedAsync`: the idempotency middleware stores and replays a `200` and frees the key on a `502`.

**Update a template** (`auth_template.update`, developer): parse `{kind}` (`404` otherwise); in one transaction under the project's wall, take a transaction scoped advisory lock on `(project_id, kind)`, load the project's row or start from the built in default; apply the sent fields (none sent answers `400`); validate (AC-8); when nothing changed, mark the key committed and answer with no event; else upsert; write `auth_template.updated` (payload `project_id`, `kind`, `changed`) and its audit row; commit; answer the template.

**Reset a template** (`auth_template.reset`, developer): delete the row; when a row went, write `auth_template.reset` and its audit row; else mark the key committed; answer `204`.

**Test a template** (`auth_template.test`, developer): parse `{kind}`; read the caller's account email (`IAccountDirectory.GetAsync`); read the settings (`409` when none); read the project's version or the default and the project's name; render with the sample values; in a dry run answer `200` with `sent_at: null`; send from `"<project name>" <from_address>` to the caller's email; answer as the SMTP test.

**Queue an auth email** (`IAuthEmails.QueueAsync`, in the caller's transaction): validate; protect; enqueue. No `email` table is touched.

**Send an auth email** (`email.send_auth` job, at least once, declared with `JobOptions { MaxAttempts = 100, Timeout = 5 minutes }` so `Email:Send:MaxAttempts` and the expiry, not the job queue, decide when to stop). Every transaction of the job first sets the project's wall (`set_config('orvano.project_id', …, true)`, through the module private `EmailSql.UseProjectAsync`), then holds the project (`email.forget_project` sets the wall only, since its project is already gone):
1. Transaction A: set the wall; `IProjectDirectory.HoldAsync` (false: end the job, nothing written); `INSERT … ON CONFLICT (id) DO NOTHING` the row `queued` with `attempts` 0 and `created_at` = `requested_at`, then read it `FOR UPDATE`. Status `sent` or `failed`: end the job. Read the SMTP settings (none: mark `failed` with "SMTP is not configured on this instance.", commit, end). `now >= expires_at`: mark `failed` with "The email expired before it could be sent." plus the last error when there is one, commit, end. Read the project's template or the default and the project's name. Commit.
2. Outside any transaction: unprotect the sealed variables (a failure means the project's key is gone, so the project is being deleted: end the job, writing nothing) and the password (a failure is a temporary failure, "The saved SMTP password can no longer be read. Save it again."), render, build the message, send with `SmtpSender`.
3. Transaction B: set the wall; hold the project again (false: end); lock the row; success sets `sent`, `sent_at`, `attempts + 1` and clears `error`; a failure sets `attempts + 1` and `error`, then `failed` when the failure is permanent, `attempts` reached `Email:Send:MaxAttempts`, the next wait would pass `expires_at`, or `job.Attempt` is the definition's `MaxAttempts` (the queue's last try), else stays `queued`. Commit, then throw `JobRetryException` with the next wait when it stays queued. A cancellation by the job's own token (shutdown, lost lease) is rethrown before step 3 and counts no attempt; once the sender has answered, step 3 runs on a token of its own, limited to 5 seconds, so a stop at that moment neither loses the outcome nor sends the email twice (2027-01-01); any other unexpected exception takes the queue's default backoff.

The project hold never spans the SMTP conversation, so a project delete waits at most for one short transaction. A crash after the server accepted the email and before step 3 commits sends it again on the next run (at least once), with the same `Message-ID`; the docs say so.

**The SMTP conversation** (`SmtpSender`): MailKit's `SmtpClient` with `none` as `SecureSocketOptions.None`, `starttls` as `SecureSocketOptions.StartTls` (never `StartTlsWhenAvailable`), `tls` as `SecureSocketOptions.SslOnConnect`; `CheckCertificateRevocation = false` set explicitly (revocation lists are often unreachable from servers, and an unreachable list would fail every send; the chain and the host name are still checked); `Authenticate` exactly when a username is saved. Connect to quit runs under a `CancellationTokenSource` linked to the caller's token with `CancelAfter(Email:Smtp:Timeout)`, so the timeout covers the whole send (MailKit's own `Timeout` is per read or write). A cancellation by that timer is a temporary failure, "Timed out at host:port while <step>."; a cancellation by the caller's token (job shutdown, lost lease, request aborted) is rethrown and counts no attempt.

**Failure classification** (`SmtpSender`, by step: connect, authenticate, send): only an `SmtpCommandException` with a `5xx` status and `ErrorCode` `RecipientNotAccepted` or `MessageNotAccepted` is permanent (the address or the message is refused; resending changes nothing). Everything else is temporary, because an admin can fix it: a `5xx` with `SenderNotAccepted` or `UnexpectedStatusCode` (such as `530` authentication required), any `4xx`, `SmtpProtocolException`, `SocketException`, `IOException`, the timeout, `AuthenticationException`, `ServiceNotAuthenticatedException`, `SaslException`, `SslHandshakeException`, and `NotSupportedException` (at connect: "The server does not offer STARTTLS"; at authenticate: "The server does not offer authentication"). The error text is the reply's status code and text for a command error, else a sentence naming the step and `host:port` with the exception's message, cut to 1,000 characters, control characters removed.

**Forget a project** (`email_projects` consumer on `project.deleted`, then the `email.forget_project` job): delete the project's `auth_templates` and `messages` rows. No event.

**Trim** (`email.messages.trim`, daily at 03:50 UTC, `AddSchedule`, `MaxConcurrency = 1`): for each project from `IProjectDirectory.ListAsync`, in a transaction under its wall, delete `messages` rows with `created_at < now - Email:Messages:Retention` in batches of 1,000 until a batch comes back short, as `auth.user_sessions.trim` does. Rows that old are all final (`expires_at` is at most 7 days), so the trim does not look at `status`. No function, no grant, no event.

### Console

- **Instance settings** (`/console/settings/`, admin only, unchanged gate): the page's description becomes "Email settings for this instance. Domains, GitHub, backups and updates come later." An "Email" section with: Host, Port (default 587 shown as a placeholder), Security (select: "STARTTLS (port 587)", "TLS (port 465)", "None (no encryption)"), Username, Password (type password; when saved, the placeholder "Saved. Leave blank to keep it." and a "Remove saved password" checkbox), From address, From name. Save (disabled while unchanged). "Send test email" with a "Send to" field starting as the account's email; the button is disabled with a short reason while settings are unsaved or the form has changes. The result is a `role="status"` success line or a `role="alert"` error box with the SMTP error in monospace and the hint. "Remove SMTP settings" (destructive, `ConfirmDialog`) when settings exist. Field errors from `400` land on their fields. Username and password are saved together: clearing the username asks to remove the password too.
- **Auth** (`/console/project/auth/?project=`): the page's description stays. Section "Email templates": a tab list (or segmented control) of the four kinds, each tab showing "Customized" in words when customized. For the chosen kind: Subject, HTML (monospace textarea), Text (monospace textarea), the variables as a list (`{{link}}` required), Save, "Reset to default" (`ConfirmDialog`, only when customized), "Send test email" (to the signed in account's email, named beside the button). The preview sits beside the editor on wide screens and below it on narrow ones: an `iframe` with `sandbox=""` and `srcdoc` for the HTML, the `srcdoc` prefixed with `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:">` so a template cannot load remote images or CSS in the viewer's browser (the console has no CSP of its own), a `pre` for the text, and the rendered subject; it updates as you type (debounced 300 ms) with the browser renderer and the sample values. Unsaved changes warn before switching kind. When `smtp_configured` is false, a notice at the top of the section; admins get a link to Instance settings. Section "Recent emails": a table (Time, Kind, To, Status as a word with an icon, Attempts), newest first, "Load more" for the next page, a failed or retrying row shows its error under it; an empty state says no auth emails have been sent yet. Viewers see fields read only and no Save, Reset or test.

### API surface

All are `management`, under `/v1`, problem+json errors, and every `POST`, `PATCH` and `DELETE` honors `Idempotency-Key` and `Orvano-Dry-Run`.

| Path (name) | Method | Key inputs | Key outputs | Access | Key errors |
|---|---|---|---|---|---|
| `/email/smtp` (`smtp_settings.get`) | GET | | settings body | admin | |
| `/email/smtp` (`smtp_settings.update`) | PATCH | `host`, `port`, `security`, `username`, `password: SecretValue`, `from_address`, `from_name` (all optional, `Optional<T>`) | settings body | admin, CSRF | `400` |
| `/email/smtp` (`smtp_settings.delete`) | DELETE | | `204` | admin, CSRF | |
| `/email/smtp/test` (`smtp_settings.test`) | POST | `to: string` (req) | `to`, `sent_at` | admin, CSRF | `409` `email.smtp_not_configured`, `502` `email.send_failed`, `400` |
| `/email/auth_templates` (`auth_template.list`) | GET | | `templates[]`, `smtp_configured` | viewer, project | |
| `/email/auth_templates/{kind}` (`auth_template.get`) | GET | `kind` | template | viewer, project | `404` `email.template_not_found` |
| `/email/auth_templates/{kind}` (`auth_template.update`) | PATCH | `subject`, `html`, `text` (all optional) | template | developer, project, CSRF | `404`, `400` |
| `/email/auth_templates/{kind}` (`auth_template.reset`) | DELETE | `kind` | `204` | developer, project, CSRF | `404` |
| `/email/auth_templates/{kind}/test` (`auth_template.test`) | POST | none (sends to the caller's account email) | `to`, `sent_at` | developer, project, CSRF | `404`, `409`, `502` |
| `/email/messages` (`email_message.list`) | GET | `PageRequest`, `status`, `kind` (opt) | `Page<EmailMessage>` | viewer, project | `400` |

**Bodies**:
- **SMTP settings**: `configured`, `host`, `port`, `security`, `username`, `has_password`, `from_address`, `from_name`, `updated_at` (all but `configured` and `has_password` `null` when not configured; `has_password` is then `false`).
- **Template**: `kind`, `subject`, `html`, `text`, `customized`, `updated_at`, `variables: [{name, required}]`.
- **Template list**: `templates` (four, in kind order), `smtp_configured`.
- **Test result**: `to`, `sent_at` (`null` in a dry run).
- **Email message**: `id`, `kind`, `to`, `user_id`, `status`, `attempts`, `error`, `created_at`, `updated_at`, `sent_at`.

**Error codes** (Email module, registered with `AddErrors`):

| Code | Status | Title | Detail and hint |
|---|---|---|---|
| `email.smtp_not_configured` | 409 | SMTP is not set up | No SMTP settings are saved on this instance. Hint: an admin saves them in Instance settings, Email |
| `email.send_failed` | 502 | The email could not be sent | The SMTP error (AC-4). Hint: check the host, port, security and credentials in Instance settings, then send a test again |
| `email.template_not_found` | 404 | No such email template | The kind is not one of the four. Hint: use `verification`, `magic_link`, `passcode` or `password_reset` |

### Events

Payload types in `Orvano.Wire/Events/EmailEvents.cs`, registered by the Email module. Each writes an audit row with the same action and time; none holds a password, a link or a code.

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `smtp_settings.updated` | `smtp_settings.update` | `host`, `port`, `security`, `from_address`, `has_password`, `changed` | `smtp_settings`, no ID, no project; `before` and `after` `{host, port, security, username, from_address, from_name, has_password}` (`before` `null` on the first save) |
| `smtp_settings.deleted` | `smtp_settings.delete` | `host`, `from_address` | `smtp_settings`; `before` as above, `after` `null` |
| `auth_template.updated` | `auth_template.update` | `project_id`, `kind`, `changed` | `auth_template`, ID the kind, the project; `before` and `after` `{subject, customized}` |
| `auth_template.reset` | `auth_template.reset` | `project_id`, `kind` | `auth_template`; `before` `{subject, customized: true}`, `after` `{customized: false}` |

The actor is the console account. The SMTP `from_address` and `username` are instance settings, not end user data, so they may appear in audit rows.

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| SMTP get | `configured`, `has_password` | Whether the row exists; whether `password` is not null |
| SMTP test | The password used | `UnprotectAsync(SecretScope.Instance, "email.smtp.password", row.password, "smtp")` |
| SMTP test | `From` | `from_name` and `from_address` of the row |
| SMTP test | `to` | The request body (the console fills it from the session's `email`, `GET /v1/account/session`) |
| Template test | `to` | `IAccountDirectory.GetAsync(caller).Email` |
| SMTP test, template test | `sent_at` | `TimeProvider` after the server accepted the message |
| Template list and get | Each kind's `subject`, `html`, `text` | The project's `auth_templates` row, else `BuiltInTemplates` |
| Template list | `smtp_configured` | Whether the SMTP row exists |
| Template list and get | `variables` | `TemplateRules` for the kind |
| Template test, auth send | `app_name` and the `From` name | `IProjectDirectory.FindAsync(project).Name`, read at render time |
| Template test, preview | `link`, `code`, `expires_in_minutes`, `expires_in` | `SampleValues` (`https://example.com/auth/sample?token=sample`, `123456`, `15`, `15 minutes`) |
| Preview | `email`, `app_name` | The session's account email; the project from `useProject()` |
| Auth send | `email` | `AuthEmailRequest.To` |
| Auth send | `link`, `code` | The sealed payload, `UnprotectAsync(SecretScope.ForProject(project), "email.auth.variables", sealed, email id)` |
| Auth send | `expires_in_minutes` | The whole minutes from the moment of the send to `expires_at`, at least 1. Rounded down, except that the first 30 seconds of a minute are forgiven, so an email that goes out at once says "15 minutes" and not "14" (2027-01-01) |
| Auth send | `expires_in` | The words rule in *Templates and rendering*, from `expires_in_minutes` |
| Auth send | Which template | The project's row for the kind at send time, else the default (an edit between queue and send applies) |
| Auth send | `Message-ID` | `<` + the `eml_…` ID + `@` + the domain part of `from_address` + `>` |
| Email row | `id`, `created_at` | The seam's `EmailId.New()` and `requested_at`, carried in the payload |
| Email row | `error` | `SmtpFailure.Text` of the last attempt |
| Retry | The next wait | `RetryPlan` (15 seconds, 1, 2, 5, then 10 minutes) by the row's `attempts` |
| Job | When it is the last try | `JobContext.Attempt == 100` (the definition's `MaxAttempts`) |
| Email list | `to`, `status`, … | The row's columns |
| Trim | The cut off | `now - Email:Messages:Retention` |
| Events | `occurred_at` and timestamps | One `TimeProvider.GetUtcNow()` per change |

### Key invariants

- At most one SMTP settings row; username and password are both set or both null, and `security` `none` never has them (checks).
- The SMTP password, a link and a code exist in plain text only in memory, for one send.
- An email row is final once `sent` or `failed`; no job sends an email whose row is final or whose `expires_at` passed.
- An auth email is sent only if the caller's transaction committed (the job is in it).
- Every stored template passes `TemplateRules` for its kind, so rendering never meets an unknown or missing required variable.
- A template row and an email row belong to exactly one project and are visible only under that project's wall.
- No transaction spans two modules: the seam writes `core.jobs` only; the job writes `email` tables only.

### Security model

- **Who may do what**: admins read, change, delete and test the SMTP settings (instance settings, spec 0011). Any project member reads its templates and its email list; developers and admins edit, reset and test templates. API keys and user tokens reach none of it (`management` only). Feature 20 and 23 endpoints reach the sending only through the seam.
- **The SMTP password**: write only (`SecretValue`, `writeOnly` in the contract), protected under the instance data key, never in a body, an event, an audit row, a log or the idempotency store.
- **Links and codes**: sealed under the project's data key in `core.jobs`, unsealed only in the job for the send, never in `email.messages`, logs or errors. Their lifetime is the caller's `expires_at`, which also ends retries.
- **SMTP errors**: shown only to admins (test) and project members (email list); cleaned of control characters and capped. MailKit's messages carry no password. A refused reply may echo the recipient address, so the `Warning` log of a failed attempt holds the step and the status code, never the error text.
- **Header injection**: subjects refuse line breaks on save and lose them at render; names and addresses go through MimeKit's types.
- **Template HTML in the console**: shown only in a `sandbox=""` frame (no scripts, no same origin) with a `default-src 'none'` policy in its `srcdoc`, so a template cannot act on the console or make the viewer's browser fetch anything.
- **Where SMTP may point**: any host the admin types, including internal addresses. The admin already runs the server, so this grants no new reach; the docs say so.
- **Sending abuse**: the SMTP test is admin only; the template test sends only to the caller's own account email, so a developer cannot use the instance's domain to mail arbitrary HTML to anyone. Both are behind sign in, roles and the normal rate limits; per IP and per email limits on auth sends are feature 27.
- **Personal data**: recipient addresses in `email.messages` (behind the wall, trimmed after 30 days, removed with the project) and in `core.jobs` payloads with the sealed variables (a done job's row goes at once; a dead one stays until the pipeline's dead job trim, and nothing removes a deleted project's job rows earlier; the sealed part cannot be opened once the project's key is gone). Never in the audit log.
- **Compliance scope**: none beyond holding end user email addresses.

### Configuration required

No new environment variable for self hosters and no change to `deploy/.env.example`: SMTP is set in the console. `EmailOptions` under `Email:`, validated at startup (`ValidateOnStart`):

- `Smtp:Timeout`: default `00:00:30`, 5 to 55 seconds; for one whole send (connect to quit). It must stay below `Api:Idempotency:ClaimLock` (default 1 minute), or a repeated request could take over the claim while the first still sends; startup refuses a timeout that is not shorter.
- `Send:MaxAttempts`: default `8`, 1 to 20.
- `Messages:Retention`: default `30.00:00:00`, 1 to 365 days.

The AppHost adds a `mailpit` container (`axllent/mailpit` at a pinned tag, the same tag as the tests' `MailpitContainer`, whose chaos and `MP_SMTP_AUTH` options are checked against that tag; SMTP on 1025, web UI on 8025) for contributors, who save `host` `localhost`, `port` the SMTP endpoint's host port, `security` `none` in the console. Constants: the retry plan, the 1,000 character error cap, the 7 day `expires_at` limit, the batch of 1,000 for the trim.

### Observability

- `EmailMetrics` (`Orvano.Email`): `orvano.email.sends` (counter, tagged `kind` (the four, or `smtp_test`, `template_test`) and `result` `sent`, `retry` or `failed`), `orvano.email.send.duration` (histogram, seconds, tagged `result`).
- Logs at `Information`: settings saved or deleted, a template updated or reset, an email sent (email ID, kind, project). At `Warning`: a failed attempt (email ID, attempts, the step and the SMTP status code, not the error text). No log line holds the password, a link, a code or a body.

### Docs site

`/docs/start/email/`: what SMTP Orvano needs and where to set it (Instance settings, Email), the three security modes and their usual ports, testing the settings and reading the error, the four auth emails and their variables, editing and resetting a template, the recent emails list and the 30 day retention, at least once sending, and that a local relay with no TLS takes `security` `none` and no password. One compiled sample through `<Sample>`: `send-test-email.ts`, which runs in the browser on the console's own address signed in as an admin (like `list-audit-events.ts`), sends `POST /v1/email/smtp/test` with the `Orvano-Csrf` header and an `Idempotency-Key`, and shows `detail` from an `email.send_failed` problem.

### Critical test scenarios

- SMTP settings (`SmtpSettingsTests`): get before and after save; first save, partial save, password kept, replaced and removed; the stored `password` column opens with the purpose and differs from the text; validation of each field and the `none` with credentials case; events and audit rows; delete and delete of nothing, verifies **AC-1**, **AC-2**, **AC-5**
- Test sends (`SmtpTestSendTests`, Mailpit): success arrives with the right `From`, subject and both parts; no settings `409`; a lost data key gives the "Save it again" `502`; failures each give `502` with the right text: closed port, wrong password (Mailpit with `MP_SMTP_AUTH`), STARTTLS required on a plain server, a refused recipient (Mailpit's chaos triggers), a timeout (a listener that never answers); dry run sends nothing; a replayed key after a `200` sends once, a key reused after a `502` sends again, verifies **AC-3**, **AC-4**, **AC-18**
- Templates (`AuthTemplateTests`): list defaults; update, the copy of untouched fields, unknown and missing variables, sizes, a subject with a line break; reset and reset of nothing; an empty `PATCH` and a `PATCH` that changes nothing; another project unchanged; template test send arrives from the project's name at the caller's own address, verifies **AC-7**, **AC-8**, **AC-9**, **AC-10**
- Rendering (unit, `TemplateRendererTests`, `TemplateRulesTests`, `MessageBuilderTests`, `ExpiresInTests`, `SmtpFailureTests`): spacing in braces, the `expires_in` words at each boundary, the classification table by step and `ErrorCode`, HTML encoding in `html` only, line breaks in `subject`, a non matching `{{` kept, the MIME structure and headers, a quoted or non ASCII `From` name, verifies **AC-11**
- The seam (`AuthEmailQueueTests`, `PipelineTestHost`, Mailpit): a probe queues each kind in a transaction; rolled back queues nothing; committed sends with the right link or code and subject; the `core.jobs` payload holds no link or code; each bad request throws; dry run, verifies **AC-12**, **AC-13**
- Failures and retries (`AuthEmailRetryTests`, `ManualClock`): a closed port retries on the plan then fails at `MaxAttempts`; the job's last try marks the row `failed`; a timeout counts as an attempt and a job token cancellation does not; expiry ends retries and a job run after expiry sends nothing; a `5xx` recipient fails at once; no settings fails; a sent row is not sent again; a project deleted before the job ends it, verifies **AC-14**
- List, wall and cleanup (`EmailMessageTests`, `ProjectWallTests`): order, paging, filters, another project's rows invisible to the API and to raw SQL; the trim; `project.deleted` removes templates and rows; no events written, verifies **AC-15**, **AC-16**
- Leaks (`EmailLeakTests`, logs at `Debug`), verifies **AC-17**
- Marks (`RoleMatrixTests` in `RoleTests.cs`, `RoleCoverageTests`, contract cases, the `403` and `401` cases), verifies **AC-6**, **AC-18**
- Options and metrics (`StartupValidationFailure` per setting, including a `Smtp:Timeout` not below `ClaimLock`, `MeterListener`), verifies **AC-21**
- Console (Playwright and axe, route mocks): the Email section empty, saved, test success and failure, remove; the templates section for a developer and a viewer, preview, save errors on fields, reset, test, the not configured notice, recent emails with a failed row, verifies **AC-19**, **AC-20**
- The docs build with its sample, the contract and SDK checks, the smoke test, verifies **AC-22**

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 20. Email + password sign in | Calls `IAuthEmails.QueueAsync` with `Verification` and `PasswordReset` inside the transaction that stores the token's hash; builds the `link` (where it points, and the redirect to the app) and picks `expires_at`; may call `IsConfiguredAsync` to answer early when no SMTP exists |
| 23. Magic link & email passcode | The same with `MagicLink` (a `link`) and `Passcode` (a `code` of 4 to 12 `A` to `Z`, `0` to `9`) |
| 27. Auth abuse protection | Per IP and per email limits on the endpoints that queue auth emails. Done by spec 0026 (AC-7): `email_per_ip` and `email_per_email` |
| 28. User management & labels | Deleting a user also deletes that user's `email.messages` rows (by `user_id` and address), and the Auth page gains Users and Sign in methods beside this spec's sections. Done by spec 0027 (AC-8, AC-17): the `user.deleted` consumer; Users and Sign in methods are Auth tabs, and this spec's sections moved to `/console/project/auth/emails/` |
| 64. Email sending & topics | The per project SMTP override (the seam then reads the project's settings first); sends to users, lists and topics may reuse `SmtpSender` and `MessageBuilder` |
| 65. Email templates, scheduling & log | General templates may replace `TemplateRenderer` (keeping `{{ name }}` meaning the same); the delivery log may widen `email.messages` (kinds, `scheduled`), with the console Email page |
| 76. MCP full tool set | `send_test_email` calls `smtp_settings.test` |
| 93. Install script & server init | Asks for SMTP and saves it through `PATCH /v1/email/smtp` after the claim, since SMTP lives in the database |
| 94. Setup check | Its test email step calls `smtp_settings.test` |
| 102. Console account emails | Emails invite links and console password resets with the instance `from_name`, reusing `SmtpSender` and `MessageBuilder`, and adds the canonical public URL setting their links need. Done in spec 0024 |

## Build plan

Tracer Bullet: step 1 runs one thin thread from the console's Instance settings through a saved, encrypted SMTP setting to a test email that arrives in Mailpit (or shows the SMTP error); each later step thickens one strand.

1. The thread: the Email module with `InitialEmail` (all three tables, the wall on two), `EmailOptions`, `EmailErrors`, MailKit, `SmtpHost`, `SmtpSettings` with the password through `ISecretProtector`, `SmtpSender` with failure classification, the four SMTP endpoints, their events and audit rows; `MailpitContainer` and `MailpitClient` in the tests; the AppHost's `mailpit`; the console Email section; contract cases, satisfies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-5**, **AC-6**, **AC-19**
2. Templates: `BuiltInTemplates`, `TemplateRules`, `TemplateRenderer`, `MessageBuilder`, `SampleValues`; the five template endpoints, events and audit rows; the console Email templates section with the browser renderer and preview, satisfies **AC-7**, **AC-8**, **AC-9**, **AC-10**, **AC-11**, **AC-20**
3. The seam: `EmailId`, `IAuthEmails` and `AuthEmails`, the `email.send_auth` job with `RetryPlan`, email rows, `email_message.list`, the trim, the `project.deleted` cleanup, the probe tests; the console Recent emails section, satisfies **AC-12**, **AC-13**, **AC-14**, **AC-15**, **AC-16**, **AC-20**
4. Close: the leak test, the role matrix rows, metrics, contract export and SDK regeneration, the smoke test with Mailpit, the docs page and sample, and the changes under *Where this spec changes earlier documents*, satisfies **AC-17**, **AC-18**, **AC-21**, **AC-22**

## Consequences

**Positive**:
- Sign in methods queue an auth email with one call inside their own transaction; SMTP, templates, retries and records are not their concern.
- An admin finds a broken SMTP setting from the test button, and a developer finds a failed email from the Auth page, both with the server's own words.
- No password, link or code sits in plain text in the database, the job queue or the logs.
- Features 64, 65 and 102 start from a working sender, message builder and email record.

**Negative / tradeoffs**:
- One more module, schema and package (MailKit), and a second container (Mailpit) for contributors and tests.
- The template test sends only to the caller's own address, so a developer cannot send a sample to a colleague's inbox.
- Sending is at least once: a crash between the server's acceptance and the row update sends a second copy.
- The `queued` row appears only when the job first runs (usually within a second), not at the moment of the request; a job that dies on a broken payload before step 1 leaves no row at all.
- The console preview renders in the browser, a second copy of the renderer's rules; a test send is the real proof.
- SMTP settings live in the database, so a fresh instance cannot send email until an admin saves them (the install script will, feature 93).
- Email records are a named exception to the outbox rule: no webhook or realtime event says an auth email failed.

**Neutral**:
- A new ID prefix (`eml`), three error codes, four events and ten operations in the contract.
- The console's Instance settings and Auth pages stop being stubs, each with only this feature's sections for now.
- Feature 102 is enrolled in the scope for the console account emails earlier specs handed here.

## Follow-up

- [x] Enroll feature 102, Console account emails (M2, Beta, needs a decision), and repoint the handoffs of specs 0010 and 0011 to it.
- [x] Record in `server/AGENTS.md`: the `mailpit-integration` skill, and as declined the MailKit skill (none exists) and the Mailpit MCP servers (community, unvetted). For `/sync`.
- [ ] A "skip certificate check" option for self signed relays, if self hosters ask for it.
