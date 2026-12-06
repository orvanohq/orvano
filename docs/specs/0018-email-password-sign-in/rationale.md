# 0018. Email and password sign in: rationale

The decision record behind [index.md](index.md). `/develop` builds from `index.md`; this file says why.

## Context

Orvano projects can hold users and sessions since spec 0016, but only a server key can start a session: an app with no backend of its own has no way to let people in. Email and password is the first built in method on the scope (feature 20, M2, Beta), and the design spec fixes its outline: Argon2id hashing, a minimum of 8 characters, a breached password check with k anonymity on by default, a verification email and a password reset by email. Specs 0016 and 0017 fixed the ends of the thread: every sign in ends in `SessionStarter`, and every auth email goes through `IAuthEmails.QueueAsync` inside the caller's transaction.

Several forces pull against each other. A self hosted instance may run offline or behind a strict egress policy, yet the breached password check is on by default and its data lives on a third party service. Orvano has no public URL setting yet (feature 102 owns it), so an emailed link cannot point at an Orvano page. Rate limits per IP and per email belong to feature 27, but a password endpoint is the first one an attacker scripts. And the console already has a password hasher, rules, a hash limit and a failure lock (spec 0010), which an end user strand should reuse without mixing console accounts and app users.

Mistakes here are account takeovers: a link sent to an attacker's site, an email address claimed by a stranger before its owner, a guessable password, a session that survives a reset. The cost of not deciding is that features 23, 24 and 28 (magic links, OAuth linking, user management) each invent their own token table, link rule and password handling.

## Options considered

### Option 1: email and password in the Auth module, on the console's password strand, with links back to the app (chosen)

Sign up and sign in are anonymous `client` endpoints of the Auth module. They reuse `PasswordHasher`, `PasswordHashGate` and `PasswordRules` (with the minimum as a parameter) and spec 0010's failure lock in a per project table, and end in `SessionStarter` with method `password`. Verification and reset tokens are opaque random tokens stored as hashes, one per user and kind, in `auth.email_tokens`; the emailed link goes back to a page of the app whose origin is a registered web platform, and the app posts the token to Orvano. The breach check is a range query to Pwned Passwords that fails open.

**Pros**:
- Everything security critical already exists and is tested: the hasher, the hash limit, the dummy hash for unknown emails, the atomic failure count.
- No new public URL, no hosted page, no new package.
- The link rule reuses the CORS origins developers already register (spec 0012), so a token can only travel to an origin the developer named.

**Cons**:
- Every app must build a landing page for the two links (the SDKs and feature 25 will help).
- A mobile only app needs a universal link domain until custom schemes are allowed.

### Option 2: Orvano hosted pages for verification and reset

The emailed link opens a small page served by Orvano (`/auth/verify`, `/auth/reset`) that does the work and then redirects to the app.

**Pros**:
- Apps need no landing page; the reset form is ready made.

**Cons**:
- Needs the canonical public URL setting (feature 102), which does not exist, so feature 20 would wait.
- A themed page per project becomes a design surface of its own (branding, languages, accessibility) that the console and docs must carry.
- Still needs a redirect rule for where the page goes afterwards.

### Option 3: ASP.NET Core Identity for end users

Use Identity's `UserManager`, token providers and stores, with a custom store over `auth.users`.

**Pros**:
- Well known, with token providers for confirmation and reset.

**Cons**:
- Built around one user table per app, EF Core stores and Data Protection backed tokens; spec 0010 chose no Data Protection in v1, and project walls and raw Npgsql do not fit its stores.
- Its default hasher is PBKDF2; Argon2id is a design spec requirement and already implemented.
- A second way to do passwords next to the console's, for no gain.

## Rationale

Option 1 is the only one that ships now without inventing infrastructure: Option 2 waits on feature 102 and adds a hosted UI to maintain, and Option 3 fights the module's data access model and the Argon2id requirement. Reusing spec 0010's strand means the hard parts (hash cost limits, equal timing for unknown emails, the atomic failure count) carry their tests with them, and only the per project keying is new.

