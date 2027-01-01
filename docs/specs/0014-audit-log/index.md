# 0014. Audit log: rows the database refuses to change, an optional trim, a filtered list for admins and one console page

**Date**: 2026-12-02
**Status**: Accepted

> Amended 2026-12-08 by [spec 0032](../0032-rows-api/index.md): every row create, update and delete writes an audit row (`db.row.created`, `db.row.updated`, `db.row.deleted`, target type `row`); their `diff` names columns and never holds a value. A guest's write is recorded with `actor_type` `anonymous`.

> Updated 2026-12-03 to match the build: `actor_name` holds the actor's name at write time (a person's account name, a key's name), not an email. Besides the removed member row, every diff that held only one side gained the other as `null`: the invitation created, accepted and revoked rows (`InvitationEndpoints.Diff`, `InvitationRevoker`) and the deleted account row (`DeleteAccountJob`). The signing key and data key diffs already held both sides.

> Amended 2026-12-08 by [spec 0033](../0033-agent-tokens/index.md): the agent read path is decided: `GET /v1/agent_token/audit_events` lists only the calling token's own actions. A row written by an agent has `actor_type` `agent`, `actor_id` the token's ID and `actor_name` the token's name; the issuer stays linked through the `agent_token.created` row.

> Amended 2026-12-09 by [spec 0039](../0039-read-only-sql-console/index.md): a new audit only action, `sql_query.ran` (target type `project`), one row per SQL console run with the text cut at 2,000 code points, the outcome, the SQLSTATE, the row count and the time; it has no event, like the sign in failure row, and is written fail closed.

> Amended 2026-12-10 by [spec 0050](../0050-realtime-console/index.md): a new audit only action, `realtime_inspector.opened` (target type `project`, `diff` after `{expires_at}`), one row per start of the live event inspector, written fail closed with no event, like `sql_query.ran`; `AuditCoverage` needs no probe entry for it.

## Summary

Every change in Orvano already writes an audit row (who did what, to what, from where and when). This spec makes those rows trustworthy and readable: the database itself refuses to edit or remove them, an admin can list and filter them through the API and on the Audit log page, and a self hoster may switch on a retention time after which old rows are trimmed (never anything younger than 90 days). A check in every test host fails the build when a feature writes an event without its audit row. For building, this means triggers, a check, seven indexes and two functions (a guard and a trim) on the existing table, a small `Audit/` folder in `Orvano.Infrastructure` with two read endpoints and one job, and the console page.

## Requirements

**User stories**:
- As an admin, I want to see every change on my instance, newest first, and narrow it by project, actor, action, target, time or request, so that I can answer "who did this and when" in a minute.
- As an admin, I want to open one event and see exactly which fields changed, from what to what, so that I can undo a mistake or confirm it was meant.
- As a self hoster, I want audit rows that no bug, script or stolen app credential can edit, so that the record still means something after an incident.
- As a self hoster with a small disk or a privacy duty, I want to choose how long audit rows are kept, so that the table does not grow for ever.
- As a contributor building features 17 to 101, I want the build to fail when my change forgets its audit row, so that the log stays complete without anyone reviewing for it.

