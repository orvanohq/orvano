# Verify: Email sending and topics · spec 0054 · updated 2026-12-11

_Steps derived from spec 0054 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Set up once (recommended): run the AppHost (`dotnet run --project server/src/Orvano.AppHost`), which starts Postgres, `orvano`, the console dev server and Mailpit, with `Email__Smtp__AllowPrivateHosts=true`. Claim the instance, create a project, and make a server key with `auth.write`, `email.read` and `email.write`. Save the instance SMTP settings pointing at Mailpit. Make two users, `ada@example.com` and `grace@example.com`, with the key.

## Topics and consent

- [x] `POST /v1/topics` `{"key":"news","name":"News"}` with the key → `201`, `tpc_` ID, `Location`, `subscriber_count` 0; the same key again → `409` `email.topic_exists` → AC-1
- [x] `GET /v1/topics`, `GET /v1/topics/news`, `PATCH /v1/topics/news` `{"name":"Bakery news"}` → `200`; `PATCH` `{}` → `400`; `GET /v1/topics/none` → `404` `email.topic_not_found` → AC-2
- [x] Signed in as ada: `GET /v1/email/subscriptions` lists `news` with `subscribed: false`; `POST /v1/email/subscriptions` `{"topic":"news"}` → `200` `subscribed: true` → AC-4, AC-5
- [x] As ada, `DELETE /v1/email/subscriptions/news` → `204`; then `POST /v1/topics/news/subscribers` with ada's ID and the key → `409` `email.subscriber_opted_out` → AC-3, AC-6, AC-7
- [x] With the key, add grace → `200`; `GET /v1/topics/news/subscribers` shows grace `subscribed` and ada `opted_out`, with no `email`; the console twin shows `email` → AC-7, AC-9
- [x] A key on `GET /v1/email/subscriptions` → `403` `auth.forbidden` → AC-4, AC-23

## Sending

- [x] `POST /v1/emails` `{"user_ids":[ada, grace],"subject":"Your order from {{app_name}}","text":"Hi {{email}}"}` → `201`, `snd_` ID, `estimated` 2; Mailpit gets two emails with the project's name in `From` and no `List-Unsubscribe`; `GET /v1/emails/{id}` ends `done` with `sent` 2 → AC-10, AC-14, AC-15, AC-17
- [x] `{{unsubscribe_url}}` in a user send → `400` naming the variable; an unknown user ID → `422` `email.recipient_not_found` → AC-11, AC-12
- [x] `POST /v1/emails` `{"topic":"news",...}` → `201`, `estimated` 1; grace's email carries `List-Unsubscribe`, `List-Unsubscribe-Post` and the footer with the console link → AC-14, AC-18
- [x] `GET /v1/email/messages?source=send` in the console lists the send's messages with `send_id` → AC-17

## Unsubscribe

- [x] `GET` the `List-Unsubscribe` URL → `200` with `project_name`, `topic_name`, `subscribed: true`, nothing changed; `POST` it with `List-Unsubscribe=One-Click` → `200` `subscribed: false` → AC-19
- [x] A changed token → `404` `email.unsubscribe_link_invalid` → AC-19
- [x] Open the footer's console link in a browser, signed out → the project and topic names and **Unsubscribe**; press it → "You're unsubscribed from Bakery news." → AC-20

## Limits and agents

- [x] Restart with `Email__Sending__DailyRecipientLimit=3`, send to 2 users, then to 2 more → `429` `email.send_limit_reached` naming when room frees up → AC-12
- [x] An agent token with `email.write`: a real `POST /v1/emails` → `403` `agent.approval_required`; with `Orvano-Dry-Run: true` → `200` envelope, nothing queued → AC-13

## Project SMTP

- [x] As the admin, `PATCH /v1/email/project_smtp` to Mailpit with a `from_address` of the project's own → `200`; `POST /v1/email/project_smtp/test` → the test arrives from the project's address; a later send comes from it too → AC-21, AC-22
- [x] With `Email__Smtp__AllowPrivateHosts=false`, the test → `502` `email.send_failed` "The SMTP host resolves to a private address." → AC-21
- [x] `DELETE /v1/email/project_smtp` → `204`; sends go back to the instance settings → AC-21, AC-22

## Console

- [x] `/console/project/email/` as a developer: the Send tab picks users by email or a topic, shows the variables, previews the HTML, confirms with the estimate, then shows the send's counts; **Recent sends** lists it → AC-27
- [x] The Topics tab: create, edit, delete with a confirm, and a topic's subscribers with remove → AC-27
- [x] The SMTP tab as the admin: save, test and remove, and the line saying which settings are used; as a viewer, everything read only → AC-27

## Commands

- [x] `dotnet test --solution Orvano.slnx` → passes, including the email, contract and coverage tests (3,541 tests, none failed) → AC-23, AC-24, AC-25, AC-26
- [x] `contract export --check` and `generate --check` → no drift → AC-28
- [x] `pnpm --filter orvano test:integration` and `dart test -P integration` against the SDK test server → the subscription tests pass → AC-28
- [x] `pnpm --filter @orvano/console test:e2e` → the email and unsubscribe specs pass with axe in light and dark → AC-20, AC-27
- [x] `pnpm --filter @orvano/website test:e2e` → *Sending email* and *Email topics* in the sidebar; samples compile → AC-28
- [ ] `deploy/smoke-test.sh` → the topic email through Caddy carries `List-Unsubscribe` and its one click POST opts out → AC-28 (port 443 was held by another stack here, so the CI Compose smoke job runs it)

## Acceptance criteria coverage

AC-1 to AC-9 topics and consent · AC-10 to AC-17 sending · AC-18 to AC-20 unsubscribe · AC-21, AC-22 project SMTP · AC-23 to AC-28 everything

## Found and fixed

- `/test` found that an unsubscribe link with a character outside base64url in it (a `=`, a `!`) made `UnsubscribeToken.Verify` throw, so the endpoint answered `500` instead of `404` `email.unsubscribe_link_invalid`. It now decodes with the status form that never throws and allows only one spelling of a token, like `SignedLinks`. `EmailSendUnitTests` and `UnsubscribeTests` hold both cases → AC-19