The engineer chose that users sign in before verifying (the Firebase and Appwrite model). That makes sign up reveal taken emails, so the spec does not pretend otherwise: recovery answers alike for consistency, and the docs name the leak. It also creates the squatting case (a stranger signs up with someone else's email). The reset closes it: a completed reset proves the inbox, ends every session and marks the email verified, so the owner always wins; feature 24 must not undo that by linking an OAuth identity to an unproven account.

For the breach check the engineer chose fail open. The forces are an offline self hosted server against a default that must not lock people out. Fail open keeps sign up working everywhere, a warning and a metric make a long outage visible, an instance switch turns the call off, and the mirror URL lets a careful self hoster keep the check with no outside call. Applying it to console passwords too closes the gap spec 0010 left open ("the breach check waits for feature 20"); an admin account should not be weaker than an app user's.

The failure lock is pulled forward from feature 27 because the engineer judged a Beta password endpoint with only the instance rate limit too open. It reuses spec 0010's statement and settings, so feature 27 later makes the numbers settable per project and adds per IP limits instead of building a lock from scratch. Its known weakness (anyone can lock an email for 15 minutes) is accepted, as spec 0010 accepted it for the console.

### Calls made while writing

- **Verify does not sign in.** The user got a session at sign up; making the 24 hour verification link a sign in link would add a second credential with a long life. Runner up: verify answers a session (Supabase), saving a step when the link opens on another device.
- **Reset signs in.** The user just proved the inbox and chose a password, and every old session is gone; asking them to type it again adds nothing. Runner up: `204`.
- **Change password is in.** Without it the only way to replace a known password is a reset by email. It is small (the same policy, lock and session ending). Runner up: feature 28.
- **One token table, one row per user and kind.** At most one live link per kind keeps reasoning simple, and replacing the row means no trim and no extra named exception. Feature 23 widens `kind`. Runner up: columns on `auth.users`.
- **`ore_` tokens.** The spec 0016 refresh token shape with its own prefix: double click selectable, recognisable by secret scanners, 240 bits. Runner up: base64url (the console invite token).
- **The address is part of the token.** A token is void when the user's email changes (feature 28), so an old link cannot verify a new address or reset after an email change. Runner up: tokens bound to the user only.
- **The resend rules.** One verification email per user per minute, and one reset email per user per 5 minutes, stop a script from filling an inbox or voiding a pending reset link every minute until feature 27, at the cost of one column read. The longer reset rule came from the cross check. Runner up: nothing until feature 27.
- **`409` when SMTP is missing.** A developer testing sign up with a link learns at once that the instance cannot send email, and no user is left waiting for an email that will never come. Sign up without a link still works. Runner up: accept and drop.
- **No audit rows for failed end user sign ins.** The audit log is for admins (spec 0014); an app's users can fail thousands of times a day, and an anonymous failure row per attempt would bury every other row. Metrics and logs carry the signal. Runner up: spec 0010's rule.
- **`StartInAsync`.** Sign up and reset must not commit a user or a new password without the session the answer promises, or the reverse. One transaction with spec 0016's lock order (tokens slotted between the user and the sessions) keeps that. Runner up: two transactions.
- **`IsRegisteredWebOrigin` through `IProjectDirectory`.** The Projects module already holds every web origin in memory for CORS; asking it keeps the module wall and costs no read. Runner up: Auth reads `projects.platforms`.
- **Range query details.** SHA-1 over the NFKC password matches what the hasher stores; `Add-Padding` hides the real bucket size; the system proxy is honored so an egress proxy works; nothing about the prefix is logged, since 5 hex characters of a password's hash are still about the password. Runner up: an in memory cache of range answers, not worth it at sign up volumes.
- **Lifetimes.** 24 hours for verification (people read email later) and 1 hour for reset (a stronger credential), as instance settings until feature 27. Runner up: one value for both.
- **Throttle table per project.** Console accounts are instance wide and keyed by email alone; app users are per project and must sit behind the wall. A second table keeps both clean. Runner up: one table with a nullable project.

### Changes from the cross check

An independent pass on another model found load bearing gaps, all applied: sign in and change check the stored hash again under the user lock, so a reset that wins a race is never undone (AC-15); the range request's prefix is kept out of HTTP client logs and trace spans (AC-16); dry runs are defined for every flow; the signing key is ensured before the long user transaction; sign up names the new user as its actor; the verification lifetime caps at 6 days (spec 0017's 7 day limit); the link cap is measured on the encoded link and old `orvano_` parameters are dropped; the breach check gets a breaker, a body cap and no redirects, and tests never reach the network; password rule units are pinned to code points; change runs the whole policy before counting; the throttle clears after commit; every failed token lookup counts; and the security model names the squatter's verification, open redirects on a registered origin, throttle row growth and recovery timing as accepted risks with handoffs to features 23, 24, 27 and 28.