**Acceptance criteria** (the contract, each criterion is IDed and independently checkable):
- **AC-1**: The app login holds exactly `SELECT` and `INSERT` on `core.audit_events`, so its `UPDATE`, `DELETE` and `TRUNCATE` fail with SQLSTATE `42501` (no privilege). For the owner login, an `UPDATE` of any row, a `TRUNCATE` (also with `CASCADE`), and a `DELETE` without the trim gate fail with SQLSTATE `23001` and the message `core.audit_events is append only`. No statement by any login, with or without the gate, removes a row younger than 90 days. The rows are unchanged after every refused statement. A project role still cannot touch the table (spec 0005, AC-11).
- **AC-2**: A row whose `diff` is not `null` and not an object with exactly the keys `before` and `after`, each an object or `null`, is refused by the check `ck_audit_events_diff` (SQLSTATE `23514`). `AuditDiff` lives in `Orvano.Infrastructure/Audit/` and is the only diff builder: `Projects/Domain/AuditDiff.cs` and the hand built diffs in Auth and Secrets are gone, and every existing write site still passes the check.
- **AC-3**: `GET /v1/audit_events`, from an admin, answers `200` with a page (spec 0006) of audit events ordered by `occurred_at` newest first, then `id` newest first. Each item carries `id`, `occurred_at`, `actor` (`type`, `id`, `name`), `action`, `target` (`type`, `id`), `organization_id`, `project_id`, `diff`, `ip` and `request_id`. Walking the list by `next_cursor` returns every row that existed at the first call exactly once, also while new rows are written.
- **AC-4**: The list takes the filters `project_id`, `actor_type`, `actor_id`, `action`, `target_type`, `target_id`, `occurred_from`, `occurred_until` and `request_id`. Each one narrows the result, and several together must all match. `action` is one exact action (`api_key.created`) or a family ending in `.*` (`api_key.*`, `db.row.*`), which matches every action that starts with the part before the star. `occurred_from` is inclusive and `occurred_until` is exclusive.
- **AC-5**: A malformed filter answers `400` `request.validation_failed` (never `id.invalid`) with one field error per bad query parameter, all collected in one answer, with these codes (spec 0006): `invalid_format` for an `action`, `target_type`, ID or time that breaks its grammar (a time must be RFC 3339 with an offset); `invalid_value` for an unknown `actor_type`, an ID of the wrong kind, an `actor_id` whose kind disagrees with `actor_type`, and `occurred_until` not after `occurred_from` (on `occurred_until`); `required` on `target_type` when `target_id` comes without it; `too_long` for a `target_id` over 255 characters; `invalid` for a parameter sent twice. A well formed filter that matches nothing (a deleted project's ID, an action no feature writes) answers `200` with an empty page.
- **AC-6**: `GET /v1/audit_events/{audit_event_id}`, from an admin, answers `200` with the same body as a list item. An ID no row has answers `404` `audit_event.not_found`; a malformed ID or one of another kind answers `400` `id.invalid` or `id.wrong_type` (spec 0006).
- **AC-7**: Both endpoints are on the `management` surface and carry `.RequiresRole(ApiRole.Admin)`. A developer or viewer gets `403` `auth.role_required`, a caller with no session `401` `auth.required`, and an API key `403` `auth.forbidden`. `RoleCoverageTests` passes and the role matrix test lists both operations. Reading the log writes no audit row and no event.
- **AC-8**: A row written with the actor type `anonymous` (a failed sign in, spec 0010) reads as `actor: { "type": "anonymous", "id": null, "name": null }`. A `system` row reads with `id` and `name` `null`. Every other row reads with the prefixed ID that fits its type (`acc_`, `usr_`, `key_`, `agt_`) and the name stored on the row.
- **AC-9**: Rows outlive what they describe. After a project is deleted, its rows are still listed and `project_id=<its ID>` still finds them. After a member is removed or a key's row is gone, their rows still show the stored actor name.
- **AC-10**: Every `OrvanoAppFactory` (the pipeline test hosts included) checks, when it is disposed, that each event it saw appear in `core.outbox_events` or `core.events` while it ran has a row in `core.audit_events` with the same `action` (the event's `type`) and the same `occurred_at`; if one is missing the test fails and names the event types. Events that existed before the host started are not checked, so one test's leftovers never fail another test sharing the database. Test only event types (any type starting `probe.`, plus `AuditCoverage.ProbeTypes`) are left out, and a test that writes an event with no audit row on purpose says so with `AuditCoverage.Skip(reason)`. The whole existing suite passes with the check on, and a test proves that a planted event with no audit row fails it.
- **AC-11**: With `Audit:Retention` not set (the default), the `audit.trim` job removes nothing, ever, and writes nothing.
- **AC-12**: With `Audit:Retention` set, the hourly `audit.trim` job removes every row whose `occurred_at` is older than now minus the retention, in transactions of at most 100,000 rows. Each transaction that removed at least one row also writes one `audit_log.trimmed` event and one audit row (actor `system`, target type `audit_log`) that carry the number of rows removed and the cutoff time, so the rows are gone exactly when the record exists. A run that finds nothing to remove writes nothing.
- **AC-13**: The database keeps a floor of 90 days whatever the caller asks: `core.trim_audit_events` called with a cutoff newer than 90 days ago removes only rows older than 90 days, and the delete trigger refuses any younger row even inside the function. `Audit:Retention` under 90 days stops startup with an error that names the setting.
- **AC-14**: The list and the single read run with a statement timeout of `Audit:QueryTimeout` (default 5 seconds). A query the database cancels answers `503` `audit_event.query_timeout` with a hint to add a time range or another filter. `Audit:QueryTimeout` outside 1 to 60 seconds stops startup.
- **AC-15**: The seven indexes named under *Data model* exist after startup (a catalog test), and `AuditTableAllowListTests` fails the build when a `.cs` file under `server/src` outside `Orvano.Infrastructure/Audit/`, `Core/Writers.cs`, `Core/CoreDbContext.cs` and `Core/Migrations/` names `audit_events` (the same matcher as `SecretsAllowListTests`: any case, quoted or not, with or without the schema; tests are not scanned). `core.audit_events` joins the project wall exempt list with the reason written beside it.
- **AC-16**: `/console/audit-log/` shows, for an admin, a table with the columns Time, Actor, Action, Target and Project, newest first, 50 rows at a time with "Load more". It has a loading state, "No events yet." when the log is empty, "No events match these filters." with "Clear filters" when filters match nothing, and an error state with "Try again". A signed in person who is not an admin sees "Only admins can read the audit log." and the page makes no audit call.
- **AC-17**: The page offers every filter of AC-4. Project, actor type, action and the time range sit in the filter bar; actor ID, target type, target ID and request ID sit under "More filters". The filters live in the page address, so a reload, the back button and a shared link show the same list. A text filter applies on Enter or when it loses focus; a select applies at once. While any filter holds a bad value, a message shows beside that field and no list call is sent until it is fixed or cleared.
- **AC-18**: Choosing a row opens a side sheet with every field of the event, a table of the changed fields with their before and after values, copy buttons for the event ID, the request ID and the actor and target IDs, and "Filter by this actor", "Filter by this target" and "Filter by this request". The open event is in the address as `?event=aud_…`; opening that address shows the sheet even when the event is not on the loaded page. An event the API answers `404` for, or an `event` value that is not a valid `aud_` ID (checked before any call), shows "This event no longer exists. It may have been trimmed.".
- **AC-19**: The list loads when the page opens and when "Refresh" is pressed (which goes back to the first page). Coming back to the tab reloads it only while one page is loaded and no sheet is open, so rows never move under a reader.
- **AC-20**: The page, the filter bar, "More filters" and the sheet work by keyboard alone, closing the sheet gives focus back to the row that opened it, an actor's type is shown as text and never by colour alone, and axe finds nothing in light and dark.
- **AC-21**: `contract/` holds the operations `audit_events.list` and `audit_events.get`, the event `audit_log.trimmed` and the errors `audit_event.not_found` and `audit_event.query_timeout`; `contract export --check` passes and `ContractCases` has a real call for each operation.
- **AC-22**: The docs site has `/docs/start/audit-log/` in "Start here" after API keys: what is recorded, who may read it, each filter with a sample call that the docs build checks, what "cannot be changed" does and does not promise, and the retention setting. `deploy/README.md` names `Audit__Retention`. `deploy/smoke-test.sh` reads `GET /v1/audit_events?limit=1` with the admin session it already holds, after the claim and before its sign out, and checks `200` and one event.
- **AC-23**: The meter `Orvano.Audit` counts trimmed rows (`orvano.audit.rows_trimmed`) and is listed in `OrvanoMeters`; each trim transaction logs one `Information` line with the count and the cutoff, and a run that stops at its limit with rows left logs a `Warning`.

## Decision

**Chosen option**: Option 1: guard the existing table with triggers, read it with plain SQL from an `Audit/` folder in Infrastructure, and trim it through one guarded function when a retention time is set.

The audit log stays one plain Postgres table that only grows; triggers refuse every change, admins read it through two `management` endpoints, and the only delete is a function that never touches the newest 90 days.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `postgresql-best-practices` (`microsoft/postgres-skills`, `.claude/skills/postgresql-best-practices/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Where this spec and a skill differ, this spec and specs 0006 and 0007 win.

**Decisions made with the engineer**:
- **Immutability**: database triggers only. Runner up: a chain of hashed checkpoints, which detects tampering but is more to build than v1 needs.
- **Retention**: keep for ever by default; an optional `Audit:Retention` trims through one function. Runner up: no delete path at all.
- **Trim guard**: a hard floor of 90 days inside the database. Runner up: a floor of 30 days.
- **API access**: admins only, by session. Agents and keys get their own read path when agent tokens and MCP are designed.
- **Coverage**: a check in every test host. Runner up: one combined writer.
- **Filters**: the structured set of AC-4, exact matches only. Runner up: adding free text search.
- **Endpoints**: a list and a single read. No facets endpoint.
- **Bad filters**: `400` on the field; a well formed value that matches nothing gives an empty page.
- **New columns**: none.
- **Diff shape**: one shared builder plus a database check.
- **Read path**: the app login gets `SELECT`; an allow list test keeps the table name inside the audit folder.
- **Code home**: `Orvano.Infrastructure/Audit/`, beside the writer and the table.
- **Gone things**: the stored actor name; a project's current name while it exists, else its ID.
- **Console**: five columns, a side sheet with its own address, the raw action string, a Refresh button, no export in v1.

**Decisions made here** (pick, why, runner up):
- **Order**: `occurred_at` then `id`, both newest first. It is the time the reader cares about and the index serves it. Runner up: `id` alone, which is time ordered too but is made at write time and can disagree with `occurred_at` by a few microseconds.
- **Organization**: an admin sees every row of the instance, with no organization filter, because v1 has exactly one organization (spec 0010) and instance rows carry none. A second organization would need a rule here first.
- **Action families**: a prefix match on whole parts (`api_key.*`), served by an index on `action COLLATE "C"`. Runner up: `LIKE`, where the underscore in `api_key` is itself a wildcard.
- **Trim record**: each trim transaction writes an event and an audit row, so the outbox rule gets no new exception. Runner up: an audit row only, which would need one.
- **Trim size**: 20 calls of 5,000 rows per transaction, at most 10 transactions per run, hourly, with a job timeout of 30 minutes (the default 5 minutes is too short for a million deletes through eight indexes and a row trigger). Runner up: one row count per day in one transaction, which holds a long transaction on a big first trim.
- **Trim gate**: a setting local to the transaction (`orvano.audit_trim`) that only the function turns on. Runner up: a dedicated database role, which migrations may not name (spec 0005).
- **Slow queries**: a statement timeout and `503` `audit_event.query_timeout`. Runner up: no limit, where one odd filter on a huge table holds a connection for minutes.
- **Reads are not audited**: the log records changes; a read of the log changes nothing.
- **References**: none, like specs 0001 to 0013.

## Rationale

Reasoning and options: see [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

| Document | Was | Becomes |
|---|---|---|
| Spec 0005, AC-14 and step 5 of startup | The app login can only insert into `core.audit_events` | It can insert and select. Update, delete and truncate are refused by triggers for every role, the owner included |
| Spec 0005, `core.audit_events` | The table, its primary key and the actor check | Adds `ck_audit_events_diff`, three guard triggers, seven indexes and `core.trim_audit_events` |
| Spec 0005, "Audit" under *Security model* | "Feature 16 adds reading and the proof against edits by the owner" | Done here |
| Spec 0005 and 0012, diff building | `AuditDiff` in `Orvano.Modules.Projects/Domain/`; Auth and Secrets build diffs by hand | One `AuditDiff` in `Orvano.Infrastructure/Audit/`, used by every module |
| Spec 0008 AC-15, wall exempt list and `ProjectWallTests` | Four pipeline tables and `core.data_keys`; the fact "exactly the four pipeline tables and the data keys" | Also `core.audit_events` (it has `project_id`, the app login can now read it, and admins read every project); the fact's name and expected list change with it |
| Spec 0010, handoff | "Feature 16 must map the literal actor type `anonymous`" | `AuditActorType` in `Orvano.Wire` lists it; `ActorType` is unchanged |
| Spec 0013, follow up | "Revisit trimming dead key rows once the audit log can show a key's name without the row" | It can: the name is stored on each audit row. The follow up is free to be decided |
| Design spec, folder note | `Orvano.Modules.Projects/` owns "instance, projects, keys, roles, audit" | Audit reading and trimming live in `Orvano.Infrastructure/Audit/`; the Projects module owns no audit code |
| Design spec, Audit event row | "Immutable; shown in the console and queryable by agents" | Adds: kept for ever unless `Audit:Retention` is set; reading by agents arrives with agent tokens |
| Root `AGENTS.md`, rules | No rule on audit coverage | `/sync` records: every event needs its audit row (`AuditCoverage`), and only `Audit/` may read `core.audit_events` |

### Projects and files this feature creates or changes

| Path | What |
|---|---|
| `server/src/Orvano.Infrastructure/Audit/` | New folder: `AuditEndpoints.cs` (the two operations), `AuditQuery.cs` (filters to SQL), `AuditFilters.cs` (binding and validation), `AuditDiff.cs` (moved), `AuditTrimJob.cs`, `AuditOptions.cs`, `AuditErrors.cs`, `AuditMetrics.cs`, `AuditServiceCollectionExtensions.cs` (`AddOrvanoAudit`) |
| `server/src/Orvano.Infrastructure/Core/CoreDbContext.cs` | The indexes and the check on `AuditEventRecord`; `audit_events` leaves `InsertOnlyTables` and joins a new `AppendOnlyTables`; `trim_audit_events` joins `AppFunctions` |
| `server/src/Orvano.Infrastructure/Core/Migrations/` | `InitialCore` deleted and generated again, carrying its hand written SQL plus the new triggers and function |
| `server/src/Orvano.Infrastructure/Database/` | `DatabaseGrants.AppendOnly = "SELECT, INSERT"`, `appendOnlyTables` on `AddOrvanoDbContext` and `DatabaseSchemaRegistration` |
| `server/src/Orvano.Wire/Audit/` | `AuditEvent`, `AuditActor`, `AuditActorType`, `AuditTarget`, `AuditDiffBody`, with XML docs and their entries in `OrvanoJsonContext` |
| `server/src/Orvano.Wire/Events/AuditEvents.cs` | `AuditLogTrimmed` and its `EventDefinition` |
| `server/src/Orvano.Host/Program.cs` | `AddOrvanoAudit()` |
| `server/src/Orvano.ServiceDefaults/Extensions.cs` | `Orvano.Audit` in `OrvanoMeters` |
| Diff write sites | Every one switches to the shared `AuditDiff` (see *Diff builder*); `Projects/Domain/AuditDiff.cs` is deleted |
| `server/tests/Orvano.IntegrationTests/Support/AuditCoverage.cs`, `OrvanoAppFactory.cs` | The coverage check, its probe type list and `Skip`; the factory's dispose hook and start snapshot |
| `server/tests/Orvano.IntegrationTests/` | `AuditImmutabilityTests`, `AuditListTests`, `AuditFilterTests`, `AuditTrimTests`, `AuditCoverageTests`; rows in `RoleTests`, `ContractCases`, `TelemetryMeterTests`; `ProjectWallTests` (the exempt list and its fact); `DatabaseStartupTests` (`core.audit_events:INSERT` becomes `core.audit_events:INSERT,SELECT`) |
| `server/tests/Orvano.ArchitectureTests/AuditTableAllowListTests.cs` | Who may name the table |
| `console/src/audit-log/` | `audit-log-page.tsx`, `audit-events.ts` (types, queries), `filters.ts` (address to filters and back, Zod), `audit-filter-bar.tsx`, `audit-table.tsx`, `audit-event-sheet.tsx`, `actor-label.tsx` |
| `console/src/app/(console)/(instance)/audit-log/page.tsx` | Renders the page inside `Suspense` in place of the stub |
| `console/src/projects/projects.ts` | `useAllProjects()`, every page of the project list |
| `console/tests/` | `audit-log.spec.ts`; `/v1/audit_events` in the `ApiMock` of `fixtures.ts` (empty by default) |
| `website/src/content/docs/docs/start/audit-log.mdx`, `website/astro.config.mjs` | The docs page and its sidebar entry |
| `deploy/README.md`, `deploy/smoke-test.sh` | The retention setting; the read check |
| `contract/` | Generated again |

### Data model

`core.audit_events` keeps the columns spec 0005 gave it. Nothing is added or renamed.

| Column | Type | Null | Notes |
|---|---|---|---|
| `id` | `uuid` | no | Primary key, a UUID version 7, shown as `aud_…` |
| `organization_id` | `uuid` | yes | No foreign key |
| `project_id` | `uuid` | yes | No foreign key |
| `actor_type` | `text` | no | `system`, `account`, `user`, `api_key`, `agent` or `anonymous` |
| `actor_id` | `uuid` | yes | `null` only for `system` and `anonymous` (`ck_audit_events_actor`) |
| `actor_name` | `text` | yes | The actor's name at write time: a person's account name, a key's name |
| `action` | `text` | no | The event type, 2 or 3 parts |
| `target_type` | `text` | no | Such as `project`, `api_key` |
| `target_id` | `text` | yes | A prefixed ID or a name |
| `diff` | `jsonb` | yes | `{"before": object or null, "after": object or null}` |
| `ip` | `inet` | yes | |
| `request_id` | `uuid` | yes | |
| `occurred_at` | `timestamptz` | no | The caller's one clock read for the change |

**New check**: `ck_audit_events_diff`: `diff IS NULL OR (jsonb_typeof(diff) = 'object' AND diff ? 'before' AND diff ? 'after' AND diff - 'before' - 'after' = '{}'::jsonb AND jsonb_typeof(diff -> 'before') IN ('object', 'null') AND jsonb_typeof(diff -> 'after') IN ('object', 'null'))`.

**New indexes** (all on `core.audit_events`):

| Name | Columns | Serves |
|---|---|---|
| `ix_audit_events_occurred_at_id` | `(occurred_at DESC, id DESC)` | The default list, the time range and the trim |
| `ix_audit_events_project_id_occurred_at_id` | `(project_id, occurred_at DESC, id DESC)` | `project_id` |
| `ix_audit_events_actor_id_occurred_at_id` | `(actor_id, occurred_at DESC, id DESC) WHERE actor_id IS NOT NULL` | `actor_id` |
| `ix_audit_events_actor_type_occurred_at_id` | `(actor_type, occurred_at DESC, id DESC)` | `actor_type`; kept because the types an admin hunts (`anonymous`, `agent`, `system`, `api_key`) are rare next to `account` |
| `ix_audit_events_action_occurred_at_id` | `(action COLLATE "C", occurred_at DESC, id DESC)` | An exact `action` in time order; a family as a range scan plus a sort |
| `ix_audit_events_target_occurred_at_id` | `(target_type, target_id, occurred_at DESC, id DESC)` | `target_type` with `target_id` in time order; `target_type` alone as a range scan plus a sort |
| `ix_audit_events_request_id` | `(request_id) WHERE request_id IS NOT NULL` | `request_id` |

Declare them in the model where EF Core can; write the rest as SQL in the baseline. Every predicate on `action` in `AuditQuery` is written with `COLLATE "C"`, or the planner cannot use the action index. A family or a bare `target_type` on a very large table may be slow; the statement timeout (AC-14) bounds it and its hint asks for a time range.

**Guard function and triggers** (hand written SQL in `InitialCore`):

```sql
CREATE FUNCTION core.guard_audit_events() RETURNS trigger
  LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    IF current_setting('orvano.audit_trim', true) = 'on'
       AND OLD.occurred_at < now() - interval '90 days' THEN
      RETURN OLD;
    END IF;
  END IF;
  RAISE EXCEPTION 'core.audit_events is append only'
    USING ERRCODE = '23001',
          HINT = 'Audit rows are never changed. Old rows leave only through core.trim_audit_events.';
END $$;

CREATE TRIGGER audit_events_no_update BEFORE UPDATE ON core.audit_events
  FOR EACH ROW EXECUTE FUNCTION core.guard_audit_events();
CREATE TRIGGER audit_events_guard_delete BEFORE DELETE ON core.audit_events
  FOR EACH ROW EXECUTE FUNCTION core.guard_audit_events();
CREATE TRIGGER audit_events_no_truncate BEFORE TRUNCATE ON core.audit_events
  FOR EACH STATEMENT EXECUTE FUNCTION core.guard_audit_events();
```

**Trim function**:

```sql
CREATE FUNCTION core.trim_audit_events(p_before timestamptz, p_limit integer) RETURNS integer
  LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE removed integer;
BEGIN
  PERFORM set_config('orvano.audit_trim', 'on', true);
  WITH expired AS (
    SELECT id FROM core.audit_events
    WHERE occurred_at < LEAST(p_before, now() - interval '90 days')
    ORDER BY occurred_at, id
    LIMIT p_limit
  ), gone AS (
    DELETE FROM core.audit_events a USING expired e WHERE a.id = e.id RETURNING 1
  )
  SELECT count(*)::integer INTO removed FROM gone;
  PERFORM set_config('orvano.audit_trim', 'off', true);
  RETURN removed;
END $$;
REVOKE ALL ON FUNCTION core.trim_audit_events(timestamptz, integer) FROM PUBLIC;
```

The floor uses the database clock (`now()`, fixed for the whole transaction, so the trigger and the function agree), the retention cutoff uses the application clock; the `LEAST` makes the stricter one win. The gate is only a convenience for the function: the owner can set `orvano.audit_trim` by hand and delete rows older than 90 days without the function, which the threat model accepts (see *Security model*); nothing removes a younger row.

### Diff builder

`AuditDiff` moves to `Orvano.Infrastructure/Audit/AuditDiff.cs` as a `public static class` with XML docs:

- `JsonElement Of(IReadOnlyList<(string Name, object? Value)>? before, IReadOnlyList<(string Name, object? Value)>? after)` builds `{"before": {...} | null, "after": {...} | null}`, always with both keys.
- Values: `null`, `string`, `int`, `long`, `bool`, `DateTimeOffset` (UTC, six fraction digits, `Z`), `IEnumerable<string>` (an array) and `JsonNode` (written as it is); any other type throws `ArgumentException`.

Every write site that builds a diff today switches to it: Projects (the users of `Domain/AuditDiff.cs`, `Setup/SetupOrganization.cs`, `Provisioning/ProjectProvisioner.cs`, `Members/AddMemberJob.cs`, whose removed member diff today has no `after` key and must gain `"after": null`), Auth (`Sessions/SessionIssuer.NameDiff`, `Invitations/InvitationEndpoints.Diff`, `Invitations/InvitationRevoker`, `Accounts/DeleteAccountJob`, `SigningKeys/SigningKeyJobs.Diff`) and Secrets (`SecretAudit` in `SecretProtector.cs`). The stored values do not change. Every diff that held only one side gains the other as `null`: the removed member row, the invitation created, accepted and revoked rows (`InvitationEndpoints.Diff`, `InvitationRevoker`) and the deleted account row (`DeleteAccountJob`). The signing key and data key diffs already held both sides.

**Grants**: `core.audit_events` gets `SELECT, INSERT` for the app login (the new append only set). `core.outbox_events` stays insert only. The app login gets `EXECUTE` on `core.trim_audit_events` through `AppFunctions`.

**Relationships**: none. A row points at an organization, a project, an actor and a target by value only, so nothing it names can block on it or take it along when deleted.

### Wire types

`AuditEvent` in `Orvano.Wire/Audit/`, JSON in `snake_case`:

| Field | Type | Notes |
|---|---|---|
| `id` | `AuditEventId` | `aud_…` |
| `occurred_at` | timestamp | UTC |
| `actor` | `AuditActor` | `type` (`AuditActorType`), `id` (string or `null`), `name` (string or `null`) |
| `action` | string | |
| `target` | `AuditTarget` | `type` (string), `id` (string or `null`) |
| `organization_id` | `OrganizationId?` | |
| `project_id` | `ProjectId?` | |
| `diff` | `AuditDiffBody?` | `before` and `after`, each a JSON object or `null`; the whole field is `null` when the row has no diff |
| `ip` | string or `null` | The address as text, with no mask suffix |
| `request_id` | `RequestId?` | `req_…` |

`AuditActorType` has `system`, `account`, `user`, `api_key`, `agent` and `anonymous`. It is its own enum, so `ActorType` (used by events and SDK callers) never gains `anonymous`.

### API surface

Both operations map from `AddOrvanoAudit` through `AddV1Endpoints`, with `.WithSurface(ApiSurface.Management)`, `.RequiresRole(ApiRole.Admin)`, a name, a summary and `.WithErrors(...)`. Neither carries `.RequiresProject()`: the project is a filter, not a context.

| Endpoint | Method | Key inputs | Key outputs | Auth | Key errors |
|---|---|---|---|---|---|
| `/v1/audit_events` (`audit_events.list`) | GET | `limit`, `cursor`, and the filters below, all optional | `Page<AuditEvent>` | Session, admin | `400` `request.validation_failed`, `400` `pagination.limit_invalid`, `400` `pagination.cursor_invalid`, `503` `audit_event.query_timeout` |
| `/v1/audit_events/{audit_event_id}` (`audit_events.get`) | GET | `audit_event_id` | `AuditEvent` | Session, admin | `404` `audit_event.not_found`, `400` `id.invalid`, `400` `id.wrong_type`, `503` `audit_event.query_timeout` |

**Filters** (query parameters, each at most once; a repeated one is a field error with the code `invalid`). `AuditFilters` binds them itself with a static `BindAsync`, like `PageRequest`: it reads every parameter as raw text, checks all of them, collects every field error (the codes are in AC-5), and throws one `ApiException(PlatformErrors.ValidationFailed, …)` carrying them all. No filter is a typed `[FromQuery]` ID parameter, because the ID binder would answer `id.invalid` instead.

| Parameter | Accepts | SQL |
|---|---|---|
| `project_id` | A `prj_` ID | `project_id = $n` |
| `actor_type` | One `AuditActorType` name | `actor_type = $n` |
| `actor_id` | An `acc_`, `usr_`, `key_` or `agt_` ID | `actor_id = $n AND actor_type = <the type its prefix names>`; with `actor_type` also sent, the two must agree |
| `action` | Exact: `^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,2}$`. Family: `^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)?\.\*$` | Exact: `action COLLATE "C" = $n`. Family: `action COLLATE "C" >= $n AND action COLLATE "C" < $m`, where `$n` is the text before the star (it ends in a dot) and `$m` is the same text with that last dot replaced by `/` (the next character after a dot) |
| `target_type` | `^[a-z][a-z0-9_]{0,62}$` | `target_type = $n` |
| `target_id` | 1 to 255 characters; needs `target_type` | `target_id = $n` |
| `occurred_from` | RFC 3339 with an offset, at most six fraction digits | `occurred_at >= $n` |
| `occurred_until` | The same, later than `occurred_from` | `occurred_at < $n` |
| `request_id` | A `req_` ID | `request_id = $n` |

A query parameter this table does not name is ignored, as on the other lists.

**The list query**: `AuditQuery` builds the `WHERE` clause from fixed text fragments, one per sent filter, with every value as a parameter; no value is ever put into the SQL text. It adds the keyset condition `(occurred_at, id) < ($a, $b)` when a cursor came, orders by `occurred_at DESC, id DESC`, and fetches `limit + 1` rows. The cursor carries two keys, `occurred_at` with microseconds and the `aud_` ID; `page.AfterKeys(2)` checks the count and a key of the wrong kind throws `PageRequest.InvalidCursor()`. Because the cursor's fingerprint covers the query string (spec 0006), a cursor never works with other filters.

**Reading**: plain Npgsql on the app login's data source, in a transaction that opens with `SET TRANSACTION READ ONLY`, then sets `statement_timeout` to `Audit:QueryTimeout` through `StatementLimit`, whose commands wait 5 seconds longer than the server (amended 2026-12-31). Only a `PostgresException` with SQLSTATE `57014` (the server cancelled the query) maps to `503` `audit_event.query_timeout`; a client that goes away raises `OperationCanceledException`, which is never turned into a `503`.

**Errors** (`AuditErrors`, registered with `AddErrors`):

| Code | Status | Description | Hint |
|---|---|---|---|
| `audit_event.not_found` | `404` | No audit event has this ID | Check the ID. An old event may have been trimmed if a retention time is set |
| `audit_event.query_timeout` | `503` | The audit query took too long and was stopped | Add `occurred_from` and `occurred_until`, or another filter, and try again |

### Events

| Event | Written by | Payload | Audit target and diff |
|---|---|---|---|
| `audit_log.trimmed` | `AuditTrimJob`, once per trim transaction that removed rows | `AuditLogTrimmed`: `removed` (integer), `cutoff` (timestamp) | Target type `audit_log`, no target ID; `{"before": null, "after": {"removed": n, "cutoff": "<time>"}}` |

It has no organization and no project, and its actor is `system`. Summary: "Old audit events were removed". Description: "Written each time the retention trim removes audit events older than the configured retention."

### The trim job

- Kind `audit.trim`, payload `NoPayload`, `MaxConcurrency = 1`, `Timeout = 30 minutes`, schedule `23 * * * *` in UTC, registered by `AddOrvanoAudit` with `AddJob` and `AddSchedule`.
- `Audit:Retention` not set: return at once.
- Read the clock once: `cutoff = now - Retention`.
- Up to 10 times: open one transaction on the app login; call `SELECT core.trim_audit_events($cutoff, 5000)` up to 20 times, stopping after a call that returns fewer than 5,000; add the counts. When the sum is above zero, write `audit_log.trimmed` and its audit row with that sum and `cutoff`, using `now` as `occurred_at`, then commit through `ChangeCommitter` like the other jobs; when it is zero, roll back. Stop the loop after a transaction that removed fewer than 100,000 rows.
- After each committed transaction: add the sum to `orvano.audit.rows_trimmed` and log it. When all 10 transactions were full, log the warning; the next hour goes on.
- The job runs as `system` (the job runner sets it). It is safe to repeat: a second run finds nothing older than the cutoff. Two `orvano` processes trimming at once are safe too: each deletes only rows it locked, and each transaction records its own count.

### The coverage check

`AuditCoverage` in the integration tests' `Support/`, hooked into `OrvanoAppFactory` only (`PipelineTestHost.Create` returns an `OrvanoAppFactory`, so pipeline tests are covered too):

- **Start snapshot**: when the factory's host has started and `Readiness` reports the database ready, it reads, on a fresh `NpgsqlDataSource` from its owner connection string, the IDs of every event already in `core.outbox_events` and `core.events`, and keeps them. A `PostgresFixture` database is shared by every factory of a test class, so this is what keeps one test's leftovers out of another's check.
- **Check**: `AssertAsync` runs, on the owner login:
  ```sql
  SELECT DISTINCT e.type FROM (
    SELECT id, type, occurred_at FROM core.outbox_events
    UNION ALL
    SELECT id, type, occurred_at FROM core.events
  ) e
  WHERE NOT (e.id = ANY($1))
    AND e.type NOT LIKE 'probe.%'
    AND NOT (e.type = ANY($2))
    AND NOT EXISTS (
      SELECT 1 FROM core.audit_events a
      WHERE a.action = e.type AND a.occurred_at = e.occurred_at)
  ```
  and throws with the list when it returns a row. `$1` is the start snapshot. `$2` is `AuditCoverage.ProbeTypes`: the test only types that do not start with `probe.` (today the planted `x.y` and `x.y.z` of the contract and outbox tests; a test that plants another one adds it there).
- **Hook**: the factory overrides `DisposeAsync`, and `Dispose(bool)` runs the same path, so tests using `using` and `await using` are both covered. It runs the check only when the host was built (`_watch` set), the database was ready, and `Skip` was not called; then it disposes as before. A failed check throws from dispose, which fails the test.
- `AuditCoverage.Skip(reason)` on a factory turns the check off for a test that writes an event by hand; the reason is required, as with `ContractCheck.Skip`.
- It matches on `occurred_at` because every change passes one clock read to the event and the audit row (spec 0005). Events removed by `events.trim` during a test are not checked; that is a miss, never a false failure.

### Console

Design source: the design system in `docs/design/design-system/` and the existing pages (Members, project Settings); there is no mockup for this page.

**Page** (`/console/audit-log/`, title and description from `auditLogItem`):
- Header row: the title, the description, "Updated <time>" (the list query's `dataUpdatedAt`, in local time) and a "Refresh" button.
- Filter bar: Project (a select: "All projects", then every current project by name; a `project_id` from the address that is not among them shows as an extra option with its ID and "deleted"), Actor type (a select: "Anyone", "Member", "API key", "Agent", "Function" (2026-12-31), "App user", "System", "Not signed in", for `account`, `api_key`, `agent`, `function`, `user`, `system`, `anonymous`), Action (a text field, placeholder `api_key.created or api_key.*`), Time (a select: "All time", "Last 24 hours", "Last 7 days", "Last 30 days", "Custom", where Custom shows From and To fields in local time), "More filters" (a popover with Actor ID, Target type, Target ID, Request ID) with a count of the ones set, and "Clear filters" when any is set.
- Table columns: Time (local date and time to the second, with the UTC time as its title), Actor (the type label as text with its icon, then the stored name; "System" and "Not signed in" have no name), Action (the raw string in the mono font), Target (the type, then the ID shortened in the middle), Project (the project's name; its ID and "deleted" when it is not in the project list; "Instance" when the row has none).
- Each row has one real control, the action as a link to `?event=<id>`; a mouse click anywhere on the row does the same.
- Under 640px the table shows Time, Actor and Action only.
- "Load more" under the table while `next_cursor` is set; the number of rows shown is announced in a polite live region.

**Address**: the filters use the API's parameter names (`project_id`, `actor_type`, `actor_id`, `action`, `target_type`, `target_id`, `request_id`), plus `range` (`24h`, `7d`, `30d`) or `occurred_from` and `occurred_until` for Custom, plus `event`. Custom times are typed in local time but always stored in the address and sent to the API as UTC with `Z` (no `+hh:mm`, which a query string would turn into a space), URL encoded, at most six fraction digits. `filters.ts` parses the address with Zod using the grammars of the filter table; while any value fails, it shows the error on its field and the list query is disabled. Changing a filter replaces the history entry; opening and closing the sheet pushes one.

**Data**:
- `useAuditEventsQuery(filters)` is a TanStack infinite query on `GET /v1/audit_events` with `limit=50`. A relative `range` is resolved to a fixed `occurred_from` once, when the filter is applied or Refresh is pressed; that value is part of the query key and is sent unchanged with every page, so "Load more" keeps the same query string and the cursor stays valid.
- Focus refetch (AC-19): `refetchOnWindowFocus: (query) => query.state.data?.pages.length === 1 && !eventOpen`. Refresh resets the query (back to the first page) and resolves `range` again.
- `useAuditEvent(id)` reads the event from the loaded pages when it is there, else calls `GET /v1/audit_events/{id}`.
- Project names come from `useAllProjects()`, a new helper in `src/projects/projects.ts` that walks every page of `GET /v1/projects` (the existing `useProjectsQuery` loads only the first page). A `project_id` not in the full list is shown as deleted.
- Everything goes through `apiFetch`. The page first checks `hasRole(useRole(), "admin")` and renders the admin only message without calling.

**Sheet** (title "Audit event", description the action):
- Fields: Time (local and UTC), Actor (type label, name, ID), Action, Target (type and ID), Project, IP address, Request ID, Event ID. IDs have a copy button with an accessible name.
- Changes: a table Field, Before, After over every key in `before` or `after`. A string shows as text, anything else as compact JSON, a missing side as a dash with the hidden text "not set". `before` `null`: the heading "Created with" and no Before column. `after` `null`: "Removed" and no After column. No diff: "No field changes were recorded for this event.".
- Actions: "Filter by this actor" (sets `actor_id` and clears `actor_type`; for `system` and `anonymous` sets `actor_type` and clears `actor_id`), "Filter by this target" (sets `target_type`, and sets `target_id` when the row has one or clears it when not), "Filter by this request" (shown when the row has a request ID; sets `request_id`). Each keeps every other filter, closes the sheet and clears `event`.
- Closing returns focus to the row's link through `onCloseAutoFocus`, or to the Refresh button when that row is no longer shown.

### Value sourcing

| Action | Value produced / displayed | Source |
|---|---|---|
| List, get | `id`, `occurred_at`, `action`, `organization_id`, `project_id`, `request_id` | The row's columns, formatted as their ID types |
| List, get | `actor.type` | `actor_type`, parsed as `AuditActorType` |
| List, get | `actor.id` | `actor_id` formatted by type: `AccountId`, `UserId`, `ApiKeyId`, `AgentTokenId`; `null` for `system` and `anonymous` |
| List, get | `actor.name` | `actor_name` as stored |
| List, get | `target.type`, `target.id` | `target_type`, `target_id` |
| List, get | `diff` | The `diff` column parsed as `AuditDiffBody` |
| List, get | `ip` | `host(ip)`, the address with no mask |
| List | The order and the cursor keys | `occurred_at` (microseconds) and `id` of the last kept row |
| List | Which rows an admin sees | All rows; no organization or project is taken from the caller |
| List, get | The statement timeout | `Audit:QueryTimeout` |
| `actor_id` filter | The actor type to match | The prefix of the sent ID |
| Family filter | The upper bound `$m` | The prefix with its final `.` replaced by `/` |
| Trim | `cutoff` | The job's one clock read minus `Audit:Retention` |
| Trim | The 90 day floor | The literal in `core.guard_audit_events` and `core.trim_audit_events`, against the database's `now()` |
| Trim | `removed` | The sum of the function's return values in that transaction |
| Trim record | `occurred_at`, actor | The job's clock read; `system` from the job runner |
| Coverage check | The event types to skip | `AuditCoverage.ProbeTypes` |
| Console, Project column | The project's name | Every page of the project list (`useAllProjects`), matched by `project_id` |
| Console, "Updated" | The time | The list query's `dataUpdatedAt` |
| Console, "Load more" | `occurred_from` of a relative range | The value fixed when the filter was applied or Refresh pressed, kept in the query key |
| Console, Actor column | The label of a type | The fixed map in `actor-label.tsx` |
| Console, Time column | Local time | The browser's time zone; UTC from `occurred_at` |
| Console, "Last 24 hours" | `occurred_from` | The browser's clock when the query is made |
| Console, sheet | The event | The loaded pages by ID, else `audit_events.get` |

### Key invariants

- No statement changes an audit row. No row younger than 90 days ever leaves. Older rows leave through `core.trim_audit_events` (or by hand by the owner, which is outside the threat model).
- A trim transaction that removed rows contains its own `audit_log.trimmed` event and audit row.
- The app login holds `SELECT` and `INSERT` on `core.audit_events` and nothing else; project roles hold nothing.
- Only files under `Orvano.Infrastructure/Audit/` read the table.
- A `diff` is `null` or has exactly `before` and `after`.
- Every event has an audit row with the same action and time (proved in tests, not in production).
- The list order is total (`occurred_at`, then `id`), so a cursor walk never repeats or skips a row.
- No filter value reaches the SQL text.

### Security model

- **Who reads**: an admin with a console session, on both endpoints. Developers, viewers, keys and anonymous callers are refused (AC-7). The page hides itself from other roles, and the server refuses them anyway.
- **What is in a row**: names (in actor names and some diffs), emails (in some diffs, spec 0011), IP addresses and request IDs. That is why reading is admin only. Diffs never hold a secret (specs 0005, 0009, 0013); this feature adds no new writer.
- **What "cannot be changed" promises**: no code path in Orvano and no ordinary SQL statement edits a row or removes one younger than 90 days, whichever login runs it; a stolen app login can at most trim rows older than 90 days. It promises nothing about rows added: a stolen app login can insert forged or backdated rows, so the log proves what was not removed, not that every row is genuine. It does not protect against a person who holds the owner password or superuser rights: they can drop the triggers. A self hoster who needs that ships the rows elsewhere; a stronger proof (hashed checkpoints) is a follow up. The docs page says all of this.
- **No project wall**: the table is exempt because admins read across projects. The allow list test keeps every other folder from naming it, so no later feature can leak rows by accident.
- **Injection**: filters are validated against fixed grammars and always sent as parameters; the action family bounds are built from text that already passed the grammar.
- **Abuse**: the endpoints sit in the normal rate limit tier of a session caller; the statement timeout bounds what one query can cost.
- **Compliance**: emails, names and IP addresses are personal data. `Audit:Retention` is the control for how long they are kept; with it unset they are kept for ever, and the docs page says so. No regulated data.

### Configuration required

| Setting | Default | Rule |
|---|---|---|
| `Audit:Retention` | not set (keep for ever) | A time span of at least 90 days when set (`Audit__Retention=180.00:00:00` in Compose) |
| `Audit:QueryTimeout` | 5 seconds | 1 to 60 seconds |

`AuditOptions` is bound and checked with `ValidateOnStart`; a bad value stops startup and names the setting. No secret and no new service.

### Observability

- Meter `Orvano.Audit` (`AuditMetrics`, name in a `const string MeterName`): counter `orvano.audit.rows_trimmed`.
- Logs: one `Information` line per trim transaction (rows, cutoff), one `Warning` when a run stops at its limit, one `Warning` when a query hits the timeout (with the names of the filters that were set, never their values).

### Docs site

`/docs/start/audit-log/`: what an audit event holds, that only admins read it and where, each filter with one sample call (checked by the docs build like the API keys page), how to read a diff, what immutability promises and what it does not, how to set `Audit:Retention` and what the 90 day floor means, and that agents will read it once agent tokens exist.

### Critical test scenarios

- Immutability (`AuditImmutabilityTests`, against existing rows so the row triggers fire): as the app login, update, delete and truncate fail with `42501`; as the owner, update, delete and truncate (also `TRUNCATE … CASCADE`) fail with `23001`; as the owner with `orvano.audit_trim` set by hand, a delete of a fresh row fails and a delete of a 100 day old row succeeds (the documented limit); the grants on the table are exactly `SELECT` and `INSERT`, verifies **AC-1**
- Diff check: inserts with `{}`, `{"before": null}`, `{"before": null, "after": null, "x": 1}`, `{"before": 1, "after": "x"}` and an array fail with `23514`; `null` and the right shape pass; the existing suite (every write site) stays green, verifies **AC-2**
- Happy path (`AuditListTests`): create, rename and delete a project and a key, then list; newest first; every field; walk with `limit=2` while another change commits between pages and see each first call row once, verifies **AC-3**
- Filters (`AuditFilterTests`): one test per filter and one with four together; `api_key.*` matches `api_key.created` and not `api_keyx.created`; the time bounds are inclusive and exclusive as written, verifies **AC-4**
- Bad filters: each case of AC-5 gives `400` `request.validation_failed` with the field and its code, never `id.invalid`; three bad filters at once give three field errors; a deleted project's ID and an unused action give an empty page, verifies **AC-5**
- Single read: found, unknown, malformed, wrong kind, verifies **AC-6**
- Access: viewer, developer, no session, a key; `RoleCoverageTests` and the role matrix; no audit row and no event after reads, verifies **AC-7**
- Actors: a failed sign in row reads as `anonymous`; a job's row as `system`; a key's row with `key_…` and its name, verifies **AC-8**
- Gone things: delete a project and remove a member, then filter by the project and read the member's rows, verifies **AC-9**
- Coverage (`AuditCoverageTests`, on a database of its own from `CreateDatabaseAsync()`): a host that writes a product event with no audit row fails on dispose and names the type; a probe type passes; `Skip` passes; an unmatched event left by an earlier host on the same database does not fail a later host; the full suite is green, verifies **AC-10**
- Retention off: rows 400 days old stay after the job runs; nothing is written, verifies **AC-11**
- Retention on (`AuditTrimTests`, `PipelineTestHost` with a `ManualClock` started at the database's `now()`, rows planted by the owner relative to that same `now()`): rows at 200, 130 and 30 days with a retention of 120 days; the first two go, one `audit_log.trimmed` event and audit row carry `removed: 2` and the cutoff; a second run writes nothing; 12,000 old rows go in one transaction with one record, verifies **AC-12**
- Floor: the function called with a cutoff of now removes only rows older than 90 days; `Audit:Retention` of 30 days stops startup naming the setting, verifies **AC-13**
- Timeout: with `Audit:QueryTimeout` of 1 second while the owner holds `LOCK TABLE core.audit_events IN ACCESS EXCLUSIVE MODE` in another transaction, the list answers `503` `audit_event.query_timeout`; 0 and 61 seconds stop startup, verifies **AC-14**
- Catalog and allow list: the seven index names exist; a planted file naming the table fails `AuditTableAllowListTests`; the wall exempt list names the table, verifies **AC-15**
- Console (`audit-log.spec.ts`, mocked API): the table and its states; a non admin; each filter into the call's query and the address; a reload keeps them; a bad action shows its message and sends nothing; "Last 7 days" then "Load more" sends the same `occurred_from` on both pages; a Custom range is sent as UTC `Z`; the sheet from a row and from a cold `?event=` address; the three "Filter by" actions keep the other filters and clear the conflicting one; a `404` event and a malformed `event`; a project past the first page of projects shows its name; Refresh and the focus rule; keyboard and focus return; axe in light and dark, verifies **AC-16** to **AC-20**
- Contract: the export check and `ContractCases`, verifies **AC-21**
- Docs, deploy and smoke: the docs build with its sample, the smoke test's read, verifies **AC-22**
- Metrics: `TelemetryMeterTests` knows `Orvano.Audit`; a trim makes a measurement, verifies **AC-23**

### Handed to later specs

| Feature | What it takes from here |
|---|---|
| Agent tokens and MCP | The read path for agents, bound to the token's project, and where the issuing person is stored on a row |
| Rows API and other high volume writers | Whether every data row change writes an audit row, and with it whether seven indexes and one table still fit (monthly partitions were weighed here and left out) |
| Webhooks | Sending audit events to outside systems |
| Any feature that adds an organization | The rule for which organization's rows an admin sees |
| Every later feature | Its events need audit rows (the coverage check), its diffs come from `AuditDiff`, and its actions and targets show on the page with no console change |

## Build plan

Tracer Bullet: first one thin thread from the table to the page, then each strand thickened.

1. The thread: regenerate `InitialCore` with the append only grant set and the default index; `AuditEvent` and its wire types with the actor mapping; `AddOrvanoAudit` with `audit_events.list` (order, cursor, no filters) under the admin mark; the table on the allow list and the wall exempt list; the console page with the five column table, its states, "Load more" and the admin only message; the contract export, satisfies **AC-3**, **AC-7**, **AC-8**, **AC-9**, **AC-15**, **AC-16**
2. Immutability and the diff shape: the guard function and three triggers, `ck_audit_events_diff`, `AuditDiff` moved to Infrastructure with every write site in *Diff builder* switched to it (every diff that held one side gains the other as `null`), the `DatabaseStartupTests` grant line, and the tests for both, satisfies **AC-1**, **AC-2**
3. Filters and the single read: `AuditFilters` and `AuditQuery` with the six other indexes, the bad filter answers, the timeout and `AuditOptions`, `audit_events.get` and `AuditErrors`, satisfies **AC-4**, **AC-5**, **AC-6**, **AC-14**, **AC-15**
4. The console filters and sheet: `useAllProjects`, the filter bar and "More filters", filters in the address with the fixed relative range, the sheet with `?event=`, the "Filter by" actions, Refresh and the focus rule, keyboard and axe, satisfies **AC-17**, **AC-18**, **AC-19**, **AC-20**
5. Coverage: `AuditCoverage`, the start snapshot and dispose hook in `OrvanoAppFactory`, `Skip`, the probe list, and whatever the check finds in the existing suite fixed or marked with a reason, satisfies **AC-10**
6. Retention: `core.trim_audit_events`, `AuditTrimJob` with its schedule, `AuditLogTrimmed`, the floor and the startup rule, the metric and the logs, satisfies **AC-11**, **AC-12**, **AC-13**, **AC-23**
7. Hardening, docs and close: the role matrix rows, `ContractCases`, the docs page with its sample, `deploy/README.md`, the smoke test, and the amendments to specs 0005, 0008, 0010, 0013 and the design spec, satisfies **AC-21**, **AC-22**

## Consequences

**Positive**:
- The audit log becomes something an admin can use: every change is findable by who, what, where, when and which request.
- Recent history is safe from application bugs and from a stolen app credential, with no new moving part.
- Later features get audit reading for free and cannot forget their audit row without a red build.
- A self hoster controls how long personal data in the log is kept.

**Negative / tradeoffs**:
- Seven indexes make every audit insert cost more, and every change in the product writes one. This is fine at today's volume and must be measured again before the Rows API writes a row per data change.
- The triggers stop mistakes and app level attacks, not a person with the owner password, and they do not stop a stolen app login from inserting forged rows. The spec says so plainly, and the docs must too.
- The 90 day floor is fixed in SQL. A self hoster who must keep less (a strict privacy rule) cannot, short of a new baseline.
- Agents and keys cannot read the log yet, although the design spec says agents can query it; that promise now waits for agent tokens.
- The coverage check runs in tests only. An event written without its audit row by a path no test runs would not be caught.
- With no facets endpoint the Action filter is a text field: the admin has to know or copy an action name.
- Before v1.0 this regenerates `InitialCore`, so dev and test databases are recreated once more.

**Neutral**:
- `Orvano.Infrastructure` gains its second set of product endpoints (after the contract ones) and a new grant set, append only.
- `AuditDiff` moves; three modules change one `using` and a few call sites.
- A trimmed log has a visible gap, marked by `audit_log.trimmed` rows.
- The Projects module no longer matches the design spec's folder note; the note is amended.

## Follow-up

- [ ] Measure audit insert cost with all seven indexes before the Rows API is designed, and decide there whether data row changes are audited at all.
- [ ] Decide the agent read path (scope, project binding, MCP tool) in the agent tokens spec.
- [ ] Consider hashed checkpoints with a verify command if a self hoster needs proof against the database owner.
- [ ] Consider a way to offer known actions in the Action filter (from the events catalog in the contract) once the page is in use.
- [ ] Spec 0013's follow up on trimming dead key rows is unblocked: audit rows carry the key's name.
- [x] `/sync`: record the audit coverage rule and the audit table allow list in `AGENTS.md` and `server/AGENTS.md`.
