# Scope: Auth

Sign in for the end users of apps built on Orvano. Every feature here is Beta, because a mistake is a security hole. Part of the [Orvano scope](index.md).

## M2 (Phase 1: Foundation)

### 18. Sessions & tokens · Beta · done
The session model every sign in method ends in: a short lived access token plus a rotating refresh token.
**Done when:** sign in returns a 15 minute access JWT signed with a per project key (with rotation and a JWKS endpoint) and a rotating refresh token stored hashed; a reused refresh token is refused; sign out and sign out of all devices work. (The `httpOnly` cookie clause moved to feature 25 by spec 0016.)
**From spec 0012:** each project's ES256 key and `auth.signing_keys` exist from feature 14 (made by the Auth module from `project.created`, `kid` is the `sgk_…` ID, one key per project). This feature adds rotation (replacing the one per project index), the JWKS endpoint and signing, and handles a project whose key the job has not made yet.
Spec [0016](../specs/0016-sessions-tokens/index.md) · code in `server/src/Modules/Orvano.Modules.Auth/`
- [x] Design it (spec): `/architect sessions & tokens`
- [x] Build it: `/develop sessions & tokens`
  - [x] The thread: users, a server minted session, the access token and the user caller on a real `client` endpoint (AC-1 to AC-4, AC-7, AC-13)
  - [x] Refusals and refresh: token codes, the limiter, rotation, grace and reuse (AC-5, AC-6, AC-8 to AC-10, AC-17)
  - [x] Ending sessions: sign out, everywhere, server end, cap, trim, project delete (AC-11, AC-12, AC-18, AC-19)
  - [x] Signing keys: JWKS, rotate, revoke, trim, console section (AC-14 to AC-16, AC-21)
  - [x] Close: marks, metrics, contract and SDKs, smoke test, docs, amendments (AC-20, AC-22 to AC-24)
- [x] Verify it: `/check verify sessions & tokens`
- [x] Test it: `/test sessions & tokens`

### 20. Email + password sign in · Beta · done
The first real sign in method, and the thinnest thread through auth: sign up, verify, sign in, reset.
**Done when:** a user can sign up, verify their email, sign in and reset a password; passwords need at least 8 characters, are hashed with Argon2id and are checked against breached passwords by default.
Spec [0018](../specs/0018-email-password-sign-in/index.md)
- [x] Design it (spec): `/architect email + password sign in`
- [x] Build it: `/develop email + password sign in`
  - [x] The thread: password users, sign up and sign in ending in a session (AC-1, AC-2, AC-5, AC-6)
  - [x] The breached password check for end user and console passwords (AC-3, AC-4, AC-19)
  - [x] The failure lock and change password (AC-7, AC-14, AC-18)
  - [x] Email verification and password reset through links back to the app (AC-8 to AC-13, AC-15)
  - [x] Close: leaks, marks, metrics, contract and SDKs, smoke test, docs, amendments (AC-16, AC-17, AC-19, AC-20)
- [x] Verify it: `/check verify email + password sign in`
- [x] Test it: `/test email + password sign in`

### 23. Magic link & email passcode · Beta · done
Sign in without a password, from an emailed link or a one time passcode.
**Done when:** a user can sign in from an emailed link or a passcode; links and codes expire and work only once.
Spec [0021](../specs/0021-magic-link-passcode/index.md) · code in `server/src/Modules/Orvano.Modules.Auth/Passwordless/`
- [x] Design it (spec): `/architect magic link & email passcode`
- [x] Build it: `/develop magic link & email passcode`
  - [x] The thread: a magic link send and sign in, ending in a session for a known or a new user (AC-1, AC-3, AC-4)
  - [x] Refusals and rules: single use, the limiter, `create_user`, the 60 second rule, dry runs (AC-2, AC-5)
  - [x] Passcode: the keyed hash, six digit codes, counted wrong tries (AC-6 to AC-8)
  - [x] The proven inbox: clearing an unproven password, and the races (AC-9, AC-10)
  - [x] Close: cleanup, leaks, marks, settings and metrics, contract and SDKs, smoke test, docs, amendments (AC-11 to AC-15)
- [x] Verify it: `/check verify magic link & email passcode`
- [x] Test it: `/test magic link & email passcode`

