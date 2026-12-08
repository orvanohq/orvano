# 0021. Magic link and email passcode: single use sign in links and six digit codes, users made on first use, and a proven inbox that clears an unproven password

**Date**: 2026-12-06
**Status**: Accepted

> Amended 2026-12-06 by [spec 0023](../0023-nextjs-helpers/index.md): row 25 of *Handed to later specs* lands the magic link on an app page with a button whose Server Action calls `handleEmailLink` on `createServerClient()`, because mail scanners open links; no `GET` route signs in.

> Amended 2026-12-06 by [spec 0022](../0022-google-apple-sign-in/index.md): the prove step (verify the email, clear an unproven password, end the user's sessions) moved from `PasswordlessSignIn` to `Users/EmailProof.cs`, shared with Google and Apple sign in.

> Amended 2026-12-06 by [spec 0025](../0025-flutter-sdk/index.md): for the feature 26 row of *Handed to later specs*, emailed links stay `https` (App Links and universal links on the developer's domain, handled by `orvano_flutter`); custom schemes are accepted only as the OAuth start's redirect.

## Summary

This spec adds two ways for an app's users to sign in without a password. The app asks Orvano to email either a sign in link (a magic link, which opens a page of the app that posts its token back) or a six digit code (a passcode, which the user types into the app). Using either one ends in the same session as every other sign in, works once, and expires in 15 minutes (link) or 10 minutes (code); a code dies after 5 wrong tries. An email with no account yet becomes a user only when its link or code is used, so the inbox is proven before anything is created, and when the inbox owner signs in this way over an account whose password was set before the email was ever verified (maybe by a stranger), that password is cleared and its other sessions end. For building, this means one new table in `auth`, four `client` endpoints, a keyed hash in the secrets building block, no console screen, and a docs page.

## Requirements

**User stories**:
- As an end user of an app, I want to type my email and get a sign in link, so that I can sign in without making or remembering a password.
- As an end user on a phone or a device where opening links is awkward, I want a short code by email that I type into the app, so that I can sign in on the device I am holding.
- As an end user who has never used the app, I want my first link or code to create my account, so that signing up and signing in are the same step.
- As the owner of an email someone else signed up with, I want signing in from my inbox to take the account back, so that a stranger who set a password with my address loses it.
- As an app developer, I want links and codes that expire, work once and cannot be guessed, without running anything extra, so that passwordless sign in is not the weak door into my app.
- As an app developer who only lets known users in, I want to ask for a link or code without creating new users, so that sign in stays closed to strangers.
- As a contributor building feature 27, I want every link and code send to pass through one place, so that per IP and per email limits plug in there.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `POST /v1/auth/magic_link` (`client`, anonymous, `Orvano-Project`) with `email` and `redirect_url`, when SMTP is set up, answers `202` with no body for an email whether or not a user of the project has it. In one transaction it stores one sign in token of kind `magic_link` for the project and normalized email (`ore_` format of spec 0018, only its SHA-256 kept, expiring at now plus `Auth:Passwordless:MagicLinkLifetime`, 15 minutes by default), replacing any older one for that email (its link stops working), calls `IAuthEmails.QueueAsync` with `MagicLink`, the recipient (the user's stored email when a user has it, else the email as given, trimmed), the user ID or none, the link and `expires_at`, and writes `magic_link.requested` and its audit row (actor `anonymous`). The link is built by `RedirectLink` with `orvano_action=magic_link`. The email arrives in Mailpit with the link.
- **AC-2**: A send refuses or does nothing in these cases: an email that breaks spec 0010's email rule answers `400` `request.validation_failed` on `email`; a `redirect_url` that breaks spec 0018 AC-8 answers `400` on `redirect_url` with its code; a `create_user` that is not a boolean answers `400` on `create_user` (absent or `null` means `true`); no SMTP answers `409` `auth.email_not_configured` before any read or write. With `create_user: false` and no user with that email, it answers the same `202`, writes nothing and queues nothing. When the email's token of that kind was made less than 60 seconds ago (used tokens are gone, but an exhausted code still counts, AC-8) it answers `202` with `Retry-After` (the seconds left), makes no token, queues nothing and writes no event; two parallel first sends for one email and kind store one token and queue one email. A `202` that wrote nothing marks its idempotency key committed, so a replay answers the stored `202`, `Retry-After` included. Both sends call `SignInEmailGate.CheckAsync` after validation and before the transaction, the one place feature 27 adds its limits; today it allows every call. A dry run runs every check, writes inside its transaction, rolls back and answers `202`.
- **AC-3**: `POST /v1/auth/magic_link/sign_in` (`client`, anonymous, `Orvano-Project`) with the token of a current link, for an email a user of the project has, answers `201` with `Location: /v1/auth/session` and the token body of spec 0016, session method `magic_link`. In one transaction it deletes every sign in token of that project and email (both kinds), and when the user's `email_verified_at` is null it sets it to now, deletes the user's `verification` email token and writes `user.email_verified` (`via` `magic_link`); it writes `user_session.created`; each event with its audit row and the user as actor. After the commit it clears the user's password failure count (spec 0018 AC-7) on its own connection. The same token sent again answers `400` `auth.email_token_invalid`.
- **AC-4**: A sign in token for an email no user of the project has creates the user on use, in the sign in transaction: `email` as given at the send (trimmed), `email_verified_at` now, no password, writing `user.created` (audit diff `{has_email: true, has_password: false}`) and `user.email_verified` (`via` the method), then the session, answering `201` as AC-3. When the token was sent with `create_user: false` and no user has the email at use time, it answers `400` `auth.email_token_invalid` (counted) and creates nothing. When a user with that email appears or goes after the sign in chose its actor (a parallel password sign up), it answers `503` `auth.busy` with `Retry-After: 1`, keeps the token and counts nothing; the same request again signs in that user as AC-3 (AC-9 included), and no second user exists. A stored `email` that no longer passes `UserEmail` answers `400` `auth.email_token_invalid` (counted).
- **AC-5**: A magic link token that does not match `^ore_[0-9a-hjkmnp-tv-z]{48}$` answers `400` `auth.email_token_invalid` with no read and no count. One that is unknown, already used, replaced by a newer send, expired, of the other kind, or of another project answers the same code, and every such lookup counts in the `"user_tokens"` limiter (60 a minute per address, then `429` `auth.token_lookups_limited` with `Retry-After`); a successful sign in does not count. A dry run checks the token, keeps it, makes no user, session or signing key and answers `201` with both tokens `null`.
- **AC-6**: `POST /v1/auth/passcode` (`client`, anonymous, `Orvano-Project`) with `email` follows AC-1 and AC-2 without `redirect_url`: it stores a token of kind `passcode` holding a 6 digit code made by `RandomNumberGenerator` (`000000` to `999999`, leading zeros kept), stored only as `HMAC-SHA256` under the keyed hash of spec 0009 (purpose `auth.passcode`) over the project ID, the normalized email and the code, expiring at now plus `Auth:Passwordless:PasscodeLifetime` (10 minutes by default); it queues `Passcode` with the code, and writes `passcode.requested` and its audit row. A newer code replaces the older one. A magic link and a passcode for one email are independent until one of them is used (AC-3).
- **AC-7**: `POST /v1/auth/passcode/sign_in` (`client`, anonymous, `Orvano-Project`) with `email` and the current `code` answers as AC-3 and AC-4 with session method `passcode` and `via` `passcode`. Before the check the code has its outer white space trimmed and inner spaces and hyphens removed; what remains must match `^[0-9]{6}$`, else `400` `auth.passcode_invalid` with no read and no count. A malformed email answers the same `400` with no read and no count.
- **AC-8**: A wrong code, an email with no pending code, an expired code (`now >= expires_at`), an exhausted code, a used code and a code of another project all answer `400` `auth.passcode_invalid` with one body, and each counts in the `"user_tokens"` limiter. A wrong code also adds one to its token's `failed_attempts` in the check transaction, which commits even when the request fails or is a dry run; at 5 the code is exhausted: it stays stored until it expires, answers `400` even to the right code, and still holds back a new send for 60 seconds from its `created_at` (AC-2). Twenty parallel wrong tries for one email compare at most 5 codes. A counted `400` commits no outbox event, so it frees its idempotency key. The counter writes no event (a named exception).
- **AC-9**: A passwordless sign in (AC-3, AC-7) by a user whose `password_hash` is not null and whose `email_verified_at` is null (a password set before the email was proven) also, in the same transaction, clears `password_hash` and `password_changed_at`, deletes every email token of the user, ends every session of the user in the project before the new one starts (one `user_session.ended` with reason `password_cleared` each), and writes `user.password_changed` (`reason` `cleared`, `sessions_ended`) with its audit row; the user body then says `has_password: false` and `email_verified: true`. A user whose email was already verified keeps their password and sessions. A user with no password and no verified email (made by a server key) is verified and keeps their sessions. A password set before a verification link was used is not cleared (it cannot be told from a real user who signed up and then verified); this is spec 0018's accepted risk, handed on to features 24 and 28.
- **AC-10**: Races end consistently: two sign ins with one link, or with one code, give one `201` and one `400`; a passwordless sign in for a new email and a password sign up for it give one user (the sign in may answer `503` `auth.busy` once, and its retry signs that user in); a magic link sign in and a passcode sign in for one email at once give at most one new user and both succeed or the later one answers `400`; a passwordless sign in that clears an unproven password and a password sign in or change with that password never leave a session the clear should have ended (sign in and change already check, under the user lock, that the stored hash is the one they verified, spec 0018 AC-15).
- **AC-11**: With logs at `Debug`, across every flow of this spec (both sends for a known and an unknown email, the 60 second rule, both sign ins for a known and a new user, wrong and malformed tokens and codes, the fifth wrong try, the unproven password clear), the captured logs, every problem body, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` (outside the sealed part) and `core.idempotency_keys` hold no magic link token, its hash, link, passcode or its keyed hash; no audit row holds an end user email. Both sign ins carry `.WithSecretResponse()`; an anonymous caller's idempotency keys are scoped by its client address (spec 0006).
- **AC-12**: Every new operation carries its marks: all four are `client`, `.AllowAnonymous()` and `.RequiresProject()`, and answer `403` `auth.forbidden` when the pipeline set another caller (a console session), as refresh does. Every one honors `Idempotency-Key` and `Orvano-Dry-Run`. `RoleCoverageTests`, `ScopeCoverageTests` and the contract cases pass.
- **AC-13**: `auth.sign_in_tokens` sits behind the project wall; `auth.forget_project` also removes it when a project is deleted; the daily `auth.user_sessions.trim` also deletes sign in tokens whose `expires_at` has passed, writing no event (a named exception).
- **AC-14**: `Auth:Passwordless:MagicLinkLifetime` (5 minutes to 1 hour) and `Auth:Passwordless:PasscodeLifetime` (5 minutes to 1 hour) are validated at startup, each error naming its setting, and the metrics under *Observability* are recorded.
- **AC-15**: `contract/` is regenerated with the four operations, the two new events, the new error code and the new values of `sign_in_method`, `via`, `reason` and the session end reason; `contract export --check` passes; each operation has a contract case; the SDKs are regenerated (`generate --check` passes, and `ReaderTests` moves from 68 to 72 operations). The docs site gains `/docs/start/passwordless-sign-in/` with one compiled sample; `deploy/smoke-test.sh` sends a passcode and a magic link, reads each from Mailpit and signs in with each, all through Caddy; and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: magic links and passcodes in the Auth module, stored per project and email in their own table, made into a user on first use, ending in spec 0016's session.

A send stores one hashed token per project, email and kind and queues the email in the same transaction; using it proves the inbox, so it creates the user if needed, marks the email verified, clears a password that was set before the email was proven, and starts the session in one transaction.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `mailpit-integration` (`Aaronontheweb/dotnet-skills`, `.claude/skills/mailpit-integration/`)

Chosen with the engineer in the design conversation:

- **An email with no account**: the email always goes out, and the user is made only when the link or code is used, already verified; the app may send `create_user: false` to sign in existing users only. Runner up: make the user, unverified, when sending (as Supabase and Appwrite do), which leaves users for every typo and makes a stranger's request block a later password sign up with `409`.
- **A password set before the email was proven**: a passwordless sign in marks the email verified, clears that password and ends the user's other sessions, as a reset does. Runner up: verify and keep the password, which lets a squatter who knows it sign in again.
- **Which device a link works on**: any device that opens it; the link is single use, short lived and only goes to a registered origin. Runner up: optional device binding with a code challenge (PKCE), kept as a follow up.

Calls made while writing, each with its runner up (reasoning in `rationale.md`):

- **Paths and names**: `/v1/auth/magic_link` (send) and `/v1/auth/magic_link/sign_in`, `/v1/auth/passcode` (send) and `/v1/auth/passcode/sign_in`; operations `auth.send_magic_link`, `auth.sign_in_with_magic_link`, `auth.send_passcode`, `auth.sign_in_with_passcode`, so the SDKs say `signInWithMagicLink` beside `signInWithPassword`. Runner up: one `/v1/auth/otp` with a `type` field, which hides two different flows behind one shape.
- **Two sends, two emails**: a link and a code are separate requests and separate emails, because spec 0017 fixed one required variable per template (`link` or `code`) and `QueueAsync` refuses both in one email. Runner up: one email holding both, which needs a new template kind.
- **Storage**: a new table, `auth.sign_in_tokens`, keyed by project, normalized email and kind, because the token must exist before the user does; spec 0018 suggested widening `auth.email_tokens`, whose key is the user. Runner up: a nullable `user_id` on `auth.email_tokens` plus a second unique key, which mixes two lookups in one table.
- **The magic link token**: spec 0018's `EmailToken` (`ore_` plus 48 Crockford base32 characters over 30 random bytes, stored as SHA-256) and `RedirectLink` with `orvano_action=magic_link`. Runner up: a new prefix, which secret scanners and the SDK helper would have to learn for no gain.
- **The passcode**: 6 digits, the shape users know from other apps and inside spec 0017's 4 to 12 character rule; 5 wrong tries kill the code. Runner up: 8 characters of letters and digits, harder to guess but harder to type on a phone.
- **Hashing the passcode**: `HMAC-SHA256` with a key derived from the instance master key (spec 0009), over the project, the email and the code, because a plain SHA-256 of a 6 digit code is reversed in a second from a database dump. Rotating the master key voids pending codes, which live 10 minutes. Runner up: sealing the code with `ISecretProtector`, which needs a data key read per check for the same protection.
- **Lifetimes**: links 15 minutes, codes 10 minutes, each 5 minutes to 1 hour, as instance settings (per project ones come with feature 27). Runner up: one hour like a reset, which leaves a stolen inbox's link working longer.
- **The resend rule**: a second send of the same kind for the same email within 60 seconds answers `202` with `Retry-After` and sends nothing, so a script cannot fill an inbox or keep voiding a pending link before feature 27. It goes through `SignInEmailGate`, the one place feature 27 adds its limits. Runner up: no guard until feature 27.
- **One proof ends all pending proofs**: a sign in with either kind deletes every sign in token of that email in the project, so a link left in the inbox stops working once the user signed in with a code. Runner up: delete only the used one.
- **Verified on use**: a passwordless sign in marks the email verified (`via` `magic_link` or `passcode`) and deletes a pending verification link. Runner up: leave verification to the link of spec 0018, which would make a passwordless user unverified for ever.
- **New users get two events**: `user.created` then `user.email_verified`, so a consumer that acts on verification sees passwordless users too. Runner up: `user.created` alone with the flag in its diff.
- **The send events**: `magic_link.requested` and `passcode.requested`, not `user.…`, because the user may not exist yet; the audit target is the user when one exists, else the email (`email`, `eml_…`), and no audit row holds the address. Runner up: no event for an unknown email, which breaks the outbox rule for a stored token and a queued email.
- **Wrong codes are counted per code, not per email lock**: 5 wrong tries exhaust the code (kept until it expires, so the 60 second rule still binds), and every miss also counts in the address limiter; spec 0018's password failure lock is not used, so wrong codes never lock the user's password or magic link sign in. An attacker can still burn each new code with 5 wrong tries, denying passcode sign in while the magic link keeps working; per email and per IP limits are feature 27's. A success clears the password failure count, as a reset does. Runner up: count wrong codes in `auth.user_sign_in_failures`, which lets a stranger lock out every method that uses it.
- **Answers**: a used, wrong, expired or unknown link answers `400` `auth.email_token_invalid` (spec 0018's code); a code answers the new `400` `auth.passcode_invalid`; neither says why. Runner up: `401` `auth.invalid_credentials`, whose hint speaks of passwords.
- **Agent skills**: no new tool or package (the keyed hash is `HMACSHA256` and `HKDF` from the base library), so no search. **References**: none, as specs 0016 to 0018.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0016, `auth.user_sessions.sign_in_method` | Check `IN ('server', 'password')` | Adds `magic_link` and `passcode` |
| Spec 0016, `user_session.ended` reasons | Seven reasons | Adds `password_cleared` |
| Spec 0016, `auth.forget_project` and `auth.user_sessions.trim` | Users, sessions, email tokens, throttle rows | Also sign in tokens; the trim also deletes expired sign in tokens |
| Spec 0018, `user.email_verified` `via` | `link`, `password_reset` | Adds `magic_link`, `passcode` |
| Spec 0018, `user.password_changed` `reason` | `reset`, `change` | Adds `cleared` (a passwordless sign in cleared a password set before the email was proven) |
| Spec 0018, `orvano_action` values | `verify_email`, `reset_password` | Adds `magic_link` |
| Spec 0018, *Handed to later specs*, feature 23 | "Reuse `auth.email_tokens` (widen `kind`)" | Feature 23 keeps its tokens in `auth.sign_in_tokens`, keyed by email, because they exist before the user; `EmailToken`, `RedirectLink`, the resend rule and the limiter are reused |
| Spec 0018, *Handed to later specs*, features 21 and 22 | Seven password methods and the link helper | Also `sendMagicLink`, `signInWithMagicLink`, `sendPasscode`, `signInWithPasscode`; the link helper also handles `orvano_action=magic_link` |
| Spec 0006, idempotency | A stored response keeps its status, body and `Location` | It also keeps `Retry-After`, so a replayed `202` from the resend rule says the same wait |
| Spec 0016 and 0018, the `auth.busy` code | Too many password hashes at once | Also a passwordless sign in that lost a race with another change to the same user |
| Spec 0009, secrets | `ISecretProtector`, `ISecretKeys` | Adds `IKeyedHash`: an HMAC-SHA256 under a key derived (HKDF) from the current master key for a named purpose |
| Root `AGENTS.md`, outbox exceptions | Through spec 0018 | Adds the passcode failure counter (`auth.sign_in_tokens.failed_attempts`, which exhausts a code at 5) and the trim of expired sign in tokens |
| Design spec, Auth, Methods | "magic link, one-time passcode by email" | Adds: the user is made on first use, already verified, and a passwordless sign in clears a password set before the email was proven (spec 0021) |
| `tools/Orvano.SdkGen` tests | `ReaderTests` counts 68 operations | 72 |
| Scope, feature 23 | Needs a decision | Links this spec; its done when is unchanged |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Auth/Passwordless/` | `SignInTokenStore` (insert or replace, find by hash, find by email, count a miss, delete all of an email), `Passcode` (make, normalize, keyed hash), `SignInEmailGate` (allows every call today; feature 27's limits later), `PasswordlessEndpoints` (the four endpoints), `PasswordlessSender` (both sends), `PasswordlessSignIn` (the shared use step: find or create the user, verify, clear an unproven password, start the session), request types |
| `…/Auth/Users/` | `UserChanges` gains `ReasonCleared` (the clear writes through `PasswordChangedAsync`); `User` gains `ClearPassword` and `HasUnprovenPassword` |
| `…/Auth/UserSessions/` | `UserSession.MagicLinkMethod`, `PasscodeMethod`, the `password_cleared` end reason |
| `…/Auth/EmailLinks/` | `EmailTokenKinds` gains the `magic_link` action for `RedirectLink` |
| `…/Auth/` | `AuthOptions.Passwordless`, `AuthErrors.PasscodeInvalid`, `AuthMetrics`, `AuthModule` (endpoints, events), `SigningKeyJobs` (`forget_project`), `TrimUserSessionsJob`, `InitialAuth` regenerated |
| `server/src/Orvano.Infrastructure/Secrets/` | `IKeyedHash` and its implementation on `MasterKeyring` |
| `server/src/Orvano.Wire/Events/` | `MagicLinkRequested`, `PasscodeRequested`; the doc comments of `UserEmailVerified`, `UserPasswordChanged` and `UserSessionEnded` name the new values |
| `server/tests/` | The classes in *Critical test scenarios*; `UserTestSupport` gains `SignInWithPasscodeAsync` and `SignInWithMagicLinkAsync`; `EmailLinkTestSupport` gains `CodeOf` (the code from Mailpit) |
| `deploy/smoke-test.sh` | The passcode and magic link steps |
| `contract/`, `sdks/*/generated/`, `tools/Orvano.SdkGen.Tests` | Regenerated; the operation count |
| `website/src/content/docs/docs/start/passwordless-sign-in.mdx`, `website/samples/typescript/passwordless-sign-in.ts` | The docs page and its sample |

No console screen: the templates exist (spec 0017), the Users and Sign in methods pages are feature 28.

### Data model

Schema `auth`. `InitialAuth` is regenerated once, in build step 1, with the whole target below and its hand written SQL carried across.

**`auth.sign_in_tokens`** (new, project wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `project_id` | `uuid` | no | Primary key `(project_id, email_normalized, kind)` (its leading column serves the wall's index) |
| `email_normalized` | `text` | no | The normalized address the email went to; the lookup key |
| `kind` | `text` | no | Check `IN ('magic_link', 'passcode')` |
| `email` | `text` | no | The address as given (trimmed), stored on the user when the use creates one |
| `token_hash` | `bytea` | no | 32 bytes (check). Magic link: `SHA256(UTF8(token))`; passcode: the keyed hash. Unique index |
| `create_user` | `boolean` | no | Whether using it may create a user |
| `failed_attempts` | `integer` | no | Default 0; check `0 <= failed_attempts <= 5` (5 is exhausted); stays 0 for a magic link |
| `created_at` | `timestamptz` | no | The resend rule reads it |
| `expires_at` | `timestamptz` | no | `created_at` plus the kind's lifetime. Index for the trim |

**`auth.user_sessions`** (changed): `sign_in_method` check `IN ('server', 'password', 'magic_link', 'passcode')`.

**Relationships**: a project and email have 0 or 1 token per kind. A token names no user: the user is found by `auth.users.email_normalized` (unique per project) when the token is used. Nothing references another module's table.

**State transitions**:

- A sign in token: `current`, then `used` (deleted, with the email's other token), `replaced` (overwritten by a newer send), `exhausted` (a code at 5 wrong tries, kept until it expires), `expired` (derived; deleted by the trim). Only `current`, under 5 wrong tries and `now < expires_at` is accepted.
- A user made by this feature: born verified, with no password; later states as spec 0018.
- A user's password: `set` before verification to `none` by a passwordless sign in (AC-9). A password set after verification is never cleared by this feature.
- A user's email: `unverified` to `verified` by a passwordless sign in.

### Tokens, codes and formats

- **Magic link token**: spec 0018's `EmailToken.Generate()`; parsed with exactly `^ore_[0-9a-hjkmnp-tv-z]{48}$`; stored as its SHA-256.
- **Link**: `RedirectLink.TryBuild(redirect_url, …, token, "magic_link")`, spec 0018's rule (registered web origin, 2,048 characters at most), with `orvano_token=<token>&orvano_action=magic_link`.
- **Passcode**: `RandomNumberGenerator.GetInt32(1_000_000)` written as 6 digits with leading zeros. Normalized at use: trim, remove `' '` and `'-'`, then exactly `^[0-9]{6}$`.
- **Passcode hash**: `IKeyedHash.Compute("auth.passcode", data)` where `data` is the 16 bytes of the project ID, the UTF-8 of `email_normalized`, one zero byte, and the 6 ASCII digits. Compared with `CryptographicOperations.FixedTimeEquals`.
- **Keyed hash** (`IKeyedHash`, a public interface in Infrastructure `Secrets/` with an internal implementation over `MasterKeyring`, so Auth uses no internal type): `HMACSHA256` under `HKDF-SHA256(current master key, label "orvano/keyed-hash/<purpose>/v1")`, the key derived once per purpose and kept for the process. A purpose matches `^[a-z][a-z0-9_.]{0,62}$`. It reads the master key only on first use, like `MasterKeyring`.

### Flows

Every change reads `TimeProvider` once and uses that time for its rows, events and audit rows. Each transaction sets the project's wall and calls `IProjectDirectory.HoldAsync` first (gone: `404` `project.not_found`). Lock order: project hold, user row (`FOR UPDATE`), the email's sign in tokens (both kinds in one statement, `WHERE project_id = $1 AND email_normalized = $2 ORDER BY kind FOR UPDATE`), the user's email tokens, the user's sessions, the signing key (spec 0018's order with sign in tokens inserted after the user). The passcode check transaction locks only its own token row and holds nothing else. The four endpoints take their project and organization from `AnonymousProject` as spec 0018's anonymous flows do, and answer `403` `auth.forbidden` when the pipeline set another caller.

**Send** (`magic_link` or `passcode`): validate `email` through `UserEmail`; for a magic link, make the token and build the link (`400` on `redirect_url`); `IAuthEmails.IsConfiguredAsync` (false: `409`); `SignInEmailGate.CheckAsync(project, emailNormalized, kind, clientIp)`; transaction: read the user by `email_normalized` (no lock); none and `create_user` false: mark the idempotency key committed, commit, `202`; else the conditional upsert `INSERT … ON CONFLICT (project_id, email_normalized, kind) DO UPDATE SET … , failed_attempts = 0 WHERE sign_in_tokens.created_at <= $now - interval '60 seconds' RETURNING created_at`. No row returned means a token younger than 60 seconds exists (the conflict row is locked by the statement, so two parallel first sends serialize and the second takes this branch): read its `created_at`, mark the key committed, commit, `202` with `Retry-After`. A row returned: `QueueAsync`, the event and its audit row (actor `anonymous`), commit through `ChangeCommitter`, `202`. The tenant actor is `system` from the gate on, so the `202` is stored with its idempotency key for replay, and the audit row records the actor as `anonymous` (spec 0018's recovery does the same). The email's language and template are spec 0017's (the project's version of the kind, else the built in default).

**Gate** (`SignInEmailGate`): today it holds no state and allows every call; the 60 second rule lives in the send's upsert because it needs the row. Feature 27 adds its per IP and per email limits in `CheckAsync`, answering `429` with `Retry-After` before any write (done by spec 0026, which also moves the gate call ahead of the SMTP check).

**Magic link sign in**: parse (bad: `400`, no read, no count); the `"user_tokens"` limiter (refused: `429`); read the token row by hash under the wall without a lock (none, other kind or expired: `400`, counted); then the use step.

**Passcode sign in**: normalize `email` and `code` (bad: `400`, no read, no count); the limiter (refused: `429`); the check transaction, its own connection, never rolled back for a dry run (only the use step is): set the wall, read the email's `passcode` row `FOR UPDATE`; none, expired or exhausted: commit, `400`, counted; compute the keyed hash and compare in fixed time; wrong: add one to `failed_attempts` (5 exhausts it), commit, `400`, counted; right: commit with no change and take the hash it matched to the use step.

**Use step** (`PasswordlessSignIn`, both methods, with the row's `email_normalized`, `email`, `kind`, `token_hash` and `create_user`): the tenant actor can be set only once per request, so it is chosen first: read the user's ID by `email_normalized` with no lock in a short transaction, and act as that user, or as a new `UserId` when there is none; then ensure the signing key in its own short transaction (skipped in a dry run, spec 0018); main transaction: read the user by `email_normalized` `FOR UPDATE`; lock both of the email's token rows and check that this kind's row is still there with the same `token_hash`, unexpired and not exhausted (else `400`, counted); no user and `create_user` false: `400`, counted; a user that is not the one first read (one appeared or went since): `503` `auth.busy` with `Retry-After: 1`, the token kept, nothing counted; no user: check the stored `email` with `UserEmail` (bad: `400`, counted), insert the user with the chosen ID (verified, no password), `user.created` and `user.email_verified`; a unique violation on the email (a parallel sign up won) answers the same `503`, and the retry finds that user and applies everything below to it, AC-9 included (a token gone by then answers `400`); a user: when `email_verified_at` is null: set it, delete the user's `verification` email token, write `user.email_verified`; and when the user also has a password (AC-9): clear it, delete every email token of the user, delete every session of the user with `user_session.ended` (`password_cleared`) each, write `user.password_changed` (`cleared`, `sessions_ended`). Then delete every sign in token of the email in the project; `SessionStarter.StartInAsync(…, method, ClientIp, User-Agent)`; commit; clear the user's password failure count after the commit on its own connection; `201`. A dry run rolls back and answers both tokens `null`.

**Dry runs**: as spec 0018: every flow runs its checks, writes inside its transaction and rolls back; `QueueAsync` is still called and its ID goes only into the recorded event; a wrong code still counts (the check transaction is not the dry run's); answers carry `null` tokens. An answer that committed no outbox event frees its idempotency key (a counted `400` included); a `202` that wrote nothing marks its key committed itself.

**Project delete and trim**: `auth.forget_project` also deletes the project's `sign_in_tokens`. `auth.user_sessions.trim` also deletes, per project, sign in tokens with `expires_at <= now`, in the job's shared batches of 10,000, writing no event.

### API surface

All under `/v1`, all `client`, `.AllowAnonymous()`, `.RequiresProject()` (`Orvano-Project` required). Every `POST` honors `Idempotency-Key` and `Orvano-Dry-Run`; both sign ins carry `.WithSecretResponse()`.

| Endpoint (operation) | Method | Key inputs | Key outputs | Key errors |
|---|---|---|---|---|
| `/auth/magic_link` (`auth.send_magic_link`) | POST | `email: string` (req), `redirect_url: string` (req), `create_user: boolean` (opt, default `true`) | `202`, `Retry-After` within 60 seconds | `400`, `409` `auth.email_not_configured` |
| `/auth/magic_link/sign_in` (`auth.sign_in_with_magic_link`) | POST | `token: string` (req) | `201`, `Location: /v1/auth/session`, token body | `400` `auth.email_token_invalid`, `429` `auth.token_lookups_limited`, `503` `auth.busy` |
| `/auth/passcode` (`auth.send_passcode`) | POST | `email: string` (req), `create_user: boolean` (opt, default `true`) | `202`, `Retry-After` within 60 seconds | `400`, `409` `auth.email_not_configured` |
| `/auth/passcode/sign_in` (`auth.sign_in_with_passcode`) | POST | `email: string` (req), `code: string` (req) | `201`, `Location`, token body | `400` `auth.passcode_invalid`, `429` `auth.token_lookups_limited`, `503` `auth.busy` |

**Bodies**: the token body of spec 0016 with spec 0018's user fields. `202` answers carry no body. Every operation can also answer the usual `400` header errors and `404` `project.not_found`.

**Errors** (new, `AuthErrors`, docs link to `/docs/start/passwordless-sign-in/`):

| Code | Status | Title | Hint |
|---|---|---|---|
| `auth.passcode_invalid` | 400 | Code not valid | The code is wrong, expired, used, or replaced by a newer one, and 5 wrong tries end it. Ask for a new code |

### Events

Payload types in `Orvano.Wire/Events/`, registered by the Auth module. Each writes an audit row with the same action and time; none holds a token, a code, a hash, a link or (in the audit row) an email.

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `magic_link.requested` | send magic link | `project_id`, `user_id` (null for a new email), `email_id`, `expires_at`, `create_user` | `user` when one has the email, else `email` and the `eml_` ID; `after` `{expires_at, new_email}` |
| `passcode.requested` | send passcode | the same | the same |
| `user.created` (spec 0016) | a sign in that makes the user | unchanged | `after` `{has_email: true, has_password: false}` |
| `user.email_verified` (spec 0018) | a sign in by an unverified or new user | `via` `magic_link` or `passcode` | as spec 0018 |
| `user.password_changed` (spec 0018) | AC-9 | `reason` `cleared`, `sessions_ended` | as spec 0018 |
| `user_session.created`, `user_session.ended` (spec 0016) | every sign in; AC-9 | methods `magic_link`, `passcode`; reason `password_cleared` | as spec 0016 |

The sends' events carry the actor `system` and their audit rows `anonymous`; the sign ins' carry the user (chosen before the main transaction, the new user's ID included). Wrong codes, refused tokens and the trim write no event and no audit row.

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| Send | `email_normalized`, `email` | The body through `UserEmail` |
| Send | Whether a user exists, the user ID | `auth.users` by `email_normalized` under the wall |
| Send | Recipient | The user's stored `email`, else the body's email trimmed |
| Send magic link | `token`, `token_hash`, link | `EmailToken.Generate()`, its SHA-256, `RedirectLink` with `magic_link` |
| Send passcode | `code`, `token_hash` | `Passcode.Generate()`, `IKeyedHash` over project, email and code |
| Send | `expires_at` | `now + Auth:Passwordless:MagicLinkLifetime` or `PasscodeLifetime` |
| Send | `create_user` | The body, default `true` |
| Send | `Retry-After` | `created_at + 60 seconds - now`, whole seconds, at least 1 |
| Send | `email_id` in the event | `QueueAsync`'s answer |
| Queued email | `Kind`, `Link` or `Code`, `ExpiresAt`, `UserId` | `MagicLink` or `Passcode`; the link or code; the token's `expires_at`; the user's ID or none |
| Queued email | App name, sender, `expires_in` | Spec 0017 |
| Sign in | Which project and email | The token row found by hash (link) or by the body's email (code) under the header project's wall |
| Sign in | Which user | `auth.users` by the row's `email_normalized` |
| New user | `email`, `email_normalized`, `email_verified_at` | The row's `email` through `UserEmail`; `now` |
| Sign in | Session `ip`, `user_agent`, `sign_in_method` | `TenantContextHolder.ClientIp`; `User-Agent` cut to 512; `magic_link` or `passcode` |
| Sign in | `via` | The method |
| AC-9 | Whether the password is unproven | `password_hash IS NOT NULL AND email_verified_at IS NULL` on the locked user row |
| AC-9 | `sessions_ended` | Rows deleted in the same transaction |
| Wrong code | `failed_attempts` | The row, plus one |
| Limiter | The address key | `CallerKeys.ForAddress(ClientIp)` and the `"user_tokens"` `RejectionLimiter` |
| Events | `occurred_at` and timestamps | One `TimeProvider.GetUtcNow()` per change |

### Key invariants

- At most one current token per project, email and kind; a token works only while current, unexpired and (for a code) under 5 wrong tries, and only once.
- A successful passwordless sign in leaves no sign in token for that email in the project, and the user's email verified.
- No user exists from this feature until its inbox was proven.
- After a passwordless sign in, the user has no password that was set before the email was proven, and no session from before that clear.
- An email is queued only in the transaction that stored its token.
- No token, code, hash or link leaves the module except a link or code in the sealed job payload and the session tokens in the answer that issued them.

### Security model

- **Who may do what**: anyone who knows the project ID may ask for a link or code for any email and use one (anonymous `client` endpoints, as the design intends); with `create_user: true` (the default), anyone may thereby sign up, as password sign up already allows. There is no switch to turn the methods off until feature 28's Sign in methods page; that is accepted, as for password sign up. API keys and console sessions call none of them (a console session gets `403`).
- **Guessing a code**: 1 in a million per try, 5 tries per code, a new code at most once a minute per email (an exhausted code still holds the minute), and every miss counted against the address (60 a minute). An attacker gets at most 5 tries a minute per email from any number of addresses, about 1 in 200,000 for each minute. A cap across codes per email (say 3 exhausted codes an hour) is feature 27's.
- **Denying passcode sign in (accepted risk)**: anyone can exhaust each new code with 5 wrong tries, so a determined stranger can keep a user from signing in by code; the magic link and the password are unaffected. Feature 27's per IP and per email limits narrow it.
- **Login CSRF (accepted risk)**: a stranger can ask for a link to their own email and get a victim to open it, signing the victim into the stranger's account. The docs tell apps to show "Signed in as …" after a magic link sign in; device binding (a follow up) closes it.
- **A password set before a verification link** (spec 0018's accepted risk): a squatter who set a password and got the owner to click a verification link keeps that password, because AC-9 only clears a password while the email is still unverified, and such a password cannot be told from a real user's who signed up and then verified. Handed to features 24 and 28.
- **Shared addresses**: the `"user_tokens"` limiter counts per address, so many users behind one NAT (an office, a campus) who mistype codes can hit it together; the docs say so and feature 27 owns finer limits.
- **Guessing a link**: 240 random bits; misses counted against the address.
- **A database dump**: links are stored as SHA-256 of 240 bit tokens; codes as an HMAC under a key the database never holds, so a dump does not reveal a code.
- **Where links go**: only to an origin the developer registered (spec 0018), so a link cannot carry a token to an attacker's site. A page on a registered origin that redirects anywhere could leak it; the docs say to point `redirect_url` at a page you control and to send `Referrer-Policy: no-referrer`.
- **Mail scanners**: the link opens the app's page and the app posts the token, so a scanner that only fetches the URL uses nothing; one that runs scripts could. The docs suggest a "Sign in" button on the landing page when users sit behind such scanners.
- **Forwarded or stolen inbox**: whoever holds the email holds the account, the same trust a password reset already places in the inbox; links live 15 minutes and codes 10.
- **Email flooding and voiding**: one email of each kind per address per minute until feature 27; a stranger can void a pending link or code once a minute (accepted until feature 27).
- **Account discovery**: the sends answer alike for known and unknown emails; with `create_user: false`, an unknown email never gets `Retry-After`, so a second quick send tells a known email from an unknown one (accepted: password sign up already reveals it).
- **Squatting**: a stranger who signed up with the owner's email keeps nothing once the owner signs in from the inbox (AC-9). A stranger cannot make a passwordless user for someone else's email, because creation needs the inbox.
- **Personal data**: emails in `sign_in_tokens` behind the wall, gone within a day of expiry and with the project. No end user email in the audit log.
- **Compliance scope**: none beyond holding end user emails.

### Configuration required

`AuthOptions` gains `Passwordless`, validated at startup:

- `Auth:Passwordless:MagicLinkLifetime`: default `00:15:00`, 5 minutes to 1 hour.
- `Auth:Passwordless:PasscodeLifetime`: default `00:10:00`, 5 minutes to 1 hour.

Constants: 6 digits, 5 wrong tries, the 60 second resend rule. No new Compose setting.

### Observability

- `AuthMetrics`: `orvano.auth.email_tokens.issued` and `orvano.auth.email_tokens.used` (spec 0018) take the kinds `magic_link` and `passcode`; new `orvano.auth.passcode_failures` (counter, `result`: `wrong`, `exhausted`), `orvano.auth.passwordless_users_created` (counter, `method`) and `orvano.auth.unproven_passwords_cleared` (counter). `orvano.auth.user_sessions.started` gets `method=magic_link` and `method=passcode`. Dry runs count no metric.
- Logs at `Information`: a sign in link or code sent (user ID or "new email", project), a user created by passwordless sign in, an unproven password cleared (IDs only). At `Warning`: a code exhausted by 5 wrong tries (project and IP; the check transaction reads no user). No line holds an email, a token, a code, a hash or a link.

### Docs site

`/docs/start/passwordless-sign-in/`: when to use a magic link or a passcode; sending each; the landing page for a link (registering the web platform, `redirect_url`, reading `orvano_token` when `orvano_action` is `magic_link`, posting it, clearing it from the address bar, `Referrer-Policy: no-referrer`, a button for scanned inboxes); typing a code; that the first use creates the user, verified, and `create_user: false`; the 60 second rule and `Retry-After`; lifetimes and the 5 tries, and that a stranger can burn codes (offer the magic link too); showing "Signed in as …" after a magic link sign in (login CSRF); that many users behind one address share the token limiter; that a passwordless sign in clears a password set before the email was verified, and why; editing the two email templates; each error code. One compiled sample through `<Sample>`: `passwordless-sign-in.ts` (reads `ORVANO_URL` and `ORVANO_PROJECT`, sends a passcode to an address from `ORVANO_EMAIL`, signs in with a code read from standard input, reads the session, signs out).

### Critical test scenarios

- Magic link (`MagicLinkTests`, `PipelineTestHost`, Mailpit): send for a known and an unknown email, the link and its action, the event and audit row with the right target; sign in for a known user, the token body, method and verified email; a new user made on use; `create_user: false` for an unknown email sends nothing and its token never creates; a used, replaced and expired link; a bad format with no read; the limiter at 61; dry runs, verifies **AC-1**, **AC-2**, **AC-3**, **AC-4**, **AC-5**
- Passcode (`PasscodeTests`, Mailpit, `ManualClock`): the code from Mailpit, the stored keyed hash (not the SHA-256 of the code), the spaced and hyphenated forms accepted, a malformed code with no read; wrong, expired, used, other project and no pending code give one body; the fifth wrong try exhausts the code, the right code then fails and a new send within the minute answers `Retry-After`; a wrong try in a dry run still counts; 20 parallel wrong tries compare at most 5; the 60 second rule with `Retry-After` and its replay; two parallel first sends queue one email; a passcode sign in voids the pending link, verifies **AC-6**, **AC-7**, **AC-8**
- Unproven password (`PasswordlessSignInTests`): a password user who never verified loses the password and every old session, gains a verified email and the events; a verified password user keeps both; a server made user with no password keeps its sessions; spec 0018 sign in with the cleared password answers `401`, verifies **AC-9**
- Races (`PasswordlessRaceTests`): two sign ins with one link and with one code; a passcode sign in for a new email beside a password sign up; a link and a code for one new email at once (no deadlock); the retry after a lost insert applies AC-9 to the user it finds; a clear racing a password sign in, verifies **AC-10**
- Leaks (`PasswordlessLeakTests`, logs at `Debug`), verifies **AC-11**
- Marks and conventions (`RoleCoverageTests`, `ScopeCoverageTests`, contract cases, a console session gets `403`), verifies **AC-12**
- Wall and cleanup (`ProjectWallTests`, project delete, the trim with a `ManualClock`), verifies **AC-13**
- Options, metrics and the keyed hash (`StartupValidationFailure` per setting, `MeterListener`, `KeyedHashTests` unit: one purpose gives one key, two purposes differ, a bad purpose throws), verifies **AC-14**
- The docs build with its sample, the contract and SDK checks, `ReaderTests`, the smoke test, verifies **AC-15**

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 21, 22. SDK cores | `sendMagicLink`, `signInWithMagicLink`, `sendPasscode`, `signInWithPasscode`; the URL helper handles `orvano_action=magic_link` and signs in; `Retry-After` on a `202` shown to the caller |
| 24. Google & Apple sign in | Users made by this feature are verified, with no password, so an OAuth sign in with their verified email links to them; the AC-9 clear is the model for an unproven password |
| 25. Next.js helpers | A route that lands the magic link and sets the session cookies |
| 26. Flutter SDK | Deep links for the magic link; custom URL schemes need a redirect rule beyond web origins (spec 0018's follow up) |
| 27. Auth abuse protection | Per IP and per email limits on both sends in `SignInEmailGate.CheckAsync` (the 60 second rule may then go), a cap on exhausted codes per email (passcode denial), and finer limits than the per address `"user_tokens"` limiter for shared addresses; per project lifetimes and the code length on the security settings page, overriding `Auth:Passwordless`. Settled by spec 0026: `SignInEmailGate.CheckAsync` counts `email_per_ip` and `email_per_email` (the 60 second rule stays); the passcode cap is `passcode_per_email`; shared server addresses are solved by forwarding (shared NAT is not); lifetimes and the code length move to the Auth scope's Deferred list |
| 28. User management & labels | The Sign in methods page turns magic link and passcode on and off (a turned off method answers before any write); a blocked user's passwordless sign in is refused; changing a user's email deletes sign in tokens of the old address; showing a password set before the email was verified needs `password_changed_at < email_verified_at` (no stored flag). Done by spec 0027 (AC-5, AC-7, AC-8, AC-13): the `magic_link` and `passcode` switches, the blocked refusal, the sign in tokens of an old or deleted email removed |

## Build plan

Tracer Bullet: step 1 runs one thin thread from an anonymous send through Mailpit to a session for a new user; each later step thickens one strand.

1. The thread: regenerate `InitialAuth` (`auth.sign_in_tokens` with its wall and indexes, the widened `sign_in_method` check); `SignInTokenStore`; `auth.send_magic_link` without the resend rule or `create_user`; `auth.sign_in_with_magic_link` for a known and a new user (verified on use, sign in tokens deleted); `magic_link.requested` and the user events with audit rows; `AuthOptions.Passwordless`; contract cases, satisfies **AC-1**, **AC-3**, **AC-4**
2. Refusals and rules: the format check, the limiter, single use, replace on resend, `create_user`, `SignInEmailGate` and the 60 second rule, the SMTP and link refusals, dry runs, the race of a new user with a password sign up, satisfies **AC-2**, **AC-5**
3. Passcode: `IKeyedHash` in Infrastructure, `Passcode`, `auth.send_passcode`, `auth.sign_in_with_passcode` with the counted misses and the fifth try, `passcode.requested`, `auth.passcode_invalid`, satisfies **AC-6**, **AC-7**, **AC-8**
4. The proven inbox: the unproven password clear with session ending and its events; the race tests, satisfies **AC-9**, **AC-10**
5. Close: `forget_project` and the trim, the leak test, the marks, the settings checks and metrics, contract export and SDK regeneration with the `ReaderTests` count, the smoke test, the docs page and sample, the amendments under *Where this spec changes earlier documents*, satisfies **AC-11**, **AC-12**, **AC-13**, **AC-14**, **AC-15**

## Consequences

**Positive**:
- App users can sign in, and sign up, with nothing but their inbox, by link or by code, ending in the same session as every other method.
- Passwordless users are verified from the start, which feature 24's account linking can trust.
- Signing in from the inbox is a second way, beside a reset, to take back an email a stranger signed up with.
- Feature 27 has one place to add send limits.

**Negative / tradeoffs**:
- Whoever controls the inbox controls the account; a forwarded link or a read code signs someone in within its lifetime.
- A real user who set a password and never verified loses that password on their first passwordless sign in, and must reset to get one back.
- Anyone can make Orvano email any address a link or code once a minute per kind until feature 27, and can void a pending one as often.
- A link sent from one device signs in whichever device opens it; device binding is a follow up.
- Rotating the instance master key voids pending codes.
- Four more operations, two more events and one more error code in the contract and the SDKs.

**Neutral**:
- `InitialAuth` is regenerated, so dev and test databases are recreated.
- No console screen; the email templates already exist.

## Follow-up

- [x] Apply the amendments under *Where this spec changes earlier documents* (build step 5).
- [ ] Optional device binding for magic links (a `code_challenge` at send and a verifier at sign in, PKCE style), if apps ask for it.
- [x] Revisit a code length or alphabet setting with feature 27's per project settings. Spec 0026 left it out of the Security page; tracked in the auth scope as "Per project lifetimes and code length".
- [ ] The TypeScript SDK (spec 0019) answers `void` for `sendMagicLink` and `sendPasscode`, so an app cannot read the `Retry-After` of a `202` from the 60 second rule, as the handoff row for features 21 and 22 asked. Surface it in the SDK core (feature 22's Dart core can do the same).
