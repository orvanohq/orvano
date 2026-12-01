# Verify: Instance admin and console sign in · spec 0010 · updated 2026-12-01 · verified 2026-12-01

_Steps derived from spec 0010 acceptance criteria and its value sourcing table. `/check verify` runs these; `/test` locks the durable ones._

## UI / manual

Run the stack (`deploy/`, Compose) or a local host with a fresh database, then open the console in Chrome.

- [x] Fresh instance: open `/console/members/` → lands on `/console/setup/` → AC-16
- [x] Read the token with `docker compose logs orvano | grep "setup token"` → exactly one `Warning` line holding `XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX` and `/console/setup/` → AC-2
- [x] Restart `orvano` before claiming → a different token is logged; the old one answers "The setup token is wrong" → AC-2, AC-3
- [x] Type the token in lower case with spaces, `o` for `0` and `l` for `1`, fill the form, submit → "Finishing setup" briefly, then the Projects page with the account menu (initials) → AC-3, AC-4, AC-16
- [x] Open the setup form again in a new private window after the claim → it leads to sign in; a claim sent anyway answers "already set up" → AC-1, AC-3
- [x] Submit the setup form empty → field errors, focus on the setup token; a password of 11 characters, or equal to the email → its field error → AC-5, AC-16
- [x] Account menu → shows name and email; Sign out → `/console/sign-in/?next=...`; the old cookie value then gets `401` → AC-13, AC-16
- [x] Sign in with the email in capitals and outer spaces → returns to `next`; `?next=//evil.example/` and `?next=/other/` go to the Projects page → AC-6, AC-16
- [x] Five wrong passwords for the admin email → the sixth try, even with the right password, shows "Too many failed sign ins" and a wait of about 15 minutes; another email still gets "wrong" → AC-7
- [x] Change password with a wrong current password → "The current password is wrong"; with the right one → "Done", other browsers are signed out, this one stays → AC-14
- [x] Sign out everywhere (after its confirm) with two browsers signed in → both lead to sign in → AC-13
- [x] Stop Postgres while signed in → the console shows "Can't reach Orvano", counts down and retries; start Postgres → it recovers → AC-16
- [x] Open the console over plain HTTP at a LAN address (not localhost) → setup and sign in show "This page needs HTTPS" instead of the form → AC-9, AC-16
- [x] Keyboard only: Tab through both forms and submit with Enter; open the account menu with the keyboard; focus returns to the menu button after a dialog closes → AC-16
- [x] Both themes: setup, sign in, the account menu and its dialogs read well in light and dark → AC-16
- [x] Contributor AppHost: `dotnet run --project server/src/Orvano.AppHost`, open the `console` resource, claim with the token from the `orvano` logs, sign in → works through the dev proxy → AC-17

## Commands

- [x] `dotnet test --solution Orvano.slnx` → all pass (SetupTests, SignInTests, SessionTests, OrganizationSetupTests, AuthThreadTests, the leak test, contract cases) → AC-1 to AC-15, AC-18
- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` → "The contract is current" → AC-11
- [x] `python3 -c "import json;d=json.load(open('contract/openapi.json'));print(d['components']['securitySchemes'])"` → the `session` cookie scheme; anonymous operations have `security: []` → AC-11
- [x] `deploy/smoke-test.sh` → passes, including "Spec 0010, AC-17" (claim through Caddy over HTTPS, session read, sign out) → AC-9, AC-17
- [x] `docker compose exec orvano dotnet Orvano.Host.dll account list` → one row: email, name, creation time → AC-15
- [x] `docker compose exec -T orvano dotnet Orvano.Host.dll account reset-password --email <admin> --password-stdin <<< 'a new long password'` → exit 0, sessions ended; an unknown email exits 1; a short password exits 2 → AC-15
- [x] `docker compose exec orvano dotnet Orvano.Host.dll account reset-password --email <admin>` on a terminal → asks twice without echo; a mismatch changes nothing → AC-15
- [x] `curl -sk https://localhost/v1/account/session` → `401 auth.required`; `curl -sk https://localhost/v1/contract/errors` → `200` → AC-11
- [x] Set `ORVANO_SETUP_TOKEN=SHORT` and start → `orvano` stops, naming `Auth:SetupToken` but not the value → AC-2
- [x] `pnpm --filter @orvano/console build && pnpm --filter @orvano/console test:e2e` → all pass (gate, forms, menu, axe) → AC-16
- [x] `pnpm --filter @orvano/website build && pnpm --filter @orvano/website test:e2e` → all pass; `/docs/start/first-run/` exists and every new error code has an anchor → AC-19
- [x] In psql: `SELECT length(token_hash) FROM auth.account_sessions` → 32, never the cookie value; `SELECT password_hash FROM auth.accounts` → starts `$argon2id$v=19$m=65536,t=3,p=1$` → AC-5, AC-8

