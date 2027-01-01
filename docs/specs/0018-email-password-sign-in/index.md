# 0018. Email and password sign in: sign up and sign in at once, verification and reset links that return to the app, a fail open breached password check, and the console's failure lock per project

**Date**: 2026-12-06
**Status**: Accepted

> Amended 2026-12-06 by [spec 0019](../0019-typescript-sdk-core/index.md): the link helper of handoff row 21 is `handleEmailLink`. It clears `orvano_token` and `orvano_action` from the address first, posts only `verify_email` (and spec 0021's `magic_link`), and answers the token of a `reset_password` link, since a reset needs the new password the app asks for.

> Amended 2026-12-06 by [spec 0020](../0020-dart-sdk-core/index.md): the Dart SDK core does row *21, 22. SDK cores* of *Handed to later specs* for Dart. Every method is generated, and `orvano.session.handleLink(link)` reads `orvano_token` and `orvano_action`, verifies an email at once, hands back a reset token, and answers `cleanLink` without the token; clearing the address bar is the Flutter app's (feature 26).

> Amended 2026-12-06 by [spec 0021](../0021-magic-link-passcode/index.md): `user.email_verified` `via` adds `magic_link` and `passcode`; `user.password_changed` `reason` adds `cleared`; `orvano_action` adds `magic_link`. Feature 23 keeps its tokens in a new `auth.sign_in_tokens`, keyed by email, instead of widening `auth.email_tokens`; it reuses `EmailToken`, `RedirectLink`, the resend rule and the `"user_tokens"` limiter. The SDK handoff to features 21 and 22 adds `sendMagicLink`, `signInWithMagicLink`, `sendPasscode` and `signInWithPasscode`, and the link helper handles `orvano_action=magic_link`.

> Amended 2026-12-07 by [spec 0024](../0024-console-account-emails/index.md): the handoff row 102 is done: the console password reset by email calls `PasswordPolicy` with 12 and uses this spec's token shape with its own prefix `orc_`.

> Amended 2026-12-06 by [spec 0022](../0022-google-apple-sign-in/index.md): `user.email_verified` `via` adds `google` and `apple`; the user body adds `identities`; `orvano_action` adds `oauth`, and `RedirectLink` also builds an error redirect carrying `orvano_action` and `orvano_error` with no token; the feature 24 handoff (the unproven password rule) is done by its AC-9, through the prove step spec 0021 made.

> Amended 2026-12-31: text with no NFKC form (it holds U+FFFE) is refused in a new password (`invalid`) and in an email, console accounts included, and matches nobody at sign in, where it costs one hash like any wrong password.

## Summary

This spec adds the first real way for an app's users to sign in: an email and a password. Signing up gives a session at once, and the user carries an `email_verified` flag the app can check; when the app passes a `redirect_url`, Orvano emails a verification link back to that page of the app. A forgotten password is reset from an emailed link that also returns to the app, and the app sends the token back with the new password. Passwords need 8 characters, are hashed with the same Argon2id hasher the console uses, and are checked against known data breaches through a privacy preserving range query (only 5 characters of a hash leave the server) that lets the password through when the breach service cannot be reached. Five wrong passwords lock an email in one project for 15 minutes until feature 27 brings settable limits. For building, this means three changed or new tables in `auth`, seven `client` endpoints, a breach check shared with console passwords, no console screen, and a docs page.

## Requirements

**User stories**:
- As an end user of an app, I want to sign up with my email and a password and be signed in at once, so that I can start using the app straight away.
- As an end user, I want to confirm my email from a link that opens the app, so that the app knows the address is mine.
- As an end user who forgot my password, I want a reset link by email that lets me choose a new one and signs out my other devices, so that I get back in and anyone who knew the old password is out.
- As an end user, I want to change my password while signed in, so that I can replace a weak or shared one.
- As an app developer, I want weak and breached passwords refused, and guessing slowed, without running anything extra, so that my users' accounts are not the easy ones to take over.
- As a self hoster, I want the breached password check to keep working (or step aside) when my server is offline, and to point it at my own copy of the data, so that sign up never depends on someone else's service.
- As a contributor building features 23 to 28, I want the email tokens, the link rule and the password strand in one place, so that magic links, OAuth linking and user management reuse them.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `POST /v1/auth/password/sign_up` (`client`, anonymous, `Orvano-Project`) with `email` and `password` answers `201` with `Location: /v1/auth/session` and the token body of spec 0016, whose session has `sign_in_method` `password` and whose user has the email as given (trimmed), `has_password: true`, `email_verified: false` and `email_verified_at: null`. The user row's `password_hash` is an Argon2id PHC string with `m=65536`, `t=3`, `p=1` over the NFKC normalized password (spec 0010's hasher, under `PasswordHashGate`), and `password_changed_at` is now. `user.created` and `user_session.created` (plus `signing_key.created` when the project had no current key, spec 0016 AC-13) commit with the rows, each with its audit row; `user.created`'s audit diff is `{has_email: true, has_password: true}` and never the email. Without `redirect_url` no email is queued. A dry run runs every check and the breach check, inserts and rolls back (so a taken email still answers `409`), makes no signing key and answers `201` with both tokens `null`.
- **AC-2**: Sign up refuses, writing nothing: an email whose normalized form a user of the same project already has (with or without a password) answers `409` `user.email_taken` (the same email in another project is allowed); an email that breaks spec 0010's email rule answers `400` `request.validation_failed` on `email`; a password shorter than 8 or longer than 256 Unicode scalars (code points) after NFKC normalization (never trimmed or cut), made only of white space, holding a control character, or equal to the email (both trimmed, ignoring case) answers `400` `request.validation_failed` on `password` with code `too_short`, `too_long` or `invalid`. The hint of `user.email_taken` says a user made by a server key gets a password through a reset (AC-12, AC-13). These three password rules, and the breached check of AC-3, hold for every new end user password: sign up, reset (`password`) and change (`new_password`).
- **AC-3**: With `Auth:BreachedPasswords:Enabled` on (the default), every new end user password, and every new console password (the claim, `PATCH /v1/account` and the `account reset-password` host command), is checked against the Pwned Passwords range API: the server sends `GET <RangeUrl><first 5 hex characters of the uppercase SHA-1 of the NFKC password>` with `Add-Padding: true` and `User-Agent: Orvano`, and refuses the password when its remaining 35 characters appear in the answer with a count above 0, answering `400` `request.validation_failed` on the field with code `breached` and a reason that never states the count. Only the 5 character prefix leaves the process; no log line, metric tag, problem body or row holds the prefix, the SHA-1 or the password.
- **AC-4**: When the range request times out (`Auth:BreachedPasswords:Timeout`, 2 seconds by default), cannot connect, answers anything but `200`, or answers a body it cannot read, the password is accepted (fail open), a `Warning` names the host and the reason (at most one a minute), and `orvano.auth.breach_checks` counts `unavailable`. After 5 unavailable checks in a row the check is skipped for 60 seconds (still counted `unavailable`), so an offline instance does not wait 2 seconds on every sign up. Redirects are not followed and an answer over 1 MiB counts as unreadable. With the check off, nothing is sent and the metric counts `off`. A `RangeUrl` set to a mirror is used instead of the public API. The console's 12 character rule (spec 0010) is unchanged.
- **AC-5**: `POST /v1/auth/password/sign_in` (`client`, anonymous, `Orvano-Project`) with an email (any case, outer spaces trimmed) and the right password answers `201` with `Location: /v1/auth/session` and the token body, session method `password`, writing `user_session.created` and its audit row. An unverified user signs in like a verified one; the user body says which. A stored hash with weaker settings is replaced in the same transaction, with no event (spec 0010's named exception).
- **AC-6**: A wrong password, an unknown email, and a user with no password all answer `401` `auth.invalid_credentials` with the same body, and each runs exactly one Argon2id verify (against the dummy hash when there is no hash), so timing does not tell them apart; none writes an event or an audit row; each logs at `Information` with the user ID or "unknown" and counts `invalid` in `orvano.auth.user_sign_ins`. A malformed email is treated as an unknown one (the same `401`, one dummy verify), as the console sign in does. When the hash gate is full, `503` `auth.busy` with `Retry-After: 1`. A dry run verifies and counts the attempt (AC-7), makes no session and answers both tokens `null`.
- **AC-7**: Each sign in attempt, and each password change, is counted before any hash in one atomic statement keyed by the project and the normalized email. The attempt that reaches `Auth:SignIn:MaxFailures` (5) within `Auth:SignIn:FailureWindow` (15 minutes) locks that email in that project for one window from that attempt; while locked, sign in and change answer `429` `auth.sign_in_throttled` with `Retry-After` (whole seconds, at least 1) even with the right password, and run no hash. A success, and a completed reset (AC-13), clears the count after its commit, on a connection of its own; a failed clear is logged and ignored. The same email in another project, and other emails, are unaffected. Twenty parallel wrong attempts with a slow test hasher let at most 5 reach the hasher. The count survives a restart; dry runs count like real attempts.
- **AC-8**: A `redirect_url` is an absolute `http` or `https` URL with no user info, no white space, backslash or control character, and a host with no trailing dot, whose origin matches one of the project's `web` platforms by spec 0012's rule (exact origin, host compared in its punycode form, any port on a loopback host when the platform names none); otherwise `400` `request.validation_failed` on `redirect_url` with code `invalid_format` or `origin_not_registered` (hint: add a web platform for that origin; a new platform reaches other instances within `Projects:OriginsRefreshInterval`). The emailed link is the URL's `AbsoluteUri` with any `orvano_token` and `orvano_action` parameters removed and `orvano_token=<token>` and `orvano_action=verify_email` or `reset_password` added to its query, before any fragment, every other part kept. A link longer than 2,048 characters answers `400` on `redirect_url` with code `too_long` before any write.
- **AC-9**: Sign up with a `redirect_url`, when SMTP is set up, also inserts one email token of kind `verification` (expiring at now plus `Auth:UserEmails:VerificationLifetime`, 24 hours by default) and calls `IAuthEmails.QueueAsync` with `Verification`, the user's email, the link and `expires_at`, in the same transaction, writing `user.verification_requested` and its audit row; the email arrives in Mailpit with the link. With a `redirect_url` and no SMTP settings it answers `409` `auth.email_not_configured` before any hash or write. A sign up that fails after the queue call (a taken email) queues nothing, because the job rolls back with it.
- **AC-10**: `POST /v1/auth/email/verification` (`client`, user caller, `.RequiresNoScope()`, `Orvano-Project`) with `redirect_url` answers `202` and replaces the user's verification token with a new one (the old link stops working), queuing a new email and writing `user.verification_requested`. An already verified user answers `409` `auth.email_already_verified`, a user with no email `409` `user.email_missing`, no SMTP `409` `auth.email_not_configured`. When the user's verification token was made less than 60 seconds ago, it answers `202` with `Retry-After` (the seconds left), makes no token, queues nothing and writes no event. An API key gets `403` `auth.forbidden` from the handler, as spec 0016's `auth.get_session` does. A dry run runs every check, writes nothing and answers `202`.
- **AC-11**: `POST /v1/auth/email/verify` (`client`, anonymous, `Orvano-Project`) with the token of a current verification link answers `200` with the user body (`email_verified: true`, `email_verified_at` now), deletes the token and writes `user.email_verified` (`via` `link`) and its audit row with the user as actor. It starts no session. A token that does not match `^ore_[0-9a-hjkmnp-tv-z]{48}$` answers `400` `auth.email_token_invalid` with no read and no count; one that is unknown, already used, expired, of another kind, of another project, sent to an address the user no longer has, or of a user already verified answers the same code, and every such lookup counts in the `"user_tokens"` limiter (60 a minute per address, then `429` `auth.token_lookups_limited`); a successful lookup does not count. A dry run checks the token, keeps it and answers the user body as it would be.
- **AC-12**: `POST /v1/auth/password/recovery` (`client`, anonymous, `Orvano-Project`) with `email` and `redirect_url` answers `202` with no body whether or not a user has that email. For a user with that email it replaces the user's `password_reset` token (expiring at now plus `Auth:UserEmails:PasswordResetLifetime`, 1 hour by default), queues `PasswordReset` with the link, and writes `user.password_reset_requested` and its audit row (actor `anonymous`, target the user, no email); for an unknown email it writes nothing. When the user's reset token was made less than 5 minutes ago it answers the same `202` (no `Retry-After`, so the answer stays the same for unknown emails), makes no token and queues nothing, so a stranger cannot void a pending link more than once every 5 minutes. A bad `email` or `redirect_url` answers `400`; no SMTP answers `409` `auth.email_not_configured` before the user is looked up. A dry run answers `202` and commits nothing.
- **AC-13**: `POST /v1/auth/password/reset` (`client`, anonymous, `Orvano-Project`) with a current reset token and `password` answers `201` with `Location: /v1/auth/session` and the token body of a new session (method `password`). In one transaction it replaces the hash and `password_changed_at`, sets `email_verified_at` when it was null (writing `user.email_verified` with `via` `password_reset`), deletes every email token of the user, ends every session of the user in the project (one `user_session.ended` with reason `password_reset` each), writes `user.password_changed` (`reason` `reset`, `sessions_ended`) and starts the new session; each event with its audit row. Old access tokens then answer `401` `auth.session_ended` and old refresh tokens `401` `auth.refresh_token_invalid`. It works for a user who had no password. The token checks, codes and counting of AC-11 apply; a password that breaks AC-2 or AC-3 answers `400` on `password`, leaves the token usable and counts nothing. A dry run checks everything, writes nothing, keeps the token and answers both tokens `null`.
- **AC-14**: `POST /v1/auth/password/change` (`client`, user caller, `.RequiresNoScope()`, `Orvano-Project`) with `current_password` and `new_password` answers `204`, replaces the hash, ends every other session of the user in the project (reason `password_changed`) while the caller's session keeps working, and writes `user.password_changed` (`reason` `change`) and its audit row. A wrong `current_password` answers `403` `auth.current_password_wrong` and counts toward the lock of the user's stored email (AC-7, shared with sign in); a locked email answers `429`; a user with no password answers `409` `auth.password_not_set`; a `new_password` that breaks AC-2 or AC-3 (the breach check included) answers `400` on `new_password` before the attempt is counted or any hash runs. A `new_password` equal to the current one is allowed. A success clears the count after its commit. An API key gets `403` `auth.forbidden` from the handler. A dry run verifies and counts like a real change, writes nothing and answers `204`.
- **AC-15**: Races end consistently: two sign ups with one email give one `201` and one `409`; two resets with one token give one `201` and one `400`; a verify and a reset with tokens of one user both succeed or the later one answers `400`, never a half applied change; a reset and a sign in, or a reset and a change, for one user never leave a session the reset should have ended nor set a password the reset replaced: after taking the user lock, sign in and change check that the stored hash is still the one they verified (else sign in answers `401` `auth.invalid_credentials` and change `403` `auth.current_password_wrong`), and a hash upgrade writes only `WHERE password_hash = <the verified hash>`.
- **AC-16**: With logs at `Debug`, across every flow of this spec (sign up with and without a link, failed and good sign in, resend, verify, recovery for a known and an unknown email, reset, change, the breach check clean, breached and unavailable), the captured logs, every problem body, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` (outside the sealed part) and `core.idempotency_keys` hold no password, password hash, SHA-1 or its prefix, email token, token hash or link, and no `Activity` (trace span) tag holds the range request's path; no audit row holds an end user email. Sign up, sign in and reset carry `.WithSecretResponse()`. `core.idempotency_keys.request_hash` is the HMAC of spec 0009, never a plain hash of a body that holds a password, and an anonymous caller's keys are scoped by its client address (spec 0006).
- **AC-17**: Every new operation carries its marks: all seven are `client` with `.RequiresProject()`; sign up, sign in, verify, recovery and reset are `.AllowAnonymous()`; send verification and change are `.RequiresNoScope()` and answer `403` `auth.forbidden` to a key or a console session. Every one honors `Idempotency-Key` and `Orvano-Dry-Run`. `RoleCoverageTests`, `ScopeCoverageTests` and the contract cases pass.
- **AC-18**: `auth.email_tokens` and `auth.user_sign_in_failures` sit behind the project wall; `auth.forget_project` also removes them when a project is deleted; the daily `auth.user_sessions.trim` also deletes throttle rows whose window ended more than a day ago and are not locked, writing no event.
- **AC-19**: The new settings under `Auth:BreachedPasswords:` and `Auth:UserEmails:` are validated at startup (each error names its setting; `VerificationLifetime` at most 6 days, so `expires_at` always stays inside spec 0017's 7 day limit), Compose passes `ORVANO_BREACHED_PASSWORD_CHECK` and `ORVANO_BREACHED_PASSWORD_RANGE_URL` through, and the metrics under *Observability* are recorded.
- **AC-20**: `contract/` is regenerated with the seven operations, the user body's new fields, the six new error codes and the four new events; `contract export --check` passes; each operation has a contract case; the SDKs are regenerated (`generate --check` passes, and the SDK generator's real contract operation count moves from 61 to 68). The docs site gains `/docs/start/password-sign-in/` with one compiled sample; `deploy/smoke-test.sh` signs up, signs in, asks for a reset, reads the link from Mailpit, resets and signs in with the new password, all through Caddy; and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: email and password in the Auth module, on the console's password strand and spec 0016's session, with emailed tokens that return to the app's registered URL.

Sign up and sign in end in `SessionStarter` with method `password`; one table holds the current verification and reset token per user (only their hashes), the links point back to a page of the app whose origin is a registered web platform, the breach check is a k anonymity range query that fails open, and wrong passwords are counted per project and email before any hash.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `mailpit-integration` (`Aaronontheweb/dotnet-skills`, `.claude/skills/mailpit-integration/`) · `docker-compose-patterns` (`docker/skills`, `.claude/skills/docker-compose-patterns/`)

Chosen with the engineer in the design conversation:

- **Verification and sign in**: a user may sign in before verifying; the user body carries `email_verified` and each app decides what to allow; a taken email answers `409` `user.email_taken`. Runner up: verification required first, with a uniform sign up answer, which hides who has an account but makes every app wait on email delivery.
- **Breached password check**: the Pwned Passwords range API (k anonymity: only the first 5 hex characters of the SHA-1 leave the server, with padding), fail open on any trouble with a warning and a metric, an instance switch and a mirror URL. Runner up: fail closed, which stops sign up on an offline or air gapped instance.
- **Where links point**: back to the app, through a `redirect_url` whose origin must be one of the project's registered web platforms; the app posts the token back. Runner up: an Orvano hosted page, which needs the public URL setting of feature 102.
- **Guessing before feature 27**: the console's failure lock (spec 0010), per project and email: 5 wrong passwords in 15 minutes lock that email for 15 minutes. Runner up: nothing until feature 27, leaving only the instance rate limit.

Calls made while writing, each with its runner up (reasoning in `rationale.md`):

- **Paths and names**: `/v1/auth/password/sign_up`, `/sign_in`, `/change`, `/recovery`, `/reset`, and `/v1/auth/email/verification` (send) and `/verify`; operations `auth.sign_up_with_password`, `auth.sign_in_with_password`, `auth.change_password`, `auth.send_password_reset`, `auth.reset_password`, `auth.send_email_verification`, `auth.verify_email`, so the SDKs say `signInWithPassword` as the design spec's example does. Runner up: resource style paths (`POST /v1/auth/users`), which hide what each call does.
- **Verify does not sign in**: the link only marks the email; the user already has a session from sign up. Runner up: verify answers a session, which makes a 24 hour link a sign in link.
- **Reset signs in**: the reset answers a new session after ending every old one, because the user just proved the inbox and chose a password. Runner up: answer `204` and make the app sign in again.
- **Reset proves the inbox**: a completed reset also marks the email verified. This is the fix for an email someone else signed up with first: the owner resets, which ends the squatter's sessions and takes the account. Runner up: leave verification to the link only.
- **Change password**: included (`auth.change_password`), ending the user's other sessions and keeping the caller's. Runner up: wait for feature 28, leaving no way to change a known password but a reset.
- **Email tokens**: one table, `auth.email_tokens`, one row per user and kind (`verification`, `password_reset`; feature 23 adds its kinds), holding only the SHA-256 of the token and the normalized address it was sent to. A new token replaces the old row, so at most one link of a kind works and no trim is needed. Runner up: token columns on `auth.users`, which feature 23 would have to widen again.
- **Token format**: `ore_` plus 48 characters of lowercase Crockford base32 over 30 random bytes, hashed with SHA-256, the shape of spec 0016's refresh token, so secret scanners know it. Runner up: base64url like the console invite token.
- **Lifetimes**: verification 24 hours (at most 6 days), reset 1 hour, as instance settings (per project ones come with feature 27). Runner up: one lifetime for both.
- **The resend rules**: a second verification request within 60 seconds, or a second reset request within 5 minutes, of the user's last token of that kind answers as usual and sends nothing, so a script cannot fill an inbox or keep voiding a pending reset link before feature 27's limits exist. Runner up: no guard until feature 27.
- **Recovery answers alike**: `202` for known and unknown emails. Sign up already reveals who has an account (the engineer's choice), so this is consistency, not a promise of secrecy; the docs say so. Runner up: `404` for an unknown email.
- **No SMTP**: sign up with a `redirect_url`, resend and recovery answer `409` `auth.email_not_configured` before writing, so a developer learns at once. Sign up without `redirect_url` works with no SMTP. Runner up: accept and drop the email silently.
- **Failed sign ins write no audit row**: end user failures are counted (metric and log), not audited. The console audits failures against its few accounts (spec 0010); an app's users would flood the admin's log with rows nobody acts on. Runner up: spec 0010's rule, an audit row per failure against a real user.
- **One password strand**: `PasswordRules` takes the minimum length (12 for console accounts, 8 for end users), and the breach check runs in `PasswordRules` callers for both, which closes the spec 0010 comment "the breach check waits for feature 20". Runner up: end users only, which leaves the admin account weaker than the app's users.
- **Breach check details**: `IHttpClientFactory` client `breached_passwords` with the configured timeout, no loggers (`RemoveAllLoggers`), no redirects, a 1 MiB answer cap, its requests left out of the HTTP client trace instrumentation (they carry an `HttpRequestOptions` mark the ServiceDefaults filter drops), a breaker that skips the call for 60 seconds after 5 unavailable checks in a row, the system proxy settings, SHA-1 over the UTF-8 of the NFKC password, a suffix match ignoring case, padding rows (count 0) ignored; the check runs before the hash and outside any transaction. Runner up: cache range answers in memory, which saves little at sign up volumes.
- **Throttle storage**: `auth.user_sign_in_failures` behind the wall, keyed by project and normalized email, with spec 0010's atomic upsert and the same `Auth:SignIn:` settings, trimmed by the daily user session trim. Runner up: reuse `auth.sign_in_failures` with a project column, which mixes console accounts and app users in one table.
- **Session start in the caller's transaction**: `SessionStarter` gains `StartInAsync(connection, transaction, …)`, so sign up and reset start the session in the transaction that wrote the user, and a failure leaves neither. `StartAsync` keeps its own transaction. Runner up: commit, then start the session, which can leave a new user with no session.
- **Redirect origins through Contracts**: `IProjectDirectory.IsRegisteredWebOrigin(projectId, origin)`, answered from the Projects module's in memory `WebOriginSnapshot`. Runner up: Auth reads `projects.platforms`, which breaks the module wall.
- **New errors**: `auth.email_token_invalid` (400), `auth.email_not_configured` (409), `auth.email_already_verified` (409), `auth.current_password_wrong` (403), `auth.password_not_set` (409), `user.email_missing` (409). Reused: `auth.invalid_credentials`, `auth.sign_in_throttled`, `auth.busy`, `user.email_taken`, `auth.token_lookups_limited`. Runner up: reuse `account.current_password_wrong`, whose name says console account.
- **Agent skills**: no new tool or package (the range query is `HttpClient`), so no search. **References**: none, as specs 0016 and 0017.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0016, `auth.users` | `id`, `project_id`, `email`, `email_normalized`, `labels`, `created_at`, `updated_at` | Adds `password_hash`, `password_changed_at`, `email_verified_at` (all nullable) and a check that a password needs an email |
| Spec 0016, user body | `id`, `project_id`, `email`, `labels`, `created_at`, `updated_at` | Adds `email_verified`, `email_verified_at`, `has_password` |
| Spec 0016, `auth.user_sessions.sign_in_method` | Check `IN ('server')` | Check `IN ('server', 'password')` |
| Spec 0016, `user_session.ended` reasons | Five reasons | Adds `password_reset` and `password_changed` |
| Spec 0016, `SessionStarter` | `StartAsync` in its own transaction | Adds `StartInAsync(connection, transaction, …)`; `StartAsync` wraps it |
| Spec 0016, `auth.forget_project` and `auth.user_sessions.trim` | Users and sessions | Also email tokens and throttle rows; the trim also deletes old throttle rows |
| Spec 0010, `PasswordRules` and AC-5 | 12 to 256 characters, "no outside call" | The minimum is a parameter (12 console, 8 end users); both refuse a password of only white space or one holding a control character; console passwords also take the breached check of this spec's AC-3 and AC-4 |
| Spec 0012, `IProjectDirectory` | `FindAsync`, `ListAsync`, `HoldAsync` | Adds `IsRegisteredWebOrigin(ProjectId, string origin)` |
| Design spec, Auth, Passwords | "breached-password check (k-anonymity) on by default" | Adds: it fails open when the range API cannot be reached, and can point at a mirror (spec 0018). Sign in does not wait for email verification; the user carries `email_verified` |
| `deploy/compose.yaml`, `deploy/.env.example` | No breach settings | `Auth__BreachedPasswords__Enabled` from `ORVANO_BREACHED_PASSWORD_CHECK` (default `true`) and `Auth__BreachedPasswords__RangeUrl` from `ORVANO_BREACHED_PASSWORD_RANGE_URL` |
| `tools/Orvano.SdkGen` tests | `ReaderTests` counts 61 operations | 68 |
| Scope, feature 20 | Needs a decision | Links this spec; its done when is unchanged |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Auth/Passwords/` | `PasswordRules` (minimum as a parameter, `EndUserMinLength = 8`), `BreachedPasswordCheck` (behind `IBreachedPasswordCheck`, the range query, fail open), `PasswordPolicy` (length, email, breach in one call for every writer of a password) |
| `…/Auth/PasswordSignIn/` | `SignUpEndpoint`, `SignInEndpoint`, `ChangePasswordEndpoint`, `RecoveryEndpoint`, `ResetEndpoint`, their request types, `UserSignInThrottle` (per project and email, the upsert of spec 0010) |
| `…/Auth/EmailTokens/` | `EmailToken` (format, parse, hash), `EmailTokenStore` (insert or replace, find, consume, delete all of a user), `RedirectLink` (the AC-8 rule and the link), `VerificationEndpoints` (send, verify) |
| `…/Auth/Users/` | `User` gains `PasswordHash`, `PasswordChangedAt`, `EmailVerifiedAt`; `UserBody` gains the three fields |
| `…/Auth/UserSessions/SessionStarter.cs` | `StartInAsync`, `UserSession.PasswordMethod`, the two new end reasons |
| `…/Auth/Setup/`, `Accounts/`, `Commands/` | The console password writers call `PasswordPolicy` with 12 |
| `…/Auth/` | `AuthOptions` (`BreachedPasswords`, `UserEmails`), `AuthErrors`, `AuthMetrics`, `AuthModule` (endpoints, events, the HTTP client), `InitialAuth` regenerated |
| `server/src/Orvano.Contracts/IProjectDirectory.cs`, Projects `ProjectDirectory` | `IsRegisteredWebOrigin` |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | The HTTP client trace filter that drops requests marked by the breach check |
| `server/src/Orvano.Wire/Events/` | `UserVerificationRequested`, `UserEmailVerified`, `UserPasswordResetRequested`, `UserPasswordChanged` |
| `server/tests/` | The classes in *Critical test scenarios*; a fake range handler for the `breached_passwords` client; `UserTestSupport` gains `SignUpAsync` and `SignInWithPasswordAsync` |
| `deploy/compose.yaml`, `deploy/.env.example`, `deploy/smoke-test.sh` | The two settings; the password steps |
| `contract/`, `sdks/*/generated/`, `tools/Orvano.SdkGen.Tests` | Regenerated; the operation count |
| `website/src/content/docs/docs/start/password-sign-in.mdx`, `website/samples/typescript/password-sign-in.ts` | The docs page and its sample |

No console screen: the Users and Sign in methods pages are feature 28, the security settings page feature 27.

### Data model

Schema `auth`. `InitialAuth` is regenerated once, in build step 1, with the whole target below and its hand written SQL carried across.

**`auth.users`** (changed; the spec 0016 columns stay):

| Column | Type | Null | Rule |
|---|---|---|---|
| `password_hash` | `text` | yes | Argon2id PHC string. Check `password_hash IS NULL OR email IS NOT NULL` |
| `password_changed_at` | `timestamptz` | yes | Null exactly when `password_hash` is null (check) |
| `email_verified_at` | `timestamptz` | yes | When the email was proven by a link or a reset |

**`auth.email_tokens`** (new, project wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `user_id` | `uuid` | no | FK to `auth.users`, delete cascades. Primary key `(user_id, kind)` |
| `kind` | `text` | no | Check `IN ('verification', 'password_reset')`; feature 23 widens it |
| `project_id` | `uuid` | no | Index |
| `token_hash` | `bytea` | no | `SHA256(UTF8(token))`, 32 bytes (check). Unique index |
| `email_normalized` | `text` | no | The address the link went to; a token whose address differs from the user's current one is invalid |
| `created_at` | `timestamptz` | no | The resend rules read it (an expired row still counts by this time) |
| `expires_at` | `timestamptz` | no | `created_at` plus the kind's lifetime |

**`auth.user_sign_in_failures`** (new, project wall): `project_id uuid`, `email_key text` (spec 0010's `KeyFor`: the normalized email, or `sha256:` and its hex past 254 characters), `failures integer`, `window_started_at timestamptz`, `locked_until timestamptz` null. Primary key `(project_id, email_key)`. Index `(window_started_at)` for the trim.

**Relationships**: a user has 0 or 1 token per kind and 0 or 1 throttle row per project and email (by key, not by FK, because unknown emails are counted too). Nothing references another module's table.

**State transitions**:

- A user's password: `none` (server made user) to `set` by a reset; `set` to `set` by a change or a reset. Never back to `none` in this feature.
- A user's email: `unverified` to `verified` by a verify or a completed reset; never back in this feature (feature 28 resets it when the email changes).
- An email token: `current`, then `used` (deleted), `replaced` (overwritten by a newer request), `void` (its address no longer matches) or `expired` (derived, never stored). Only `current` and not expired is accepted.
- A throttle row: `counting`, `locked` until `locked_until`, then a new window; deleted by a success, a reset, or the trim.

### Tokens, links and formats

- **Email token**: `ore_` and 30 bytes from `RandomNumberGenerator` as 48 lowercase Crockford base32 characters (the `RefreshToken` writer, with its own prefix). Parsed with exactly `^ore_[0-9a-hjkmnp-tv-z]{48}$`; hashed `SHA256(UTF8(token))`.
- **Link** (`RedirectLink.Build`): refuse a raw value over 2,048 characters or holding white space, a backslash or a control character; parse it as an absolute `Uri` (`http` or `https`, no user info, no trailing dot on the host); start from its `AbsoluteUri` (percent encoded, punycode host); drop any `orvano_token` and `orvano_action` query parameters; append `orvano_token=<token>&orvano_action=<verify_email | reset_password>` with `&` or `?`; keep the fragment after. A result over 2,048 characters (the `IAuthEmails` limit) is refused with `too_long`, so `QueueAsync` never throws on it.
- **Origin check**: `IProjectDirectory.IsRegisteredWebOrigin(project, origin)` with the origin as `OriginRules.Normalize` writes it (lowercase punycode host, default port removed, IPv6 in brackets); the Projects module answers from `WebOriginSnapshot` with spec 0012's matching rule, which allows any port on a loopback host whose platform names none. A platform added in another instance is seen within `Projects:OriginsRefreshInterval` (30 seconds). Mobile apps use a universal link or app link on a registered web origin; custom schemes are a follow up.
- **Range query**: `SHA1(UTF8(NFKC(password)))` as 40 uppercase hex characters; `GET {RangeUrl}{first 5}`; each answer line is `SUFFIX:COUNT`; the password is breached when a line's suffix equals the other 35 characters ignoring case and its count is above 0.

### Flows

Every change reads `TimeProvider` once and uses that time for its rows, events and audit rows. Each transaction sets the project's wall and calls `IProjectDirectory.HoldAsync` first (gone: `404` `project.not_found`). Lock order everywhere: project hold, user row (`FOR UPDATE`), the user's email tokens, the user's sessions, the signing key (spec 0016's order with tokens inserted). Anonymous endpoints take their project and organization from the project stage's resolution (`AnonymousProject`), as refresh does; a request on which the pipeline set another caller (a console session) answers `403` `auth.forbidden`, as refresh does. The handlers that find a user set the caller to that user after the lookup (`tenant.Set(new Actor(ActorType.User, id, null), organization, project)`); sign up makes the new `UserId` first and sets the caller to it before its transaction, so `user.created`, `user_session.created` and any `signing_key.created` name the new user. The two user only operations answer `403` `auth.forbidden` when the request has no `UserCaller` (a key), as `auth.get_session` does.

**Signing key first**: sign up, sign in and reset call `SigningKeyStore.EnsureCurrentAsync` in a short transaction of their own (project hold, then the key) before their main transaction, so a missing key is never made inside a long user transaction nor rolled back with a refused sign up; `StartInAsync` then finds the current key (it keeps spec 0016's make it if missing path for the rare race). A dry run skips this step and never makes a key.

**Dry runs**: every flow runs its checks and its breach check, writes inside its transaction and rolls back; `IAuthEmails.QueueAsync` is still called (spec 0017: nothing commits, an ID still comes back) and that ID goes only into the event the dry run envelope records; the throttle counts like a real attempt (spec 0010); answers carry `null` tokens. An answer that committed nothing frees its idempotency key (spec 0006), so a `401`, `409`, `429` or `400` never holds a key.

**Password policy** (`PasswordPolicy.CheckAsync(password, email, minLength)`): the length and email rules first (no outside call); then, when they pass, the breach check. Writers call it before hashing and outside any transaction.

**Sign up**: validate `email`; the length and email rules with 8; when `redirect_url` is present, check it (AC-8) and `IAuthEmails.IsConfiguredAsync` (false: `409`); then the breach check; hash under the gate; transaction: insert the user (a unique violation answers `409` `user.email_taken`); `user.created` and its audit row; when `redirect_url` is present, insert the verification token, `QueueAsync`, `user.verification_requested` and its audit row; `SessionStarter.StartInAsync(…, "password", ClientIp, User-Agent)`; commit through `ChangeCommitter`; `201`. The check of the email before the hash lets a bad body fail cheaply; a taken email still costs one hash.

**Sign in**: reserve an attempt in `UserSignInThrottle` on its own connection (locked: `429`, no hash); an email that breaks the email rule is no user; read the user by `email_normalized` under the wall; verify the password, or the dummy hash when there is no user or no hash; wrong: log, count, `401`. Right: ensure the signing key; transaction: lock the user row; when its `password_hash` is no longer the verified one, answer `401` (a reset or change won the race); when the hash needs an upgrade, `UPDATE … SET password_hash = <new> WHERE id = <user> AND password_hash = <verified>` (no event); `StartInAsync` (at the cap it evicts one session with `user_session.ended` `evicted`); commit; clear the count after the commit; `201`. A dry run rolls back and answers `null` tokens.

**Send verification**: user caller; read the user (`FOR UPDATE`); verified: `409`; no email: `409`; check `redirect_url` and the built link; SMTP: `409`; when the current verification token is younger than 60 seconds, mark the idempotency key committed and answer `202` with `Retry-After`; else upsert the token (`ON CONFLICT (user_id, kind) DO UPDATE`), `QueueAsync`, the event and audit row, commit, `202`.

**Verify**: parse (bad: `400`, no read, no count); the `"user_tokens"` limiter (refused: `429`); read the token row by hash and kind under the wall without a lock to learn the user (none: `400`, counted); transaction: lock the user, then the token row, and check again that it is current, unexpired, that its address equals the user's `email_normalized` and that the user is not verified yet (else `400`, counted); set `email_verified_at`, delete the token, write the event and audit row as the user; commit; `200`.

**Recovery**: validate `email`, `redirect_url` and the built link; SMTP: `409`; transaction: read the user by `email_normalized` `FOR UPDATE`; none, or the reset token younger than 5 minutes: mark the idempotency key committed, commit, `202`; else upsert the token, `QueueAsync` with `PasswordReset`, the event and audit row (actor `anonymous`), commit, `202`.

**Reset**: parse and limiter as verify; read the token row (kind `password_reset`) to learn the user and address (none: `400`, counted); the policy with 8 on `password`, the user's stored email for the email rule (refused: `400`, the token untouched, not counted); hash under the gate; ensure the signing key; transaction: lock the user, lock the token row and check it again (else `400`, counted); set the hash and `password_changed_at`; when `email_verified_at` is null set it and write `user.email_verified` (`via` `password_reset`); delete every email token of the user; delete every session of the user and write `user_session.ended` (`password_reset`) for each; write `user.password_changed` (`reset`, `sessions_ended`); `StartInAsync`; commit; then clear the throttle row of the user's email on its own connection; `201`.

**Change**: user caller; read the user; no hash: `409`; the whole policy on `new_password` with the stored email, breach check included (`400`); reserve an attempt for the stored email (locked: `429`); verify `current_password` (wrong: `403`, counted); hash; transaction: lock the user; when its `password_hash` is no longer the verified one, answer `403` `auth.current_password_wrong`; set the hash and `password_changed_at`, delete every session of the user but the caller's (`UserCaller.SessionId`) with `user_session.ended` (`password_changed`) each, write `user.password_changed` (`change`); commit; clear the count after the commit; `204`.

**Throttle** (`UserSignInThrottle.ReserveAsync(projectId, emailKey)`): spec 0010's upsert on `auth.user_sign_in_failures` with the `(project_id, email_key)` conflict target, in a transaction of its own that sets the wall and commits at once (bookkeeping, no event, also in a dry run).

**Breach check** (`BreachedPasswordCheck.CheckAsync(normalized)`): off: `off`. The breaker open (5 `unavailable` in a row, less than 60 seconds ago): `unavailable` with no call. Else SHA-1, `GET` with the client's timeout, no redirects, the body read up to 1 MiB; a match: `breached`; no match: `clean` (the breaker resets); anything else: `unavailable`, the `Warning` at most once a minute. The request carries an `HttpRequestOptions` key that the ServiceDefaults HTTP client trace filter drops, and the client has no loggers. Test hosts set `Enabled` to `false` unless a test installs the fake handler, so tests never reach the network.

**Project delete and trim**: `auth.forget_project` also deletes the project's `email_tokens` and `user_sign_in_failures`. `auth.user_sessions.trim` also deletes throttle rows with `window_started_at` older than one window plus a day and `locked_until` null or past, in the same way and batches it deletes sessions.

### API surface

All under `/v1`, all `client` with `.RequiresProject()` (`Orvano-Project` required). Every `POST` honors `Idempotency-Key` and `Orvano-Dry-Run`; sign up, sign in and reset carry `.WithSecretResponse()`, so a retried key answers `409` `idempotency.response_unavailable`.

| Endpoint (operation) | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/auth/password/sign_up` (`auth.sign_up_with_password`) | POST | `email: string` (req), `password: SecretValue` (req), `redirect_url: string` (opt) | `201`, `Location: /v1/auth/session`, token body | anonymous | `400`, `409` `user.email_taken`, `409` `auth.email_not_configured`, `503` `auth.busy` |
| `/auth/password/sign_in` (`auth.sign_in_with_password`) | POST | `email: string` (req), `password: SecretValue` (req) | `201`, `Location`, token body | anonymous | `401` `auth.invalid_credentials`, `429` `auth.sign_in_throttled`, `400`, `503` `auth.busy` |
| `/auth/password/change` (`auth.change_password`) | POST | `current_password: SecretValue` (req), `new_password: SecretValue` (req) | `204` | user, no scope | `403` `auth.current_password_wrong`, `409` `auth.password_not_set`, `429`, `400`, `503`, `403` `auth.forbidden` |
| `/auth/password/recovery` (`auth.send_password_reset`) | POST | `email: string` (req), `redirect_url: string` (req) | `202` | anonymous | `400`, `409` `auth.email_not_configured` |
| `/auth/password/reset` (`auth.reset_password`) | POST | `token: string` (req), `password: SecretValue` (req) | `201`, `Location`, token body | anonymous | `400` `auth.email_token_invalid`, `400`, `429` `auth.token_lookups_limited`, `503` |
| `/auth/email/verification` (`auth.send_email_verification`) | POST | `redirect_url: string` (req) | `202` | user, no scope | `409` `auth.email_already_verified`, `409` `user.email_missing`, `409` `auth.email_not_configured`, `400`, `403` |
| `/auth/email/verify` (`auth.verify_email`) | POST | `token: string` (req) | `200`, user body | anonymous | `400` `auth.email_token_invalid`, `429` `auth.token_lookups_limited` |

**Bodies**: the token body and session body of spec 0016. The user body gains `email_verified` (`email_verified_at` is not null), `email_verified_at` and `has_password` (`password_hash` is not null). `202` answers carry no body. Every operation can also answer the usual `400` header errors, `404` `project.not_found` and the token codes of spec 0016 where a caller is needed.

**Errors** (new, `AuthErrors`, docs link to `/docs/start/password-sign-in/`):

| Code | Status | Title | Hint |
|---|---|---|---|
| `auth.email_token_invalid` | 400 | Link not valid | The link was used, replaced by a newer one, or expired. Ask for a new email |
| `auth.email_not_configured` | 409 | Email is not set up | This instance cannot send email yet. An admin sets up SMTP in Instance settings, Email |
| `auth.email_already_verified` | 409 | Email already verified | Nothing to do; the user's email is verified |
| `auth.current_password_wrong` | 403 | Current password is wrong | Check the current password. Repeated failures lock the email for a while |
| `auth.password_not_set` | 409 | No password yet | This user has no password. Send a password reset email to set one |
| `user.email_missing` | 409 | User has no email | Only a user with an email can verify it |

### Events

Payload types in `Orvano.Wire/Events/`, registered by the Auth module. Each writes an audit row with the same action and time; none holds a password, a hash, a token, a link or (in the audit row) an email.

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `user.created` (spec 0016) | sign up | unchanged | `user`; `after` `{has_email, has_password}` |
| `user.verification_requested` | sign up with a link, send verification | `user_id`, `project_id`, `email_id`, `expires_at` | `user`; `after` `{expires_at}` |
| `user.email_verified` | verify, reset | `user_id`, `project_id`, `via` (`link`, `password_reset`) | `user`; `before` `{email_verified: false}`, `after` `{email_verified: true, via}` |
| `user.password_reset_requested` | recovery | `user_id`, `project_id`, `email_id`, `expires_at` | `user`; `after` `{expires_at}` |
| `user.password_changed` | reset, change | `user_id`, `project_id`, `reason` (`reset`, `change`), `sessions_ended` | `user`; `after` `{reason, sessions_ended}` |
| `user_session.created`, `user_session.ended` (spec 0016) | sign up, sign in, reset; reset, change, and sign in at the cap (`evicted`) | unchanged; new method `password`, new reasons `password_reset`, `password_changed` | as spec 0016 |

The actor is the user for every endpoint that acts on a known user (set after the token or caller lookup), and `anonymous` for recovery. Sign in failures and the throttle write no event and no audit row.

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| Sign up | `email`, `email_normalized` | The body through `UserEmail` |
| Sign up, reset, change | `password_hash` | `PasswordHashGate.HashAsync` over `PasswordRules.Normalize` |
| Sign up, reset, change | Refusal of a weak password | `PasswordRules.Check(password, email, 8)` and `IBreachedPasswordCheck` |
| Change | The email for the rule and the lock | The caller's user row |
| Reset | The email for the rule | The user row the token names |
| Every check | The minimum length | `PasswordRules.EndUserMinLength` (8) or `ConsoleMinLength` (12) |
| Breach check | Prefix and suffix | `SHA1(UTF8(NFKC(password)))`, hex uppercase, split at 5 |
| Breach check | URL, timeout, on or off | `Auth:BreachedPasswords:RangeUrl`, `Timeout`, `Enabled` |
| Sign up, sign in, reset | Session `ip`, `user_agent`, `sign_in_method` | `TenantContextHolder.ClientIp`; the `User-Agent` header cut to 512 characters; the constant `password` |
| Every link | The app page | The body's `redirect_url`, checked by `IProjectDirectory.IsRegisteredWebOrigin` |
| Every link | `token`, `token_hash` | `EmailToken.Generate()` and its SHA-256 |
| Every link | `orvano_action` | `verify_email` for kind `verification`, `reset_password` for `password_reset` |
| Every token | `expires_at` | `now + Auth:UserEmails:VerificationLifetime` or `PasswordResetLifetime` |
| Every token | `email_normalized` | The user's `email_normalized` at request time |
| Queued email | `To`, `UserId`, `Kind`, `Link`, `ExpiresAt` | The user's `email` as stored; the user's ID; the kind; the link; the token's `expires_at` |
| Queued email | `email_id` in the event | The `EmailId` `QueueAsync` returns |
| Queued email | App name, sender | Spec 0017 (the project's name at send time) |
| Resend rules | The last request time | The token row's `created_at` |
| Verify, reset | Which user and project | The token row found by hash under the header project's wall |
| Verify | `email_verified_at` | `now` |
| Throttle | The key | `(tenant project, SignInThrottle.KeyFor(email))`; for change, the caller's stored email |
| Throttle | Limit and window | `Auth:SignIn:MaxFailures`, `Auth:SignIn:FailureWindow` |
| `auth.sign_in_throttled` | `Retry-After` | `locked_until - now`, whole seconds, at least 1 |
| Change | Which session survives | `UserCaller.SessionId` (spec 0016) |
| `user.password_changed` | `sessions_ended` | Rows deleted in the same transaction |
| User body | `email_verified`, `has_password` | `email_verified_at IS NOT NULL`; `password_hash IS NOT NULL` |
| Limiter | The address key | `CallerKeys.ForAddress(TenantContextHolder.ClientIp)` and the `"user_tokens"` `RejectionLimiter` |
| Events | `occurred_at` and timestamps | One `TimeProvider.GetUtcNow()` per change |

### Key invariants

- A user with a password has an email (check).
- At most one current token per user and kind; a token is accepted only while it is current, unexpired, of the right kind, and its address equals the user's current normalized email.
- A completed reset leaves no other session of the user and no other email token of the user, and verified the email.
- Every new password, end user or console, passed the length rule, the email rule and (when on and reachable) the breach check before it was hashed.
- Every sign in attempt and password change is counted before any hash; a locked email is never hashed.
- An email is queued only in the transaction that stored its token, so a link exists exactly when its token committed.
- No password, password hash, SHA-1, email token or link leaves the module except a link in the sealed job payload and the tokens in the one answer that issued them.

### Security model

- **Who may do what**: anyone who knows the project ID may sign up, sign in, ask for a reset and use a link in that project (anonymous `client` endpoints, as the design intends). Only the user, with their access token, sends their own verification and changes their own password. API keys and console sessions reach none of the user only operations; server side user management is feature 28.
- **Guessing passwords**: Argon2id at 64 MiB behind the hash gate; the failure lock per project and email counted before the hash; the instance rate limit per address (120 a minute anonymous). Per IP limits and settable limits are feature 27.
- **Weak and breached passwords**: 8 characters minimum, not the email, and not in Pwned Passwords. The range query sends 5 hex characters of a SHA-1 (one of about a million buckets, each holding hundreds of hashes, with padding so answer sizes say nothing), over HTTPS. When the service cannot be reached the password passes; the warning and metric let an admin notice a long outage.
- **Account discovery**: sign up answers `409` for a taken email (the engineer's choice); sign in answers one body for every failure; recovery answers `202` either way. The docs say sign up reveals whether an email has an account.
- **An email someone else signed up with**: the squatter has a session but an unverified email. The owner asks for a reset; the reset ends every session, sets the owner's password and marks the email verified. Apps that need a proven email check `email_verified`. Feature 24 must not link an OAuth identity to an unverified password user silently (*Handed to later specs*).
- **Links**: 240 bit tokens stored as hashes, one current per user and kind, single use, 24 hours (verification) or 1 hour (reset), void when the address changes, and only toward origins the developer registered, so a link cannot send a token to an attacker's site. Token lookups that miss count against the address (60 a minute). The token travels in the query of the app's URL; the docs tell apps to post it and then replace the URL (`history.replaceState`) and to send `Referrer-Policy: no-referrer` on that page.
- **Email flooding and link voiding**: one verification email per user per 60 seconds and one reset email per user per 5 minutes until feature 27's limits; a stranger can still void a pending reset link once every 5 minutes (accepted until feature 27). An email queued before a reset still goes out and its link answers `400`; the docs say so.
- **A verification the squatter asked for**: a stranger who signed up with someone else's email can make Orvano send that person a verification link; if they click it, the email reads verified while the stranger still knows the password. The default template says to ignore an email you did not expect, the docs say `email_verified` proves the inbox, not who set the password, and features 24 and 28 must treat a password set before verification as unproven (*Handed to later specs*).
- **A registered origin with an open redirect**: the rule binds the origin, not the path, so a page on a registered origin that redirects anywhere, or shows user content, could receive a token. The docs say to point `redirect_url` at a page you control; per path rules are a feature 27 follow up.
- **Throttle rows from made up emails**: each counted attempt for any email makes a row until the trim, so a script can grow the table by the instance rate limit (about 170,000 rows a day per address); accepted until feature 27's per IP limits.
- **Timing of recovery**: a known email writes and queues, an unknown one only reads, so the answer time differs by milliseconds; sign up already reveals taken emails, so this is accepted.
- **Lockout abuse (accepted risk)**: anyone can lock an email in a project for 15 minutes with 5 wrong guesses; a signed in user keeps working, and a reset clears the lock.
- **Personal data**: emails (spec 0016), the address a token went to (behind the wall, deleted with the user or the project), throttle keys (the normalized email, deleted by the trim). No end user email in the audit log.
- **Compliance scope**: none beyond holding end user emails and password hashes; the breach check sends no personal data (a 5 character hash prefix of a password, not linked to an account).

### Configuration required

`AuthOptions` gains, validated at startup:

- `Auth:BreachedPasswords:Enabled`: default `true`. Compose: `ORVANO_BREACHED_PASSWORD_CHECK` (default `true`).
- `Auth:BreachedPasswords:RangeUrl`: default `https://api.pwnedpasswords.com/range/`; an absolute `http` or `https` URL ending in `/`. Compose: `ORVANO_BREACHED_PASSWORD_RANGE_URL`.
- `Auth:BreachedPasswords:Timeout`: default `00:00:02`, 500 milliseconds to 10 seconds.
- `Auth:UserEmails:VerificationLifetime`: default `1.00:00:00`, 1 hour to 6 days (spec 0017 refuses an `expires_at` 7 days out).
- `Auth:UserEmails:PasswordResetLifetime`: default `01:00:00`, 5 minutes to 24 hours.

The failure lock reuses `Auth:SignIn:MaxFailures` and `Auth:SignIn:FailureWindow`. Constants: the 8 character minimum, the 2,048 character link cap, the 60 second and 5 minute resend rules, the breaker (5 in a row, 60 seconds), the 1 MiB answer cap, one breach warning a minute.

### Observability

- `AuthMetrics` (`Orvano.Auth`): `orvano.auth.user_sign_ins` (counter, `outcome`: `success`, `invalid`, `throttled`, `busy`), `orvano.auth.user_sign_ups` (counter, `verification`: `true` or `false`), `orvano.auth.breach_checks` (counter, `result`: `clean`, `breached`, `unavailable`, `off`), `orvano.auth.email_tokens.issued` (counter, `kind`), `orvano.auth.email_tokens.used` (counter, `kind`, `result`: `used`, `invalid`), `orvano.auth.user_password_changes` (counter, `reason`). Dry runs count no metric except the throttle's own count. `orvano.auth.user_sessions.started` gets `method=password` (spec 0016).
- Logs at `Information`: user signed up, failed sign in (user ID or "unknown", IP), email verified, password changed or reset (IDs only). At `Warning`: a newly locked email (user ID or "unknown", IP), a breach check that could not run (host and reason). No line holds an email, a password, a hash prefix, a token or a link.

### Docs site

`/docs/start/password-sign-in/`: sign up and sign in, the `email_verified` flag and when to check it, the verification link (registering the web platform, the `redirect_url`, reading `orvano_token` and posting it, clearing it from the address bar), password reset and that it signs out every device, changing a password, the password rules, the breached password check (k anonymity, fail open, `ORVANO_BREACHED_PASSWORD_CHECK`, running a mirror with the Pwned Passwords downloader behind any static file server, credit to Have I Been Pwned under CC BY 4.0), the failure lock, that sign up reveals a taken email, and each error code. One compiled sample through `<Sample>`: `password-sign-in.ts` (reads `ORVANO_URL` and `ORVANO_PROJECT`, signs up a random email, signs in, reads the session, changes the password, signs out).

### Critical test scenarios

- Happy path (`PasswordSignInTests`): sign up, the token body and the user fields, the PHC string, events and audit rows; sign in in mixed case; the session works on `GET /v1/auth/session`; a weaker stored hash upgraded, verifies **AC-1**, **AC-5**
- Sign up refusals and rules (`PasswordSignInTests`, `PasswordRulesTests` unit): taken in the same project, free in another; email shape; 7 and 257 characters after NFKC, equal to the email; the same rules on reset and change, verifies **AC-2**
- Breach check (`BreachedPasswordTests`, a fake handler on the `breached_passwords` client): the request path holds only the prefix, `Add-Padding` sent; a listed suffix refused with `breached`; a padding row ignored; timeout, refused connection, `500`, a redirect, an answer over 1 MiB and garbage each accepted with the warning and the metric; the breaker skips the call after 5 in a row and calls again after 60 seconds (`ManualClock`); one warning a minute; off sends nothing; a mirror URL used; the console claim, account change and host reset refuse a breached password, verifies **AC-3**, **AC-4**
- Failures (`PasswordSignInTests`, counting hasher): wrong password, unknown email and passwordless user give one body and one verify each, no audit row; the hash gate full gives `503`; dry run, verifies **AC-6**
- Lock (`UserSignInThrottleTests`, `ManualClock`): 5 failures then `429` with the right password refused and no hash; window from the 5th; success clears; other project and other email unaffected; 20 parallel with a slow hasher reach it at most 5 times; restart keeps it; change counts; reset clears, verifies **AC-7**
- Links (`RedirectLinkTests` unit, `EmailVerificationTests`): origin match, port and case rules, user info, length, an unregistered origin; the link keeps query and fragment and encodes the token, verifies **AC-8**
- Verification (`EmailVerificationTests`, `PipelineTestHost`, Mailpit): sign up with a link sends it; no SMTP gives `409` and no user; a taken email queues nothing; resend replaces the token and voids the old link; the 60 second rule; verify, then reuse, expiry, another project, a changed address, a bad format with no read, the limiter at 61; already verified; no email; key `403`, verifies **AC-9**, **AC-10**, **AC-11**
- Reset (`PasswordResetTests`, Mailpit, `ManualClock`): recovery for a known and an unknown email alike; the 5 minute rule; reset through the emailed link; every old session refused; the email verified on reset; a passwordless user gets a password; a weak password keeps the token; a used or expired token; dry runs; no SMTP `409`, verifies **AC-12**, **AC-13**
- Change (`PasswordSignInTests`): the caller's session survives, others end; wrong current counted then `429`; passwordless `409`; key `403`, verifies **AC-14**
- Races (`PasswordRaceTests`, a hasher that pauses between verify and lock): parallel sign ups with one email; parallel resets with one token; reset and verify together; a reset that commits while a sign in with the old password waits gives `401`; a change racing a reset gives `403`; an upgrade never overwrites a reset hash, verifies **AC-15**
- Leaks (`PasswordLeakTests`, logs at `Debug`, an `ActivityListener` on the HTTP client sources), verifies **AC-16**
- Wall and cleanup (`ProjectWallTests`, project delete, the trim with a `ManualClock`), verifies **AC-18**
- Marks and conventions (`RoleCoverageTests`, `ScopeCoverageTests`, contract cases, `403` for a key and a session), verifies **AC-17**
- Options and metrics (`StartupValidationFailure` per setting, `MeterListener`), verifies **AC-19**
- The docs build with its sample, the contract and SDK checks, `ReaderTests`, the smoke test, verifies **AC-20**

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 21, 22. SDK cores | `signUpWithPassword`, `signInWithPassword`, `changePassword`, `sendPasswordReset`, `resetPassword`, `sendEmailVerification`, `verifyEmail`; a helper that reads `orvano_token` and `orvano_action` from the page URL, posts it, and clears it |
| 23. Magic link & email passcode | Reuse `auth.email_tokens` (widen `kind`), `EmailToken`, `RedirectLink`, the resend rules and the `"user_tokens"` limiter; a magic link or passcode sign in may mark the email verified like a reset does, and then must end the sessions of a password set before verification (the squatting case) |
| 24. Google & Apple sign in | An OAuth sign in whose verified email matches a user whose `email_verified_at` is null, or whose password was set before the email was verified, must not silently join that account: recommended, treat the provider's verified email as proof, mark it verified, clear the unproven password and end its sessions, as a reset does |
| 25. Next.js helpers | Routes that land the verification and reset links in the app |
| 26. Flutter SDK | Deep links for the two links; custom URL schemes need a redirect rule beyond web origins (follow up below) |
| 27. Auth abuse protection | Per IP and per email limits on sign up, sign in, recovery and verification sends (the resend rules may then go), a per user cap on reset emails, a bound on throttle rows from made up emails, and optional allowed paths per web platform for `redirect_url`; per project password rules (minimum length, the breach switch) and lock settings on the security settings page, overriding `Auth:SignIn` and `Auth:BreachedPasswords`. Settled by spec 0026: the limits are AC-4, AC-6 and AC-7 (the resend rules stay); the per user reset cap is `email_per_email`; the minimum length (8 by default), the breach switch and the lock values are per project (AC-5, AC-10); per path redirect rules and per project lifetimes move to the Auth scope's Deferred list |
| 28. User management & labels | Show whether a password was set before the email was verified (the squatting case) and let an admin clear it; set or clear a user's password from a server key or the console; changing an email clears `email_verified_at` and deletes the user's email tokens; a blocked user's sign in is refused; deleting a user removes tokens (cascade) and their throttle row; the Sign in methods page turns email and password on and off. Done by spec 0027 (AC-5 to AC-8, AC-13, AC-18): email change, password set and clear, the blocked refusal, delete clears the tokens and the throttle row, the `password` switch; the unproven password note reads `password_changed_at` |
| 29. Permission engine | May add an `email_verified` claim or rule input |
| 102. Console account emails | Console password reset by email reuses `PasswordPolicy` with 12 and this spec's token shape. Done in spec 0024 |

## Build plan

Tracer Bullet: step 1 runs one thin thread from an anonymous sign up through a hashed password to a session and a password sign in; each later step thickens one strand.

1. The thread: regenerate `InitialAuth` with the whole data model (the three `auth.users` columns and checks, `auth.email_tokens`, `auth.user_sign_in_failures`, the widened `sign_in_method` check, walls and indexes); `PasswordRules` with the minimum as a parameter and `PasswordPolicy` (length and email only for now); `SessionStarter.StartInAsync`; `auth.sign_up_with_password` without a link and `auth.sign_in_with_password` without the lock; the user body fields; the events and audit rows; contract cases, satisfies **AC-1**, **AC-2**, **AC-5**, **AC-6**
2. Breach check: `BreachedPasswordCheck` with its breaker, the `breached_passwords` HTTP client (no loggers, no redirects, left out of traces), the settings and their validation, fail open, the policy for every end user and console password writer, Compose and `.env.example`, satisfies **AC-3**, **AC-4**, **AC-19**
3. The lock and change: `UserSignInThrottle` on sign in, `auth.change_password` with its own counting, the trim and `forget_project` additions, satisfies **AC-7**, **AC-14**, **AC-18**
4. Verification: `EmailToken`, `EmailTokenStore`, `RedirectLink`, `IProjectDirectory.IsRegisteredWebOrigin`, sign up with `redirect_url`, `auth.send_email_verification`, `auth.verify_email`, the 60 second rule, the limiter, satisfies **AC-8**, **AC-9**, **AC-10**, **AC-11**
5. Reset: `auth.send_password_reset` with the 5 minute rule, `auth.reset_password` with session ending, the email verified on reset and the throttle clear; the race tests, satisfies **AC-12**, **AC-13**, **AC-15**
6. Close: the leak test, the marks, the metrics, contract export and SDK regeneration with the `ReaderTests` count, the smoke test, the docs page and sample, the amendments under *Where this spec changes earlier documents*, satisfies **AC-16**, **AC-17**, **AC-19**, **AC-20**

## Consequences

**Positive**:
- App users can sign up, sign in, verify and reset with the first built in method, all ending in spec 0016's session.
- Weak and breached passwords are refused for app users and console accounts alike, and an offline instance keeps working.
- Features 23, 24 and 28 start from the email tokens, the link rule and the password strand.
- A reset is the one recovery path for a forgotten password and for an email someone else signed up with.

**Negative / tradeoffs**:
- Sign up reveals whether an email has an account in the project.
- Unverified users have full sessions; every app that needs a proven email must check `email_verified`.
- Fail open means a password chosen during a range API outage is not checked, and nothing checks it later.
- The default calls a third party service (Pwned Passwords) from the self hosted server, which some self hosters must turn off or mirror.
- Anyone can lock an email in a project for 15 minutes; there are no per IP limits until feature 27.
- Links need a registered web origin, so a mobile only app needs a universal link domain (or waits for custom schemes).
- Seven more operations and four more events in the contract and the SDKs.

**Neutral**:
- `InitialAuth` is regenerated, so dev and test databases are recreated.
- No console screen in this feature; the Users and Sign in methods pages are feature 28.
- Console passwords now make one outside call when they are set.

## Follow-up

- [x] Apply the amendments under *Where this spec changes earlier documents* (build step 6); the design spec's Auth line and spec 0010's AC-5 get their notes.
- [ ] Redirect rules for custom URL schemes (iOS and Android platforms), with feature 26 or when a mobile app needs links without a web domain.
- [ ] Revisit fail closed or a later recheck of passwords set during a breach service outage, if self hosters ask.
