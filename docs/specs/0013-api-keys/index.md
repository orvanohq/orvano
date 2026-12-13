# 0013. API keys: a secret shown once, sixteen fixed scopes, one scope mark per endpoint and a roll with a grace period

**Date**: 2026-12-02
**Status**: Accepted

> Amended 2026-12-02 by [spec 0014](../0014-audit-log/index.md): the follow up on trimming dead key rows is free to be decided, because each audit row stores the key's name, so the audit log names a key whose row is gone.

> Updated 2026-12-02 to match the build: the key lookup function may be named in `ApiKeys/Identify/` (its one caller) and in `Persistence/` (the migration that creates it and the constant that grants it), like `list_web_origins()` in spec 0012; and the five credential refusal codes live in `Orvano.Infrastructure` as `CredentialErrors`, beside the marks that declare them, while the Projects module registers them.

> Amended 2026-12-05 by [spec 0016](../0016-sessions-tokens/index.md): the handoff and the follow up are done: `UserTokenIdentifyStage` at order 120 takes a bearer that is not `ork_` or `ora_`, and `Orvano-Project` stays required on `client` operations.

> Amended 2026-12-08 by [spec 0030](../0030-permission-engine-rls/index.md): the `admin` scope is read by `ICallerDatabase` through `PermissionScopes.Admin` (`"admin"`); feature 38 adds it to agent tokens. It is not in `ApiScopes.All`, since a key bypasses rules anyway. Handed row 29 is done: an `api_key` caller runs as `prj_<s>_owner` after its scope check.

> Amended 2026-12-08 by [spec 0031](../0031-cli-core/index.md): the handoff row 36 is settled and moved. A CLI in CI uses a CLI login token, never a key. `orvano keys` moves to feature 67.

> Amended 2026-12-08 by [spec 0033](../0033-agent-tokens/index.md): the scope step also runs for an agent token on a `management` endpoint marked `.AllowsAgents(scope)`, and its detail says "this credential" instead of "this key". `CallerScopes` carries `admin` for an agent token that holds it. An agent token's other project in `Orvano-Project` answers `403` `project.mismatch` too.

> Amended 2026-12-10 by [spec 0042](../0042-realtime-connection-events/index.md): handed rows 49 and 50 are done for 49: `api_key.revoked` closes a key's realtime connections, its `expires_at` closes them on time, and a recheck runs every 15 minutes. `ApiKeyIdentifyStage`'s checks move into one method the stage and the socket's `ICredentialCheck` share; behaviour unchanged.

> Amended 2026-12-13 by [spec 0067](../0067-mcp-full-tool-set/index.md): `ApiScopes` gains an 18th scope, `logs.read`, read by `log.list` and `log.explain` for agent tokens; `scopes` holds 1 to 18 values, and no key endpoint requires it yet.

> Amended 2026-12-13 by [spec 0070](../0070-full-cli-command-set/index.md): the handoff row 67 is done. `orvano keys list|get|create|update|roll|revoke` are generated from the contract; `create` and `roll` print the secret once with a warning on stderr, and `roll` asks for confirmation.

## Summary

This spec gives a project server keys: long random secrets (`ork_…`) that a backend sends as a bearer token (a secret in the `Authorization` header) to call Orvano without a person signed in. A key is shown once, stored only as a hash, bound to one project, limited to an explicit list of scopes (named permissions such as `database.read`), and can expire, be revoked, or be rolled (replaced by a new key while the old one keeps working for a grace period). Keys skip permission rules, so the scope list is the only limit on them; that is why every `client` and `server` endpoint must name the one scope it needs, and a test fails the build when one does not. For building, this means one table, one narrow database function, one new pipeline stage, three new steps in the existing `Authorize` stage, seven endpoints and an API keys section on the console Settings page.

## Requirements

**User stories**:
- As a developer, I want to create a key for my backend with only the scopes it needs, so that a leak of that key cannot do more than that backend could.
- As a developer, I want to replace a key without downtime, so that rotating a secret is a routine job and not an outage.
- As an admin, I want to see every key of a project, when it was last used and when it expires, and revoke one at once, so that I can clean up and react to a leak.
- As a backend calling Orvano, I want a refused key to tell me whether it is wrong, revoked, expired or missing a scope, so that I can fix the right thing.
- As a contributor building features 18 to 60, I want one way to say which scope an endpoint needs, so that I never write my own key check.