## Value sourcing

- [x] `claimed`: delete nothing, claim, then `GET /v1/setup` → `true`; with Postgres stopped after the claim it still answers `true` (from memory) → AC-1, AC-8
- [x] The token: unset → random per start; `ORVANO_SETUP_TOKEN` set → that value claims, and the log line omits it → AC-2
- [x] `email_normalized` and the throttle key: sign in as `ADMIN@Example.COM ` and `admin@example.com` → the same account and one counter row → AC-6, AC-7
- [x] `expires_at` and `Max-Age`: the claim's cookie `Max-Age` is 2,592,000 (30 days); `expires_at` in the session body is 30 days after `created_at` → AC-8, AC-9
- [x] `idle_expires_at`: equals `last_seen_at` plus 7 days, and moves only when `last_seen_at` is written (at most every 5 minutes) → AC-8
- [x] `organization` and `role`: `null` in the claim's answer; after the setup job, the organization and `admin` → AC-4
- [x] Organization `slug`: claim with "Acme Corp!!" → slug `acme-corp`; with "!!" → `orvano` → AC-4
- [x] `csrf_token`: changes after a password change, and the old one is refused → AC-10, AC-14
- [x] Expected origin behind Caddy: a change from the console over HTTPS passes; the same with `Origin: https://evil.example` answers `auth.csrf_failed` naming both origins → AC-10
- [x] `Retry-After` on the throttle: whole seconds left on the lock, at least 1 → AC-7
- [x] Failed sign in audit: a wrong password for the admin writes `account.sign_in_failed` with actor `anonymous`, the account as target, and the client IP; an unknown email writes none → AC-6
- [x] Session row `ip` and `user_agent`: the caller's address behind Caddy (not Caddy's), and the browser's user agent cut to 512 characters → AC-8

## Acceptance-criteria coverage

- AC-1 … UI 1, 5 · value `claimed` · SetupTests
- AC-2 … UI 2, 3 · commands (pinned token) · value token · SetupTests
- AC-3 … UI 3, 4, 5 · SetupTests (normalized token, wrong token, 20 parallel, dry run, 503)
- AC-4 … UI 4 · value organization, slug · OrganizationSetupTests, AuthThreadTests
- AC-5 … UI 6 · commands (psql) · SignInTests (upgrade), SecretLeakTests
- AC-6 … UI 8 · value email key, failed audit · SignInTests
- AC-7 … UI 9 · value `Retry-After` · SignInTests (throttle)
- AC-8 … commands (psql) · value expiry, idle · SessionTests
- AC-9 … UI 13 · smoke test · SessionTests (cookie, HTTPS guard)
- AC-10 … value csrf, origin · SessionTests (CSRF)
- AC-11 … commands (curl, contract) · SessionTests (deny, anonymous list)
- AC-12 … SessionTests (surfaces)
- AC-13 … UI 7, 11 · SessionTests (sign out)
- AC-14 … UI 10 · value csrf · SessionTests (password change)
- AC-15 … commands (account list, reset-password) · OrganizationSetupTests
- AC-16 … UI 1, 4, 6 to 8, 12 to 15 · console Playwright
- AC-17 … UI 16 · smoke test
- AC-18 … OrganizationSetupTests (trim job and meter)
- AC-19 … docs build and Playwright; the amendment notes in the design spec and specs 0003, 0005, 0006, 0007 and 0009
