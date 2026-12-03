# Verify: API keys · spec 0013 · updated 2026-12-02

_Steps derived from spec 0013 acceptance criteria. `/check verify` runs these; `/test` locks the durable ones._

## UI / manual

- [ ] Open `/console/project/settings/?project=<id>` as an admin → the sections read General, Platforms, API keys, Members, Delete project → AC-19
- [ ] With no keys → "No API keys yet. Create one for your backend. Never put a server key in an app or a web page." → AC-19
- [ ] Create API key → "90 days" is chosen first, "No expiry" is its own choice, the sixteen scopes are grouped by service with "Select all" and "Clear" → AC-19
- [ ] Create with no scope → "Choose at least one scope." and no call is sent → AC-19
- [ ] Create a key → the secret shows once with "Copy" and the warning; Escape and a click outside do nothing; "Done" closes it; opening the dialog again shows an empty form; the secret is in neither `localStorage` nor `sessionStorage` → AC-2, AC-19
- [ ] Create with a custom date → the request's `expires_at` is the end of that local day (23:59:59.999) as UTC → AC-19
- [ ] The table shows `ork_…<hint>`, the first two scopes and "+n" that opens the full list, "Never" for an unused key, and "Last used is updated at most every 5 minutes." → AC-19
- [ ] Roll a key → "24 hours" is chosen first; the new secret shows once; the old key's row says "Replaced, works until <date>" and offers no roll → AC-7, AC-19
- [ ] Rename a key, then revoke it through the confirm that names it → the row leaves the default list and shows "Revoked" with no actions under "Show revoked and expired" → AC-5, AC-6, AC-19
- [ ] Sign in as a viewer → the table and the switch show, and no create, rename, roll or revoke controls → AC-16, AC-19
- [ ] Every control works by keyboard, and axe finds nothing in light and dark on the section, the create dialog, the secret view and the roll dialog → AC-19

## Commands

