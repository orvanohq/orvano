# 0021. Magic link and email passcode: rationale

The decision record behind [index.md](index.md). `/develop` builds from `index.md`; this file says why.

## Context

Since spec 0018, an app's users can sign up and sign in with an email and a password. The design spec (Auth, Methods) also promises a magic link and a one time passcode by email, and the scope (feature 23, M2, Beta) asks that links and codes expire and work only once. The ends of the thread exist: every sign in ends in `SessionStarter` (spec 0016), every auth email goes through `IAuthEmails.QueueAsync` in the caller's transaction (spec 0017, which already ships the `magic_link` and `passcode` templates and accepts a code of 4 to 12 letters and digits), and spec 0018 built the opaque email token, the rule that links only go to a registered web origin, the address limiter for token lookups and the resend rules.

Several forces pull against each other. A passwordless method is also a sign up method for most apps, but an email address alone proves nothing until its inbox answers, and spec 0018 already lets a stranger squat an address with a password. A six digit code is easy to type and easy to guess, so its tries must be bounded without letting a stranger lock the real owner out. Codes and tokens stored in a database must not be readable from a dump. Rate limits per IP and per email belong to feature 27, yet the send endpoints are the ones a script would use to flood an inbox. And Orvano has no hosted pages, so a link must land in the app.

Mistakes here are account takeovers: a guessable code, a link sent to an attacker's site, a token that works twice, a stranger's password surviving the owner's proof of the inbox. Not deciding leaves the design spec's promise open and features 24 and 28 without a verified passwordless user to build on.

## Options considered

### Option 1: tokens per project and email in their own table, the user made on first use (chosen)

A send stores one hashed token per project, normalized email and kind in `auth.sign_in_tokens` and queues the email. Using it finds the user by email, or creates one (verified) when allowed, marks the email verified, clears a password set before verification, and starts the session, all in one transaction.

**Pros**:
- No user exists until the inbox is proven, so typos and strangers leave nothing behind and cannot block a later password sign up.
- Reuses spec 0018's token format, link rule, limiter and resend rule, and spec 0016's session start.
- A passwordless user is verified from the first moment.

**Cons**:
- A new table beside `auth.email_tokens`, against spec 0018's suggestion to widen it.
- The address as typed must be stored with the token, so the user row can be made at use.

### Option 2: make the user at send, reuse `auth.email_tokens`

The send creates an unverified user without a password when none has the email, and stores the token in `auth.email_tokens` keyed by that user (the approach of Supabase and Appwrite).

**Pros**:
- No new table; one token store for every emailed token.
- The user list shows who asked to sign in.

**Cons**:
- Every typo or stranger's request leaves a user who never signed in.
- Such a user makes the real owner's password sign up answer `409` until they use a reset or a link.
- An unverified passwordless user is a new state for features 24 and 28 to handle.

### Option 3: existing users only

Links and codes only sign in users that already exist (by password sign up or a server key); unknown emails get the same answer and nothing.

**Pros**:
- The smallest surface; no creation path to secure.

**Cons**:
- No passwordless sign up, which is most of the reason apps choose magic links.
- An app must still collect a password or run a backend to create users.

## Rationale

Option 1 matches what apps expect from a magic link (signing up and signing in are one step) while keeping the rule that nothing is created before the inbox answers. That rule matters more here than in Supabase or Appwrite because spec 0018 chose to answer `409` for a taken email: under Option 2 a stranger's request would make the owner's later sign up fail. The engineer chose Option 1, with `create_user: false` for apps that only let known users in.

The table is keyed by email because a token for a new email has no user to hang from; a nullable `user_id` on `auth.email_tokens` would need a second key and two lookup paths in one table, so a separate table is simpler to read and to wall.

**The proven inbox clears an unproven password.** Spec 0018 handed this feature the squatting case: a stranger can sign up with someone else's email and a password. When the owner signs in from the inbox, the engineer chose to mark the email verified, clear that password and end its sessions, as a reset does. Keeping the password would let the stranger sign in again; leaving verification alone would make passwordless users unverified for ever. The cost is that a real user who set a password and never verified loses it once; a reset gives it back, and they hold the inbox.

**Codes are bounded per code, not per email.** Five wrong tries delete the code, every miss counts in the address limiter, and a new code comes at most once a minute per email, which caps guessing at about 1 in 200,000 a minute per email. Counting wrong codes in spec 0018's per email lock would let any stranger lock the owner out of the one method that needs no password.

**Codes are hashed with a key the database does not hold.** A million possible codes means a plain hash falls to a dump at once. An HMAC under a key derived from the master key (spec 0009) costs nothing per check and needs no data key read; the price is that a master key rotation voids codes pending at that moment, which live 10 minutes.

**Any device may open a link.** The engineer chose the common behavior over device binding: the link is single use, short lived and only goes to a registered origin. PKCE style binding stays a follow up, because it needs SDK support in features 21, 22 and 25 to be useful.

**Lifetimes**: 15 minutes for a link and 10 for a code follow common practice for sign in emails, shorter than spec 0018's one hour reset because these grant a session directly. Both are instance settings until feature 27 adds per project ones.

### Changes from the cross check

An independent pass on another model found load bearing gaps, all applied: an exhausted code now stays stored until it expires, so a new send still waits out the minute (before, deleting it let an attacker get 5 fresh tries per send); wrong tries are counted inside the check transaction itself, which a dry run never rolls back (a second connection would have waited on the first one's lock); the use step locks both token rows of an email in one ordered statement, so a link and a code used at once cannot deadlock; the send's 60 second rule is a conditional upsert, so two parallel first sends store one token and queue one email; the retry after a lost user insert is defined (one retry, actor reset, AC-9 applied to the user it finds); the signing key is ensured while the actor is anonymous; counted `400`s free their idempotency key and a replayed `202` repeats `Retry-After`; `create_user` must be a boolean; a stored address that no longer passes the email rule answers `400`. The security model now names as accepted risks passcode denial by burning codes, login CSRF through a magic link, a password set before a verification link (spec 0018's), the shared address limiter, and the lack of an on and off switch before feature 28; the claim that nobody can lock an inbox out was removed.

## Changes while building

- **The race with a new user answers `503`, not a silent retry.** The design ran the main transaction once more with the actor reset after a lost insert. The request's tenant actor can be set only once, though, and the outbox takes its actor from it, so the sign in now reads the user's ID first, acts as that user (or as the new user's ID), and answers `503` `auth.busy` with `Retry-After: 1` when the user it finds under the lock is not the one it read. The token is kept and nothing is counted, so the client's retry signs in the user that won. The signing key is ensured after the actor is set, so a `signing_key.created` written then names the user.
- **The sends act as `system`.** An anonymous request's idempotency key is withheld (spec 0006), so a `202` from the resend rule could not be replayed with its `Retry-After`. The sends now set the tenant actor to `system`, as spec 0018's recovery does, and write their audit rows as `anonymous`. The idempotency store also keeps `Retry-After` now.
- **The trim uses the job's shared batch of 10,000**, not a batch of its own.
- **No `UserChanges.PasswordClearedAsync`.** The clear writes `user.password_changed` through the existing `PasswordChangedAsync` with the reason `cleared`.
- **The exhausted code warning names the project and the IP only**, because the check transaction reads no user.