### 24. Google & Apple sign in · Beta · done
Sign in with Google or Apple, with account linking by verified email.
**Done when:** a user can sign in with Google or Apple through OAuth with PKCE; redirects are limited to registered platforms; a sign in whose verified email matches an existing account joins that account instead of creating a duplicate; an unverified email never links.
Spec [0022](../specs/0022-google-apple-sign-in/index.md) · code in `server/src/Modules/Orvano.Modules.Auth/OAuth/`
- [x] Design it (spec): `/architect google & apple sign in`
- [x] Build it: `/develop google & apple sign in`
  - [x] The thread: a saved Google provider, start, the stub's approval, the callback and a session for a new user (AC-1, AC-3, AC-5, AC-7)
  - [x] Providers in full and every refusal: Apple settings, list, delete, roles, start and callback failures, code checks (AC-2, AC-4, AC-6, AC-11)
  - [x] Apple and linking: form_post and the client secret JWT, existing identities, joining by verified email, refusals, races (AC-8 to AC-10, AC-12)
  - [x] SDKs: TypeScript and Dart `startOAuth` and link handling through the stub (AC-17)
  - [x] Close: cleanup, leaks, marks, settings and metrics, contract and SDKs, smoke test, docs, amendments (AC-13 to AC-16, AC-18)
- [x] Verify it: `/check verify google & apple sign in`
- [x] Test it: `/test google & apple sign in`

### 27. Auth abuse protection · Beta · done
Rate limits on the endpoints attackers hammer, and the settings page that controls them.
**Done when:** sign in, sign up, magic link and passcode sends are limited per IP and per email, answering `429` with `Retry-After`; the console security settings page shows and changes the limits and password rules.
**From spec 0023:** apps that sign users in from their server (Next.js through `orvano/next`) reach Orvano from one address; add a trusted way for a server key to name the end user's IP, so limits and session IPs see the real user.
Spec [0026](../specs/0026-auth-abuse-protection/index.md) · code in `server/src/Modules/Orvano.Modules.Auth/Security/`
- [x] Design it (spec): `/architect auth abuse protection`
- [x] Build it: `/develop auth abuse protection`
  - [x] The thread: settings row, cache, `AuthLimiter`, `auth.rate_limited` on password sign in, and reading the settings (AC-1, AC-4, AC-9, AC-18)
  - [x] Every limit on every endpoint, the console recovery and the instance switch (AC-4 to AC-9, AC-11, AC-12)
  - [x] Changing the settings: validation, event and audit, project lock values and password rules (AC-2, AC-3, AC-5, AC-10)
  - [x] Forwarding: the scope, both stages, `orvano/next` and the SDK test server (AC-13 to AC-16)
  - [x] Console Security page and close: Auth sub pages, leaks, metrics, contract and SDKs, docs, smoke test, amendments (AC-15, AC-17, AC-19)
- [x] Verify it: `/check verify auth abuse protection`
- [x] Test it: `/test auth abuse protection`

### 28. User management & labels · Beta · in-progress
The console pages for a project's users, plus the labels that permissions later match on.
**Done when:** the console Users page lists and searches users, opens a user, blocks and unblocks, deletes, and revokes sessions; labels can be set by server keys or the console and appear in the user's claims; the sign in methods page turns methods on and off and holds the Google and Apple setup.
**From spec 0025:** the Google and Apple setup also edits each provider's `native_client_ids` (the iOS and Android client IDs, the app bundle IDs).
Spec [0027](../specs/0027-user-management-labels/index.md) · code in `server/src/Modules/Orvano.Modules.Auth/Users/`, `SignInMethods/`
- [x] Design it (spec): `/architect user management & labels`
- [x] Build it: `/develop user management & labels`
  - [x] The thread: labels set by a key, in the token and read fresh, with the console twin (AC-2 to AC-4, AC-11)
  - [x] Users on both surfaces: list and search, block and every sign in refusal, sessions, email and password edits, delete, identities (AC-1, AC-5 to AC-10, AC-15)
  - [x] Sign in methods: switches, sign up switch, the gate in every flow (AC-12 to AC-14)
  - [x] Console: Users page, user page, Sign in methods page (AC-17 to AC-19)
  - [x] Close: marks, leaks, metrics, contract and SDKs, docs, smoke test, amendments (AC-16, AC-20 to AC-22)
- [x] Verify it: `/check verify user management & labels`
- [ ] Test it: `/test user management & labels`

## Deferred
- **Teams and roles**: groups of end users as a permission principal
- **MFA**: a second factor with TOTP
- **Passkeys**: sign in with a device credential
- **Phone passcode**: sign in by SMS
- **More OAuth providers**: beyond Google and Apple
- **SSO**: enterprise sign in
- **Anonymous users**: sessions before sign up
- **Sign up hooks**: custom code that runs during sign up
- **Per project lifetimes and code length**: per project values for session, link, code and OAuth flow lifetimes and the passcode length on the Security page (from spec 0026)
- **Redirect path rules**: optional allowed paths per web platform for `redirect_url` (from specs 0018, 0022 and 0026)
- **Sliding window auth limits**: replace the fixed windows if a burst across a window boundary shows up in practice (from spec 0026)
- **Self service provider linking**: a signed in user connects or disconnects Google and Apple themselves (from specs 0022 and 0027)
- **User data export**: hand a user, or an admin for a user, everything Orvano stores about them (from specs 0016 and 0027)
