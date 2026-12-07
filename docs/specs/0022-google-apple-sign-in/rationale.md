# 0022. Google and Apple sign in: rationale

The decision record behind [index.md](index.md). `/develop` builds from `index.md`; this file says why.

## Context

Since specs 0018 and 0021, an app's users can sign in with a password, a magic link or an emailed code. The design spec (Auth, Methods and Account linking) also promises Google and Apple sign in "with PKCE", and says an OAuth sign in whose verified email matches an existing account joins that account. The scope (feature 24, M2, Beta) adds that redirects go only to registered platforms and that an unverified email never links. The ends exist: `SessionStarter` (spec 0016), the registered web origins and `RedirectLink` (specs 0012, 0018), the sealed secrets and the keyed hash (specs 0009, 0021), spec 0021's step that proves an email and clears a password set before it, and two SDK cores that store any answer shaped like a session (specs 0019, 0020).

The forces pull in several directions. Every project brings its own Google client and Apple Services ID, so credentials are per project, sealed, and set by members, while the console page for them belongs to feature 28. A browser leaves the app, visits Google or Apple and must come back somewhere, and Orvano has no hosted pages: the provider can only return to a URL registered in the developer's Google or Apple console, which the app's page cannot be for every project, and Apple will not return to `localhost`. A provider says an email is verified; Orvano must decide what that is allowed to join, knowing spec 0018 already lets a stranger squat an address with a password. Feature 26 will add native sign in, which posts an ID token instead of running a redirect, and feature 27 will add rate limits; both need seams now.

Mistakes here are account takeovers: a stolen redirect code that signs someone in, a forged callback that signs a victim into an attacker's account, an unverified address that joins a stranger's account, a recycled address that joins an old one, a secret that leaks through logs. Not deciding leaves the design spec's promise open and feature 28's sign in methods page with nothing to configure.

## Options considered

### Option 1: Orvano is the OAuth client; a one time code under PKCE finishes on the app's page (chosen)

The app starts a flow with the project header and a PKCE challenge and gets back the provider's address. The provider returns to Orvano's callback, which exchanges the code with the project's credentials, checks the ID token and leaves a one time code on the flow. The browser goes to the app's registered page with that code, and the app posts the code with its verifier to get a session; that sign in finds, joins or creates the user.

**Pros**:
- One callback URL per provider for the instance; the app's page can be any registered origin, with no per app setup at Google or Apple.
- Secrets never reach the browser; provider codes are exchanged on the back channel with the client secret.
- PKCE on the app's leg makes a stolen code and a forged callback useless, and every refusal reaches the app as a typed problem.
- The find, join or create step is reusable by feature 26's native ID tokens.

**Cons**:
- An extra redirect hop and two small tables of transient state.
- One endpoint outside `/v1` and the contract.
- Apple sign in needs an instance on a real `https` domain.

### Option 2: the app runs the provider flow itself and posts the ID token

The app uses Google's and Apple's own web libraries to get an ID token in the browser and posts it to Orvano, which checks it and signs in (the native style, for the web too).

**Pros**:
- No callback, no flow table, no redirect through Orvano.
- The same endpoint serves feature 26's native sign in.

**Cons**:
- The client ID must be public in the app and the provider's script must run in it; Apple's web library still needs a redirect for many browsers.
- No authorization code with a client secret, so the design spec's "OAuth with PKCE" is not met; the nonce has to come from the app.
- The ID token travels through the browser, so replay protection rests entirely on the nonce the app chose.

### Option 3: the provider returns straight to the app's page, which posts the provider's code to Orvano

The app's page is the provider's redirect URI; it posts the provider's code (and its PKCE verifier) to Orvano, which exchanges it.

**Pros**:
- No endpoint outside `/v1`; one redirect fewer.
- PKCE end to end with the provider.

**Cons**:
- Every app page must be registered at Google and Apple, per environment, and Apple refuses `localhost`, so local development of the app cannot use Apple at all.
- The app must know which provider and flow a returned code belongs to; Apple's `form_post` needs a server route in the app to receive a `POST`.

### Option 4: a hosted auth provider or library

Put Keycloak, an Auth0 style service or an OpenIddict server in front and federate.

**Pros**:
- Many providers at once, battle tested flows.

**Cons**:
- A second identity system beside Orvano's own users, sessions and audit, against the design spec's single Auth module and the self hosted, one Compose stack model.
- Another service to run, upgrade and back up.

## Rationale

Option 1 is the only one that meets every force at once. The design spec asks for OAuth with PKCE, and Option 1 uses the authorization code flow with a client secret on the back channel plus PKCE on the leg the browser can tamper with, the app's. Because Orvano holds one callback per provider, a developer registers one URL at Google and Apple for each project's client, and the app's pages come from the platforms the developer already registers (spec 0012), which also settles the "redirects limited to registered platforms" rule with code that exists (spec 0018's `RedirectLink`, tightened to `https` or loopback as spec 0012 handed on). Option 3 would force every app page and every environment into the Google and Apple consoles and rule out local Apple testing entirely. Option 2 is the right shape for native apps, which is why its find, join or create step is shared and handed to feature 26, but on the web it drops the client secret and pushes nonce handling into every app. Option 4 contradicts the product: Orvano is the auth system.

The linking rules follow the engineer's answers and the earlier specs' accepted risks. A provider subject is the stable key, so a changed or recycled address never moves an identity. A verified email joins, and joining an unverified account is a proof of the inbox, so it clears a password set before it exactly as spec 0021 does; an unverified email joins nothing and creates nothing, because a new user holding an unverified address would keep that provider identity after the real owner later proves the inbox. A second identity of the same provider is refused, which closes the recycled address case for users already linked to that provider.

Small calls keep the moving parts few: the verifier and nonce are derived from the state with the keyed hash, so the flow row holds only hashes; Apple's client secret is minted per exchange; provider tokens are dropped; the provider endpoints come from discovery documents whose URLs are settings, so a stub provider (shared by the integration tests and the SDK test server) can stand in for Google and Apple everywhere except the Compose smoke test, which checks the start without a network call.

### What the research confirmed

During the design conversation, a read only check of the providers' documentation confirmed: Google's issuers (`https://accounts.google.com`, `accounts.google.com`), its echo of `nonce` in the ID token, and that it allows `http://localhost` redirect URIs; Apple's `form_post` requirement when asking for `name email`, its `user` form field on the first authorization only, its email in the ID token on every sign in, and its client secret JWT shape (ES256, `iss` team, `sub` client, `aud` Apple, at most six months). Apple documents no PKCE parameter and refuses `localhost` and IP return URLs; the types of `email_verified` and the presence of `nonce` in Apple's ID token were not confirmed, so the spec accepts both a boolean and a string and checks Apple's nonce only when present.