**Acceptance criteria** (the contract, each one checkable on its own):
- **AC-1**: `POST /v1/api_keys` with `Orvano-Project`, a `name`, `scopes` and an optional `expires_at`, from a developer or admin, answers `201` with `Location: /v1/api_keys/<id>`, the key body and `secret`. The secret matches `^ork_[0-9a-hjkmnp-tv-z]{48}$` and is made from 30 bytes of `RandomNumberGenerator`. The row holds the SHA-256 of the secret's text and its last four characters, never the secret. One `api_key.created` event and one audit row are written in the same transaction.
- **AC-2**: A secret appears only in the answer of the create or roll that made it. With logs at `Debug`, across a create, a roll, a valid call, each kind of refused call and a revoke, no secret and no secret hash appears in a log line, another response body, `core.outbox_events`, `core.events`, `core.audit_events` or `core.idempotency_keys`. A retry of a create or roll with the same `Idempotency-Key` answers `409` `idempotency.response_unavailable` and makes no second key. A dry run of either answers the dry run envelope with `secret: null` and leaves no row.
- **AC-3**: A name that breaks the name rule answers `400` `request.validation_failed` on `name`. `scopes` must hold 1 to 16 values, each from the scope list; an empty list or an unknown value answers `400` on `scopes`, and the `detail` names each unknown value. Repeats are dropped and the list is stored in the order of the scope list. `expires_at` left out or `null` means no expiry; a time that is not later than now, or later than 10 years from now, answers `400` on `expires_at`. One more live key than `Projects:MaxApiKeysPerProject` answers `409` `api_key.limit_reached`; revoked and expired keys do not count.
- **AC-4**: `GET /v1/api_keys` answers a page of the project's live keys, newest first, to any member; with `status=all` it also holds revoked and expired keys. `GET /v1/api_keys/{api_key_id}` answers one key in any state. Each body carries `status`, which is `revoked` when `revoked_at` is set, else `expired` when `expires_at` is not later than now, else `live`. A key of project A asked for with project B in the header answers `404` `api_key.not_found`.
- **AC-5**: `PATCH /v1/api_keys/{api_key_id}` with a new `name`, from a developer or admin, answers `200` with the key and writes one `api_key.renamed` event and audit row with the old and the new name. The same name again answers `200` and writes nothing. `scopes` or `expires_at` in the body is an unknown field and is refused (spec 0006). A key that is not live answers `409` `api_key.not_live`, whether or not the body holds a `name`.
- **AC-6**: `DELETE /v1/api_keys/{api_key_id}`, from a developer or admin, answers `204`, sets `revoked_at` and writes `api_key.revoked` and its audit row. The very next request with that key's secret, in any `orvano` process, is refused. A second revoke answers `204` and writes nothing. The row stays and is listed with `status=all`.
- **AC-7**: `POST /v1/api_keys/{api_key_id}/roll` with an optional `grace_period_seconds` (0 to 604800; default `Projects:ApiKeys:DefaultRollGrace`), from a developer or admin, answers `201` with `Location` of the new key, the new key's body and its `secret`. The new key has the old key's name and scopes, and an expiry as long after now as the old key's was after its creation (none when the old key had none). The old key's `expires_at` becomes the earlier of its own and now plus the grace period, and its `rolled_to_id` names the new key. `api_key.created` and `api_key.rolled` and their audit rows commit together. The old secret works until that time and is then refused as expired. A key rolled before answers `409` `api_key.already_rolled` (checked first, whatever its state); a key that is not live answers `409` `api_key.not_live`. The key being rolled does not count toward the limit, so a project at its limit can still roll; a project over it with that key left out answers `409` `api_key.limit_reached`. Two rolls of one key at once give one `201` and one `409` `api_key.already_rolled`.
- **AC-8**: A request with `Authorization: Bearer <secret>` of a live key runs as that key: the actor has type `api_key`, the key's ID and name; `ITenantContext` holds the key's organization and project; every event and audit row the request writes names the key as actor; and the request counts in the `Api:RateLimits:Server` tier under `api_key:<key ID>`.
- **AC-9**: A key that is not live sets no caller. On an endpoint that is not anonymous, a secret that does not match the format or matches no row answers `401` `api_key.invalid`; a revoked key answers `401` `api_key.revoked`; an expired key answers `401` `api_key.expired`, and its `detail` says when it expired. Each carries `WWW-Authenticate: Bearer error="invalid_token"`, the handler does not run, and the request counts against the anonymous rate limit of its address. On an anonymous endpoint the key is not read at all.
- **AC-10**: After 60 lookups that found no key from one client address (an IPv6 address counted by its `/64`, as the rate limit does) within one minute, a further key from that address is not looked up until the minute ends and answers `429` `api_key.lookups_limited` with `Retry-After`. Only "no such key" counts: a valid, revoked or expired key never counts, and a secret with a wrong format answers `api_key.invalid`, costs no database read and does not count. The `RateLimit-*` headers on that answer keep describing the anonymous tier. When the database cannot be reached during a lookup, the request answers `503` `service.unavailable` with `Retry-After: 5`.
- **AC-11**: A key caller gets `403` `auth.forbidden` from every endpoint that is not anonymous and whose surface is not `client` or `server` (a `management` endpoint, or a `/v1` endpoint with no surface tag), with a `detail` saying a key may call only `client` and `server` endpoints. A console session still gets `403` `auth.forbidden` from every `server` endpoint (spec 0010).
- **AC-12**: On an endpoint marked `.RequiresProject()`, a key caller with no `Orvano-Project` header runs in the key's project. With a header that names the key's project it runs the same way. With a header that names any other project ID it answers `403` `project.mismatch` and the handler does not run. A header that is not a project ID answers `400` `id.invalid` or `id.wrong_type`. A session caller behaves as before (spec 0012).
- **AC-13**: `ApiScopes` in `Orvano.Wire` lists exactly sixteen scopes: `read` and `write` for each of `auth`, `database`, `email`, `functions`, `realtime`, `sites`, `storage` and `webhooks`. (Amended by spec 0026: a 17th, `auth.forward_client_ip`, required by no endpoint and accepted only alone, as a forwarding key; `scopes` then holds 1 to 17 values.) Every `/v1` endpoint tagged `client` or `server` and not marked `.AllowAnonymous()` carries exactly one scope mark, `.RequiresScope(<scope>)` or `.RequiresNoScope()`; an anonymous one carries none (no key is read there). `ScopeCoverageTests` fails the build otherwise, and also when a `POST`, `PATCH` or `DELETE` endpoint carries a `read` scope. A key that does not hold the endpoint's scope answers `403` `auth.scope_required`, the `detail` names the scope, and the handler does not run. `write` does not include `read`. A caller whose actor type is `api_key` and who carries no scope list is refused with `403` `auth.forbidden` on every endpoint that is not anonymous (the check fails closed).
- **AC-14**: `GET /v1/api_key`, tagged `server` and marked `.RequiresNoScope()`, answers the calling key's own body to any live key, with no `secret`. A caller with no credential answers `401` `auth.required`; any other kind of caller answers `403` `auth.forbidden`.
- **AC-15**: A key that passes its lookup (live) sets `last_used_at` to now when it is empty or older than `Projects:ApiKeys:LastUsedInterval`, and otherwise writes nothing. This happens even when a later step refuses the request (a missing scope, a `management` endpoint, `project.mismatch`, the rate limit), because the key was still used. The write changes no other column, writes no event, and never waits on a lock held by another change of that key. When it fails, a warning is logged and the request still runs. A key refused by its lookup (`api_key.invalid`, `api_key.revoked`, `api_key.expired`, `api_key.lookups_limited`) never writes it.
- **AC-16**: The six `/v1/api_keys` operations are tagged `management`, carry `.RequiresProject()` and one role mark: reads `viewer`, changes `developer`. A viewer who sends a change gets `403` `auth.role_required`. `RoleCoverageTests` passes and `RoleMatrixTests` covers each operation. Every `POST`, `PATCH` and `DELETE` honors `Idempotency-Key` and `Orvano-Dry-Run`, and the create and the roll carry `.WithSecretResponse()`.
- **AC-17**: Deleting a project removes its keys in the delete's own transaction, the `project.deleted` audit row counts them, and afterwards a secret of that project answers `401` `api_key.invalid`.
- **AC-18**: `projects.api_keys` sits behind the project wall: with project A set, no statement of the app login sees or changes a key of project B. The one read across projects is the function `projects.find_api_key(bytea)`, which is revoked from `PUBLIC` and named only inside `Modules/Orvano.Modules.Projects/ApiKeys/Identify/`, its one caller, and `Modules/Orvano.Modules.Projects/Persistence/`, which creates and grants it (a source scan test).
- **AC-19**: `/console/project/settings/?project=<id>` gains an "API keys" section between Platforms and Members: a table of the keys, a switch that also shows revoked and expired keys, and, for a developer or admin, create, rename, roll and revoke. The create dialog offers the sixteen scopes grouped by service with "Select all", and an expiry choice with 90 days chosen first and "No expiry" as its own choice. After a create or roll the secret is shown once with a copy button and a warning, is held in the dialog's state only, and cannot be shown again. A viewer sees the table and no controls. Every control works by keyboard and the section passes the axe checks.
- **AC-20**: `contract/` is regenerated: the seven operations, a `bearer` security scheme on every `client` and `server` operation that needs a caller, `x-orvano-scope` on each of them, `Orvano-Project` as an optional header on `server` operations marked `.RequiresProject()`, the scope list as the enum of `scopes` in the create request (the key body's `scopes` stays a plain string array), the key refusal codes declared on every operation that needs a caller, the four events and the new error codes. `contract export --check` passes and each new endpoint has a contract test case.
- **AC-21**: `orvano.api_keys.created`, `orvano.api_keys.revoked`, `orvano.api_keys.rejected` and `orvano.auth.scope_denied` are recorded as *Observability* says.
- **AC-22**: The docs site gains `/docs/start/api-keys/` with one compiled sample; `deploy/smoke-test.sh` creates a key through Caddy, calls `GET /v1/api_key` with it, revokes it and sees `401` `api_key.revoked`; and every change under *Where this spec changes earlier documents* is applied.

## Decision

**Chosen option**: Option 1: an opaque random secret looked up by its hash on every request, a fixed scope list with one mark per endpoint, and a roll that overlaps the old and the new key.

A key is 30 random bytes behind the `ork_` prefix, stored as a SHA-256 hash and found through one narrow database function; a new stage in `Identify` turns it into a caller that carries its project and scopes; the existing `Authorize` stage refuses bad keys, keys on `management` endpoints and missing scopes; and keys are never edited beyond their name.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `optimizing-ef-core-queries` (`dotnet/skills`, `.claude/skills/optimizing-ef-core-queries/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `react-hook-form` (`pproenca/dot-skills`, `.claude/skills/react-hook-form/`) · `zod` (`pproenca/dot-skills`, `.claude/skills/zod/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Chosen with the engineer in the design conversation:

- **Scope shape**: a service plus `read` or `write`. Runner up: one scope per service.
- **Scope list**: all sixteen fixed now, in one shared place. Runner up: each service adds its own when it ships.
- **Full access**: no wildcard. A key stores an explicit list and the console has "Select all"; a scope added later is not given to old keys. Runner up: a stored scope that means everything.
- **Expiry**: optional in the API; the console chooses 90 days first and makes "No expiry" its own choice. Runner up: required, at most one year.
- **Rotation**: a roll action with a grace period of 0 to 7 days, 24 hours by default. Runner up: create a second key and revoke the first by hand.
- **Editing**: the name only. Runner up: scopes may also be removed.
- **First key call**: `GET /v1/api_key`, about the calling key itself. Runner up: test endpoints only.
- **Project header with a key**: optional, and refused when it names another project. Runner up: ignored.
- **Old keys**: the row stays until the project is deleted. Runner up: trim after 90 days.
- **Usage record**: the last used time only, written at most every 5 minutes. Runner up: the time and the client address.
- **Data model**: as shown under *Data model*, with no creator column; the audit log holds who created a key.

Calls made while writing, each with its runner up:

- **Secret format**: `ork_` and 48 characters of lowercase Crockford base32 (the ID alphabet) over 30 random bytes, 240 bits. Only letters and digits, so a double click selects all of it. Runner up: base64url, whose `-` and `_` break selection.
- **No checksum in the secret**: the prefix and fixed length already let a scanner find one, and a public checksum stops no attacker. Runner up: a CRC32 tail, which needs a new package.
- **What is hashed**: the UTF-8 text of the whole secret, with plain SHA-256. A 240 bit random value needs no slow hash and no salt. Runner up: Argon2id, which would cost tens of milliseconds on every request.
- **Finding a key**: one `SECURITY DEFINER` function (a database function that runs with its owner's rights) that takes a hash and returns one row. The project is not known before the lookup, so the project wall cannot be set first. Runner up: the key ID inside the secret, which still needs a read across projects.
- **No cache**: one indexed read per request, so a revoke applies at once in every process. Runner up: an in memory cache with a short life, which lets a revoked key work for that long.
- **Where a bad key is refused**: `Identify` only notes the reason; Auth's `Authorize` answers, after the rate limit has counted the request. Runner up: answer in `Identify`, which the rate limit never sees.
- **Three codes for a bad key**: `api_key.invalid`, `api_key.revoked`, `api_key.expired`. Only someone who holds the secret can learn that it was revoked or expired. Runner up: one code, which sends an operator to the wrong fix.
- **Scope check lives in Auth's `Authorize`**, next to the role check, reading a `CallerScopes` value that the key stage sets. Agent tokens (feature 38) set the same value. Runner up: a second authorize stage in the Projects module.
- **Scope error code**: `auth.scope_required`, beside `auth.role_required`. Runner up: `api_key.scope_required`, which agent tokens could not share.
- **`write` does not include `read`**: each scope stands alone. Runner up: `write` implies `read`, which hides a permission behind another.
- **Other project in the header**: `403` `project.mismatch`, a new code that agent tokens will share. Runner up: `404` `project.not_found`, which is what the stage answers today and reads like a wrong ID.
- **A session and a key on one request**: the session wins and the key is not read. Runner up: refuse the request, a new failure for no gain.
- **Revoke**: `DELETE` on the key, like revoking an invitation, although the row stays. Runner up: `POST …/revoke`.
- **Revoking twice**: `204` and nothing written. Runner up: `409`, which makes a retry look like a failure.
- **A key can be rolled once**: its successor is the key to roll next. Runner up: many successors per key, which makes "which key replaced this one" a list.
- **Events**: `api_key.created`, `api_key.renamed`, `api_key.revoked`, `api_key.rolled`. A roll writes `api_key.created` for the new key too, so a consumer that counts keys sees every one. Nothing is written when a key simply passes its expiry. Runner up: an `api_key.expired` event from a sweep job, a moving part nobody needs yet.
- **Limit**: 100 live keys per project, a setting. Runner up: no limit.
- **Refused lookups**: 60 lookups that find no key, per client address (IPv6 by `/64`) per minute, with the limiter of spec 0010's review moved to `Orvano.Infrastructure` and shared. Revoked and expired keys do not count, so a backend still holding a rolled key cannot lock out its neighbours behind the same address. Its own code, `api_key.lookups_limited`, because spec 0006 says every `rate_limit.exceeded` carries `RateLimit-Remaining: 0`, which this answer cannot promise. Runner up: count every refusal under `rate_limit.exceeded`.
- **A roll at the limit**: the key being rolled does not count, so a full project can still rotate a leaked key. A project holds at most the limit plus the keys inside their grace period. Runner up: count it, which forces a revoke (an outage) before a rotation.
- **No HTTPS guard on key calls**: a backend on the same private network may call `orvano` over plain HTTP, and Caddy already redirects public HTTP. Runner up: refuse plain HTTP outside loopback, which breaks that setup.
- **Scope list in the console**: a constant that mirrors `ApiScopes`, checked against the enum in `contract/openapi.json` by a Playwright test. Runner up: read the contract at run time, a network call for a fixed list.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Now |
|---|---|---|
| Design spec, core platform model | API key: "`ork_…`, scopes, project, expiry" | Adds the sixteen scopes, the roll, and that only the name can change |
| Spec 0005, `projects.api_keys` | `id`, `project_id`, `name`, `secret_hash`, `scopes text[]`, `expires_at?`, `revoked_at?`, `last_used_at?` | `secret_hash` is `bytea`. Adds `secret_hint`, `rolled_to_id`, `created_at`, `updated_at` and the function `projects.find_api_key` |
| Spec 0006, surface table | Who may call `client` and `server` | Unchanged, and every `client` or `server` endpoint carries exactly one scope mark |
| Spec 0006 and 0010, `Identify` | Auth at order 100, Projects at order 200 | The key stage runs at order 150, between them |
| Spec 0007, operations | One security scheme, `session` | Adds `bearer`, `x-orvano-scope`, and an optional `Orvano-Project` on `server` operations |
| Spec 0010, `Authorize` | Steps 1 to 6 | Step 4 answers a noted credential error before `auth.required`; a new step refuses a key outside `client` and `server`; a new last step checks the scope, failing closed |
| Spec 0010, `RejectedCookieLimiter` | A class in the Auth module, keyed by the full address | `RejectionLimiter` in `Orvano.Infrastructure/Api/Access/`, keyed by `CallerKeys.ForAddress` (IPv6 by `/64`), with `SecondsToWindowEnd()`; two keyed singletons, `"cookies"` and `"api_keys"` |
| Spec 0007, contract | One `Project` header parameter, required | Adds `ProjectOptional`, used on `server` operations marked `.RequiresProject()` |
| Spec 0010, AC-11 | The list of anonymous endpoints | Unchanged: this spec adds none |
| Spec 0011, request pipeline | "`client` and `server` endpoints take no role mark" | They take exactly one scope mark instead. The role matrix gains six operations |
| Spec 0012, `ProjectIdentifyStage` | A caller that already names a project and sends another in the header: not found. No header: `project.required` | Another project: `project.mismatch`. No header and a caller that already names a project: found |
| Spec 0012, `SetProject` | "Feature 15 widens it for keys" | Not widened. The key stage passes the project to `TenantContextHolder.Set`, which already takes one |
| Spec 0012, `DeleteAsync` | Step 4 deletes platforms | Step 4 also deletes the project's keys, and the audit row's `before` gains `api_keys: <count>` |
| Spec 0012, Settings page | Four sections | Five: General, Platforms, API keys, Members, Delete project |
| Root `AGENTS.md`, Rules | Role mark rule; named exceptions to the outbox rule | Adds "every `client` and `server` endpoint carries exactly one scope mark" and the exception "the key touch (`last_used_at`)". For `/sync` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Wire/Api/ApiScopes.cs` | The sixteen scope names, `All` in list order, `IsKnown` |
| `server/src/Orvano.Wire/Events/` | `ApiKeyCreated`, `ApiKeyRenamed`, `ApiKeyRevoked`, `ApiKeyRolled` |
| `server/src/Orvano.Infrastructure/Api/Access/ScopeMarks.cs` | `RequiresScopeMetadata`, `NoScopeMetadata`, `.RequiresScope()`, `.RequiresNoScope()`, `CallerScopes`, `ScopeCoverage`, `AccessErrors.ScopeRequired` |
| `server/src/Orvano.Infrastructure/Api/Access/RejectedCredential.cs` | The value a stage in `Identify` leaves for `Authorize` when it refused a credential, and `CredentialErrors`: `api_key.invalid`, `api_key.revoked`, `api_key.expired`, `api_key.lookups_limited` and `project.mismatch`, declared by the marks in this folder |
| `server/src/Orvano.Infrastructure/Api/Access/RejectionLimiter.cs` | Moved from `Orvano.Modules.Auth/Sessions/RejectedCookieLimiter.cs`; keyed by `CallerKeys.ForAddress`; adds `SecondsToWindowEnd()` (whole seconds, at least 1, from the window aligned to `UtcTicks / Window.Ticks`); registered as keyed singletons `"cookies"` and `"api_keys"`. Auth's `IdentifyStage` takes the `"cookies"` one with `[FromKeyedServices]` |
| `server/src/Orvano.Infrastructure/Api/ApiPaths.cs` | `MatchedV1Endpoint(HttpContext)`: the "a real `/v1` endpoint" test of `V1Endpoint.Of`, shared by both modules |
| `server/src/Orvano.Infrastructure/Api/Contract/` | The `bearer` scheme, `x-orvano-scope`, the optional project header parameter |
| `server/src/Modules/Orvano.Modules.Auth/Sessions/AuthStages.cs` | The three `Authorize` changes; `V1Endpoint.Of` calls `ApiPaths.MatchedV1Endpoint` |
| `server/src/Modules/Orvano.Modules.Auth/` | `AuthMetrics.ScopeDenied`; registers `auth.scope_required` |
| `server/src/Modules/Orvano.Modules.Projects/ApiKeys/` | `ApiKey` (the aggregate), `ApiKeySecret`, `ApiKeyStatus`, `ApiKeyBody`, `ApiKeyEndpoints` (the six operations), `CurrentApiKeyEndpoint` |
| `server/src/Modules/Orvano.Modules.Projects/ApiKeys/Identify/` | `ApiKeyIdentifyStage`, `ApiKeyLookup` (the only caller of `projects.find_api_key`), `ApiKeyTouch` |
| `server/src/Modules/Orvano.Modules.Projects/Resolution/ProjectStages.cs` | `ProjectResolution.Mismatch` and the two changed branches |
| `server/src/Modules/Orvano.Modules.Projects/Provisioning/ProjectProvisioner.cs` | `DeleteAsync` deletes and counts the keys |
| `server/src/Modules/Orvano.Modules.Projects/` | `ProjectsOptions`, `ProjectsMetrics`, `ProjectsErrors` (its own key codes, plus aliases of `CredentialErrors` so the module registers them), `ProjectsModule` (stage, events, endpoints), `InitialProjects` regenerated |
| `server/tests/` | The classes in *Critical test scenarios*; probe endpoints under `/v1/test/` for a `server` endpoint with a scope, one with `.RequiresProject()`, and one `client` endpoint |
| `server/tests/Orvano.ArchitectureTests/FindApiKeyAllowListTests.cs` | The source scan of AC-18: only `ApiKeys/Identify/` and `Persistence/` may name `find_api_key` |
| `console/src/project-settings/` | `api-keys-section.tsx`, `api-key-dialog.tsx`, `api-key-secret.tsx`, `roll-key-dialog.tsx`, `api-keys.ts` (types and the scope list) |
| `console/tests/` | Route mocks, Playwright and axe tests for the section; the scope list check |
| `contract/` | Regenerated |
| `deploy/smoke-test.sh` | Create a key, call with it, revoke it, see the refusal |
| `website/src/content/docs/docs/start/api-keys.mdx`, `website/samples/typescript/check-api-key.ts` | The docs page and its sample |

### Data model

Schema `projects` (Projects module, `InitialProjects` regenerated per the one baseline rule, with its hand written SQL carried across):

| Column | Type | Null | Rule |
|---|---|---|---|
| `id` | `uuid` (`key`) | no | Primary key |
| `project_id` | `uuid` | no | FK to `projects.projects`, delete restricted (the project delete removes keys itself, first) |
| `name` | `text` | no | The `DisplayName` rule: 1 to 63 characters after trimming, no control characters. Need not be unique |
| `secret_hash` | `bytea` | no | `SHA256(UTF8(secret))`. Check `octet_length(secret_hash) = 32`. Unique index `ix_api_keys_secret_hash` |
| `secret_hint` | `text` | no | The last four characters of the secret. Check `char_length(secret_hint) = 4` |
| `scopes` | `text[]` | no | Check `cardinality(scopes) >= 1`. Known names, no repeats, in list order (checked by the aggregate) |
| `expires_at` | `timestamptz` | yes | Empty means no expiry |
| `revoked_at` | `timestamptz` | yes | Set once, never cleared |
| `last_used_at` | `timestamptz` | yes | Written only by the touch |
| `rolled_to_id` | `uuid` | yes | FK to `projects.api_keys(id)` `ON DELETE NO ACTION` (checked at the end of the statement, so the project delete's one `DELETE` removes a whole roll chain), written with `migrationBuilder.Sql`. The key that replaced this one |
| `created_at`, `updated_at` | `timestamptz` | no | From `TimeProvider`. The touch does not change `updated_at` |

- Index `ix_api_keys_project_id_id` on `(project_id, id)` for the list.
- Project wall through `EnableProjectWall("projects", "api_keys")`.

One database function, in the `InitialProjects` migration:

```sql
CREATE FUNCTION projects.find_api_key(p_secret_hash bytea)
  RETURNS TABLE (id uuid, project_id uuid, organization_id uuid, name text, scopes text[],
                 expires_at timestamptz, revoked_at timestamptz, last_used_at timestamptz)
  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
  SELECT k.id, k.project_id, p.organization_id, k.name, k.scopes, k.expires_at, k.revoked_at, k.last_used_at
  FROM projects.api_keys k JOIN projects.projects p ON p.id = k.project_id
  WHERE k.secret_hash = p_secret_hash
$$;
REVOKE ALL ON FUNCTION projects.find_api_key(bytea) FROM PUBLIC;
```

- It runs as its owner, the owner login, which owns the table and so passes the project wall, like `projects.list_web_origins()` (spec 0012).
- `AddOrvanoDbContext` for `ProjectsDbContext` lists it under `functions`, so startup grants `EXECUTE` to the app login.
- It returns a row only to a caller that already holds the hash of a real secret, so it tells nothing to anyone else.

**Relationships**: one project has 0 to 100 live keys and any number of revoked or expired ones. A key points to at most one successor.

**State transitions** (derived from two columns and the clock, never stored):

- `live` to `revoked`: a revoke sets `revoked_at`. Final.
- `live` to `expired`: time passes `expires_at`. Final, because nothing ever moves `expires_at` later.
- `expired` to `revoked`: a revoke of an expired key is allowed and sets `revoked_at`.
- A roll keeps the old key `live` until its new `expires_at`, and makes a new `live` key.
- `revoked` wins over `expired` when both hold.

### The scope list

`ApiScopes.All`, in this order. A scope is its exact text; `write` does not include `read`.

| Scope | What a service's key callable endpoints use it for |
|---|---|
| `auth.read` | Read users, their labels and their sessions |
| `auth.write` | Create, change, block and delete users, set labels, end sessions |
| `database.read` | Read rows |
| `database.write` | Insert, change and delete rows, and run server transactions |
| `email.read` | Read the delivery log and topics |
| `email.write` | Send or schedule email, change topic subscriptions |
| `functions.read` | Read functions, runs and logs |
| `functions.write` | Call a function |
| `realtime.read` | Subscribe to channels |
| `realtime.write` | Broadcast and set presence (Amended by [spec 0044](../0044-presence-broadcast/index.md): also needed by an agent token to change room rules) |
| `sites.read` | Read sites and deployments |
| `sites.write` | Deploy and promote |
| `storage.read` | List and download files, make signed links |
| `storage.write` | Upload, replace and delete files |
| `webhooks.read` | Read webhooks and their delivery log |
| `webhooks.write` | Change webhooks, replay a delivery |

- Each service's own spec decides which of its endpoints are `client` or `server` at all, and marks each with one scope from this list. A scope whose service has no key callable endpoint grants nothing.
- No scope reaches a `management` endpoint. Schema changes, project settings, members and keys themselves stay with people in the console, the CLI and MCP.
- A scope name stored on a key that `ApiScopes` no longer knows matches no mark and is shown as is.

### Tokens and formats

- **Secret**: `ork_` followed by 30 bytes from `RandomNumberGenerator` written as 48 characters of lowercase Crockford base32 (alphabet `0123456789abcdefghjkmnpqrstvwxyz`, 5 bits per character, most significant first; 240 bits, no padding). 52 characters in all.
- **Parsing** (`ApiKeySecret.TryParse`): the exact pattern `^ork_[0-9a-hjkmnp-tv-z]{48}$`. No trimming, no case folding, no reading `i`, `l` or `o` as digits.
- **Hash**: `SHA256` over the UTF-8 bytes of the 52 characters.
- **Hint**: the last four characters. The console shows `ork_…<hint>`.
- **Header**: `Authorization: Bearer <secret>`, exactly one header value, the scheme compared ignoring case, one space.

### Request pipeline

**Marks** (in `Orvano.Infrastructure/Api/Access/`):
- `.RequiresScope(string scope)` adds `RequiresScopeMetadata(scope)` and declares `auth.scope_required`. It throws at startup when `ApiScopes.IsKnown(scope)` is false.
- `.RequiresNoScope()` adds `NoScopeMetadata`: any live key may call the endpoint.
- Both marks also declare `api_key.invalid`, `api_key.revoked`, `api_key.expired` and `api_key.lookups_limited`. The contract post pass adds the same four to every other operation that is not anonymous, because a bad key on any of them answers one. `.RequiresProject()` on a `client` or `server` endpoint also declares `project.mismatch`.
- `CallerScopes(IReadOnlySet<string> Scopes)` on `HttpContext.Features` means "this caller is limited to these scopes". A caller without it (a user token, feature 18) is not judged by scopes.
- `RejectedCredential(ErrorDefinition Error, string Detail, IReadOnlyDictionary<string, string>? Headers)` on `HttpContext.Features` means "a credential was sent and refused".
- `ScopeCoverage.Check(sources)` returns one line per `/v1` endpoint tagged `client` or `server` that is not anonymous and carries no scope mark or more than one; that is anonymous and carries a scope mark; or that carries a `read` scope on a method for which `ApiPaths.IsMutating` is true. Today's three `/v1/contract` endpoints are `client` and anonymous, and pass.

**Key identify** (`ApiKeyIdentifyStage`, Projects module, `ApiStage.Identify`, order 150):
1. `ApiPaths.MatchedV1Endpoint(context)` is null: pass.
2. A caller is already set (a session or a test caller): pass. The key is not read.
3. `Authorization` is missing, has more than one value, is not `Bearer` and one token, or the token does not start with `ork_`: pass. Other bearer tokens belong to features 18 and 38.
4. The endpoint is anonymous: pass, with no lookup.
5. `ApiKeySecret.TryParse` fails: set `RejectedCredential(ApiKeyInvalid, …)`, count `invalid`, pass. No lookup, and the limiter neither checks nor counts it.
6. The `"api_keys"` `RejectionLimiter.Allows(clientIp)` is false: set `RejectedCredential(ApiKeyLookupsLimited, "Too many unknown API keys from this address. Wait and try again.", Retry-After: SecondsToWindowEnd())`, count `limited`, pass.
7. `SELECT * FROM projects.find_api_key($1)` on the app login with the hash. A database failure (the same exception set as Auth's `IdentifyStage`) throws `ApiException(PlatformErrors.ServiceUnavailable, "The API key could not be checked.")` with `Retry-After: 5` and logs a warning.
8. No row: `api_key.invalid`, and `RejectionLimiter.Rejected(clientIp)`. `revoked_at` set: `api_key.revoked`. `expires_at` not later than now: `api_key.expired`, with the time in the `detail`. Revoked and expired keys do not touch the limiter. Each sets `RejectedCredential`, counts its reason, and passes.
9. Otherwise: `tenant.Set(new Actor(ActorType.ApiKey, id, name), organizationId, projectId)` and `Features.Set(new CallerScopes(scopes))`.
10. When `last_used_at` is null or older than now minus `Projects:ApiKeys:LastUsedInterval`: the touch (below). A database failure is logged as a warning and swallowed.

**The touch** (`ApiKeyTouch`): one short transaction on the app login: `SELECT set_config('orvano.project_id', $1, true)`, then `UPDATE projects.api_keys SET last_used_at = $2 WHERE id = (SELECT id FROM projects.api_keys WHERE id = $3 AND (last_used_at IS NULL OR last_used_at < $4) FOR UPDATE SKIP LOCKED)`. A row held by a rename, revoke or roll, or by another touch at the same moment, is skipped rather than waited on. No event, no audit row. It runs before `Authorize`, so a live key refused later (scope, surface, project, rate limit) is still recorded as used.

**Authorize** (Auth's `AuthorizeStage`, spec 0010 and 0011). The existing steps stay in order; three things change:
- Step 4 ("no caller set"): when the request carries a `RejectedCredential`, answer its error with its `Detail` and `Headers`, plus `WWW-Authenticate: Bearer error="invalid_token"` when its status is `401`. Otherwise `401` `auth.required` as today.
- New, right after step 4: the actor's type is `api_key` and the endpoint's surface is neither `client` nor `server` (a `management` endpoint, or a `/v1` endpoint with no surface tag): `403` `auth.forbidden`, detail "An API key may call only client and server endpoints. Management calls need a console session."
- New, right after that: the actor's type is `api_key` and the request carries no `CallerScopes`: `403` `auth.forbidden` and an `Error` log (a bug in the key stage; the scope check never fails open).
- New, last: the endpoint's surface is `client` or `server` and the request carries `CallerScopes`:
  - `RequiresScopeMetadata(scope)` and the scope is not held: `403` `auth.scope_required`, detail "This call needs the scope `<scope>`, and this key does not hold it.", count `orvano.auth.scope_denied`, log `Information` with the path and the scope.
  - `NoScopeMetadata`: pass.
  - Neither: `403` `auth.forbidden` and an `Error` log naming the route (a build that passes `ScopeCoverageTests` never reaches this).

Anonymous endpoints pass at step 3, before all three new steps, as today.

**Project resolution** (`ProjectIdentifyStage`, spec 0012), two branches change:
- No header and `tenant.ProjectId` is already set: `ProjectResolution.Found(tenant.ProjectId)`. With no project set it is still `Missing`.
- A well formed header and `tenant.ProjectId` is already set to another project: `ProjectResolution.Mismatch(projectId)`. `ProjectAuthorizeStage` answers it with `403` `project.mismatch`, detail "This credential belongs to another project than the one in the `Orvano-Project` header."

**Rate limit**: unchanged. A key caller is already counted as `api_key:<id>` in the `Server` tier (spec 0006); a refused key has no caller and counts as anonymous by address.

### Flows

Every change reads `TimeProvider` once and uses that time for the rows, the events and the audit rows. Every flow runs in one `ProjectsDbContext` transaction with the project from `ITenantContext.ProjectId`, so the wall applies to its reads too.

**Create** (`api_key.create`, developer):
1. `SELECT 1 FROM projects.projects WHERE id = $1 FOR NO KEY UPDATE`. No row: `404` `project.not_found`. This makes creates and rolls of one project take turns, so the limit holds.
2. Count the project's live keys (`revoked_at IS NULL AND (expires_at IS NULL OR expires_at > now)`). At `Projects:MaxApiKeysPerProject`: `409` `api_key.limit_reached`.
3. `ApiKeySecret.Generate()`, then `ApiKey.Create(projectId, name, scopes, expiresAt, secret, now)`, which applies AC-3 and returns the field errors.
4. Insert. Write `api_key.created` and the audit row.
5. Build the body from the aggregate, with `secret` set to the secret's text, or `null` when `IDryRunContext.Active`. Commit through the committer. Answer `201`.

**List and get** (`api_key.list`, `api_key.get`, viewer): `status` is `live` (the default) or `all`; any other value answers `400` `request.validation_failed` on `status`. The list orders by `id DESC` and pages on `id`; the cursor's fingerprint includes `status`. `status` in each body is worked out from the request's one `now`.

**Rename** (`api_key.update`, developer): `name` is `Optional<string>`. `null`: `400` with the field code `invalid_type` (spec 0006). Otherwise load the key with `FOR NO KEY UPDATE` (missing: `404` `api_key.not_found`); not live: `409` `api_key.not_live`, also when `name` is left out; `name` left out, or unchanged after trimming: `200`, write nothing; else save, write `api_key.renamed` and the audit row.

**Revoke** (`api_key.revoke`, developer): load with `FOR NO KEY UPDATE` (missing: `404`). `revoked_at` already set: `204`, write nothing. Else set `revoked_at` and `updated_at`, write `api_key.revoked` and the audit row, answer `204`.

**Roll** (`api_key.roll`, developer):
1. Lock the project row as in create, then load the key with `FOR NO KEY UPDATE` (missing: `404`).
2. `rolled_to_id` set: `409` `api_key.already_rolled` (checked first, so the loser of two rolls at once always gets this code). Not live: `409` `api_key.not_live`. The live count without this key at the limit: `409` `api_key.limit_reached`.
3. The grace period is the body's `grace_period_seconds`, or `Projects:ApiKeys:DefaultRollGrace` when it is left out.
4. The new key: `ApiKey.Create` with the old key's name and scopes, a new secret, and `expires_at` of `null` when the old key had none, else `now + (old.expires_at - old.created_at)`. Insert it first.
5. The old key: `expires_at = min(old.expires_at, now + grace)` (just `now + grace` when it had none), `rolled_to_id = <new id>`, `updated_at = now`.
6. Write `api_key.created` (with `rolled_from_id`) and `api_key.rolled`, each with its audit row. Build the new key's body with its `secret` as in create. Commit. Answer `201`.

**The calling key** (`api_key.get_current`): no caller is refused by `Authorize` with `401` `auth.required`. A caller whose actor type is not `api_key` (a user token later; a session is already refused on `server`): `403` `auth.forbidden`, detail "Only an API key may call this.". Else load the row by the actor's ID and answer its body.

**A row deleted under a change**: a `DbUpdateConcurrencyException` (the project was deleted meanwhile) maps to `404` `api_key.not_found`.

**Project delete** (`ProjectProvisioner.DeleteAsync`, spec 0012): step 3 also counts the project's keys; step 4 also runs `DELETE FROM projects.api_keys WHERE project_id = $1`.

### Console

The section follows the Platforms section: TanStack Query for data, react-hook-form and zod for forms, shadcn/ui parts, tokens only. Every call passes `{ project: id }`.

- **Table**: Name; Key, shown as `ork_…<hint>` in `mono-small`; Scopes, the first two as badges and "+n" that opens the full list; Created; Last used, "Never" when empty; Expires, a date or "Never". A key that is not live shows a "Revoked" or "Expired" badge and has no actions. A rolled key that is still live shows "Replaced, works until <date>". Under the table: "Last used is updated at most every 5 minutes."
- **Loading**: 50 per page with "Load more". Query key `["api-keys", projectId, status]`. The switch "Show revoked and expired" sets `status=all`.
- **Empty**: "No API keys yet. Create one for your backend. Never put a server key in an app or a web page." Loading: skeleton rows. Error: the shared error block with "Try again".
- **Create dialog** (developer and up): `name`; the sixteen scopes as checkboxes grouped by service, `read` and `write` side by side, with "Select all" and "Clear"; expiry as a radio group: 30 days, 90 days (chosen first), 1 year, a custom date, No expiry. The form sends `expires_at` as now plus the chosen days, worked out in the browser when it submits; a custom date sends the end of that day (23:59:59.999) in the browser's time zone, as UTC; No expiry sends `null`. zod mirrors the server's rules; field errors show on the field, `api_key.limit_reached` in the dialog's alert.
- **Secret view**: on `201` the same dialog shows the secret in a read only `mono` field with "Copy", the line "This is the only time this key is shown. Store it somewhere safe.", and "Done". Escape and a click outside do nothing while it is open; only "Done" closes it. The secret lives in the dialog's state only: the mutation uses `gcTime: 0`, and nothing writes it to the query cache or to browser storage.
- **Roll dialog**: says what a roll does and offers the grace period: Now, 1 hour, 24 hours (chosen first), 7 days, sent as `grace_period_seconds` (0, 3600, 86400, 604800). On `201` it shows the same secret view. `api_key.already_rolled` and `api_key.not_live` show in the dialog's alert.
- **Rename**: a small dialog with the name. **Revoke**: a confirm dialog that names the key and says calls with it will fail at once.
- Every change invalidates `["api-keys", projectId]`.
- A viewer sees the table and the switch, and no buttons.
- Dates use the formatter the Members table uses.

### API surface

All under `/v1`. The six `/api_keys` operations are tagged `management`, carry `.RequiresProject()`, need `Orvano-Csrf` on changes (spec 0010) and accept `Idempotency-Key` and `Orvano-Dry-Run`.

| Endpoint (operation) | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/api_keys` (`api_key.create`) | POST | `name: string` (req), `scopes: string[]` (req), `expires_at: timestamp` (opt) | `201`, `Location`, key body with `secret` | developer | `400` `request.validation_failed`, `409` `api_key.limit_reached` |
| `/api_keys` (`api_key.list`) | GET | `status` (`live` or `all`), `limit`, `cursor` | `200`, page of key bodies, newest first | viewer | `400` `page.invalid_cursor`, `400` on `status` |
| `/api_keys/{api_key_id}` (`api_key.get`) | GET | `api_key_id` | `200`, key body | viewer | `404` `api_key.not_found`, `400` `id.invalid`, `id.wrong_type` |
| `/api_keys/{api_key_id}` (`api_key.update`) | PATCH | `name: Optional<string>` | `200`, key body | developer | `404`, `409` `api_key.not_live`, `400` |
| `/api_keys/{api_key_id}` (`api_key.revoke`) | DELETE | `api_key_id` | `204` | developer | `404` `api_key.not_found` |
| `/api_keys/{api_key_id}/roll` (`api_key.roll`) | POST | `grace_period_seconds: integer` (opt, 0 to 604800) | `201`, `Location`, the new key's body with `secret` | developer | `404`, `409` `api_key.not_live`, `409` `api_key.already_rolled`, `409` `api_key.limit_reached` |
| `/api_key` (`api_key.get_current`) | GET | none; `Orvano-Project` optional | `200`, key body | `server`, any live key, `.RequiresNoScope()`, `.RequiresProject()` | `401` `api_key.invalid`, `api_key.revoked`, `api_key.expired`; `403` `project.mismatch`, `auth.forbidden` |

Every `/api_keys` operation can also answer `400` `project.required`, `400` `id.invalid` or `id.wrong_type` for the header, `404` `project.not_found`, `401` `auth.required`, and `403` `auth.role_required`, `auth.csrf_failed` or `auth.forbidden`.

**Key body**: `id`, `project_id`, `name`, `scopes`, `secret_hint`, `status`, `expires_at`, `revoked_at`, `last_used_at`, `rolled_to_id`, `created_at`, `updated_at`. The create and the roll answer the same body plus `secret` (`null` in a dry run). No body ever holds the hash.

**Errors** (new, each with a docs link to `/docs/start/api-keys/`). `api_key.not_found`, `api_key.limit_reached`, `api_key.not_live` and `api_key.already_rolled` are in `ProjectsErrors`. `api_key.invalid`, `api_key.revoked`, `api_key.expired`, `api_key.lookups_limited` and `project.mismatch` are `CredentialErrors` in `Orvano.Infrastructure/Api/Access/`, because the scope marks and `.RequiresProject()` there declare them and the contract post pass adds them; `ProjectsErrors` aliases them and the Projects module registers them. `auth.scope_required` is noted below:

| Code | Status | Title | Hint |
|---|---|---|---|
| `api_key.not_found` | 404 | API key not found | List the project's keys to find the right ID. A key ID starts with `key_`, never `ork_` |
| `api_key.limit_reached` | 409 | Too many API keys | Revoke a key you no longer use. A project holds at most <n> live keys |
| `api_key.not_live` | 409 | This key is revoked or expired | Create a new key instead |
| `api_key.already_rolled` | 409 | This key was already rolled | Roll the key that replaced it; `rolled_to_id` names it |
| `api_key.invalid` | 401 | API key not valid | Check that the whole key was copied and that it belongs to this server. Create a new key if it is lost |
| `api_key.revoked` | 401 | API key revoked | Someone revoked this key. Create a new one in the project's settings |
| `api_key.expired` | 401 | API key expired | Create a new key, or roll keys before they expire |
| `api_key.lookups_limited` | 429 | Too many unknown keys | This address sent many keys that do not exist. Fix the key your code sends, then wait `Retry-After` seconds |
| `project.mismatch` | 403 | Wrong project for this credential | Remove the `Orvano-Project` header, or use a key of that project |
| `auth.scope_required` (in `AccessErrors`, registered by Auth) | 403 | This key lacks a scope | Create a key that holds the scope named in `detail`. Scopes cannot be added to a key |

### Events

Payload types in `Orvano.Wire/Events/`, registered with `AddEvents` by the Projects module. Each event also writes an audit row with the same string as its action. No payload and no audit row holds a secret or a hash.

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `api_key.created` | `api_key.create`, `api_key.roll` | `api_key_id`, `project_id`, `name`, `scopes`, `expires_at`, `rolled_from_id` (null for a create) | `api_key`; `after` `{name, scopes, expires_at, secret_hint}` |
| `api_key.renamed` | `api_key.update` | `api_key_id`, `project_id`, `name`, `previous_name` | `api_key`; `before` `{name}`, `after` `{name}` |
| `api_key.revoked` | `api_key.revoke` | `api_key_id`, `project_id`, `name` | `api_key`; `before` `{revoked_at: null}`, `after` `{revoked_at}` |
| `api_key.rolled` | `api_key.roll` | `api_key_id` (the old key), `project_id`, `rolled_to_id`, `expires_at` (the old key's new one) | `api_key`; `before` `{expires_at}`, `after` `{expires_at, rolled_to_id}` |

Every row carries the organization and the project. The actor is the session's account. Deleting a project writes `project.deleted` only, with the key count in its audit row.

### Value sourcing

| Action | Value produced or shown | Source |
|---|---|---|
| `api_key.create`, `api_key.roll` | `id` | `ApiKeyId.New()` |
| `api_key.create`, `api_key.roll` | `secret` | `ApiKeySecret.Generate()`: 30 bytes of `RandomNumberGenerator` |
| `api_key.create`, `api_key.roll` | `secret_hash`, `secret_hint` | `SHA256(UTF8(secret))`; the secret's last four characters |
| `api_key.create` | `name`, `scopes`, `expires_at` | The body, through `ApiKey.Create` (trimmed name; scopes without repeats in `ApiScopes.All` order) |
| `api_key.roll` | The new key's `name` and `scopes` | The old key's row |
| `api_key.roll` | The new key's `expires_at` | `null` when the old key's is `null`, else `now + (old.expires_at - old.created_at)`, both read before the old row changes |
| `api_key.roll` | The grace period | The body's `grace_period_seconds`, else `Projects:ApiKeys:DefaultRollGrace` |
| `api_key.roll` | The old key's `expires_at` | The earlier of its stored value and `now + grace` |
| Every change | `created_at`, `updated_at`, `revoked_at`, `occurred_at` | One `TimeProvider.GetUtcNow()` per change |
| Every change | The actor of the event and audit row | `ITenantContext.Actor`, the session's account |
| Every `/api_keys` call | `project_id` | `ITenantContext.ProjectId`, set by `ProjectIdentifyStage` from `Orvano-Project` |
| `api_key.create`, `api_key.roll` | `Location` | `/v1/api_keys/<the new key's id>` |
| `api_key.create`, `api_key.roll` | The limit and the live count | `Projects:MaxApiKeysPerProject`; the count in step 2 under the project lock |
| `api_key.list`, `api_key.get` | `status` | `revoked_at`, `expires_at` and the request's `now` |
| `api_key.list` | Order and cursor | `id DESC`; the cursor holds the last `id` and the `status` filter |
| `api_key.renamed` | `previous_name` | The loaded row, before the change |
| Key identify | The secret | The one `Authorization` header value after `Bearer ` |
| Key identify | The key's row | `projects.find_api_key(SHA256(UTF8(secret)))` |
| Key identify | Actor ID and name, organization, project, scopes | That row: `id`, `name`, `organization_id` (joined from `projects.projects`), `project_id`, `scopes` |
| Key identify | Whether it is expired | `expires_at <= now`, with `now` from `TimeProvider` |
| Key identify | The client address for the limiter | `TenantContextHolder.ClientIp` (spec 0006) |
| Key identify, limited | `Retry-After` | `RejectionLimiter.SecondsToWindowEnd()` |
| Key identify, limiter | The address key | `CallerKeys.ForAddress(clientIp)` (IPv6 by `/64`) |
| Contract, `Orvano-Project` | Required or optional | `Project` for `management` and `client` operations marked `.RequiresProject()`; `ProjectOptional` for `server` ones |
| The touch | When to write | `last_used_at` from the lookup row and `Projects:ApiKeys:LastUsedInterval` |
| `api_key.expired` answer | "expired at" in the `detail` | The row's `expires_at` |
| `auth.scope_required` answer | The scope in the `detail` | The endpoint's `RequiresScopeMetadata` |
| `project.mismatch` | The two projects | `tenant.ProjectId` from the key and the parsed header |
| `api_key.get_current` | Which key | `ITenantContext.Actor.Id` |
| Rate limit | Caller key and tier | `api_key:<id>` and `Api:RateLimits:Server` (spec 0006) |
| Contract | `x-orvano-scope` | The endpoint's scope mark: the scope name, or `none` |
| Contract | The `scopes` enum (create request only) | `ApiScopes.All` |
| Console, scope checkboxes | The sixteen names and their groups | The constant in `console/src/project-settings/api-keys.ts`, checked against the `scopes` enum in `contract/openapi.json` |
| Console, create | `expires_at` | The browser's clock plus the chosen days, or the end of the chosen local day |
| Console, table | Key column | `ork_…` plus `secret_hint` |
| Console, role aware controls | The caller's role | `useRole()` from the session (spec 0011) |
| Console, "Replaced, works until" | The date | The row's `expires_at` when `rolled_to_id` is set and `status` is `live` |
| `project.deleted` audit row | `api_keys` count | The count in step 3 of the delete |

### Key invariants

- A secret is never stored, logged, written to an event, an audit row or an idempotency row. It leaves the server once, in the answer that made it.
- A key belongs to exactly one project and never moves. Its scopes and its hash never change, and its `expires_at` only ever moves earlier.
- `revoked_at` is set at most once. A revoked or expired key never becomes live again.
- A create never takes a project past the limit, and a roll never adds more than the one key it replaces; creates and rolls of one project take turns under the project row lock.
- A key has at most one successor, and the successor is made in the same transaction that shortens the old key's life.
- A key is checked against the database on every request. Nothing caches a key, so a revoke applies to the next request everywhere.
- A key caller never reaches a `management` endpoint, and so can never create, roll or revoke a key, change a member or delete a project.
- Every `client` and `server` endpoint carries exactly one scope mark, and a caller with `CallerScopes` passes only when the mark allows it.
- A caller is set once per request. When a session set it, a key on the same request is not read.
- An anonymous endpoint never reads a key, so the contract and setup status keep answering whatever the header holds.
- Only `ApiKeys/Identify/` calls `projects.find_api_key`; only it and `Persistence/` (the migration and the grant) name it.
- Lock order is always project row first, key row second, which is also the project delete's order.

### Security model

- **Who may do what**: any member of the organization reads a project's keys (never a secret). A developer or admin creates, renames, rolls and revokes. Roles are organization wide (spec 0011).
- **What a key may do**: call `client` and `server` endpoints of its one project, each only when the key holds the endpoint's scope. Permission rules do not apply to a key (design spec; feature 29 builds that), so the scope list is the whole limit. That is why scopes cannot be added after creation and why the build fails on an endpoint without a mark.
- **Tenancy**: key rows sit behind the project wall. The lookup function is the one read across projects; it needs the hash of a real secret to return anything, is revoked from `PUBLIC`, and a scan test keeps its name inside two folders: the one that calls it and the one that creates and grants it.
- **The secret**: 240 random bits, so guessing is not a threat and a plain SHA-256 is enough; the lookup is an index read on the hash, which an attacker cannot steer toward a prefix, so its timing tells nothing. A leaked database dump does not let anyone call the API.
- **Guessing and load**: a refused key counts against the address's anonymous rate limit, and 60 lookups a minute per address (IPv6 by `/64`) that find no key cap the database reads that garbage keys can cause. Revoked and expired keys are left out of that count: sending one needs a real secret, so it is not guessing, and counting it would let one stale backend lock out its neighbours during a roll.
- **Fails closed**: a key caller with no scope list, or on an endpoint with no surface tag, is refused. A key is never judged by "no check applies".
- **Browsers**: a key is a bearer header, never a cookie, so CSRF does not apply to it. `server` endpoints carry no CORS mark (spec 0012), so a page on another site cannot read their answers. The docs and the console's empty state say a server key never belongs in an app or a page.
- **Plain HTTP**: not refused (see *Decision*). The docs say to call the public HTTPS address from anywhere but a private network.
- **Audit**: every create, rename, revoke and roll writes an audit row with the acting account; every change a key makes later names the key as actor. Refused calls are counted and not audited.
- **Compliance scope**: none. A key row holds no personal data.

### Configuration required

No new environment variable and no change to `deploy/.env.example` or the AppHost. `ProjectsOptions` (section `Projects`) gains, validated at startup:

- `Projects:MaxApiKeysPerProject`: default `100`, 1 to 1000.
- `Projects:ApiKeys:LastUsedInterval`: default `00:05:00`, 1 minute to 1 day.
- `Projects:ApiKeys:DefaultRollGrace`: default `1.00:00:00`, 0 to 7 days.

The largest grace period (7 days) and the refused lookup limit (60 per minute per address) are constants.

### Observability

- `ProjectsMetrics`: `orvano.api_keys.created` (counter, tagged `rolled`: `true` or `false`), `orvano.api_keys.revoked` (counter), `orvano.api_keys.rejected` (counter, tagged `reason`: `invalid`, `revoked`, `expired`, `limited`).
- `AuthMetrics`: `orvano.auth.scope_denied` (counter, tagged `scope`).
- Logs at `Information`: key created, renamed, revoked, rolled (the key ID and project ID only), and a scope refusal (path and scope). A warning when a lookup or a touch fails. No log line holds a secret, a hash or an `Authorization` value.

### Docs site

`/docs/start/api-keys/`: what a server key is and that it skips permission rules; where it may live (a backend, never an app or a page); the scope table; expiry; rolling with a grace period; revoking; the refusal codes and what to do for each; that a lost secret cannot be shown again; and that a retried create answers `409` and may leave a key to revoke. One compiled sample through `<Sample>`: `check-api-key.ts` (reads the key from `ORVANO_API_KEY`, calls `GET /v1/api_key`, prints the scopes and the expiry).

### Critical test scenarios

- Happy path (`ApiKeyEndpointsTests`): create, list, get, rename, revoke, each with its rows, event and audit row; the secret's pattern; the stored hash equals `SHA256` of the answered secret; the hint, verifies **AC-1**, **AC-4**, **AC-5**, **AC-6**
- Shown once (`ApiKeyLeakTests`, logs at `Debug`): a create, a roll, a valid call, each refusal and a revoke leave no secret and no hash in logs, other bodies, `core.outbox_events`, `core.events`, `core.audit_events` or `core.idempotency_keys`; the same `Idempotency-Key` twice gives `409` and one key; a dry run answers `secret: null` and leaves no row, verifies **AC-2**
- Validation and limit (`ApiKeyEndpointsTests`): each name error; no scopes, an unknown scope named in `detail`, repeats stored once in list order; `expires_at` in the past and equal to now; the limit with two creates at once; revoked and expired keys not counted, verifies **AC-3**
- States (`ApiKeyEndpointsTests`, `ManualClock`): `status` before and after the clock passes `expires_at`; revoked wins; `status=all`; a key of project A under project B's header; rename of a key that is not live; `scopes` in a `PATCH` body refused; a second revoke writes nothing, verifies **AC-4**, **AC-5**, **AC-6**
- Roll (`ApiKeyRollTests`): the new key's name, scopes and expiry length; the old key works inside the grace period and answers `api_key.expired` after it; grace `0` ends it at once; an old key whose own expiry is sooner keeps it; a key with no expiry rolls to one with none; already rolled, not live and at the limit; two rolls at once; both events, verifies **AC-7**
- Sign in by key (`ApiKeyIdentifyTests`, on probe endpoints): a live key sets the actor, organization and project; an event the probe writes names the key; the rate limit headers show the `Server` tier; a walled read sees only the key's project, verifies **AC-8**
- Refusals (`ApiKeyIdentifyTests`): a wrong format, an unknown secret, a revoked key and an expired key, each with its code, the `WWW-Authenticate` header and no handler run; a revoke seen by the very next request; an anonymous endpoint ignores a bad key and reads nothing; `Bearer` in another case; two `Authorization` values; a session and a key together, verifies **AC-9**
- Limiter and outage (`ApiKeyIdentifyTests`): the 61st unknown key from one address answers `429` `api_key.lookups_limited` with `Retry-After` and no database read; two addresses in one IPv6 `/64` share a count; a wrong format still answers `api_key.invalid` while limited and never counts; revoked and expired keys never count; a valid key never counts; the next minute is clean; Postgres down during the lookup answers `503`; the cookie limiter still works after the move, verifies **AC-10**
- Surfaces (`ApiKeyAccessTests`): a key on each kind of `management` endpoint (role marked, session only) and on a `/v1` probe with no surface tag gets `403` `auth.forbidden`; a key actor set by a test stage with no `CallerScopes` is refused; a session on the `server` probe gets `403`, verifies **AC-11**, **AC-13**
- Project binding (`ApiKeyAccessTests`, `ProjectResolutionTests`): no header, the same project, another project, a malformed header; the session cases of spec 0012 unchanged, verifies **AC-12**
- Scopes (`ScopeTests`, `ScopeCoverageTests`): a key with and without the probe's scope; `write` without `read` is refused on a `read` probe; the real endpoint list (including the anonymous `/v1/contract` endpoints) passes the coverage check; a probe with no mark, with two marks, with a `read` scope on a `POST`, and an anonymous probe with a scope mark each fail it; `.RequiresScope("nope.read")` throws at startup; `ApiScopes.All` is the sixteen names in order, verifies **AC-13**
- The calling key (`ApiKeyEndpointsTests`): `GET /v1/api_key` with a live key; with a session; the body holds no `secret`, verifies **AC-14**
- Last used (`ApiKeyIdentifyTests`, `ManualClock`): the first call writes it; a call four minutes later does not; one six minutes later does; a call refused for a missing scope still writes it; `updated_at` and the outbox are unchanged; a touch while a rename holds the row skips without waiting; a touch that fails logs a warning and the call still answers `200`; a revoked, expired or unknown key writes nothing, verifies **AC-15**
- Roll edges (`ApiKeyRollTests`): a roll at the limit succeeds; `expires_at` more than 10 years ahead is refused on create, verifies **AC-3**, **AC-7**
- Roles and conventions (`RoleMatrixTests`, `RoleCoverageTests`, `ApiKeyEndpointsTests`): each operation by each role; idempotent and dry run cases for rename and revoke, verifies **AC-16**
- Project delete (`ProjectDeleteTests`): keys gone, the count in the audit row, the old secret answers `api_key.invalid`, verifies **AC-17**
- Isolation (`ProjectWallTests`, `FindApiKeyAllowListTests`): with project A set, a raw `SELECT`, `UPDATE` and `DELETE` on project B's key touch nothing; the function is not callable by `PUBLIC`; the source scan, verifies **AC-18**
- Console (Playwright and axe, with route mocks): the section in its four states and both roles; create with "Select all", each expiry choice and the value sent; the secret view cannot be closed except by "Done" and is gone after; roll with each grace choice; rename; revoke; the switch; the scope list equals the contract's enum, verifies **AC-19**
- Contract (`ContractCaseTests`, `contract export --check`): a case per endpoint, the `bearer` scheme, `x-orvano-scope`, the optional header, verifies **AC-20**
- Metrics (`MeterListener`), the docs build with its sample, the smoke test, verifies **AC-21**, **AC-22**

### Handed to later specs

| Feature | What it must settle, and what this spec already fixed for it |
|---|---|
| 16. Audit log | Reads the actions `api_key.*` and the target `api_key`. Key rows are kept, so a `key_` actor always has a name to show |
| 18. Sessions & tokens | Its own bearer branch in `Identify` for tokens that do not start with `ork_` or `ora_`. A user caller sets no `CallerScopes`. Each of its `client` endpoints carries one scope mark. It decides whether `Orvano-Project` stays required in the contract for `client` operations, now that a key may leave it out |
| 28 and every service feature | Marks each `client` and `server` endpoint with one scope from `ApiScopes`. A new scope name is a change to this spec |
| 29. Permission engine & RLS | A caller whose actor type is `api_key` runs under the project's owner role and skips permission rules. The scope check has already happened |
| 67. Full CLI command set (was 36, moved by spec 0031) | `orvano keys` over these endpoints. Which credential a CLI in CI uses was settled by spec 0031: a CLI login token, never a key |
| 38. Agent tokens | Its `ora_` branch sets `CallerScopes` and uses `RejectedCredential`, `RejectionLimiter` and `project.mismatch`. Agents may call `management` endpoints, so the "key on management" step tests the actor type, not `CallerScopes`. It decides how the `admin` scope fits the list |
| Functions | The short lived server key a function run gets. It may need keys made by `system`, which this spec does not build |
| MCP and the approval queue | "Rotate keys" maps to `api_key.roll` |
| 49 and 50. Realtime | A WebSocket opened with a key outlives the request that checked it. Realtime must drop or check again a key's connections when `api_key.revoked` arrives and when the key's `expires_at` passes, or "refused on the next request" does not hold there |
| Operations | Alerts on `orvano.api_keys.rejected` |

## Build plan

Tracer Bullet: step 1 runs one thin thread from the console's create dialog through a real key call to a walled row; each later step thickens one strand.

1. The thread: `ApiScopes`; `projects.api_keys` with its wall, `projects.find_api_key` and its scan test; `ApiKeySecret` and `ApiKey`; `api_key.create` and `api_key.list`; `ApiKeyIdentifyStage` for a live key; the "key on management" step in `Authorize`; `.RequiresNoScope()` and `GET /v1/api_key`; the `bearer` scheme in the contract; the console section with the table, the create dialog and the secret view, satisfies **AC-1**, **AC-8**, **AC-11**, **AC-14**, **AC-18**
2. Refusals and binding: `RejectedCredential` and step 4 of `Authorize`, the four key errors, `RejectionLimiter` moved, keyed by `/64` and shared, the outage answer, the declared errors in the contract, `ProjectOptional`; `ProjectResolution.Mismatch` and the header rules, satisfies **AC-9**, **AC-10**, **AC-12**
3. Scopes: `.RequiresScope()`, `CallerScopes`, the scope step in `Authorize`, `auth.scope_required`, `ScopeCoverage` and its test, the probe endpoints, `x-orvano-scope` and the `scopes` enum, satisfies **AC-13**
4. The key's life: validation and the limit, `api_key.get`, rename, revoke, `status` and `status=all`, the touch, the leak test, the idempotency and dry run cases; the console's rename, revoke and switch, satisfies **AC-2**, **AC-3**, **AC-4**, **AC-5**, **AC-6**, **AC-15**
5. Roll and delete: `api_key.roll` with its two events, the console's roll dialog; keys removed and counted in `DeleteAsync`, satisfies **AC-7**, **AC-17**
6. Hardening, docs and close: `RoleMatrixTests` rows, the metrics, the contract cases, the smoke test, the docs page and sample, the amendments to earlier documents, the axe passes, satisfies **AC-16**, **AC-19**, **AC-20**, **AC-21**, **AC-22**

## Consequences

**Positive**:
- Key sign in, the project binding, the surface rule and the scope check are proven end to end on a real endpoint before any service depends on them.
- A revoke applies to the next request in every process, with no cache to flush.
- A database dump holds no usable key, and no log, event or retry record ever holds one.
- Later services get one small tool, `.RequiresScope()`, and a test that fails when they forget it.
- Agent tokens reuse the same refusal, limiter, scope and mismatch pieces instead of building their own.
- Rotating a key is one call with no downtime, so teams can make it routine.

**Negative / tradeoffs**:
- Every key call costs one indexed database read, and when Postgres is down every key call answers `503`.
- The scope names are fixed before any of the sixteen has an endpoint. A name that fits its service badly must be changed here before v1.0, and after that it is a breaking change.
- A lost secret cannot be recovered, and a create whose answer was lost in transit leaves a live key nobody can use. The caller must find it in the list and revoke it.
- Scopes and expiry cannot be edited, so widening a key means making a new one and deploying it.
- `write` does not include `read`, so a key that both reads and writes must list two scopes per service.
- Sixty unknown keys a minute from one address (or one IPv6 `/64`) lock out every key from it for the rest of the minute, including good ones behind the same NAT. Stale rolled or revoked keys do not trigger this.
- A project can hold more live keys than the limit while rolled keys sit in their grace period.
- A key sent over plain HTTP is accepted, so a self hoster who exposes `orvano` without Caddy leaks keys on the wire.
- Revoked and expired rows are never trimmed, so a project that rolls keys daily for years grows a long tail of dead rows.
- `projects.find_api_key` is a second read across projects, a small opening in the second wall, guarded by a scan test.
- Auth's `Authorize` stage grows three steps and now reads two values that another module sets.
- "Last used" can be up to five minutes stale.

**Neutral**:
- `InitialProjects` is regenerated, so dev and test databases are recreated.
- `RejectedCookieLimiter` moves and is renamed; its behavior does not change.
- A test caller that names a project and sends another in the header now gets `403` `project.mismatch`, not `404`; the tests of spec 0012 that rely on the old answer change with it.
- The Settings page has five sections.

## Follow-up

- [ ] Apply the amendments under *Where this spec changes earlier documents* (build step 6), and let `/sync` add the scope mark rule and the key touch exception to the root `AGENTS.md`.
- [ ] Check each scope name against its service when that service's spec is written (features 28, 31 and on); change this spec before v1.0 if one fits badly.
- [ ] Decide in feature 18's spec whether `Orvano-Project` stays required in the contract for `client` operations.
- [ ] Revisit an HTTPS guard for key calls if a self hoster reports a leaked key over plain HTTP; it would be a setting, on by default.
- [ ] Revisit trimming dead key rows once the audit log (feature 16) can show a key's name without the row.
