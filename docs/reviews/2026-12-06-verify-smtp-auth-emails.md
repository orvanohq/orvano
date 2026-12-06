# Verify, SMTP and auth emails (feature 19, spec 0017), 2026-12-06

**Branch**: `feat/smtp-auth-emails`, from commit `bf685aa`, plus the milestone 4 work and the fixes below
**Steps**: `docs/specs/0017-smtp-auth-emails/verify.md` (15 UI, 22 Commands, 5 Value sourcing)
**Build approach**: Tracer Bullet (root `AGENTS.md`; the scope row sets no override). So every strand had to be real: real SMTP servers (Mailpit), the real host, real Postgres, the real console.

## /check verify SMTP and auth emails · PASS

**42 of 42 steps met with evidence. All 22 acceptance criteria met, and every specced surface is built.** Three problems were found and fixed during the run (below).

Two parts were proven through the integration suites instead of the live host, and you should know which:

- **The auth email seam (AC-11 to AC-14).** Nothing in the product calls `IAuthEmails` yet; features 20 and 23 will. `AuthEmailQueueTests`, `AuthEmailRetryTests` and `EmailMessageTests` drive the real host code, the real job runner, real Postgres and a real Mailpit: 15 of 15 passed. The live host covered everything around the seam: the list, filters, paging, the wall, the trim schedule, project cleanup and Recent emails, on seeded rows.
- **A wrong password answering `535` (part of AC-4).** Locally the only SMTP server that asks for a password is Mailpit with a self signed certificate, and the live host (rightly) refuses it: "The TLS handshake with localhost:11026 failed: the certificate was not trusted". `SmtpTestSendTests.A_wrong_password_answers_the_servers_refusal_without_the_password` covers the `535` against a real Mailpit with only the certificate check relaxed, and passed.

Next: feature 19 is `Alpha`, so verify is its last box.

### Found and fixed

- **The `orvano` image could not build.** `deploy/orvano.Dockerfile` restores from project files only and did not copy `Orvano.Modules.Email.csproj`, so `dotnet publish` found no restore output for the new module. Seen in the Compose smoke test. Fixed by copying it with the other modules; the smoke test then passed, including the new spec 0017 step.
- **Two pipeline tests still listed the old set.** `SchedulerTests` lists every code schedule and `EventConsumerTests` counts every consumer's bookmark; neither knew `email.messages.trim` or `email_projects`. Both now include them.
- **The docs sidebar test** did not expect the new Email page. It now does.

## How it ran

- A fresh Postgres 17 container (port 55433) and the real `orvano` host (`dotnet run --no-build --no-launch-profile`, Development, logs at `Debug`) on `http://localhost:5199`, serving the console build from `console/out`.
- Three Mailpit containers (`axllent/mailpit:v1.34.1`): plain, with `MP_SMTP_AUTH` and STARTTLS, and one allowing only `@allowed.example.com` recipients. A small Python listener that accepts and never answers stood in for a dead server, and a closed port for a refused connection.
- The instance was claimed with the logged setup token. A developer and a viewer were invited and accepted through the API. Projects Storefront, Other and Temp were made.
- `curl` and `jq` drove the API; `psql` read the database; Mailpit's API showed what arrived.
- The console was driven in the built in browser as the admin; a Playwright script with `@axe-core/playwright` ran axe on both pages in light and dark, as the admin and as the viewer.
- A second run exported metrics over OTLP (`http/protobuf`, a 3 second interval) to a small receiver.
- Evidence (ledgers, bodies, logs, metric exports) is in the session scratchpad, not committed.

Suites:
- `dotnet test --project server/tests/Orvano.IntegrationTests`: 821 of 826 on the first full run; the 5 were the two pipeline tests above and one Postgres container startup error under load. After the fixes those classes and the email classes passed (13 of 13, then 82 of 82 with `RoleMatrixTests`, `RoleCoverageTests` and `ContractCaseTests`).
- Unit tests 486 of 486; architecture tests 105 of 105.
- `pnpm --filter @orvano/console exec playwright test`: 262 passed.
- `pnpm --filter @orvano/website build` and `test:e2e`: 60 passed after the sidebar fix.
- `contract export --check`: "The contract is current." `generate --check`: "The SDKs are current."
- `deploy/smoke-test.sh`: "Smoke test passed", including "PATCH /v1/email/smtp -> 200, POST /v1/email/smtp/test -> 200, and the email arrived in Mailpit".

## Highlights of the evidence

- AC-1: `GET /v1/email/smtp` before a save answered `configured: false` with every field `null`; a first `PATCH` without `host` answered `400` "The first save needs a host."; the event and audit diff hold `has_password: true` and no password; the stored password is a sealed `\x0101…` value.
- AC-3: the test email arrived from `Acme Auth <auth@orvano.example.com>`; a dry run answered `sent_at: null` and nothing arrived; one `Idempotency-Key` twice gave one email and `Idempotency-Replayed: true`; after a `502` the same key sent again (a new `request_id`, no replay header).
- AC-4: `550 5.1.0 Requested action not taken: mailbox unavailable`; "Could not connect to localhost:11099: Connection refused"; "Timed out at 127.0.0.1:11028 while connecting." after 30 seconds.
- AC-6: developer and viewer got `auth.role_required` on all four SMTP operations; an API key `403 auth.forbidden`; no caller `401 auth.required`.
- AC-8 to AC-10: the patched subject kept the default html and text; `{{nope}}` and a text without `{{link}}` answered `400` on their fields; the other project stayed on the default; the passcode test arrived from "Storefront" with `123456`; reset answered `204` twice with one `auth_template.reset`.
- AC-15 and AC-16: pages of 10 by `cursor`, newest first; `status=failed&kind=magic_link` gave 8 rows of only that pair; a bad `status` answered `400` on `query`; the other project saw only its own rows, through the API and as the app login under the wall; moving the trim schedule to now removed both 40 day old rows and wrote no event; deleting a project removed its email rows and its customized template.
- AC-17: the live `Debug` log and `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs`, `core.idempotency_keys`, `email.messages` and `email.smtp_settings` hold the SMTP password zero times; `EmailLeakTests` covers links and codes too.
- AC-19 and AC-20: "Sent. The mail server accepted the test email to ada@example.com."; an unsaved change disabled the test with "Save your changes first: the test uses the saved settings."; the error box showed the SMTP answer in monospace; "Saved. Leave blank to keep it." and "Remove saved password"; clearing the username alone answered "The username and password go together."; the remove dialog; the SMTP notice on the auth page; the preview followed the subject; the discard dialog; `{{nope}}` landed on the subject field; "Customized"; the template test arrived with the customized subject; Recent emails showed 25 rows, the errors under failed and retrying rows, an icon on every status, and "Load more" brought the last 5.
- axe found nothing on either page, in light and dark, as the admin and the viewer. The viewer saw "Only admins can change instance settings." and no Save, Reset or test on the auth page, with every field read only. The tab list moves by arrow keys and the brand focus ring shows.
- AC-21: `Email:Send:MaxAttempts=50`, `Email:Messages:Retention=00:00:00`, and `Email:Smtp:Timeout` equal to `Api:Idempotency:ClaimLock` each stopped startup naming the setting; the OTLP export held `orvano.email.sends` (kind `smtp_test` and `template_test`, result `sent`) and `orvano.email.send.duration`.
