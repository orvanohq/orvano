# Verify: User management and labels · spec 0027 · updated 2026-12-08

_Steps derived from spec 0027 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

Checked live on 2026-12-08 against `tools/Orvano.SdkTestServer` (real Postgres, Mailpit, the OIDC stub and the host serving the built console, its admin password reset with `account reset-password`).

Set up once: run the stack (`dotnet run --project server/src/Orvano.AppHost`, which starts Mailpit on 8025 and 1025), claim the instance, create a project with a `web` platform `https://app.example.com`, save SMTP settings pointing at Mailpit, and create a server key holding `auth.read` and `auth.write`. Sign up two users with a password (`ada@example.com`, `bo@example.com`) and create one with no email through `POST /v1/users`.

## Commands

- [x] `GET /v1/users` with the key and `GET /v1/auth/users` as a viewer → `200`, the three users newest first, each with `blocked`, `blocked_at`, `last_sign_in_at`, `password_changed_at` and its identities; `limit=1` pages with `cursor`; `search=ADA` finds Ada by email, `search=<Bo's usr_ ID>` finds Bo, another project's ID gives an empty page, `search=%` finds nobody; `label=pro` and `blocked=true` filter; `label=Pro`, `blocked=maybe` or a 255 character search → `400` on the field → AC-1
- [x] `GET /v1/auth/users/{id}` as a viewer → the same body as `GET /v1/users/{id}`; an unknown or another project's user → `404` `user.not_found` → AC-2
- [x] `PATCH /v1/users/{id}` with `{"labels":["pro","beta","pro"]}` → `200`, `labels` `["beta","pro"]`; `user.updated` with `changed` `["labels"]`, the key as actor, and its audit row with `labels` before and after; the same body again → `200`, no event; `labels: null`, `blocked: "yes"` or an unknown field → `400`; `Orvano-Dry-Run: true` → the would be body, nothing written → AC-3
- [x] `labels` with `"Pro"` → `400` `invalid_label` naming index and label; 21 distinct labels → `too_many_labels`; `labels: []` clears; `POST /v1/users` with `labels` stores them and its `user.created` audit diff holds `labels` → AC-4
- [x] Change Ada's email to `ada2@example.com` → `email_verified` `false`, her pending reset and magic links stop working; Bo's email → `409` `user.email_taken`; `email: null` on a user with a password → `400` `password_needs_email`; `email_verified: true` on the no email user → `400` `email_required` → AC-5
- [x] `password` of 7 characters → `400` `too_short`; a good one → `200`, every session ended with reason `password_set`, the new password signs in; `password: null` → sessions ended with `password_cleared`, the password sign in answers `401` → AC-6
- [x] `blocked: true` → Ada's access token answers `401` `auth.session_ended` on the next request and her refresh `auth.refresh_token_invalid`; password, magic link, passcode, reset and `user.create_session` answer `403` `auth.user_blocked` (a wrong password still `401` first); sends to her email answer `202` and Mailpit gets nothing; `blocked: false` → she signs in again → AC-7
- [x] `DELETE /v1/users/{id}` → `204`; `user.deleted` with `sessions_ended`; after the pipeline runs her `email.messages` rows are gone; a new sign up with her email makes a new user; a dry run → `204`, nothing gone → AC-8
- [x] `GET /v1/users/{id}/sessions` → her live sessions newest first; `DELETE …/sessions/{session_id}` ends one (`user_session.ended` reason `ended_by_server`), `DELETE …/sessions` ends the rest; an unknown session → `404` `user_session.not_found` → AC-9
- [x] With the OIDC stub, sign a no email user in with Google; `DELETE /v1/users/{id}/identities/{identity_id}` → `409` `user.last_sign_in_method`; on a user with an email → `204` and `user.identity_removed`; another user's identity → `404` `user.identity_not_found` → AC-10
- [x] Decode an access token → `labels` sorted, `[]` when none; change labels, the next request's `EndUserClaims` holds them, the token's claim catches up after a refresh → AC-11
- [x] `GET /v1/auth/sign_in_methods` → four `true` and `updated_at` `null`; `PATCH` with `{"magic_link":false}` → `200` and `sign_in_methods.updated` with its audit row; a viewer → `403` `auth.role_required`; `null` → `400`; a dry run keeps the settings → AC-12
- [x] `password` off → sign up, sign in, recovery and reset answer `403` `auth.method_disabled` before the limits; change password still works; `magic_link` or `passcode` off refuses their send and sign in → AC-13
- [x] `sign_up` off → password sign up `403` `auth.sign_up_disabled`; a magic link to a new email answers `202` and sends nothing; Google sign in for a new account `403` and the flow is gone; existing users still sign in; `POST /v1/users` still works → AC-14
- [x] Any sign in, and `user.create_session`, sets `last_sign_in_at`; refresh leaves it → AC-15
- [x] A key without `auth.write` on `PATCH /v1/users/{id}` → `403` `auth.scope_required`; a viewer on `PATCH /v1/auth/users/{id}` → `403` `auth.role_required`; a console session on `/v1/users` or a user token on either → `403` `auth.forbidden` → AC-16
- [x] Delete the project → its `auth.sign_in_methods` row is gone after `auth.forget_project`; `dotnet test --project server/tests/Orvano.IntegrationTests -- --filter-class Orvano.IntegrationTests.UserManagementLeakTests` passes → AC-20
- [x] `contract export --check` and `generate --check` → both current; `ReaderTests` counts 100 operations; `deploy/smoke-test.sh` labels a user, finds it by label and reads the sign in methods through Caddy; the docs build shows `/docs/start/users-and-labels/` after Google and Apple sign in and `samples/typescript/manage-users.ts` compiles; the documents in the spec's amendment table carry the change → AC-21, AC-22 (both checks, the docs build and its 69 Playwright tests, and the amendments checked here; the smoke test was not run on this machine because it publishes ports 80 and 443 that parallel sessions share, so the CI `smoke` job covers its spec 0027 step)

## Console

- [x] Project, **Auth** → tabs Users, Sign in methods, Emails, Security; Users is the landing tab; the Emails page now lives at `/console/project/auth/emails/` → AC-17
- [x] **Users** → the table (email or "No email", methods, labels, status badge, created, last sign in); search, label and status filters land in the address (`q`, `label`, `status`) and survive a reload; Load more pages; the empty states (no users, no match with Clear filters) → AC-17
- [x] Open a user → ID with copy, email with verified state, password state with the unverified note and Clear password; edit labels, change email, mark verified, set and clear the password, end one or all sessions, remove an identity, block and unblock, delete by typing the email; each destructive action confirms and returns focus → AC-18
- [x] As a viewer → every section read only with a note; an unknown user ID → not found with a link back → AC-18 (live: shown within 0.2 seconds of the `404`)
- [x] **Sign in methods** → the three methods and sign ups with descriptions, Save sends only the changed fields; the Google and Apple cards with status badges, write only secret fields, native client IDs one per line, the callback URL with Copy, Remove confirmed, field errors on their fields → AC-19
- [x] By keyboard only, and with axe in light and dark (`pnpm --filter @orvano/console test:e2e`) → AC-17 to AC-19

## Value sourcing

Every value these steps read comes from the spec: the filters and body fields from AC-1 and AC-2, the label rules from AC-4, the refusal codes from AC-5 to AC-14, the metric names and tags from AC-20, the operation count from AC-21.
