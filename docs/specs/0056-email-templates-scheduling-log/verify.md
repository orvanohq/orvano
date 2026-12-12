# Verify: Email templates, scheduling and log · spec 0056 · updated 2026-12-11

_Steps derived from spec 0056 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): run `dotnet run --project tools/Orvano.SdkTestServer` with `Console__RootPath=<repo>/console/out` and `Email__Smtp__AllowPrivateHosts=true` in the environment, after `pnpm --filter @orvano/console build`. It starts Postgres, Mailpit and `orvano`, and its file gives you the server key (every scope), a CLI token (a member credential for the console twins) and the Mailpit URL. Make a user, `ada@users.example.com`, with the key. To sign in to the console, ask for a password reset for `admin@sdk-tests.localhost` and open the link from Mailpit (this ends the CLI token, so do the console last).

## Templates

- [x] `POST /v1/templates` `order-shipped` with `{{order_id}}`, `{{carrier}}`, `{{email}}` and `{{OrderId}}` → `201`, `tpl_` ID, `Location: /v1/templates/order-shipped`, `variables` `["carrier","order_id"]`, `topic_only` false; the same key → `409` `email.template_exists`; key `Order` → `400` on `key` → AC-1, AC-2
- [x] A template using `{{topic_name}}` and `{{unsubscribe_url}}` → `topic_only` true, `variables` []; a 41 character name → `400` on `text` "A variable name is 1 to 40 of a to z and _." → AC-2
- [x] `GET /v1/templates` lists both without `text` and `html`; `PATCH` `{"description":"Weekly"}` → `200`; `PATCH` `{}` → `400`; `GET /v1/templates/none` → `404` `email.template_not_found`; `DELETE` → `204`, then `404` → AC-3
- [x] As a member, `POST /v1/email/templates/order-shipped/test` `{"variables":{"order_id":"T-9"}}` → `200` `{to, sent_at}`; Mailpit gets one email to the member with `T-9` and `[carrier]`; no message row; with `Orvano-Dry-Run: true` → envelope with `sent_at: null` and nothing in Mailpit → AC-4, AC-17

## Sending with templates and variables

- [x] `template` with `subject` → `400` on `template`; unknown template → `404`; the `topic_only` template to `user_ids` → `400` on `template` → AC-5
- [x] No values → `400` on `variables`, code `missing_variable`, naming `{{carrier}}, {{order_id}}`; `{"email":…}` → "Orvano sets {{email}} itself."; a NUL in a value → `400` on `variables` → AC-7
- [x] A send with `order_id` holding a line break and `Bcc: …`, and `carrier` holding `"><script>x</script> {{email}}` → `201` with `template`; Mailpit shows the subject with a space for the line break, the text with the value as written and `{{email}}` not filled, the HTML attribute encoded (`&quot;&gt;&lt;script&gt;`), no `Bcc` → AC-8
- [x] Editing the template's subject after that send changes nothing in the email that went out → AC-6

## Scheduling

- [x] `send_at` one minute ago → `400` "send_at must be in the future"; 31 days ahead → `400` "at most 30 days ahead"; `2026-12-20T09:00:00+01:00` → `201` `scheduled`, `send_at` `08:00:00Z` → AC-9
- [x] Cancel it → `200` `canceled` with `canceled_at`; again → `200`; a sent send → `409` `email.send_not_cancelable`; an unknown ID → `404` `email.send_not_found`; `email_send.canceled` with reason `caller` in `core.events` → AC-13
- [x] A send 25 seconds ahead → `scheduled`, then `done` with `sent` 1, and the email in Mailpit → AC-9, AC-12
- [x] A key schedules a send, then the key is deleted → at its time the send is `canceled` with "The key that made this send was revoked." and reason `creator_lost_access`, nothing in Mailpit → AC-11
- [x] The daily limit by `send_at` both sides of a window, and a topic that grew past it canceled at dispatch: `ScheduledSendTests` (a manual clock; a live run would need a restart with a small limit) → AC-10, AC-12

## Delivery log

- [x] `GET /v1/emails/{send_id}/messages` on the done send → one item with `user_id`, `status: sent`, `attempts: 1`, no address; on a scheduled send → empty page; `?status=nope` → `400` → AC-15
- [x] `GET /v1/email/messages?user_id=…` as a member → only that user's rows, with `to` → AC-14
- [x] An SMTP error that names the recipient is stored and logged as `<recipient>`: `EmailLogTests` (Mailpit accepts everything, so a live failure was not produced) → AC-16

## Everything

- [x] No credential → `401` `auth.required`; a user token on `GET /v1/templates` → `403` `auth.forbidden`; `Idempotency-Key` twice on a create → `201` both; a dry run scheduled send → envelope with `status: scheduled`, nothing stored; a key without `email.read`: `ScopeCoverageTests` → AC-17
- [x] With `Debug` logs, the host log and `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs`, `core.idempotency_keys` hold no recipient address, variable value or script text from these sends (`user.created` holds the user's email by spec 0027's design); template audit rows hold key, name, description and subject, with text and HTML only named in `changed` → AC-19
- [x] Project delete and the trim: `EmailCleanupTests` → AC-18

## Console

- [x] Templates tab lists `digest` (Topic sends only) and `order-shipped` (`carrier`, `order_id`) with the day; the editor shows the template, a sample value `DHL` fills the text preview at once, the HTML preview is an iframe with `sandbox=""` → AC-20
- [x] The editor's **Send test to me** → "Sent. The mail server accepted the test email to admin@…", and Mailpit gets `[order_id]` and `DHL` → AC-4, AC-20
- [x] Send tab: pick the user, **Use a template**, pick `Order shipped (order-shipped)`, values `UPS` and `C-77` fill both previews, **Schedule** starts 2 minutes ahead in the browser's zone, the confirm reads "It goes to 1 user on Fri, Dec 11, 2026, 3:36 PM (America/Los_Angeles)"; Recent sends shows it Scheduled with Cancel and View log; at 3:36 it went out rendered → AC-20, AC-9
- [x] Recent sends **Cancel** on a scheduled send → **Cancel send** → the row shows Canceled → AC-13, AC-20
- [x] Log tab lists the sends' emails with recipient, subject, status and attempts; `&send_id=` shows "Only the emails of the send Soon"; `&status=failed` → "No email matches these filters." → AC-14, AC-20

## Commands

- [x] `pnpm --filter @orvano/console test:e2e` → `email-templates.spec.ts` and `email.spec.ts` pass with axe in light and dark (665 of 668 in the full run; the 3 others, in database, storage and user page specs, pass alone) → AC-20
- [x] `pnpm --filter @orvano/website test:e2e` → 78 passed, *Email templates* and *Scheduling and the log* in the sidebar; `pnpm --filter @orvano/website typecheck` compiles both samples → AC-21
- [x] `contract export --check`, `generate --check`, `ReaderTests` (215 operations) → AC-21
- [ ] `deploy/smoke-test.sh` → the template step sends `order-shipped` with values through Caddy and finds it rendered in Mailpit → AC-21 (left to the CI Compose smoke job)

## Acceptance criteria coverage

AC-1 to AC-4 templates · AC-5 to AC-8 sending with variables · AC-9 to AC-13 scheduling · AC-14 to AC-16 the log · AC-17 to AC-21 everything

## Found and fixed

- The Email page's header still described only send, topics and SMTP; it now names templates, scheduling and the log (`emailNav` in `console/src/shell/nav.ts`).