- [ ] `POST /v1/api_keys` with `Orvano-Project`, a name and scopes, as a developer → `201`, `Location: /v1/api_keys/<id>`, `secret` matches `^ork_[0-9a-hjkmnp-tv-z]{48}$`; the row holds `SHA256(UTF8(secret))` and the last four characters; one `api_key.created` event and one audit row → AC-1
- [ ] Repeat a create with the same `Idempotency-Key` → `409` `idempotency.response_unavailable`, one key; a create with `Orvano-Dry-Run: true` → `secret: null`, no row → AC-2
- [ ] With logs at `Debug`, run a create, a roll, a valid call, each refusal and a revoke → no secret or hash in logs, other bodies, `core.outbox_events`, `core.events`, `core.audit_events` or `core.idempotency_keys` → AC-2
- [ ] Create with a blank name, 64 characters, `scopes: []`, an unknown scope, `expires_at` in the past and more than 10 years ahead → `400` `request.validation_failed` on `name`, `scopes` (the `detail` names each unknown value) and `expires_at`; repeated scopes are stored once in list order → AC-3
- [ ] Set `Projects:MaxApiKeysPerProject=2` and send two creates at once on a project holding one key → one `201`, one `409` `api_key.limit_reached`; revoke one and a create works again → AC-3
- [ ] `GET /v1/api_keys` → live keys newest first; `?status=all` adds revoked and expired; `?status=dead` → `400` on `status`; a key of project A asked for under project B → `404` `api_key.not_found` → AC-4
- [ ] `PATCH` a key's name → `200`, one `api_key.renamed` with the old and new name; the same name again writes nothing; `scopes` in the body → `400` `request.unknown_field`; a revoked key → `409` `api_key.not_live`, with or without a name → AC-5
- [ ] `DELETE` a key → `204`; the next call with its secret → `401` `api_key.revoked`; a second `DELETE` → `204` and no second event → AC-6
- [ ] `POST /v1/api_keys/{id}/roll` with `grace_period_seconds: 3600` on a 30 day key → `201` with the same name and scopes, a 30 day lifetime, the old key's `rolled_to_id` set and its expiry at now plus an hour; the old secret works until then and then answers `api_key.expired` → AC-7
- [ ] Roll with grace `0`, a key whose own expiry is sooner, a key with no expiry, a key already rolled, a dead key, a project at and over its limit, and two rolls at once → old key ends at once; sooner expiry kept; successor with no expiry; `api_key.already_rolled`; `api_key.not_live`; `201` at the limit and `api_key.limit_reached` over it; one `201` and one `409` → AC-7
- [ ] Call a `server` probe with a live key → actor type `api_key` with the key's ID and name, its organization and project; an event the call writes names the key; `RateLimit-Limit` is the `Server` tier → AC-8
- [ ] Send `ork_short`, an unknown secret, a revoked key and an expired key → `401` `api_key.invalid`, `api_key.invalid`, `api_key.revoked`, `api_key.expired` (its `detail` says when), each with `WWW-Authenticate: Bearer error="invalid_token"` and no handler run; an anonymous endpoint ignores a bad key → AC-9
- [ ] Send 60 unknown keys from one address, then any key from another address in the same IPv6 `/64` → `429` `api_key.lookups_limited` with `Retry-After`; revoked and good keys never count; a wrong format still answers `api_key.invalid`; the next minute is clean → AC-10
- [ ] Revoke `EXECUTE` on `projects.find_api_key` from the app login and call with a key → `503` `service.unavailable` with `Retry-After: 5` → AC-10
- [ ] Use a key on `GET /v1/api_keys`, `GET /v1/projects` and a `/v1` route with no surface tag → `403` `auth.forbidden` saying a key may call only client and server endpoints; a session on a `server` endpoint → `403` `auth.forbidden` → AC-11
- [ ] With a key: no `Orvano-Project`, its own project, another project, `prj_nope` → runs in its project, runs, `403` `project.mismatch`, `400` `id.invalid` → AC-12
- [ ] A key with `database.write` on a `database.read` endpoint → `403` `auth.scope_required` naming the scope; a test actor of type `api_key` with no scope list → `403` `auth.forbidden`; `ScopeCoverageTests` pass and catch the planted violations → AC-13
- [ ] `GET /v1/api_key` with a live key → its body, no `secret`; with no credential → `401` `auth.required`; with a session → `403` `auth.forbidden` → AC-14
- [ ] Call with a key, again 4 minutes later, again 6 minutes later (manual clock) → `last_used_at` written, unchanged, written again; `updated_at` and the outbox unchanged; a call refused for a scope still writes it; a revoked key never does; a row held by another change is skipped without waiting; a failing touch logs a warning and still answers `200` → AC-15
- [ ] `dotnet test --solution Orvano.slnx` → `RoleCoverageTests` and `RoleMatrixTests` cover the six operations (reads `viewer`, changes `developer`); a viewer change → `403` `auth.role_required` → AC-16
- [ ] Delete a project holding a rolled pair of keys → no key rows left, the `project.deleted` audit row's `before.api_keys` is `2`, and the old secret answers `401` `api_key.invalid` → AC-17
- [ ] As the app login with project A set, `SELECT`, `UPDATE` and `DELETE` on `projects.api_keys` touch none of project B's keys; `has_function_privilege('public', 'projects.find_api_key(bytea)', 'EXECUTE')` is false; `FindApiKeyAllowListTests` pass → AC-18
- [ ] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` → "The contract is current."; the seven operations, `bearer` on `client` and `server` operations, `x-orvano-scope`, `ProjectOptional` on `GET /v1/api_key`, and the scope list as the create request's `scopes` enum → AC-20
- [ ] `ContractCaseTests` → one passing case per new operation → AC-20
- [ ] A meter listener sees `orvano.api_keys.created` (`rolled` true and false), `orvano.api_keys.revoked`, `orvano.api_keys.rejected` (each `reason`) and `orvano.auth.scope_denied` (`scope`) → AC-21
- [ ] `pnpm --filter @orvano/website lint && pnpm --filter @orvano/website typecheck && pnpm --filter @orvano/website build` → `/docs/start/api-keys/` builds and `check-api-key.ts` compiles → AC-22
- [ ] `deploy/smoke-test.sh` → "POST /v1/api_keys -> 201, GET /v1/api_key with the key -> 200, DELETE the key, then 401 api_key.revoked" → AC-22

## Value sourcing

- [ ] Two creates → different `id`s, both `key_…`, and different secrets → `ApiKeyId.New()`, `ApiKeySecret.Generate()`
- [ ] The stored `secret_hash` equals `SHA256` of the answered secret's UTF-8 text, and `secret_hint` is its last four characters → hash and hint
- [ ] Create with `" Backend "` and scopes `["storage.write", "auth.read", "storage.write"]` → name `Backend`, scopes `["auth.read", "storage.write"]` → the body through `ApiKey.Create`
- [ ] A roll's new key has the old key's name and scopes even after the old key was renamed → the old key's row
- [ ] Roll a key created 1 day ago with a 30 day expiry → the new key expires 30 days after now, not 29 → `now + (old.expires_at - old.created_at)`
- [ ] Roll with no `grace_period_seconds` and `Projects:ApiKeys:DefaultRollGrace=01:00:00` → the old key ends an hour from now → the body, else the setting
- [ ] Roll a key that expires in 10 minutes with a 24 hour grace → its expiry stays at 10 minutes → the earlier of the two
- [ ] Every row, event and audit row of one change carries one time → one `TimeProvider.GetUtcNow()` per change
- [ ] The actor of a create's event and audit row is the session's account; of a probe's event, the key → `ITenantContext.Actor`
- [ ] `project_id` of a created key is the `Orvano-Project` header's project; under another header the key is not found → `ITenantContext.ProjectId`
- [ ] `Location` of a create and a roll is `/v1/api_keys/<the new key's id>` → the new key's ID
- [ ] Set `Projects:MaxApiKeysPerProject=1` → the second create answers `api_key.limit_reached` naming 1 → the setting and the count under the project lock
- [ ] Move the clock past a key's expiry → `status` becomes `expired` in the list and the get; revoke it too → `revoked` → `revoked_at`, `expires_at` and the request's `now`
- [ ] Page through more than 50 keys → newest first with no repeats; a cursor from `status=live` used with `status=all` → `page.invalid_cursor` → `id DESC`, the cursor fingerprint
- [ ] A rename's event carries the name from before → `previous_name` from the loaded row
- [ ] Send `Authorization: bEaReR <secret>` → accepted; two `Authorization` values → no key read → the one header value after `Bearer `
- [ ] A key's caller names the key's organization and project from its row, not from any header → `projects.find_api_key`
- [ ] With a manual clock, a key expiring exactly at `now` is refused as expired → `expires_at <= now`
- [ ] Two IPv6 addresses in one `/64` share the unknown key count; an address in another `/64` does not → `CallerKeys.ForAddress`
- [ ] With the clock at 12:00:10, a limited answer carries `Retry-After: 50` → `RejectionLimiter.SecondsToWindowEnd()`
- [ ] `GET /v1/api_key` answers the calling key, not another key of the project → `ITenantContext.Actor.Id`
- [ ] The `api_key.expired` detail shows the row's `expires_at`; the `auth.scope_required` detail names the endpoint's scope; `project.mismatch` follows a header that differs from the key's project → each named source
- [ ] The contract's `x-orvano-scope` matches each endpoint's mark (`none` for `GET /v1/api_key`) and the `scopes` enum equals `ApiScopes.All`; the console's scope list equals that enum → the mark, `ApiScopes.All`, `api-keys.ts`
- [ ] The console's "Replaced, works until" shows the row's `expires_at`, and a viewer sees no controls → the row, `useRole()`
- [ ] A rate limited key caller counts as `api_key:<id>` in the `Server` tier → spec 0006 partition

## Acceptance-criteria coverage

- AC-1: Commands step 1 · AC-2: UI step 5, Commands steps 2 and 3 · AC-3: Commands steps 4 and 5 · AC-4: Commands step 6 · AC-5: UI step 9, Commands step 7 · AC-6: UI step 9, Commands step 8 · AC-7: UI step 8, Commands steps 9 and 10 · AC-8: Commands step 11 · AC-9: Commands step 12 · AC-10: Commands steps 13 and 14 · AC-11: Commands step 15 · AC-12: Commands step 16 · AC-13: Commands step 17 · AC-14: Commands step 18 · AC-15: Commands step 19 · AC-16: UI step 10, Commands step 20 · AC-17: Commands step 21 · AC-18: Commands step 22 · AC-19: UI steps 1 to 11 · AC-20: Commands steps 23 and 24 · AC-21: Commands step 25 · AC-22: Commands steps 26 and 27
