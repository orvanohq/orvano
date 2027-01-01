# 0022. Google and Apple sign in: Orvano as the OAuth client, a one time code for the app's page under PKCE, identities keyed by the provider's subject, and joining only by a verified email

**Date**: 2026-12-06
**Status**: Accepted

> Amended 2026-12-06 by [spec 0025](../0025-flutter-sdk/index.md): the feature 26 row of *Handed to later specs* is done. A provider adds `native_client_ids` (up to 10 extra audiences, in its body and `PATCH`, audited); `POST /v1/auth/oauth/{provider}/id_token` signs in with a native ID token checked by Orvano (`400` `auth.id_token_invalid`, the failed check in `detail`), each token once, through the same find, join or create step, now shared as `OAuthIdentityStep`. The start's `redirect_url` may also be a registered app scheme (`<ios or android identifier>://...`); emailed links still may not.

> Amended 2026-12-31: a token endpoint that answers `429` or any `5xx` counts as unavailable (`auth.oauth_provider_unavailable`), since it did not judge the sign in, and `Auth:OAuth:Timeout` covers the whole token answer, its body included. A token that names an unknown key waits for the keys to be read again before it is refused (at most one such read a second per provider). Callbacks for one `state` take turns in the process, so a doubled one waits, then finds the flow authorized or gone. A dry run of a blocked user's sign in keeps the code.

## Summary

This spec lets an app's users sign in with Google or Apple. The app asks Orvano for a sign in address, sends the browser there, and the provider sends the browser back to Orvano, which checks who the person is and then sends the browser on to the app's own page with a short lived one time code. The app trades that code, together with a secret only it holds (PKCE, a proof that the page finishing the sign in is the one that started it), for the same session every other sign in ends in. A person is remembered by the provider's own ID for them (an identity), a first sign in whose verified email matches an existing user joins that user, and an email the provider has not verified never joins or creates anything. For building, this means three new tables in `auth`, two `client` endpoints, a browser callback outside `/v1`, four `management` endpoints for the project's Google and Apple credentials (feature 28 puts the console page on them), the OpenID Connect library, a stub provider for tests, both SDKs and a docs page.

## Requirements

