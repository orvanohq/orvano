# 0027. User management and labels

**Date**: 2026-12-08
**Status**: Accepted

> Amended 2026-12-08 by [spec 0030](../0030-permission-engine-rls/index.md): `EndUserClaims.ToClaimsJson()` is removed; `CallerClaims` in `Orvano.Infrastructure/Permissions/` builds `orvano.claims` from `IEndUserClaims`. Handed row 29 is done: `label:<label>` matches `labels` exactly, and a request without `EndUserClaims` is a guest, a key, an agent or an account.

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): agents read sign in methods with `auth.read` and change them with `auth.write`; turning a method or sign up on or off also needs the `admin` scope (`agent.approval_required` otherwise).

> Amended 2026-12-31: `ck_users_labels` also refuses an empty entry and one holding a space, which the app never stored. The migration `UserLabelsCheckEach` first takes such entries out of any row that has them (no rule can name one), so it applies to every database, a restored one included.

## Summary

This spec lets a project's developers manage their app's users: list and search them, open one, change their email, password and labels, block and unblock them, end their sessions, remove a Google or Apple account from them, and delete them. Every one of these works from a server key (for the app's own backend) and from the console: each user action is mapped twice, once per caller, over one shared handler. Labels are short lowercase tags such as `admin` or `pro`; they ride in the access token as a `labels` claim for the app to read, and Orvano reads them fresh on every request for its own permission checks (feature 29). A new Sign in methods page turns email and password, magic link and passcode on and off, can close new sign ups, and holds the Google and Apple setup.

## Requirements

**User stories**:
- As an app developer, I want to find a user by email or ID in the console and see their sign in methods, sessions and labels, so that I can answer a support request without SQL.
- As an app developer, I want my backend to set labels such as `pro` when a payment succeeds, so that permission rules (`label:pro`) open paid features at once.
- As an app developer, I want to block an abusive user so that every session ends now and no sign in method lets them back in, and to unblock them later.
- As an app developer, I want to delete a user and everything Auth holds about them, so that I can honor a deletion request.
- As an app developer, I want to turn sign in methods on and off, close new sign ups, and set up Google and Apple on one page, so that my app offers exactly the methods I support.
- As a contributor building feature 29, I want one defined label format and one claims shape, so that `label:<label>` rules match exactly what Auth stores and the claims never go stale.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `GET /v1/users` (`server`, `.RequiresScope(AuthRead)`, operation `user.list`) and `GET /v1/auth/users` (`management`, `.RequiresRole(Viewer)`, operation `auth_user.list`), both `.RequiresProject()`, answer `200` with spec 0006's page of user bodies, newest first (`created_at` descending, then `id` descending), with `limit` and `cursor` as spec 0006 says. Optional filters: `search` (trimmed; empty means no filter; over 254 characters answers `400` `request.validation_failed` on `search`): a value that parses as a `UserId` matches that one user of the project (another project's ID gives an empty page), any other value is normalized as `UserEmail` normalizes (NFKC, lowercase) and matches users whose `email_normalized` contains it (`LIKE … ESCAPE '\'`, with `%`, `_` and `\` matched literally), so users with no email match only by ID; `label` (one label, AC-4's format, else `400` on `label`): users holding it (`labels @> ARRAY[$label]`); `blocked` (`true` or `false`, else `400` on `blocked`). Filters combine with AND. Every listed user carries its identities (with their `email` and `name`, which project members and `auth.read` keys may see). Another project's users never appear, also not to raw SQL with the project set (the wall).
- **AC-2**: `GET /v1/auth/users/{user_id}` (`management`, Viewer, `auth_user.get`) answers what `user.get` answers. The user body, wherever it appears (`user.get`, `user.create`, both lists, every sign in and session answer), gains `blocked` (boolean), `blocked_at`, `last_sign_in_at` and `password_changed_at` (each a time or `null`); the change is additive (no field is removed or renamed), and a user's own answers simply always show `blocked: false`. An unknown user, or one of another project, answers `404` `user.not_found`.
- **AC-3**: `PATCH /v1/users/{user_id}` (`server`, `.RequiresScope(AuthWrite)`, `user.update`) and `PATCH /v1/auth/users/{user_id}` (`management`, `.RequiresRole(Developer)`, `auth_user.update`) take any subset of `email` (string or `null`), `email_verified` (boolean), `password` (string or `null`), `labels` (array of strings) and `blocked` (boolean), with merge semantics (an absent field is left alone). They answer `200` with the user body after the change and, in the same transaction, write one `user.updated` event (payload `user_id`, `project_id`, `changed` (the changed field names, sorted), `labels` and `blocked` after the change) and its audit row (diff from `AuditDiff`: `labels`, `blocked` and `email_verified` before and after when changed, `email_changed: true` when the email changed, `password: "set" | "cleared"` when it changed; never an email or a password). The actor of the event, its audit row and every `user_session.ended` the request writes is the caller (the API key on `server`, the account on `management`, as spec 0014 does), all with one `occurred_at`. The admin edits write no `user.email_verified` or `user.password_changed` (those stay user driven events). A body that changes nothing answers `200` and writes nothing (its idempotency key is marked committed). `null` for `labels`, `email_verified` or `blocked`, or a wrong type, answers `400` `request.validation_failed` on the field; an unknown field `400` `request.unknown_field`. Checks run in this order: the body's shape (`400`), the user (`404` `user.not_found`, which wins over every cross field check), the password rules (spec 0026's refusals on `password`), the cross field rules of AC-5 and AC-6 (`400`), then the email's uniqueness (`409`). `Idempotency-Key` and `Orvano-Dry-Run` work: a dry run runs every check, writes inside its transaction, rolls back, answers the would be body, and logs and counts nothing.
- **AC-4**: A label is 1 to 36 characters matching `^[a-z0-9][a-z0-9_-]{0,35}$`. `labels` replaces the whole set: at most 20 entries after removing duplicates, stored sorted (ordinal) without duplicates. Breaking a rule answers `400` `request.validation_failed` on `labels` with code `invalid_label` (naming the index and the label, uppercase included: nothing is lowered silently) or `too_many_labels`, writing nothing. `user.create` accepts the same optional `labels` (refusing with the same codes), and its `user.created` audit diff gains `labels`. `labels: []` clears them. With 20 labels of 36 characters an access token grows by about 800 bytes; the docs note it for cookie stores.
- **AC-5**: Changing `email`: the new value passes `UserEmail` (else `400` `request.validation_failed` on `email`); one already used by another user of the project answers `409` `user.email_taken`. A real change clears `email_verified_at` (unless the same body sets `email_verified: true`), deletes the user's email tokens (verification and reset links), and deletes the sign in tokens and throttle rows of both the old and the new address. Identities keep the email their provider gave. `email: null` on a user who keeps a password answers `400` `request.validation_failed` on `email` with code `password_needs_email`. `email_verified: true` sets `email_verified_at` to now when it is null; `false` clears it; either on a user with no email (after the change) answers `400` `request.validation_failed` on `email_verified` with code `email_required`. An admin's `email_verified: true` keeps a password set before it (unlike a user's own proof through spec 0018, 0021 or 0022, the admin owns this call); the console warns before it.
- **AC-6**: `password` (a string) is checked by the project's password rules (spec 0026: minimum length, the breached check, which fails open as spec 0018 says) with the same refusals as sign up, needs an email after the change (else `400` `request.validation_failed` on `password` with code `email_required`), and is stored as a new Argon2id hash with `password_changed_at` now. `password: null` removes the password and deletes the user's email tokens. Setting or clearing a password ends every session of the user, each with `user_session.ended` (reason `password_set` or `password_cleared`) and its audit row. When the user's email changed between the unlocked read that checked the password and the locked read, the request answers `503` `auth.busy` with `Retry-After: 1` and writes nothing.
- **AC-7**: `blocked: true` sets `blocked_at` and ends every session of the user (reason `blocked`), so the user's access tokens are refused from the next request (`auth.session_ended`) and their refresh tokens with `auth.refresh_token_invalid`. While blocked, every way to start a session answers `403` `auth.user_blocked`, counts no failure in any limiter or lock, and changes nothing (its transaction rolls back, so the magic link, passcode, reset link or native ID token stays usable until it expires): password sign in after the right password, magic link and passcode sign in with a valid token, password reset with a valid link, native ID token sign in, and `user.create_session`. An OAuth code sign in answers the same and then deletes its flow (as spec 0022's refusals do). A wrong password still answers `401` `auth.invalid_credentials` first. Magic link, passcode and password recovery sends to a blocked user's email answer `202` and send nothing, like spec 0021's `create_user: false`. Change password and the verification resend need a session, which a blocked user never has. `blocked: false` clears `blocked_at` and restores nothing. A block and a sign in for the same user never leave a live session behind: one finishes first (both lock the user row). Metrics and logs of a refused sign in are written only for the refusal, never for steps that rolled back.
- **AC-8**: `DELETE /v1/users/{user_id}` (`server`, AuthWrite, `user.delete`) and `DELETE /v1/auth/users/{user_id}` (`management`, Developer, `auth_user.delete`) answer `204` and, in one transaction, remove the user with their sessions, email tokens and identities, the sign in tokens and throttle row of their email, and write `user.deleted` (payload `user_id`, `project_id`, `email` (or `null`), `sessions_ended`) with its audit row (diff `{sessions_ended}`, no email). The cascaded sessions write no `user_session.ended`; `sessions_ended` is their trace. When `user.deleted` arrives, the Email module deletes the project's `email.messages` rows naming that `user_id` or sent to that address (compared case insensitively), as spec 0017 handed over. A later sign in or sign up with the same email makes a new user. An unknown user answers `404` `user.not_found`. A delete and a sign in for the same user never leave a session behind. A dry run answers `204` and writes nothing.
- **AC-9**: Sessions: `GET /v1/users/{user_id}/sessions` (`server`, AuthRead, `user.list_sessions`) and `GET /v1/auth/users/{user_id}/sessions` (Viewer, `auth_user.list_sessions`) answer a page of the user's live session bodies (not past `expires_at` and not idle expired, spec 0016's `idle_expires_at` rule), newest first (`created_at`, then `id`). `DELETE …/sessions` (`user.end_sessions`, existing, and `auth_user.end_sessions`, Developer) ends all of them; `DELETE …/sessions/{session_id}` (`user.end_session`, AuthWrite, and `auth_user.end_session`, Developer) ends one, answering `204`. An unknown user answers `404` `user.not_found` on all of them; a session that is not a live session of that user answers `404` `user_session.not_found`. Each ended session writes `user_session.ended` (reason `ended_by_server`) and its audit row, the caller as actor. A dry run answers `204` and writes nothing.
- **AC-10**: `DELETE /v1/users/{user_id}/identities/{identity_id}` (`server`, AuthWrite, `user.delete_identity`) and `DELETE /v1/auth/users/{user_id}/identities/{identity_id}` (Developer, `auth_user.delete_identity`) remove one Google or Apple identity, answering `204` and writing `user.identity_removed` (payload `user_id`, `project_id`, `identity_id`, `provider`) with its audit row. An unknown user answers `404` `user.not_found`; an identity that is not the user's answers `404` `user.identity_not_found`. A dry run answers `204` and writes nothing. Removing the last identity of a user with no email answers `409` `user.last_sign_in_method` and writes nothing. A later Google or Apple sign in with that provider account links again under spec 0022's rules.
- **AC-11**: Every access token, at sign in and at refresh, carries a `labels` claim: the user's labels at that moment, a sorted JSON array, `[]` when none. The token reader accepts a token with or without it. The user token stage reads the user's current labels in the same query as the session row and exposes them, with the user and session, as `EndUserClaims` through `IEndUserClaims` in `Orvano.Contracts`; `EndUserClaims.ToClaimsJson()` gives `{"sub":"usr_…","sid":"uss_…","labels":[…]}`. A label change is seen by the next request's `EndUserClaims`; the token's own claim catches up at its next refresh. Server keys and agents have no `EndUserClaims`.
- **AC-12**: `GET /v1/auth/sign_in_methods` (`management`, Viewer, `sign_in_methods.get`) answers `password`, `magic_link`, `passcode` and `sign_up` (each a boolean, `true` until changed) and `updated_at` (`null` until the first change). `PATCH /v1/auth/sign_in_methods` (Developer, `sign_in_methods.update`) takes any subset of the four booleans (`null` or a wrong type: `400`; unknown field: `400` `request.unknown_field`), answers `200` with the body after, and writes `sign_in_methods.updated` (payload `project_id`, `changed`, the before and after values of the changed fields) with its audit row. A body that changes nothing writes nothing. Both are `.RequiresProject()`; idempotency and dry runs work (a dry run answers the would be body, writes nothing and keeps the settings cache).
- **AC-13**: A turned off method answers `403` `auth.method_disabled` after its body validates and before the auth limits, any read (other than the settings cache) and any write: `password` off refuses password sign up, sign in, the recovery send and the reset; `magic_link` off refuses the magic link send and sign in; `passcode` off refuses the passcode send and sign in. Change password and the verification resend stay open. Turning a method off ends no session and leaves refresh working. Google and Apple keep their own `enabled` (spec 0022). When both a method and sign ups are closed, `auth.method_disabled` answers first. A change applies from the next request in this process (the 30 second settings cache is dropped on update); v1 runs one process (spec 0001), and a second one would see it within 30 seconds. A test shows the limit counters unchanged after a refusal.
- **AC-14**: With `sign_up` off, no sign in method creates a user: password sign up answers `403` `auth.sign_up_disabled` (before the auth limits); a magic link or passcode send for an email with no user answers `202` and sends nothing; a magic link or passcode sign in that would create a user answers `403` `auth.sign_up_disabled`, keeps the token and counts nothing; an OAuth or native ID token sign in that would create a user answers `403` `auth.sign_up_disabled`, deleting the OAuth flow. Existing users still sign in, Google or Apple still joins an existing user by verified email, and the OAuth start is unchanged (whether a user will be created is known only at sign in). `user.create` with a server key is unaffected.
- **AC-15**: Every session start, a server key's `user.create_session` included, sets the user's `last_sign_in_at` to the start time, in the start's transaction, riding on its `user_session.created` (no event of its own, a named exception); `updated_at` does not move. Refresh does not change it.
- **AC-16**: Access: each new `server` endpoint carries its scope mark (`auth.read` for reads, `auth.write` for changes) and each new `management` endpoint its role mark (Viewer for reads, Developer for changes); `RoleCoverageTests` and `ScopeCoverageTests` pass. A key without the scope gets `403` `auth.scope_required`, a viewer changing anything `403` `auth.role_required`, a console session on a `server` endpoint or a user token on either `403` `auth.forbidden`. Every one of them acts only in the project in `Orvano-Project`.
- **AC-17**: The console's Auth area gains Users (`/console/project/auth/`, the landing tab) and Sign in methods (`/console/project/auth/sign-in-methods/`) as `authNav` entries ahead of Emails (moved to `/console/project/auth/emails/`) and Security. The Users page lists users in a table (email or "No email", sign in methods as text with icons, labels, status with a text badge for blocked, created, last sign in) with a search box, a label filter and a status filter kept in the page address (`q`, `label`, `status` with `all`, `active` or `blocked`, sent as no `blocked`, `blocked=false` or `blocked=true`), "Load more" paging, loading, error with retry and two empty states (no users yet, no match with a clear filters action). Each row opens the user page.
- **AC-18**: The user page (`/console/project/auth/user/?project=…&user=…`) shows the user's ID (copyable), email with its verified state, password state with a note when the password was set before the email was verified or the email is unverified (the note carries a "Clear password" button that sends `password: null` after a confirm), created and last sign in; and sections to edit labels (add and remove chips, save), change email, mark verified or not, set or clear the password, list identities with remove, list sessions (method, address, user agent, started, last active) with end one and end all, block or unblock, and delete (typing the email, or the ID when there is none, to confirm). Destructive actions confirm first and return focus as the console rules say. A viewer sees everything read only with a note. An unknown user shows a not found state with a link back.
- **AC-19**: The Sign in methods page shows the three email methods and the sign up switch, each with a one line description, saved together (sending only changed fields), and one card each for Google and Apple: a status badge in words (Not set up, On, Off), an enabled switch, the client ID (Apple: Services ID, team ID, key ID), the secret or private key as write only fields that say when one is saved, the native client IDs (one per line), the callback URL read only with a copy button, save and remove (confirmed), with spec 0022's field errors shown on their fields. A viewer sees it read only. Both console pages meet WCAG AA and pass axe.
- **AC-20**: `auth.sign_in_methods` sits behind the project wall, and `auth.forget_project` deletes its row on `project.deleted`. No log line, metric tag, problem body or audit row holds an email or a password, and no event holds a password (events may hold an email as spec 0016 allows: `user.created`, `user.deleted`); a test captures the host's logs over this feature's scenarios and finds neither. `orvano.auth.user_changes` counts admin changes by `change` and `orvano.auth.sign_in_refusals` counts AC-7, AC-13 and AC-14 refusals by `reason`.
- **AC-21**: The contract gains the 16 new operations (6 `server`: `user.list`, `user.update`, `user.delete`, `user.list_sessions`, `user.end_session`, `user.delete_identity`; 8 `management` `auth_user.*`; 2 `sign_in_methods.*`), 6 error codes and 4 events; `contract export --check` passes; each operation has a contract case; the TypeScript, Dart and Flutter SDKs are regenerated (`generate --check` passes; the real operation count moves from 84 to 100). None of the new operations is `client` or has a secret answer, so the browser client of spec 0023 never reaches them (spec 0023's handed row: nothing new to refuse or store).
- **AC-22**: The docs site gains `/docs/start/users-and-labels/` with one compiled sample, and the sidebar test knows it; `deploy/smoke-test.sh` reads the sign in methods and lists users through Caddy; every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: twin endpoints (`server` for keys, `management` for the console) over one shared handler per action, user changes through one `PATCH` with merge semantics, labels in the access token and read fresh per request, and the method switches in their own small settings row.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Calls made with the engineer (each with its runner up):
- **Labels in the token and read fresh** (engineer's pick): the access token's `labels` claim serves the app; Orvano's own checks use the labels read with the session row on every request, so a removed `admin` label stops working at the next request. Runner up: trust the token claim, which leaves a removed label working up to 15 minutes.
- **Blocking ends every session at once** (engineer's pick), and every sign in refuses while blocked. Runner up: refuse refresh only, leaving access tokens alive up to 15 minutes.
- **Method switches plus a sign up switch** (engineer's pick). Runner up: method switches only.
- **Admin identity removal only** (engineer's pick), with a last method guard; a signed in user connecting or disconnecting their own provider goes to the scope's Deferred list. Runner up: self service linking now, a second OAuth flow.
- **Email, password and verified are editable** (engineer's pick) from a key and the console. Runner up: labels, block and delete only.
- **Label format: lowercase slug, 20 per user** (engineer's pick); uppercase is refused, not lowered. Runner up: any case, matched case sensitively.

Calls made here (each with its runner up):
- **Twin endpoints over shared handlers**: spec 0006 gives each endpoint exactly one surface and the console only reaches `management`, so each action is mapped twice (`/v1/users/…` as `server` with a scope mark, `/v1/auth/users/…` as `management` with a role mark), both calling one handler in `Users/Admin/`. Management operation names use the prefix `auth_user`. Runner up: let console sessions call `server` endpoints, which breaks spec 0006's surface table and the SDK split for one feature.
- **One `PATCH` for every user field**, `blocked` included, as spec 0006's update convention; one `user.updated` event per request naming what changed. Runner up: separate `block`, `unblock`, `set_labels` endpoints and events, more operations for the same effect.
- **`labels` replaces the whole set**: simple and idempotent; two writers at once means the last one wins (documented). Runner up: add and remove endpoints, which avoid the lost update but double the surface.
- **Admin password changes and clears end every session** (`password_set`, `password_cleared`): an admin setting a password usually means a takeover or a squatted account. Email changes end none. Runner up: keep sessions.
- **Single `user.updated` event** for admin changes rather than reusing `user.password_changed` and `user.email_verified`, whose payloads describe user driven flows. Runner up: write those specific events too.
- **Delete is immediate and hard**, in one transaction (cascades do the work), with the Email module removing that user's email rows on `user.deleted`. Runner up: a deletion job, needless for rows that cascade.
- **`blocked_at` column**, `blocked` derived from it; the block check sits in `SessionStarter.StartInAsync`, the one call every sign in ends in, so no method is missed, and runs after each method's own credential check. Runner up: a check in each endpoint.
- **Passwordless sends stay silent** for a blocked user and, with sign ups off, for an unknown email (`202`, nothing sent), keeping spec 0021's equal answers. Runner up: refuse with `403`, which tells a stranger the email is blocked.
- **`last_sign_in_at` column** set in the session start, riding on `user_session.created` like spec 0022's identity refresh. Runner up: compute from `user_sessions`, which loses the time once sessions end.
- **Unproven password note from data, not a flag**: the body gains `password_changed_at`, and the console shows the note when it is before `email_verified_at` or the email is unverified. This covers every normal sign up too, so the note is worded as a fact, not a warning. Runner up: a stored flag, which cannot tell a squatter from a real user either (spec 0022).
- **Search**: a `UserId` matches exactly; otherwise a case insensitive substring of the normalized email, escaped, scanning the project's rows (no trigram index in v1). Runner up: `pg_trgm`, an extension for a scale not yet seen.
- **Sign in methods in `auth.sign_in_methods`**, four booleans, no row meaning all on, read through a 30 second cache dropped on update (spec 0026's pattern). Runner up: keys inside `auth.security_settings.overrides`, which mixes two pages and two events in one row.
- **Method and sign up checks run before the auth limits**, so a closed door never counts against a limit. Runner up: after, which counts attempts that can never succeed.
- **Console routes**: Users is the Auth landing tab, as the design spec lists Users first; Emails moves to `/console/project/auth/emails/`. The user page is a static route with `?user=` (static export has no dynamic segments). Runner up: Users at its own path and Emails kept as landing.
- **`EndUserClaims` in `Orvano.Contracts`**: feature 29 builds `orvano.claims` from it without touching Auth's types; its JSON names match the token's (`sub`, `sid`, `labels`), and feature 29 may add members. Runner up: put labels on `ITenantContext`, which every caller type would then carry.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Change |
|---|---|
| `docs/design/spec.md`, Auth | User labels: the format (AC-4), the `labels` claim and the fresh read (AC-11). Console: users list with search, user page, edits, block, delete, sessions, identities; Sign in methods page with method and sign up switches (spec 0027) |
| Spec 0005, `auth.users` | Adds `blocked_at`, `last_sign_in_at`, the labels check |
| Spec 0006, surfaces | A note that one action may be mapped on two surfaces over one handler (spec 0027) |
| Spec 0016, claims and handed row 28 | Claims are `iss`, `aud`, `sub`, `sid`, `labels`, `iat`, `exp`; the handed row is done (blocked users are refused by ending their sessions) |
| Spec 0017, named exception and handed row 28 | Deleting a user's `email.messages` rows (by `user_id` and address) on `user.deleted` joins AC-16's exception; the handed row is done |
| Spec 0023, handed row 28 | Done: no new operation is `client` or secret, so the browser client needs no change |
| Spec 0018, handed row 28 | Done: email change, password set and clear, blocked refusal, delete clears tokens and the throttle row, the method switch; the unproven password shows from `password_changed_at` |
| Spec 0021, handed row 28 | Done: method switches, blocked refusal, sign in tokens of an old or deleted email removed |
| Spec 0022, handed row 28 and follow up | Done: the console page, identities on the user page, admin removal with the last method guard, blocked refusal. Self service connect and disconnect moves to the auth Deferred list |
| Spec 0025, handed row 28 and follow up | Done: `native_client_ids` on the Sign in methods page |
| Spec 0026, handed row 28 | Done: Users and Sign in methods are `authNav` entries; Emails moves to `/console/project/auth/emails/` |
| Root `AGENTS.md`, named exceptions | Adds `auth.users.last_sign_in_at` at sign in (rides on `user_session.created`) and the `email.messages` delete on `user.deleted` (for `/sync`) |
| Spec 0016, personal data | Deletion is done here; user data export moves to the auth Deferred list |
| `docs/scope/auth.md` | Row 28 done; Deferred gains "Self service provider linking" and "User data export" |

### Projects and files this feature creates or changes

| Place | What |
|---|---|
| `server/src/Modules/Orvano.Modules.Auth/Users/` | `UserLabels` (the format, normalization), `User` (blocked, last sign in, change methods), `UserBodies` (new fields, the update and list requests), `UserEndpoints` (the server twins), `Admin/` (`UserAdmin` shared handlers: list, update, delete, sessions, identities; `UserAdminEndpoints` for `/v1/auth/users`), `UserQueries` (the list SQL) |
| `…/Auth/SignInMethods/` | `SignInMethods` (record and defaults), `SignInMethodsStore`, `SignInMethodsCache`, `SignInMethodsEndpoints`, `SignInGate` (the method and sign up checks used by every flow) |
| `…/Auth/UserSessions/` | `SessionStarter` (blocked check, `last_sign_in_at`, labels into the token), `SessionRefresher` (labels), `AccessTokenIssuer` (the claim), `AccessTokenReader` (tolerates it), `UserSessionLookup` (labels in the token read), `UserTokenIdentifyStage` (`EndUserClaims`), `EndReasons` (`blocked`, `password_set`) |
| Auth flows | `SignUpEndpoint`, `SignInEndpoint`, `PasswordResetEndpoints`, `PasswordlessEndpoints`, `PasswordlessSender`, `PasswordlessSignIn`, `OAuthIdentityStep`, `IdTokenSignIn`: call `SignInGate` |
| `AuthErrors`, `AuthMetrics`, `AuthModule`, `AuthDbContext` | Six codes, two metrics, the mappings, the table, the users columns and index; `InitialAuth` regenerated; `auth.forget_project` deletes `auth.sign_in_methods` |
| `server/src/Orvano.Contracts/` | `EndUserClaims`, `IEndUserClaims` |
| `server/src/Orvano.Wire/Events/` | `UserUpdated`, `UserDeleted`, `UserIdentityRemoved`, `SignInMethodsUpdated` |
| `server/src/Modules/Orvano.Modules.Email/` | A `user.deleted` consumer deleting the user's `email.messages` rows (by `user_id`, or recipient equal to the payload's `email` ignoring case) |
| `console/src/users/`, `console/src/sign-in-methods/`, `console/src/shell/nav.ts`, `src/app/(console)/project/auth/` | The two pages and the user page, their queries and forms; the Emails page moves to `auth/emails/`; tests and fixtures |
| `website/src/content/docs/docs/start/users-and-labels.mdx`, `website/tests/docs.spec.ts` | The docs page, its sample, the sidebar test |
| `contract/`, `sdks/` | Regenerated |
| `deploy/smoke-test.sh` | Reads the sign in methods and lists users |

### Data model

**`auth.users`** (spec 0016, 0018), changes:

| Column | Type | Null | Notes |
|---|---|---|---|
| `labels` | `text[]` | no | Default `'{}'`. New check `ck_users_labels`: at most 20 entries, no `NULL` entry (`array_position(labels, NULL) IS NULL`), and every entry matching AC-4's pattern (checked over `array_to_string(labels, ' ')`, whose split must give the list back); the app keeps them sorted and unique |
| `blocked_at` | `timestamptz` | yes | New. Set when blocked |
| `last_sign_in_at` | `timestamptz` | yes | New. Set by every session start |

The index on `(project_id)` becomes `ix_users_project_created` on `(project_id, created_at DESC, id DESC)` for the list.

**`auth.sign_in_methods`** (new, behind the project wall):

| Column | Type | Null | Notes |
|---|---|---|---|
| `project_id` | `uuid` | no | Primary key |
| `password` | `boolean` | no | |
| `magic_link` | `boolean` | no | |
| `passcode` | `boolean` | no | |
| `sign_up` | `boolean` | no | |
| `updated_at` | `timestamptz` | no | |

**Relationships**: a project has 0 or 1 `sign_in_methods` row (none: all `true`); nothing references it. Deleting a user cascades to `user_sessions`, `email_tokens` and `user_identities` (existing foreign keys); `sign_in_tokens` and `user_sign_in_failures` are keyed by email and deleted by the handler.

**State**: a user is active (`blocked_at` null) or blocked. Active to blocked by `blocked: true` (ends sessions); blocked to active by `blocked: false`. Either to gone by delete.

### Flows

**Update** (`UserAdmin.UpdateAsync`, both surfaces): validate the body's shape (labels through `UserLabels`, email through `UserEmail`). With a `password` string, first read the user without a lock (none: `404`), check the password rules against the email the user will have after the change (`PasswordPolicy`, spec 0026's values) and hash it through `PasswordHashGate` outside any transaction, as spec 0018's change password does. Then the transaction under the wall: hold the project; read the user `FOR UPDATE` (none: `404`); for a password body, the locked row's email is compared with the unlocked read's (not with the body's), and a difference answers `503` `auth.busy` with `Retry-After: 1`; check the cross field rules (AC-5, AC-6); compute the changes against the row; nothing changed: commit, `200`. Email change: the unique check on write (`409`), clear `email_verified_at` unless set in this body, delete the user's email tokens, delete the old email's sign in tokens and throttle row. Password set or clear: store the hash or null, end every session (`password_set` or `password_cleared`); a clear also deletes the email tokens. Block: set `blocked_at`, end every session (`blocked`). Update the row and `updated_at`; write `user.updated` and its audit row; commit through `ChangeCommitter`; `200`.

**Delete**: transaction: hold the project; read the user `FOR UPDATE` (none: `404`); count the user's sessions; delete the email's sign in tokens and throttle row; delete the user (cascade); write `user.deleted`; commit; `204`.

**Session start** (`SessionStarter.StartInAsync`): the user is locked; its first statement checks `blocked_at` and, when set, throws `ApiException(auth.user_blocked)` before any eviction or write, so the caller's transaction rolls back (never a returned `Refused` result; `StartAsync` lets it propagate the same way). The flows that do in memory work before the start (`PasswordlessSignIn`'s `Refuse()`, `limiter.Rejected`) never run it for this refusal. The OAuth code sign in catches the refusal after its rollback, deletes the flow in a statement of its own and rethrows. Otherwise as today, plus `UPDATE auth.users SET last_sign_in_at = $now` and the `labels` claim from the locked row.

**Refresh**: the refresher already reads the user; it signs the new access token with the user's labels.

**User token stage**: `ReadForTokenAsync` also selects `u.labels` (`LEFT JOIN auth.users u ON u.id = s.user_id`); the stage sets `UserCaller` with the labels and `EndUserClaims`.

**Sign in gate** (`SignInGate`): `CheckMethodAsync(project, method)` answers `auth.method_disabled` from the cached settings; `AllowsSignUpAsync(project)` answers the `sign_up` switch. Each flow calls it as AC-13 and AC-14 say: method check after validation and before `AuthLimiter`; sign up check where the flow decides to create a user (password sign up before the limits; the passwordless send treats a closed sign up like `create_user: false`; the passwordless, OAuth and ID token sign ins check at their create step).

### API surface

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/users` (`user.list`) | GET | `search`, `label`, `blocked`, `limit`, `cursor` | page of user | `server`, `auth.read` | `400` |
| `/v1/users` (`user.create`, existing) | POST | `email` (opt), `labels` (opt) | `201` user | `server`, `auth.write` | `400`, `409` `user.email_taken` |
| `/v1/users/{user_id}` (`user.update`) | PATCH | `email`, `email_verified`, `password`, `labels`, `blocked` (all opt) | `200` user | `server`, `auth.write` | `400` (shape, cross field and spec 0026's password refusals), `404` `user.not_found`, `409` `user.email_taken`, `503` `auth.busy` |
| `/v1/users/{user_id}` (`user.delete`) | DELETE | | `204` | `server`, `auth.write` | `404` `user.not_found` |
| `/v1/users/{user_id}/sessions` (`user.list_sessions`) | GET | `limit`, `cursor` | page of session | `server`, `auth.read` | `404` `user.not_found` |
| `/v1/users/{user_id}/sessions` (`user.end_sessions`, existing) | DELETE | | `204` | `server`, `auth.write` | `404` `user.not_found` |
| `/v1/users/{user_id}/sessions/{session_id}` (`user.end_session`) | DELETE | | `204` | `server`, `auth.write` | `404` `user.not_found`, `user_session.not_found` |
| `/v1/users/{user_id}/identities/{identity_id}` (`user.delete_identity`) | DELETE | | `204` | `server`, `auth.write` | `404` `user.identity_not_found`, `409` `user.last_sign_in_method` |
| `/v1/auth/users…` (`auth_user.list`, `get`, `update`, `delete`, `list_sessions`, `end_sessions`, `end_session`, `delete_identity`) | as above | as above | as above | `management`, Viewer reads, Developer changes | as above |
| `/v1/auth/sign_in_methods` (`sign_in_methods.get`) | GET | | `password`, `magic_link`, `passcode`, `sign_up`, `updated_at` | `management`, Viewer | |
| `/v1/auth/sign_in_methods` (`sign_in_methods.update`) | PATCH | the four booleans (opt) | `200` as get | `management`, Developer | `400` |

All are `.RequiresProject()` and support `Idempotency-Key` and `Orvano-Dry-Run` on changes. Sign in and send endpoints gain `auth.method_disabled`, `auth.sign_up_disabled` and `auth.user_blocked` in their `.WithErrors(...)` as they apply; `user.create_session` gains `auth.user_blocked`.

**New errors**: `auth.user_blocked` (`403`, "Account blocked", hint: the app's operator blocked this account; contact them), `auth.method_disabled` (`403`, "Sign in method turned off", hint: turn it on in the console's Sign in methods page), `auth.sign_up_disabled` (`403`, "Sign ups closed", hint: new accounts are closed for this app; a developer can open them on the Sign in methods page), `user_session.not_found` (`404`, "Session not found"), `user.identity_not_found` (`404`, "Identity not found"), `user.last_sign_in_method` (`409`, "Last way to sign in", hint: give the user an email first).

**New events**: `user.updated`, `user.deleted`, `user.identity_removed`, `sign_in_methods.updated` (payloads in AC-3, AC-8, AC-10, AC-12). Session end reasons gain `blocked` and `password_set`.

### Value sourcing

| Action | Value | Source |
|---|---|---|
| List | the project | `Orvano-Project` (spec 0012) |
| List | page order and cursor | `created_at`, `id` columns; spec 0006's `PageRequest` |
| List | identities per user | `auth.user_identities`, one query for the page's users |
| Any user body | `blocked`, `blocked_at` | `auth.users.blocked_at` |
| Any user body | `last_sign_in_at` | `auth.users.last_sign_in_at`, written by `SessionStarter` |
| Any user body | `password_changed_at` | `auth.users.password_changed_at` (spec 0018) |
| Update | new labels | the body, through `UserLabels` (sorted, unique) |
| Update | password rules | spec 0026's effective settings (cache) |
| Update, block | sessions to end | `auth.user_sessions` by `user_id`, locked |
| Update | `changed` list | the fields whose value differs from the locked row |
| Delete | `sessions_ended` | the count of the user's sessions before the delete |
| Delete | `email` in `user.deleted` | the locked user row, for the Email module's cleanup |
| Every change | actor | `ITenantContext.Actor` (the key or the account) |
| Delete | throttle row key | `SignInThrottle.KeyFor(email_normalized)` (spec 0018) |
| Access token | `labels` claim | the user row read at start or refresh |
| Request claims | labels | `auth.users.labels`, read with the session row per request |
| Sign in methods get | each switch | `auth.sign_in_methods` row, else `true` |
| Method refusal | which method | the endpoint (fixed per flow) |
| User page note | "set before verification" | `password_changed_at < email_verified_at`, or a password with `email_verified_at` null |
| Console user page | sign in methods shown | `has_password`, `email` present, `identities` |

### Key invariants

- A label always matches the format; a user has at most 20, sorted and unique (app and `ck_users_labels`).
- A blocked user has no session: the block ends them and `StartInAsync` refuses new ones under the same row lock.
- A user with a password has an email (`ck_users_password_email`, spec 0018).
- A user with no email keeps at least one identity through admin removal (AC-10); a server key can still start sessions for any unblocked user.
- Orvano's permission checks never use the token's `labels` claim; only `EndUserClaims`.
- A turned off method or closed sign up refuses before any count, read or write.

### Security model

- Who may do what: server keys with `auth.read` read users and sessions; with `auth.write` change, block, delete and end sessions. Console viewers read everything on both pages; developers change; admins as developers. No end user endpoint reads or changes another user. Every operation acts inside one project (wall plus `RequiresProject`).
- Personal data: emails are shown only to project members and server keys, never in logs, metrics, events (beyond spec 0016's `user.created`) or audit rows. Delete removes Auth's rows and the user's email log rows at once; events and older email rows without a `user_id` leave with their own trims (30 days).
- Labels are not secret and may appear in events and audit diffs; apps must not put personal data in labels (docs say so).
- A blocked user learns they are blocked only after proving a credential (right password, valid token, provider sign in).
- Setting a password or verifying an email from a key or the console adds no new power: an `auth.write` key could already start a session as any user (`user.create_session`, spec 0016), and developers manage keys. It ends the user's sessions and is audited with the actor. Admin only would be stricter for no real gain.

### Configuration required

None. The settings cache reuses spec 0026's 30 second lifetime.

### Observability

`orvano.auth.user_changes` (counter, tag `change`: `labels`, `email`, `email_verified`, `password`, `blocked`, `unblocked`, `deleted`, `identity_removed`, `sessions_ended`), `orvano.auth.sign_in_refusals` (counter, tag `reason`: `user_blocked`, `method_disabled`, `sign_up_disabled`). `Information` logs name the user ID, the project and the change, never an email.

### Docs site

`/docs/start/users-and-labels/`: managing users from a server key and the console, the label format, the `labels` claim and its lag, blocking, deleting, and the Sign in methods page. Its compiled sample: a TypeScript server client listing users by search, setting `labels: ["pro"]` and blocking one. The Google and Apple, password and passwordless pages point at the Sign in methods page. The sidebar test in `website/tests/docs.spec.ts` gains the page.

### Critical test scenarios

- A server key sets `labels: ["pro"]`; the next request by that user shows `pro` in `EndUserClaims` before any refresh; the refreshed token carries it, verifies **AC-3**, **AC-11**
- `labels: ["Pro"]`, 21 labels, `"a b"` each refused with its code; duplicates collapse and sort, verifies **AC-4**
- Block a signed in user: their next request answers `auth.session_ended`, refresh fails, password sign in with the right password answers `auth.user_blocked` and with a wrong one `401`, a magic link send answers `202` and queues nothing; unblock and sign in works, verifies **AC-7**
- A block and a sign in in parallel leave no live session, verifies **AC-7**
- Delete a user with sessions, an identity, a pending magic link and email rows: all gone, `user.deleted` written, a new sign up with the email makes a new user, verifies **AC-8**
- Change a verified user's email: unverified, old reset link refused; `email: null` with a password refused, verifies **AC-5**
- Admin password set ends sessions with `password_set`; a breached password refused, verifies **AC-6**
- Remove the only identity of a user with no email: `409`, verifies **AC-10**
- Search by ID, by email part with `%` in it, by label, by blocked; cursor walk returns each user once, verifies **AC-1**
- Turn off magic link: send and sign in answer `403` before counting; turn off sign ups: password sign up `403`, OAuth new user `403`, existing users sign in, verifies **AC-13**, **AC-14**
- A viewer `PATCH` answers `403` `auth.role_required`; a key with `auth.read` cannot delete; a console session on `/v1/users` gets `403`, verifies **AC-16**
- Console: search, open a user, edit labels, block with confirm, delete with typed confirm; Sign in methods save and the Google card; viewer read only; axe clean, verifies **AC-17** to **AC-19**

### Handed to later specs

| Feature | What |
|---|---|
| 29. Permission engine | Build `orvano.claims` from `IEndUserClaims` (`ToClaimsJson()`), matching `label:<label>` exactly against `labels`; a request without `EndUserClaims` is a guest, a key or an agent |
| 30 and later modules with user owned rows (database `owner_id`, storage) | Decide what `user.deleted` does to the user's rows (keep with a dangling owner, or delete) |
| Deferred: user data export | A user's data as one download (spec 0016 named deletion and export together; deletion is done here) |
| Deferred: self service provider linking | A signed in user connects a new Google or Apple account and disconnects one, with the last method guard (from specs 0022 and 0027) |
| 65. Delivery log | Keeps deleting a user's rows on `user.deleted` |

## Build plan

1. The thread: users columns and `InitialAuth`, `UserLabels`, `user.update` with `labels`, `user.updated` and its audit row, the `labels` claim at start and refresh, labels in the token read and `EndUserClaims`, then the management twin `auth_user.update` and `auth_user.get` over the shared handler, satisfies **AC-2**, **AC-3**, **AC-4**, **AC-11**
2. List and search on both surfaces, the new body fields, `last_sign_in_at` at session start, `labels` on `user.create`, satisfies **AC-1**, **AC-2**, **AC-4**, **AC-15**
3. Block and every sign in refusal, the session list and ending one or all on both surfaces, satisfies **AC-7**, **AC-9**
4. Email, verified and password edits with their token cleanups and session ends, satisfies **AC-5**, **AC-6**
5. Delete with its cleanups and the Email consumer; identity removal with the guard, satisfies **AC-8**, **AC-10**
6. Sign in methods: table, store, cache, endpoints, `SignInGate` in every flow, satisfies **AC-12**, **AC-13**, **AC-14**
7. Console: `authNav`, the Emails move, the Users page and the user page, Playwright and axe, satisfies **AC-17**, **AC-18**
8. Console: the Sign in methods page with the method switches and the Google and Apple cards, satisfies **AC-19**
9. Close: access marks, leaks and the log capture test, metrics, contract and SDKs, the docs page, the smoke test, amendments, satisfies **AC-16**, **AC-20**, **AC-21**, **AC-22**

## Consequences

**Positive**:
- Developers handle support, abuse and deletion requests from the console or their backend, audited.
- Feature 29 gets a fixed label format and claims that never go stale.
- Every sign in path learns about blocked users and closed methods in one place (`StartInAsync`, `SignInGate`).

**Negative / tradeoffs**:
- Sixteen operations, eight of them twins; the handlers are shared but each twin needs its own contract case.
- An app reading the token's `labels` claim sees a change only after the next refresh (up to 15 minutes); the docs say to read `user.get` when it matters.
- Replacing the label set means two writers at once can lose an update.
- Email search and the label filter scan the project's users (no trigram or GIN index); very large projects will want an index later.
- An admin's `email_verified: true` keeps a password set before it, unlike a user's own proof.
- Emails in older events and email rows without a `user_id` outlive a delete until their trims.

**Neutral**:
- One new table, three new user columns, `InitialAuth` regenerated (recreate dev databases).
- The Emails tab moves to a new address; the landing tab becomes Users.

## Follow-up

- [x] Add "Self service provider linking" and "User data export" to the auth Deferred list (in this feature's close).
- [x] Cross check (another model) applied: per flow rules for blocked users, closed methods and sign ups; dry runs, actors and error order; the old and new address cleanups; delete by address for email rows; the labels check against `NULL`; spec 0023's and spec 0016's handed rows; AC-20 split into three.
- [ ] Revisit an email search index (`pg_trgm`) when a project's user count makes the list slow.