**User stories**:
- As an end user of an app, I want to tap "Sign in with Google" or "Sign in with Apple" and be signed in, so that I need no new password.
- As an end user who already signed up with my email, I want my first Google or Apple sign in with that same verified email to open my existing account, so that I do not end up with two accounts.
- As the owner of an email someone else signed up with, I want signing in with my Google or Apple account for that email to take the account back, so that a stranger's password stops working.
- As an app developer, I want to save my project's Google and Apple credentials through the API, so that the console (feature 28), the CLI and my scripts can set the methods up.
- As an app developer, I want the sign in to come back only to pages of my registered web apps and only to the page that started it, so that a stolen code or a forged link signs nobody in.
- As a contributor building features 26, 27 and 28, I want the identity check, the linking rules and the gates in one place, so that native sign in, rate limits and the sign in methods page plug in without a second copy.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `GET /v1/oauth_providers` (`management`, viewer, `Orvano-Project`) answers a page holding both providers, Google first, with no next cursor; `GET /v1/oauth_providers/{provider}` answers one. Before any save a provider answers `configured: false`, `enabled: false`, every setting `null`, `has_secret: false`, and its `callback_url`. `PATCH /v1/oauth_providers/{provider}` (developer) creates the provider's row on its first save, which needs `client_id` and `client_secret` for `google`, and `client_id`, `apple_team_id`, `apple_key_id` and `apple_private_key` for `apple`; `enabled` defaults to `true`. It answers `200` with the body (`configured: true`, the settings, `has_secret: true`, `updated_at`), never a secret. A later `PATCH` changes only the fields it sends (a secret sent replaces the stored one; absent keeps it; `null` on a required field answers `400`). The secret is stored only as `ISecretProtector` output (project scope, purpose `auth.oauth.google_client_secret` or `auth.oauth.apple_private_key`, context the provider name). Each save writes one `oauth_provider.updated` event and its audit row, neither holding a secret; a `PATCH` that changes nothing answers `200` and writes no event.
- **AC-2**: A save is checked as a whole: a missing required field on the first save, a field of the other provider (`client_secret` for Apple, an `apple_` field for Google), a `client_id` that is not 1 to 255 visible characters, a `client_secret` that is not 1 to 512 characters, an `apple_team_id` or `apple_key_id` not matching `^[A-Z0-9]{10}$`, an `apple_private_key` that is not a PEM PKCS#8 P-256 private key of at most 4,096 characters, an `enabled` that is not a boolean, and a `PATCH` with no field each answer `400` `request.validation_failed` on the field, with an unknown `{provider}` answering `400` on `provider`. `DELETE /v1/oauth_providers/{provider}` (developer) removes the row and answers `204` with one `oauth_provider.deleted` event and its audit row; deleting an unconfigured provider answers `204` and writes nothing. A viewer's `PATCH` or `DELETE` answers `403`. Identities stay when a provider is removed or turned off.
- **AC-3**: `POST /v1/auth/oauth/{provider}` (`auth.start_oauth`, `client`, anonymous, `Orvano-Project`, `.WithSecretResponse()`, because the URL holds the state and the nonce) with `redirect_url`, `code_challenge` and optionally `code_challenge_method` (only `S256`, the default) and `create_user` (default `true`) answers `200` with `authorization_url` and `expires_at`. It stores one flow row in `auth.oauth_flows` holding only the SHA-256 of a new `state` (spec 0018's token format), the provider, the `redirect_url`, the `code_challenge`, `create_user`, the callback URL and `expires_at` (now plus `Auth:OAuth:FlowLifetime`, 10 minutes by default). For Google the URL is the provider's authorization endpoint with `response_type=code`, `client_id`, `redirect_uri` (the callback URL), `scope=openid email profile`, `state`, `nonce` and a PKCE `code_challenge` (`S256`) of Orvano's own verifier. For Apple it carries `response_type=code`, `response_mode=form_post`, `client_id`, `redirect_uri`, `scope=name email`, `state` and `nonce`, and no PKCE parameter (Apple documents none). Orvano's verifier and nonce are derived from the state with `IKeyedHash` and never stored. The flow row writes no event (a named exception). A replay of the start's idempotency key answers spec 0006's answer for a withheld body, and the app starts a new flow.
- **AC-4**: A start refuses in these cases, before any write: a provider not configured or turned off answers `409` `auth.oauth_provider_disabled`; a `redirect_url` that breaks spec 0018 AC-8 answers `400` on `redirect_url` with its code, and one whose origin is `http` on a host that is not loopback (`localhost`, a name under `.localhost`, or a loopback IP) answers `400` on `redirect_url` with code `insecure_origin`; a `code_challenge` not matching `^[A-Za-z0-9_-]{43}$`, a `code_challenge_method` other than `S256`, or a `create_user` that is not a boolean answers `400` on that field; an unknown `{provider}` answers `400` on `provider`; a provider whose discovery document cannot be read and has no last good copy in the cache answers `503` `auth.oauth_provider_unavailable` with `Retry-After: 30` (a failed refresh keeps serving the last good copy). Every start calls `OAuthGate.CheckAsync` after validation and before the transaction, the one place feature 27 adds its limits; today it allows every call. A dry run runs every check, writes inside its transaction, rolls back and answers `200` with `authorization_url: null`.
- **AC-5**: The provider's redirect reaches `GET` or `POST /auth/oauth/{provider}/callback` (outside `/v1`; Google sends a `GET` query, Apple a `POST` form). With the `state` of a current flow of that provider and a `code`, Orvano exchanges the code at the provider's token endpoint with `grant_type=authorization_code`, the code, the flow's callback URL as `redirect_uri`, `client_id`, the client secret (Google: the stored secret; Apple: a fresh ES256 JWT with header `kid` the key ID and claims `iss` the team ID, `sub` the client ID, `aud` the provider's issuer, `iat` now and `exp` now plus 5 minutes, signed with the stored private key) and, for Google, Orvano's PKCE verifier. It checks the answer's ID token with the provider's signing keys: signature (`RS256` only; `none`, `HS*` and every other algorithm refused), `iss` (Google: `https://accounts.google.com` or `accounts.google.com`; Apple: the discovery issuer), `aud` equal to the client ID, `exp` and `iat` with 1 minute of clock skew, `sub` of 1 to 255 characters, and `nonce` equal to the flow's derived nonce (required for Google; for Apple, checked when present). It then stores, on the flow row, the SHA-256 of a new one time code, the subject, the email, whether the provider verified it (`email_verified` read as a boolean or the strings `"true"` and `"false"`; absent is `false`), the name (Google's `name` claim; for Apple, the `user` form field read as JSON only when it is at most 4 KB, taking only `name.firstName` and `name.lastName` joined by a space, control characters removed, trimmed, cut to 200 characters; it is display data, never matched on), and `expires_at` now plus `Auth:OAuth:CodeLifetime` (5 minutes by default), and answers `303` to the flow's `redirect_url` with `orvano_token=<code>&orvano_action=oauth` added by spec 0018's link rule, with `Cache-Control: no-store` and `Referrer-Policy: no-referrer`. The callback writes no event (the same named exception).
- **AC-6**: A callback whose `state` is missing, malformed, unknown, expired, of another provider, or already authorized answers `400` `auth.oauth_state_invalid` (problem JSON, no redirect) and counts in the `"user_tokens"` limiter (`429` `auth.token_lookups_limited` past 60 a minute per address); an already authorized flow is left as it is, so a refreshed or doubled callback never undoes the first one. A flow whose `redirect_url` no longer passes spec 0018's rule (its web platform was removed) is deleted and answers the same `400`, with no redirect. For a current flow, these answer `303` to its `redirect_url` with `orvano_action=oauth&orvano_error=<code>` and delete the flow (only while it is still not authorized): the provider's `error` of `access_denied` or `user_cancelled_authorize` gives `auth.oauth_cancelled`; any other provider error, a missing `code`, a token endpoint answer that is not `200` or not readable (but `429` and `5xx`), a missing or failing ID token gives `auth.oauth_failed`; a provider that cannot be reached, or has not sent its whole answer, within `Auth:OAuth:Timeout`, or whose token endpoint answers `429` or `5xx`, gives `auth.oauth_provider_unavailable`; a provider removed or turned off since the start gives `auth.oauth_provider_disabled`. Each logs a `Warning` with the project, the provider and the reason (never a code, token, claim or email).
- **AC-7**: `POST /v1/auth/oauth/sign_in` (`auth.sign_in_with_oauth`, `client`, anonymous, `Orvano-Project`, `.WithSecretResponse()`) with the `code` of an authorized flow and the `code_verifier` whose `BASE64URL(SHA256(code_verifier))` equals the flow's `code_challenge`, for a subject with no identity and a verified email no user of the project has, creates the user (the provider's email, `email_verified_at` now, no password) and its identity (provider, subject, email, name), and answers `201` with `Location: /v1/auth/session` and the token body of spec 0016, session method `google` or `apple`. In one transaction it writes `user.created` (audit diff `{has_email: true, has_password: false}`), `user.email_verified` (`via` the provider), `user.identity_linked` (`new_user: true`) and `user_session.created`, each with its audit row and the new user as actor, and deletes the flow. The user body gains `identities`, a list of `{id, provider, email, name, created_at, last_sign_in_at}`, on every answer that holds a user.
- **AC-8**: A sign in for a subject that already has an identity in the project signs in that identity's user, whatever its email says now (a later Apple sign in may carry no email at all): it updates the identity's `email`, `email_verified`, `last_sign_in_at` and (when the provider sent one) `name`, never changes the user's own email, and writes `user_session.created`; the identity refresh rides on that event (a named exception, it writes none of its own).
- **AC-9**: A sign in for a subject with no identity, whose provider email is verified and matches (normalized) a user of the project, joins that user: it inserts the identity and writes `user.identity_linked` (`new_user: false`). When that user's `email_verified_at` is null, it also marks the email verified, deletes the user's `verification` email token and writes `user.email_verified` (`via` the provider); and when that user also has a password (set before the email was proven), it clears it, deletes every email token of the user, ends every session of the user (one `user_session.ended` with reason `password_cleared` each) and writes `user.password_changed` (`reason` `cleared`), all in the sign in transaction, exactly as spec 0021 AC-9. A user whose email was already verified keeps its password and sessions.
- **AC-10**: A sign in refuses, creating no user and no identity and deleting the flow, when: the provider was removed or turned off since the start, answering `409` `auth.oauth_provider_disabled`; the subject has no identity and the provider gave no email, an unverified one, or one that fails spec 0010's email rule, answering `403` `auth.oauth_email_unverified` (also when a user has that email); the matching user already has an identity of the same provider with another subject, answering `409` `auth.identity_conflict`; no identity and no user matches and the flow was started with `create_user: false`, answering `403` `auth.oauth_no_account`. None of these counts in the limiter.
- **AC-11**: A `code` not matching `^ore_[0-9a-hjkmnp-tv-z]{48}$`, or a `code_verifier` not of 43 to 128 characters from `[A-Za-z0-9._~-]`, answers `400` `auth.oauth_code_invalid` with no read and no count. A code that is unknown, not yet authorized, expired, already used or of another project answers the same, counted in the `"user_tokens"` limiter; a wrong verifier answers the same, counted, and deletes the flow (in a short transaction of its own, `WHERE code_hash = $1`, skipped in a dry run), so a code works at most once whatever the verifier. A dry run checks everything, keeps the flow, makes no user, identity, session or signing key and answers `201` with both tokens `null`.
- **AC-12**: Races end consistently: two sign ins with one code give one `201` and one `400`; two first sign ins for one subject in parallel (two codes) give one user and one identity, the later one answering `503` `auth.busy` with `Retry-After: 1` once and signing in that user when retried; an OAuth sign in for a new email and a password sign up or a passwordless sign in for that email give one user; a sign in that clears an unproven password and a password sign in or change never leave a session the clear should have ended.
- **AC-13**: With logs at `Debug`, across every flow of this spec (saves, starts, callbacks that succeed and fail, every sign in outcome), the captured logs, every problem body, `core.outbox_events`, `core.events`, `core.audit_events`, `core.jobs` and `core.idempotency_keys` hold no client secret, Apple private key or client secret JWT, `state`, one time code, verifier, nonce, provider authorization code, provider token or ID token; no audit row holds an end user email or a provider subject; `auth.oauth_providers` holds secrets only as `ISecretProtector` output, and `auth.oauth_flows` holds only hashes of `state` and the code.
- **AC-14**: Every new `/v1` operation carries its marks: the two `client` ones are `.AllowAnonymous()` and `.RequiresProject()` and answer `403` `auth.forbidden` when the caller holds a console session; a bearer credential (an API key, a user's access token) is never read on them, so it is ignored, as on every anonymous client endpoint since spec 0016; the four `management` ones carry `.RequiresProject()` and `.RequiresRole` (viewer reads, developer changes). Every `POST`, `PATCH` and `DELETE` honors `Idempotency-Key` and `Orvano-Dry-Run`. `RoleCoverageTests`, `RoleMatrixTests`, `ScopeCoverageTests` and the contract cases pass. The callback is the only endpoint this spec maps outside `/v1`: it is not in the contract, no `/v1` stage (problem mapping, rate limit, idempotency, dry run, JSON body, `Identify`, `Authorize`) acts on it, and `OAuthSettingsTests` pins its path and methods, that the contract export and `EndpointConventionChecker` skip it, and that it builds its own problem answers from `AuthErrors`. A provider `PATCH` or `DELETE` dry run answers the same status and body as a real one and writes nothing.
- **AC-15**: `auth.oauth_providers`, `auth.oauth_flows` and `auth.user_identities` sit behind the project wall; the callback, which has no project header, finds its flow only through the `SECURITY DEFINER` function `auth.find_oauth_flow(state_hash)` (answering the project and provider, nothing else), revoked from `PUBLIC` and granted to the app login, which only the Auth `OAuth/` and `Persistence/` folders may name (`FindOAuthFlowAllowListTests`); `auth.forget_project` also removes all three when a project is deleted; identities go with their user; the daily `auth.user_sessions.trim` also deletes flows whose `expires_at` has passed, writing no event (the named exception).
- **AC-16**: A discovery document is used only when its `issuer` has the same origin as the discovery URL and its token and JWKS endpoints are `https` (or `http` on a loopback host when the discovery URL is), so the stub setting cannot become a downgrade path. `Auth:OAuth:FlowLifetime` (2 to 30 minutes), `Auth:OAuth:CodeLifetime` (1 to 10 minutes), `Auth:OAuth:Timeout` (1 to 60 seconds), `Auth:OAuth:CallbackBaseUrl` (empty, or an absolute `http` or `https` URL with no path, query, fragment or user info) and `Auth:OAuth:Google:DiscoveryUrl` and `Auth:OAuth:Apple:DiscoveryUrl` (absolute `https` URLs, or `http` on a loopback host) are validated at startup, each error naming its setting, and the metrics under *Observability* are recorded.
- **AC-17**: The TypeScript SDK gains `client.startOAuth({ provider, redirectUrl, createUser? })`: it makes a verifier (32 random bytes, base64url) and its `S256` challenge, keeps `{ provider, verifier }` in the client's storage under the project, calls `auth.startOauth` and, in a browser, goes to `authorization_url` (`navigate: false` answers `{ authorizationUrl, expiresAt }` instead). One verifier is kept per project, so a second `startOAuth` replaces the first (that first flow then fails on a wrong verifier). `handleEmailLink` removes `orvano_token`, `orvano_action` and `orvano_error` from the page's address with `history.replaceState` before any request, as for the other actions. `handleEmailLink` handles `orvano_action=oauth`: with `orvano_token` it calls `auth.signInWithOauth({ code, codeVerifier })` with the kept verifier, removes it, and answers `{ action: "oauth", user }`; with `orvano_error` it removes the verifier and answers `{ action: "oauth", error }`; with no kept verifier it answers `{ action: "oauth", error: "sdk.oauth_verifier_missing" }` and sends nothing. The Dart SDK gains `Future<OAuthStart> startOAuth({required String provider, required Uri redirectUrl, bool? createUser})` (answering `authorizationUrl` and `expiresAt`; it never navigates), keeping the verifier as an `oauth` field of the one value the client already keeps in its `SessionStorage` (beside the session, which a stored value from an older version still restores), so it survives a page reload on Flutter web, and `AuthLinkAction.oauth` in `handleLink` with the same rules; the verifier is removed once Orvano answered the exchange, and stays after no answer or an abort, so the same link can be handled again (amended 2027-01-01). Unit tests cover both, and each SDK's integration suite signs in through the stub provider that the shared SDK test server now starts.
- **AC-18**: `contract/` is regenerated with the six operations, the new events, the new error codes and the new values of `sign_in_method` and `via`; `contract export --check` passes; each operation has a contract case; the SDKs are regenerated (`generate --check` passes, and `ReaderTests` moves from 72 to 78 operations). The docs site gains `/docs/start/google-and-apple-sign-in/` with one compiled sample; `deploy/smoke-test.sh` saves a Google provider and reads back its `callback_url` through Caddy, and calls the callback with a malformed `state`, expecting `400` `auth.oauth_state_invalid` (no step needs the public internet; whole flows run against the stub in the integration and SDK suites); and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: Orvano is the OAuth client of each project's Google and Apple credentials, the callback lands on Orvano, and the app's page finishes the sign in with a one time code under PKCE; users are found by the provider's subject, joined by a verified email only, and created otherwise.

The start stores a flow and answers the provider's address; the callback checks the provider's ID token and leaves a one time code on the flow; the app's sign in proves it started the flow, then finds, joins or creates the user and starts the session in one transaction.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `dart-add-unit-test` (`.claude/skills/dart-add-unit-test/`)

Chosen with the engineer in the design conversation:

- **A provider email that is not verified** (or no email), for a subject with no identity yet: refuse with `403` and create nothing. Runner up: a new user with no email, which never collides but leaves the app without an address.
- **Joining a user whose email is not verified yet**: treat the provider's verified email as proof, mark it verified, clear a password set before that and end the user's sessions, then join (spec 0021 AC-9, as spec 0018 recommended). Runner up: refuse to join until the email is verified, which lets a stranger's sign up block the owner.
- **The person's name**: kept on the identity (Apple sends it only on the first sign in), shown in the user body's `identities`. Runner up: keep nothing.
- **Connecting or disconnecting a provider while signed in**: not in this feature; a follow up near feature 28. Joining happens only through a matching verified email at sign in.
- **ID token checks**: `Microsoft.IdentityModel.Protocols.OpenIdConnect` (its `ConfigurationManager` reads discovery and caches signing keys, refreshing on an unknown key ID) with the `JsonWebTokenHandler` already in use. Runner up: our own key cache, which makes key rotation ours to get right.
- **A second identity of one provider for one user**: refused with `409` `auth.identity_conflict` (at most one per provider per user). Runner up: allow several, which lets whoever holds a recycled address at Google join the account.
- **Who sets the credentials**: members by role through `management` endpoints (viewer reads, developer changes), as platforms. Runner up: server keys too.
- **Agent skills**: searched; none installed (the found ones target browser buttons or cookie schemes). Recorded as declined.

Calls made while writing, each with its runner up (reasoning in `rationale.md`):

- **Where the callback lands**: on Orvano, one fixed URL per provider for the whole instance (`<base>/auth/oauth/{provider}/callback`), registered once in each project's Google client or Apple Services ID; the flow row says which project. Runner up: a per project path, which adds nothing because the state already names the project.
- **The callback lives outside `/v1`**: it is a browser landing that answers redirects, not an API call, and spec 0007 forbids hidden `/v1` endpoints. Runner up: a contract operation answering `303`, which the contract rules and the SDK generator would have to special case.
- **A start that answers a URL**: `POST /v1/auth/oauth/{provider}` with the `Orvano-Project` header answers `authorization_url`, and the app navigates. Runner up: a `GET` that redirects at once, which cannot carry the project header and skips idempotency and dry runs.
- **PKCE on both legs**: the app proves to Orvano that it started the flow (required, `S256` only), and Orvano proves the same to Google. Apple documents no PKCE, so Orvano sends none there and relies on its client secret, the `state` and the nonce. Runner up: PKCE to Apple too, which is untested against Apple.
- **Derived verifier and nonce**: `IKeyedHash` (spec 0021) over the state, with purposes `auth.oauth.verifier` and `auth.oauth.nonce`, so no secret sits in the flow row. Rotating the master key voids flows in progress (10 minutes). Runner up: store them sealed with `ISecretProtector`, which needs a data key read per callback.
- **Who joins and when**: the callback only proves the person; finding, joining or creating the user happens in the sign in transaction, so every refusal reaches the app as a typed problem and the code is used once. Runner up: join at the callback, which can only report failures as URL parameters.
- **The code and how it travels**: spec 0018's token format (`ore_`), as `orvano_token` with `orvano_action=oauth` in the query, so the existing link helpers and a server route (feature 25) read it; a leaked code is useless without the verifier. Runner up: a URL fragment, which a server route never sees.
- **Lifetimes**: flows 10 minutes (2 to 30), codes 5 minutes (1 to 10), instance settings (per project ones are feature 27's). Runner up: one hour, which keeps stolen codes alive longer.
- **Apple's client secret**: a fresh JWT for each code exchange, living 5 minutes, never cached or stored. Runner up: a cached six month JWT, which is one more secret to hold.
- **Provider endpoints**: from each provider's discovery document, its URL an instance setting so tests point at a stub. Runner up: hard coded endpoints, which no test can reach.
- **Callback URL source**: `Auth:OAuth:CallbackBaseUrl` when set, else the request's scheme and host after the forwarded headers stage (as spec 0011's invite links). Runner up: the setting only, which every self hoster would have to fill in.
- **Storage**: `auth.oauth_providers` (one row per project and provider, typed columns), `auth.oauth_flows` (start to sign in), `auth.user_identities` (one per project, provider and subject; one per user and provider). Runner up: identities as a `jsonb` column on `auth.users`, which cannot be unique per subject.
- **Events**: new `user.identity_linked`, `oauth_provider.updated`, `oauth_provider.deleted`; the flow rows write none (named exception, like spec 0021's counters). Runner up: an event per start and callback, noise nobody acts on, written for anonymous callers.
- **Answers**: `409` `auth.oauth_provider_disabled`, `503` `auth.oauth_provider_unavailable`, `400` `auth.oauth_state_invalid`, `400` `auth.oauth_code_invalid`, `403` `auth.oauth_email_unverified`, `409` `auth.identity_conflict`, `403` `auth.oauth_no_account`, and the redirect only codes `auth.oauth_cancelled` (`400`) and `auth.oauth_failed` (`502`). Runner up: one `auth.oauth_failed` for everything, which leaves the app nothing to tell the user.
- **The gate**: `OAuthGate.CheckAsync(project, provider, clientIp)`, allowing every call today, beside spec 0021's `SignInEmailGate`. Runner up: widen `SignInEmailGate`, whose arguments are an email and a kind.
- **The stub provider**: a small library, `tools/Orvano.OidcStub`, used by the integration tests and started by `tools/Orvano.SdkTestServer`, so the SDK suites and `/check verify` run whole flows without real credentials. Runner up: a stub only inside the integration tests, which leaves the SDKs untested end to end.
- **No provider tokens kept**: Orvano drops Google's and Apple's access and refresh tokens after reading the ID token, and asks only for `openid email profile` (Google) and `name email` (Apple). Runner up: store them for the app, which makes Orvano hold long lived Google credentials for no feature.
- **References**: none, as specs 0016 to 0021.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Spec 0016, `auth.user_sessions.sign_in_method` | `server`, `password`, `magic_link`, `passcode` | Adds `google` and `apple` |
| Spec 0016, `auth.forget_project` and `auth.user_sessions.trim` | Users, sessions, email and sign in tokens, throttle rows | Also OAuth providers, flows and identities; the trim also deletes expired flows |
| Spec 0018, `user.email_verified` `via` | `link`, `password_reset`, `magic_link`, `passcode` | Adds `google`, `apple` |
| Spec 0018, the user body | `id` to `updated_at` | Adds `identities` |
| Spec 0018, `orvano_action` values | `verify_email`, `reset_password`, `magic_link` | Adds `oauth`; the redirect may also carry `orvano_error` |
| Spec 0018 and 0021, *Handed to later specs*, feature 24 | The unproven password rule, and passwordless users as verified link targets | Done by AC-9; spec 0021's shared prove step is reused |
| Spec 0012, *Handed to later specs*, OAuth redirects | Only to a `web` platform that is `https` or loopback | Done by AC-4 (`insecure_origin`); custom schemes stay with feature 26 |
| Spec 0009, *Handed to later specs*, feature 24 | Project scope, one purpose per credential kind | Done: `auth.oauth.google_client_secret`, `auth.oauth.apple_private_key`; `IKeyedHash` purposes `auth.oauth.verifier`, `auth.oauth.nonce` |
| Spec 0019, client members | `session`, `handleEmailLink`, `dispose` | Adds `startOAuth`; `handleEmailLink` handles `oauth` |
| Spec 0020, `AuthLinkAction` | `verifyEmail`, `resetPassword`, `magicLink`, `unknown` | Adds `oauth`; `Orvano` gains `startOAuth` |
| Spec 0020, the SDK test server | Postgres, Mailpit, Orvano, a provisioned project | Also starts `Orvano.OidcStub` and saves both providers pointing at it; its JSON gains `oauth` |
| Root `AGENTS.md`, outbox exceptions | Through spec 0021 | Adds the OAuth flow rows (`auth.oauth_flows`: written by the start and the callback, deleted by the sign in, a refusal, a failed callback or the trim) and the identity refresh at sign in, which rides on that sign in's `user_session.created` |
| Spec 0018, `RedirectLink` | Builds a link with `orvano_token` and `orvano_action` | Also builds an error redirect with `orvano_action` and `orvano_error` (no token) |
| `server/AGENTS.md`, endpoints | Every endpoint is under `/v1` with the conventions | The OAuth callback lives outside `/v1` (spec 0022) |
| Design spec, Auth, Account linking | "An OAuth sign in whose verified email matches an existing account joins that account" | Adds: an unverified provider email neither joins nor creates a user, joining an unverified account clears a password set before it (spec 0022) |
| `tools/Orvano.SdkGen` tests | `ReaderTests` counts 72 operations | 78 |
| Scope, feature 24 | Needs a decision | Links this spec; its done when is unchanged |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Auth/OAuth/` | `OAuthProviders` (`OAuthProviderEndpoints`, `OAuthProviderStore`, `OAuthProviderRules`, bodies), `OAuthFlowStore`, `OAuthStartEndpoint`, `OAuthCallbackEndpoint`, `OAuthSignInEndpoint`, `OAuthSignIn` (find, join or create, then the session), `OAuthGate`, `ProviderClient` (discovery, token exchange, ID token check per provider), `AppleClientSecret`, `PkceChallenge`, `UserIdentityStore` |
| `…/Auth/Passwordless/PasswordlessSignIn.cs` | Its prove step (verify, clear an unproven password, end sessions) moves to `…/Auth/Users/EmailProof.cs`, shared by both sign ins |
| `…/Auth/Users/` | `UserBody` gains `identities`; `UserChanges.IdentityLinkedAsync` |
| `…/Auth/EmailLinks/RedirectLink.cs` | The error redirect variant |
| `…/Auth/Persistence/` | `auth.find_oauth_flow(bytea)` in `InitialAuth`, passed to `AddOrvanoDbContext` as a function |
| `server/tests/Orvano.ArchitectureTests/` | `FindOAuthFlowAllowListTests`; `ReferenceRules.cs` gains `tools/Orvano.OidcStub` (references no repo project; only test projects and `Orvano.SdkTestServer` reference it) |
| `…/Auth/` | `AuthOptions.OAuth`, `AuthErrors` (the new codes), `AuthMetrics`, `AuthModule` (endpoints, events, the named `HttpClient` `oauth`), `SigningKeyJobs` (`forget_project`), `TrimUserSessionsJob`, `InitialAuth` regenerated |
| `server/src/Orvano.Wire/Events/` | `UserIdentityLinked`, `OAuthProviderUpdated`, `OAuthProviderDeleted`; doc comments of `UserEmailVerified` and `UserSessionCreated` name the new values |
| `server/src/Orvano.Wire/Ids/` | `UserIdentityId` (`idn`) |
| `Directory.Packages.props`, the Auth project | `Microsoft.IdentityModel.Protocols.OpenIdConnect` at the `Microsoft.IdentityModel.JsonWebTokens` version |
| `tools/Orvano.OidcStub/` | New class library: a loopback Kestrel provider serving discovery, JWKS, `/authorize` (approves at once, `GET` or `form_post`), `/token` (checks the client secret or the Apple JWT, the PKCE verifier and `redirect_uri`, answers an RS256 ID token with the claims a test set) |
| `tools/Orvano.SdkTestServer/` | Starts the stub, saves both providers, adds `oauth_providers` to its JSON |
| `server/tests/` | The classes in *Critical test scenarios*; `UserTestSupport` gains `SignInWithOAuthAsync` |
| `sdks/ts/orvano/src/core/` | `oauth.ts` (`startOAuth`, verifier storage); `email-link.ts` handles `oauth` |
| `sdks/dart/orvano/lib/src/` | `startOAuth`, `AuthLinkAction.oauth` in `handleLink` |
| `deploy/smoke-test.sh`, `deploy/compose.yaml`, `deploy/.env.example` | The smoke steps; `ORVANO_OAUTH_CALLBACK_BASE_URL` (optional) |
| `contract/`, `sdks/*/generated/`, `tools/Orvano.SdkGen.Tests` | Regenerated; the operation count |
| `website/src/content/docs/docs/start/google-and-apple-sign-in.mdx`, `website/samples/typescript/oauth-sign-in.ts` | The docs page and its sample |

No console screen: feature 28's Sign in methods page uses the four `management` endpoints.

### Data model

Schema `auth`. `InitialAuth` is regenerated once, in build step 1, with the whole target below and its hand written SQL carried across.

**`auth.oauth_providers`** (new, project wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `project_id` | `uuid` | no | Primary key `(project_id, provider)` |
| `provider` | `text` | no | Check `IN ('google', 'apple')` |
| `enabled` | `boolean` | no | |
| `client_id` | `text` | no | Google client ID or Apple Services ID |
| `secret` | `bytea` | no | `ISecretProtector` output: Google's client secret or Apple's private key PEM |
| `apple_team_id`, `apple_key_id` | `text` | yes | Both set exactly when `provider = 'apple'` (check) |
| `created_at`, `updated_at` | `timestamptz` | no | |

**`auth.oauth_flows`** (new, project wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `state_hash` | `bytea` | no | `SHA256(UTF8(state))`, 32 bytes (check). Primary key |
| `project_id` | `uuid` | no | Index `(project_id)` |
| `provider` | `text` | no | Check `IN ('google', 'apple')` |
| `redirect_url` | `text` | no | The app's page, as checked |
| `code_challenge` | `text` | no | 43 characters |
| `callback_url` | `text` | no | Orvano's callback, sent again at the exchange |
| `create_user` | `boolean` | no | |
| `created_at` | `timestamptz` | no | |
| `expires_at` | `timestamptz` | no | Flow lifetime, then code lifetime once authorized. Index for the trim |
| `code_hash` | `bytea` | yes | `SHA256(UTF8(code))`, 32 bytes (check); unique where not null. Set by the callback |
| `subject`, `email`, `name` | `text` | yes | Set by the callback; `subject` not null exactly when `code_hash` is not null (check) |
| `email_verified` | `boolean` | yes | Set by the callback |
| `authorized_at` | `timestamptz` | yes | Set by the callback |

**`auth.user_identities`** (new, project wall):

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`idn`) | no | Primary key |
| `project_id` | `uuid` | no | |
| `user_id` | `uuid` | no | FK to `auth.users`, delete cascades. Unique `(user_id, provider)` |
| `provider` | `text` | no | Check `IN ('google', 'apple')` |
| `subject` | `text` | no | 1 to 255 characters. Unique `(project_id, provider, subject)` |
| `email` | `text` | yes | As the provider last gave it |
| `email_verified` | `boolean` | no | As the provider last said |
| `name` | `text` | yes | At most 200 characters; kept when a later sign in sends none |
| `created_at`, `last_sign_in_at` | `timestamptz` | no | |

**`auth.user_sessions`** (changed): `sign_in_method` check adds `google` and `apple`.

**Relationships**: a project has 0 or 1 provider row per provider. A flow belongs to a project and names no user. A user has 0 or 1 identity per provider; an identity belongs to exactly one user. Nothing references another module's table.

**State transitions**:

- A flow: `started` (no `code_hash`), then `authorized` (the callback set the code and claims), then gone: used by a sign in, deleted by a failed callback (only while `started`), a refusal or a wrong verifier, or expired (derived, deleted by the trim). A second callback for an `authorized` flow changes nothing.
- A provider: `not configured`, `enabled`, `disabled` (`enabled: false`), back to `not configured` by a delete.
- A user's email: `unverified` to `verified` by a joining sign in (AC-9); a user's password: `set before proof` to `none` by the same.

### Tokens and formats

- **`state` and the one time code**: spec 0018's `EmailToken.Generate()` (`ore_` plus 48 Crockford base32 characters over 30 random bytes), stored as SHA-256, parsed with `^ore_[0-9a-hjkmnp-tv-z]{48}$`.
- **Orvano's PKCE verifier to Google**: `BASE64URL(IKeyedHash.Compute("auth.oauth.verifier", UTF8(state)))` (43 characters); the challenge is `BASE64URL(SHA256(ASCII(verifier)))`.
- **Nonce**: `BASE64URL(IKeyedHash.Compute("auth.oauth.nonce", UTF8(state)))`.
- **The app's challenge check**: `BASE64URL(SHA256(ASCII(code_verifier)))` against the stored `code_challenge` with `CryptographicOperations.FixedTimeEquals`.
- **Callback URL**: `(Auth:OAuth:CallbackBaseUrl or OriginRules.Of(request.Scheme, request.Host)) + "/auth/oauth/" + provider + "/callback"`, computed at the start and stored on the flow; the provider bodies compute it the same way for display.
- **Redirect to the app**: `RedirectLink` (spec 0018) with `orvano_token=<code>&orvano_action=oauth`, or `orvano_action=oauth&orvano_error=<code>` (both parameters removed first, every other part kept).
- **Apple client secret**: `JsonWebTokenHandler.CreateToken` with an `ECDsaSecurityKey` from the PEM (imported per exchange, disposed after), `alg` `ES256`, `kid` the key ID.

### Flows

Every change reads `TimeProvider` once. Each transaction sets the project's wall and calls `IProjectDirectory.HoldAsync` first (gone: `404` `project.not_found`). The two `client` endpoints take their project from `AnonymousProject` and answer `403` `auth.forbidden` when the pipeline set another caller.

**Save a provider** (`oauth_provider.update`, developer): bind the `PATCH` body (`Optional<T>` fields); transaction; lock the row (`SELECT … FOR UPDATE`, or an advisory lock on `(project, provider)` when absent); apply the sent fields; check the whole result (AC-2); protect a sent secret; nothing changed: mark the key committed, answer the body; else upsert, write `oauth_provider.updated` (payload `project_id`, `provider`, `enabled`, `client_id`, `changed`, the sent field names) and its audit row (diff before and after of `enabled`, `client_id`, `apple_team_id`, `apple_key_id`, plus `secret_changed`), commit. **Delete** removes the row and writes `oauth_provider.deleted`. Reads never unprotect the secret.

**Start**: validate the provider name, `redirect_url` (spec 0018's rule through `RedirectLink.TryBuild`, then the `https` or loopback check), `code_challenge`, `code_challenge_method`, `create_user`; read the provider row (none or disabled: `409`); read the provider's discovery (cached; failure: `503`); `OAuthGate.CheckAsync`; make the state; transaction: insert the flow; build the URL; commit; `200`.

**Callback** (no idempotency, no dry run; no `/v1` stage runs, so the handler builds its own problem answers from `AuthErrors` and counts misses with `CallerKeys.ForAddress` of the client address after the forwarded headers stage in the `"user_tokens"` limiter): read `state` (query for `GET`, form for `POST`, a form body over 64 KB refused as a bad state); bad format: `400`, counted; `auth.find_oauth_flow(state_hash)` (a `SECURITY DEFINER` function, as spec 0016's `find_user_session`) answers the project and provider; none or another provider: `400`, counted. Take the flow's turn (`CallbackTurns`, in memory, no connection held while waiting). Transaction: set that project's wall, `HoldAsync` (gone: `400`), read the flow `FOR UPDATE`; expired or already authorized: `400`, counted, the flow left as it is; its `redirect_url` no longer passing `RedirectLink.TryBuild`: delete it, `400`; commit. With a provider `error` or no `code`: delete the flow, `303` with the error. Else read the provider row and unprotect the secret (gone or disabled: delete, `303` `auth.oauth_provider_disabled`); exchange the code through the named `HttpClient` `oauth` (no redirects followed, answers over 1 MiB unreadable, `Auth:OAuth:Timeout`); check the ID token (AC-5); a new transaction: wall, `HoldAsync`, lock the flow again, still unexpired and not authorized (else `400`, the flow left as it is), set the code and claims, commit; `303` to the app. Failures after the first read delete the flow in a transaction of their own with `WHERE state_hash = $1 AND code_hash IS NULL` (an authorized flow is never deleted by a callback) and redirect with the error.

**Sign in** (`OAuthSignIn`): format checks (no read, no count); the `"user_tokens"` limiter; read the flow by code hash under the header project's wall without a lock (none, not authorized, expired: `400`, counted); check the verifier (wrong: delete the flow in a short transaction of its own, skipped in a dry run, `400`, counted). Choose the actor: the identity's user by `(provider, subject)`, else when `email_verified` the user by `email_normalized`, else a new `UserId`; ensure the signing key in its own short transaction (skipped in a dry run). Main transaction, lock order: project hold, the identity row `FOR UPDATE`, the user row `FOR UPDATE`, the flow row (by code hash, `FOR UPDATE`, still there and unexpired, else `400` counted), the user's email tokens, the user's sessions, the signing key. Then:

0. Read the provider row: gone or disabled: delete the flow, commit, `409` `auth.oauth_provider_disabled`.
1. An identity exists: its user must be the chosen actor (else `503` `auth.busy`). Update the identity. Go to 5.
2. No email or not verified: delete the flow, commit, `403` `auth.oauth_email_unverified`.
3. A user has the email: it must be the chosen actor (else `503`); it has an identity of this provider: delete the flow, commit, `409` `auth.identity_conflict`. Else `EmailProof.ProveAsync` when its email is unverified (verify, and clear an unproven password with its sessions, AC-9); insert the identity (a unique violation: `503`); write `user.identity_linked` (`new_user: false`).
4. No user: `create_user` false: delete the flow, commit, `403` `auth.oauth_no_account`. Else the chosen actor must still be a new ID (a user appeared: `503`); check the email with `UserEmail` (bad: delete the flow, commit, `403` `auth.oauth_email_unverified`); insert the user (verified, no password; a unique violation on the email: `503`), `user.created`, `user.email_verified`, the identity, `user.identity_linked` (`new_user: true`).
5. Delete the flow; `SessionStarter.StartInAsync(…, provider, ClientIp, User-Agent)`; commit; `201`.

A `503` keeps the flow, so the same request again signs in the user it now finds. A dry run rolls back every write, the flow's deletion included (a counted miss still counts, since the limiter is in memory), and answers both tokens `null`.

**Project delete and trim**: `auth.forget_project` deletes the project's providers, flows and identities. `auth.user_sessions.trim` deletes, per project, flows with `expires_at <= now` in its shared batches, writing no event.

### API surface

| Endpoint (operation) | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/oauth_providers` (`oauth_provider.list`) | GET | `Orvano-Project` | page of two provider bodies | `management`, viewer | `404` `project.not_found` |
| `/v1/oauth_providers/{provider}` (`oauth_provider.get`) | GET | `provider` | provider body | `management`, viewer | `400` on `provider` |
| `/v1/oauth_providers/{provider}` (`oauth_provider.update`) | PATCH | `enabled: boolean`, `client_id: string`, `client_secret: SecretValue`, `apple_team_id: string`, `apple_key_id: string`, `apple_private_key: SecretValue` (all opt) | `200` provider body | `management`, developer | `400` |
| `/v1/oauth_providers/{provider}` (`oauth_provider.delete`) | DELETE | `provider` | `204` | `management`, developer | `400` |
| `/v1/auth/oauth/{provider}` (`auth.start_oauth`) | POST | `redirect_url: string` (req), `code_challenge: string` (req), `code_challenge_method: string` (opt, `S256`), `create_user: boolean` (opt, `true`) | `200` `{authorization_url, expires_at}` | `client`, anonymous, `Orvano-Project`, secret response | `400`, `409` `auth.oauth_provider_disabled`, `503` `auth.oauth_provider_unavailable` |
| `/v1/auth/oauth/sign_in` (`auth.sign_in_with_oauth`) | POST | `code: string` (req), `code_verifier: string` (req) | `201`, `Location`, token body | `client`, anonymous, `Orvano-Project`, secret response | `400` `auth.oauth_code_invalid`, `403` `auth.oauth_email_unverified`, `403` `auth.oauth_no_account`, `409` `auth.identity_conflict`, `409` `auth.oauth_provider_disabled`, `429`, `503` `auth.busy` |
| `/auth/oauth/{provider}/callback` (not in the contract) | GET, POST | `state`, `code` or `error`; Apple: `user` | `303` to the app | the provider's browser redirect | `400` `auth.oauth_state_invalid`, `429` |

**Provider body**: `provider`, `configured`, `enabled`, `client_id`, `apple_team_id`, `apple_key_id`, `has_secret`, `callback_url`, `created_at`, `updated_at` (`null` when not configured). The Apple key check imports the PEM with `ECDsa.ImportFromPem` and requires the `nistP256` curve.

**The user body's `identities`**: loaded with one query by user ID for each answer that holds a user (never one per row), ordered by `created_at`. It changes the body of `auth.get_session`, every sign in and sign up, `auth.verify_email`, `user.get` and `user.create`, which the contract diff shows.

**Errors** (new, `AuthErrors`, docs link `/docs/start/google-and-apple-sign-in/`):

| Code | Status | Title | Hint |
|---|---|---|---|
| `auth.oauth_provider_disabled` | 409 | Sign in method not set up | Save the provider's credentials and turn it on for this project |
| `auth.oauth_provider_unavailable` | 503 | Provider not reachable | Google or Apple could not be reached; try again shortly |
| `auth.oauth_state_invalid` | 400 | Sign in expired | This sign in was finished, replaced or too old. Go back to the app and start again |
| `auth.oauth_code_invalid` | 400 | Sign in code not valid | Start the sign in again from this page; a code works once and only for the page that started it |
| `auth.oauth_email_unverified` | 403 | Email not verified | The provider has not verified this account's email. Verify it there, or sign in another way |
| `auth.identity_conflict` | 409 | Another account is linked | This user already signs in with a different account of this provider |
| `auth.oauth_no_account` | 403 | No account | No user has this account or email, and this sign in does not create one |
| `auth.oauth_cancelled` | 400 | Sign in cancelled | The person cancelled at the provider (redirect only) |
| `auth.oauth_failed` | 502 | Sign in failed | The provider's answer could not be used; check the credentials and the callback URL (redirect only) |

### Events

Payload types in `Orvano.Wire/Events/`, registered by the Auth module. Each writes an audit row with the same action and time; none holds a secret, a code, a token, a subject or (in the audit row) an email.

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `oauth_provider.updated` | a save that changed something | `project_id`, `provider`, `enabled`, `client_id`, `changed` | `oauth_provider` (the provider name); before and after of the public settings, `secret_changed` |
| `oauth_provider.deleted` | a delete of a configured provider | `project_id`, `provider` | `oauth_provider`; `before` of the public settings |
| `user.identity_linked` | a sign in that adds an identity | `project_id`, `user_id`, `identity_id`, `provider`, `new_user` | `user`; `after` `{provider, new_user}` |
| `user.created`, `user.email_verified` (specs 0016, 0018) | AC-7, AC-9 | `via` `google` or `apple` | as before |
| `user.password_changed`, `user_session.ended` | AC-9 | `reason` `cleared`, `password_cleared` | as spec 0021 |
| `user_session.created` | every sign in | method `google` or `apple` | as spec 0016 |

The provider events carry the member as actor; the sign in events carry the user (chosen before the main transaction). Flows, callbacks and refusals write no event and no audit row.

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| Save | Settings, `has_secret` | The `PATCH` body over the stored row; the row's `secret` |
| Save, read | `callback_url` | `Auth:OAuth:CallbackBaseUrl`, else the request scheme and host |
| Start | Authorization endpoint, issuer | The provider's discovery document (`Auth:OAuth:<Provider>:DiscoveryUrl`), checked as AC-16, the last good copy kept |
| Start | `Retry-After` on `503` | The constant 30 seconds |
| Start | `client_id` | `auth.oauth_providers` |
| Start | `state`, `state_hash` | `EmailToken.Generate()`, its SHA-256 |
| Start | Verifier, challenge to Google, nonce | `IKeyedHash` over the state |
| Start | `expires_at` | `now + Auth:OAuth:FlowLifetime` |
| Callback | The flow, its project | `auth.oauth_flows` by the state hash |
| Callback | Token endpoint, signing keys | Discovery, JWKS through `ConfigurationManager` |
| Callback | Client secret | Google: the unprotected secret; Apple: a JWT from team ID, key ID, client ID and the unprotected key |
| Callback | `subject`, `email`, `email_verified`, `name` | The checked ID token's `sub`, `email`, `email_verified`, `name`; Apple's name from the `user` form field |
| Callback | The code, `expires_at` | `EmailToken.Generate()`; `now + Auth:OAuth:CodeLifetime` |
| Callback | Where to send the browser | The flow's `redirect_url` |
| Sign in | The flow | By the code hash under the header project's wall |
| Sign in | Which user | `auth.user_identities` by `(provider, subject)`, else `auth.users` by the flow's email normalized |
| New user | `email`, `email_verified_at` | The flow's email through `UserEmail`; `now` |
| Identity | `email`, `email_verified`, `name`, `last_sign_in_at` | The flow; `now` |
| Sign in | Session `ip`, `user_agent`, `sign_in_method` | `ClientIp`; `User-Agent` cut to 512; the provider |
| Sign in | `via` | The provider |
| Limiter | The address key | `CallerKeys.ForAddress(ClientIp)` and the `"user_tokens"` limiter |
| Events | `occurred_at` | One `TimeProvider.GetUtcNow()` per change |

### Key invariants

- A user has at most one identity per provider, and a provider subject belongs to at most one user per project.
- No user is created or joined from a provider email the provider did not verify.
- A flow's code works at most once, only before it expires, only with the verifier whose challenge started the flow, and only in the flow's project.
- The browser is only ever sent to a `redirect_url` that matched a registered `https` or loopback web origin at the start.
- After a joining sign in, the user's email is verified and no password set before that proof remains, nor any session from before the clear.
- No secret, code, state, verifier, nonce or provider token is stored in plain form or leaves the module, except the session tokens in the answer that issued them and the code in the redirect to the app.

### Security model

- **Who may do what**: anyone who knows the project ID may start a flow and finish one with a person's own Google or Apple account, which signs up a new user when `create_user` is true (as password sign up already allows). Only members set credentials: viewers read the public settings, developers change them; no answer ever holds a secret. API keys call none of the `client` endpoints; console sessions get `403`.
- **Stolen code**: useless without the verifier, which never leaves the page that started the flow; a wrong verifier burns the code.
- **Login CSRF**: a stranger who sends a victim to the callback with the stranger's own flow ends at the app without the matching verifier, so the sign in fails.
- **Mix up**: each provider has its own callback path, and the flow must be of that provider.
- **ID token replay**: the nonce is bound to the flow; the token comes from the back channel with the client secret, not from the browser (Apple's form `id_token` is ignored).
- **Takeover through an unverified address**: refused (AC-10). Apple always verifies; a Google account with an unverified address cannot sign in until it verifies.
- **A squatted account** (a stranger signed up with the owner's email): the owner's provider sign in proves the email, clears the stranger's password and ends their sessions (AC-9).
- **A password set before a verification link was used** (spec 0018's accepted risk, again): such a password survives a joining sign in, because it cannot be told from a real user's who signed up and then verified. The docs say `email_verified` proves the inbox, not who set the password. Feature 28 may show it.
- **Recycled addresses**: an identity is keyed by subject, so a new Google account with a recycled address cannot join a user already linked to Google (`409`), but can join a user with no Google identity (the address is verified at Google; accepted, as the design spec's linking rule intends).
- **Open redirect**: only registered origins, `https` or loopback; per path rules are feature 27's follow up, as for email links.
- **Secrets at rest**: client secrets and Apple keys sealed under the project's data key; state and code as SHA-256; verifier and nonce never stored (derived under a key the database never holds).
- **Provider outage**: a start answers `503`, a callback redirects with `auth.oauth_provider_unavailable`; signing keys are cached, so a JWKS outage only blocks after a key rotation.
- **Callback flooding and stored flows (accepted until feature 27)**: state misses count against the address (60 a minute), but the callback has no other limit, and anonymous starts can fill `auth.oauth_flows` within the API's anonymous rate limit until the trim; per IP limits on starts are feature 27's, in `OAuthGate`.
- **The code in the page's address (accepted)**: the `303` puts the code in the app page's query string, which a page with third party resources could leak through `Referer`; the verifier makes a leaked code useless, and the SDKs and docs remove the parameters on landing and set `Referrer-Policy: no-referrer`.
- **Apple private relay addresses**: verified but never matching an existing user, so a user who signed up by email and then hides their address with Apple gets a second account. The docs say so.
- **Apple's name**: sent only on the first authorization; if that flow fails after Apple's approval, the name is lost (accepted).
- **Personal data**: provider emails and names on identities and flows behind the project wall, gone with the user, the flow (within a day of expiry) or the project. No end user email or subject in the audit log.
- **Compliance scope**: none beyond holding end user emails and names.

### Configuration required

`AuthOptions` gains `OAuth`, validated at startup:

- `Auth:OAuth:FlowLifetime`: default `00:10:00`, 2 to 30 minutes.
- `Auth:OAuth:CodeLifetime`: default `00:05:00`, 1 to 10 minutes.
- `Auth:OAuth:Timeout`: default `00:00:10`, 1 to 60 seconds, for discovery, JWKS and token calls.
- `Auth:OAuth:CallbackBaseUrl`: default empty. Compose passes `ORVANO_OAUTH_CALLBACK_BASE_URL` (empty by default) for instances reached under more than one host name.
- `Auth:OAuth:Google:DiscoveryUrl`: default `https://accounts.google.com/.well-known/openid-configuration`.
- `Auth:OAuth:Apple:DiscoveryUrl`: default `https://appleid.apple.com/.well-known/openid-configuration`.

Per project credentials come through the API, not settings. Prerequisites for a developer (in the docs): a Google OAuth client of type web application with the callback URL as an authorized redirect URI; an Apple Services ID with Sign in with Apple, its return URL (Apple accepts only `https` and no `localhost`), and a Sign in with Apple key (`.p8`) with its key ID and the team ID.

### Observability

- `AuthMetrics`: `orvano.auth.oauth.flows_started` (counter, `provider`), `orvano.auth.oauth.callbacks` (counter, `provider`, `result`: `authorized`, `cancelled`, `failed`, `unavailable`, `disabled`, `state_invalid`), `orvano.auth.oauth.sign_ins` (counter, `provider`, `result`: `signed_in`, `linked`, `created`, `email_unverified`, `identity_conflict`, `no_account`, `code_invalid`, `busy`; a code that matches no flow counts under `provider=unknown`), `orvano.auth.unproven_passwords_cleared` (spec 0021) for AC-9; `orvano.auth.user_sessions.started` gets `method=google` and `method=apple`. Dry runs count no metric.
- Logs at `Information`: a user created or joined by a provider sign in (IDs and provider only), an unproven password cleared. At `Warning`: every failed callback with project, provider and reason (the token endpoint's status and its `error` value, or the failed ID token check's name). No line holds a secret, code, state, token, subject, name or email.

### Docs site

`/docs/start/google-and-apple-sign-in/`: how the flow runs (start, the provider, Orvano's callback, the app's page, the sign in); setting up a Google client (web application, the callback URL) and an Apple Services ID, return URL (`https` only) and key; saving them through `PATCH /v1/oauth_providers/{provider}`; registering the app's `https` web platform; `client.startOAuth` and the landing page with `handleEmailLink` (`orvano_action=oauth`, `orvano_error`), `Referrer-Policy: no-referrer`; `create_user: false`; how accounts join by verified email, what happens to a password set before the email was proven, and that unverified provider emails are refused; that Apple's private relay addresses make a separate account; removing the `orvano_` parameters on landing; showing "Signed in as …"; that Orvano keeps no Google or Apple tokens; `ORVANO_OAUTH_CALLBACK_BASE_URL`; each error code. One compiled sample through `<Sample>`: `oauth-sign-in.ts` (a browser module that starts a Google sign in on a button and finishes it on load with `handleEmailLink`).

### Critical test scenarios

- Providers (`OAuthProviderTests`): first save and later saves for both providers, the secret sealed (`ISecretProtector` round trip, never in a body), every validation, delete, a viewer's `403`, events and audit rows without secrets, verifies **AC-1**, **AC-2**
- Start (`OAuthStartTests`, the stub): Google and Apple URLs with every parameter, the stored row with hashes only, each refusal, an `http` non loopback origin, discovery down (`503`), dry run, verifies **AC-3**, **AC-4**
- Callback (`OAuthCallbackTests`, the stub): Google `GET` and Apple `POST`, the Apple JWT checked by the stub, PKCE checked by the stub, the `303` with its headers and the stored claims; bad state counted and the limiter at 61; cancel, provider error, token endpoint `400`, wrong signature, wrong `iss`, wrong `aud`, expired, wrong nonce, a stub that never answers (`ManualClock` not needed, a short timeout), a provider disabled meanwhile, verifies **AC-5**, **AC-6**
- Sign in (`OAuthSignInTests`): a new user with its identity and events, the user body's `identities`; an existing identity; joining a verified user; joining an unverified password user (password cleared, sessions ended); each refusal of AC-10; format, unknown, expired, used, other project and wrong verifier codes; dry run, verifies **AC-7** to **AC-11**
- Races (`OAuthRaceTests`): one code twice; two first sign ins for one subject; an OAuth sign in beside a password sign up and a passwordless sign in for one email; `BusyRetrySignsInTheUserItFinds` (the `503` answered once, then the same request signs in); two callbacks for one state at once (the second leaves the authorized flow), verifies **AC-6**, **AC-12**
- Leaks (`OAuthLeakTests`, logs at `Debug`), verifies **AC-13**
- Marks (`RoleCoverageTests`, `RoleMatrixTests`, `ScopeCoverageTests`, contract cases, the `403` for a console session and a bearer key that is ignored, the callback route test in `OAuthSettingsTests`, provider dry runs), verifies **AC-14**
- Discovery (`ProviderClientTests` with the stub): an issuer of another origin, an `http` token endpoint behind an `https` discovery URL, an `HS256` or `none` token, a refresh failure that keeps the last good copy, verifies **AC-5**, **AC-16**
- Wall and cleanup (`ProjectWallTests`, project delete, the trim, a user delete cascading identities), verifies **AC-15**
- Options and metrics (`StartupValidationFailure` per setting, `MeterListener`), verifies **AC-16**
- SDKs: TypeScript unit tests with a fake `fetch` and storage (`startOAuth` stores the verifier and navigates or answers; `handleEmailLink` for a code, an error and a missing verifier) and an integration test through the stub; Dart the same, verifies **AC-17**
- The docs build with its sample, the contract and SDK checks, `ReaderTests`, the smoke test, verifies **AC-18**

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 25. Next.js helpers | A route that lands `orvano_action=oauth` server side, keeps the verifier in an `httpOnly` cookie set at the start, and sets the session cookies |
| 26. Flutter SDK | Native Google and Apple sign in: a `client` endpoint that takes a native ID token (with the app's bundle ID or Android client as extra audiences on the provider row) and ends in `OAuthSignIn`'s find, join or create step and its errors; custom URL scheme redirects for the web flow on `ios` and `android` platforms if wanted |
| 27. Auth abuse protection | Per IP limits on starts in `OAuthGate.CheckAsync`; per project lifetimes; per path redirect rules. Settled by spec 0026: `OAuthGate.CheckAsync` counts `oauth_start_per_ip` and the code sign in counts `sign_in_per_ip`; lifetimes and per path rules move to the Auth scope's Deferred list |
| 28. User management & labels | The Sign in methods page on the four `management` endpoints (showing `callback_url`); identities on the user page; connecting and disconnecting a provider while signed in, with a guard against removing the last sign in method; a blocked user's provider sign in refused; showing a password set before the email was verified. Done by spec 0027 (AC-7, AC-10, AC-18, AC-19): the Sign in methods page, identities on the user page, admin removal with the last method guard, the blocked refusal, the unproven password note. Connecting and disconnecting while signed in moved to the auth Deferred list (spec 0027) |
| More providers (deferred) | `ProviderClient` and the `provider` checks are the seam; a new provider adds its discovery URL, its client secret rule and its claim reading |

## Build plan

Tracer Bullet: step 1 runs one thin thread from a saved Google provider through a start, the stub's approval and the callback to a session for a new user; each later step thickens one strand.

1. The thread: regenerate `InitialAuth` (the three tables with their walls and indexes, `auth.find_oauth_flow` and its allow list test, the widened `sign_in_method` check); `Microsoft.IdentityModel.Protocols.OpenIdConnect`; `tools/Orvano.OidcStub`; `oauth_provider.update` and `get` for Google; `auth.start_oauth` for Google; the callback (`GET`, token exchange with PKCE, ID token checks, and the bad state `400` with its count); `auth.sign_in_with_oauth` creating a user and identity; `UserIdentityId`, `user.identity_linked`, the user body's `identities`; `AuthOptions.OAuth`; contract cases; a first leak test over this thread, satisfies **AC-1**, **AC-3**, **AC-5**, **AC-7**, **AC-13**
2. Providers in full: Apple settings and the private key check, the list, delete, validation, roles, events and audit diffs, dry runs, satisfies **AC-1**, **AC-2**
3. Refusals and failures: start refusals and the gate, the `https` rule, discovery outage, every callback failure and the state limiter, the code checks and the burned code, dry runs, satisfies **AC-4**, **AC-6**, **AC-11**
4. Apple: `form_post` callback, the client secret JWT, the name from `user`, the optional nonce, satisfies **AC-3**, **AC-5**
5. Linking: existing identities, joining by verified email, `EmailProof` moved out of `PasswordlessSignIn` and reused, every refusal of AC-10, the races, satisfies **AC-8**, **AC-9**, **AC-10**, **AC-12**
6. SDKs: the TypeScript `startOAuth` and link handling, the Dart ones, the SDK test server starting the stub, unit and integration tests, satisfies **AC-17**
7. Close: `forget_project` and the trim, the leak test, the marks and the callback route test, the settings checks and metrics, contract export and SDK regeneration with the `ReaderTests` count, the smoke test, Compose and `.env.example`, the docs page and sample, the amendments under *Where this spec changes earlier documents*, satisfies **AC-13**, **AC-14**, **AC-15**, **AC-16**, **AC-18**

## Consequences

**Positive**:
- App users sign in with Google or Apple and land in the same session as every other method, with no new password.
- An existing user is joined, not duplicated, when the provider proves their email, and a stranger squatting the address loses it.
- Orvano holds no Google or Apple tokens, only sealed client credentials.
- Features 26, 27 and 28 each have one seam: the find, join or create step, `OAuthGate`, and the `management` endpoints.
- The stub provider lets every suite, the SDKs and `/check verify` run whole flows without real credentials.

**Negative / tradeoffs**:
- Each project's developer must set up a Google client and an Apple Services ID and key; Apple refuses `localhost` callbacks, so Apple sign in needs an instance on a real `https` domain.
- A person whose Google email is not verified cannot sign in with Google at all.
- A password set before a verification link was used survives a joining sign in (spec 0018's accepted risk).
- Rotating the instance master key voids flows in progress.
- A redirect through Orvano adds a hop compared with an app that verifies ID tokens itself.
- One new endpoint lives outside `/v1` and the contract, with its own route test.
- Six more operations, three events and nine error codes in the contract and SDKs, and a new NuGet package.

**Neutral**:
- `InitialAuth` is regenerated, so dev and test databases are recreated.
- No console screen in this feature.

## Follow-up

- [x] Apply the amendments under *Where this spec changes earlier documents* (build step 7).
- [x] Connecting and disconnecting a provider while signed in, with a last method guard (with feature 28). Moved to the auth Deferred list as "Self service provider linking" (spec 0027); spec 0027 adds admin removal with the guard.
- [x] Native ID token sign in on the server (feature 26, spec 0025).
- [ ] Next.js: feature 25 shipped without an OAuth helper, so a Next.js app starts the flow and lands the code through `createServerClient()` and keeps the verifier itself; an `orvano/next` helper that keeps the verifier in an `httpOnly` cookie set at the start (the handoff in *Interactions*) is still owed.
- [ ] An email telling a user that a new sign in method joined their account, which needs a new template kind (spec 0017).
- [ ] Try PKCE against Apple once a real Services ID is available, and send it if Apple accepts it.
- [x] `/sync`: record in `server/AGENTS.md` the OAuth folder, the callback outside `/v1`, the stub library, and the named outbox exception; record the declined identity Agent Skills (in `server/AGENTS.md`, beside the other declined auth tools).
