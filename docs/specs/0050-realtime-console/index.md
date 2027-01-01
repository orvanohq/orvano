# 0050. Realtime console: a connection count from process memory, and an audited live event inspector that reads the event log

**Date**: 2026-12-10
**Status**: Accepted

## Summary

The console's Realtime page gains two things. A **Connections** panel shows how many sockets are signed in to the project right now (by caller kind, with their subscriptions and presence members), counted from the memory of the server process that answers, like presence. A **Live events** inspector shows the row, file and account events realtime sends, as a server key subscribed to every channel would get them, read from the shared event log a page at a time behind a signed cursor. The inspector is an operator view that passes table and bucket rules, so it is open to developers and admins only, every start writes an audit row, and it has firm limits (one hour per start, bounded reads, a few at once per process) so it can never weigh on the server.

## Requirements

**User stories**:
- As a developer building on Orvano, I want to watch the events my app's realtime clients would get as they happen, so that I can see a write turn into an event without writing a client.
- As a developer, I want to narrow the stream to one table, one row, one bucket or the account channel, and to created, updated or deleted only, so that I can find the event I care about.
- As a developer, I want to pause the list to read it, clear it, and start again, so that a busy project does not scroll away under me.
- As a viewer, I want to see how many clients are connected, so that I know whether realtime is in use, without being able to watch every row change.
- As an admin, I want every start of the inspector in the audit log, so that I can see who watched the project's data stream and when.
- As an operator, I want the inspector bounded in time, rate and size, so that a forgotten console tab never loads the server.

**Acceptance criteria**:
- **AC-1**: `GET /v1/realtime/stats` (`realtime_stats.get`, `management`, `.RequiresRole(Viewer)`, `.RequiresProject()`, `.AllowsAgents(ApiScopes.RealtimeRead)`, MCP tool `get_realtime_stats`) answers `200` `RealtimeStats`: `connections` (the project's connections in state `ready` on this process), `callers` (`users`, `guests`, `api_keys`, `agents`, each a count of those connections; they sum to `connections`), `subscriptions` (every subscription those connections hold, data and room channels alike), `presence_members` (the project's tracked presence members on this process), `scope` (always `"process"`) and `measured_at` (the server clock when it counted). A project with no connection answers all zeros. It reads only process memory: no SQL, no log read, no audit row. One pass over the project entry's connection array (an immutable snapshot) takes each connection's `Snapshot()` (state, caller kind and subscription count, read together under that connection's own gate, never the entry's), so the kinds always sum to `connections`; `presence_members` is `ProjectEntry.Rooms.MemberCount`. A project this process holds no entry for answers zeros. Each socket counts once (a user with two sockets is two connections, and a presence member is one tracked socket). `callers.api_keys` counts every API key caller. The answer carries `Cache-Control: no-store`.
- **AC-2**: Sockets of another project, sockets still in `awaiting_auth` or `checking`, and sockets in `closing` are never counted. Two connections on one process and one on another give `2` from the first and `1` from the second (the count is the answering process's, which the docs and the console say).
- **AC-3**: `POST /v1/realtime/inspector` (`realtime_inspector.open`, `management`, `.RequiresRole(Developer)`, `.RequiresProject()`, `.IgnoresIdempotencyKey()`, no agent mark, no MCP tool, no body) answers `200` `RealtimeInspectorSession`: `cursor` (an `ins_` cursor at the log head read now, *Cursor*), `opened_at`, `expires_at` (`opened_at` plus `Realtime:InspectorLifetime`, default 1 hour), `poll_interval_ms` (`Realtime:InspectorPollInterval`, default 1,000), `max_events` (`Realtime:InspectorMaxEvents`, default 100). Before it answers it writes the audit row `realtime_inspector.opened` (target type `project`, target ID the project, `diff` `{"before":null,"after":{"expires_at":...}}`) in its own transaction on the app login with no outbox event (a named exception, like `sql_query.ran`); a row that cannot be written answers `500` and no cursor (fail closed). With `Orvano-Dry-Run: true` it checks access, writes no audit row and answers `cursor` `null` with the same other fields. A console session needs `Orvano-Csrf` as on every `POST` (a CLI login caller needs none, spec 0031). The dry run passes the same role, project and CSRF checks (they run before the handler), takes no read slot and reads no head; its `opened_at` and `expires_at` come from the clock. The open ignores `Idempotency-Key`, so a repeated `POST` is a second start and writes a second audit row, on purpose.
- **AC-4**: `GET /v1/realtime/inspector/events?cursor=&limit=&channel=&types=` (`realtime_inspector.read`, `management`, `.RequiresRole(Developer)`, `.RequiresProject()`, no agent mark, no MCP tool) answers `200` `RealtimeInspectorPage`: `events` (oldest first), `cursor` (the next cursor), `caught_up` (`true` when the read reached the log head; `false` means read again at once) and `gap` (`true` when events were skipped, AC-7). Each event is `id`, `type`, `topic`, `occurred_at`, `channels` and `data` (and `truncated: true` only when cut; the field is left out otherwise, as on the socket), with exactly the `type`, `topic` and `data` a bypass subscriber (a server key) of that channel receives over the socket, built by the same `EventDelivery` body code: created `{table, row}`, updated `{table, row, changed}`, deleted `{table, row: {id}}`, file created `{file}`, updated `{file, content_replaced}`, deleted `{file_id, bucket, bucket_id}`, over `Realtime:MaxEventBytes` the short form with `truncated: true`; account events carry their payload without `session_id` (and no `current`, which has no meaning outside a connection). `channels` lists the channels that would carry it: `db.{table}` and, when the row has a UUID `id`, `db.{table}.{row id}`; `storage.{bucket}` with the bucket from the envelope's `resource`; or `account`. An event whose payload lacks what its type promises (no `table` or `row` object, no `file` object or `resource`, no parsable `user_id` on an account event) is skipped, as the dispatcher skips it. Only the 13 event types realtime delivers appear (`db.row.created`, `updated`, `deleted`; `storage.file.created`, `updated`, `deleted`; `user.updated`, `user.email_verified`, `user.password_changed`, `user.identity_linked`, `user.identity_removed`, `user_session.created`, `user_session.ended`), only of the project in `Orvano-Project`, in log order, each once across consecutive reads.
- **AC-5**: Filters. `channel` (optional) is one channel in the socket's grammar (spec 0042 *Channels*): `db.{table}` keeps that table's row events, `db.{table}.{row id}` that row's, `storage.{bucket}` that bucket's file events, `account` the account events; `presence.*`, `broadcast.*` and anything that breaks the grammar answer `400` `request.validation_failed` on `channel`. `types` (optional) is a comma separated list of 1 to 13 distinct types from AC-4's list; an unknown, repeated or empty entry answers `400` on `types`. A filter that can match nothing (a table or bucket that does not exist, or `types` of another channel kind than `channel`) is not refused: it answers empty pages, since checking existence would need a schema read. `limit` is 1 to `InspectorMaxEvents` (default `InspectorMaxEvents`), else `400` on `limit`. A missing `cursor` answers `400` on `cursor`. Filters only narrow: the cursor moves past events a filter drops, so changing filters between reads never replays or skips an event the new filters keep, after the read where they changed.
- **AC-6**: Cursor. An `ins_` cursor binds the project and the caller (the account, or for a CLI login the approving account, by actor type and ID): any other project, account or a forged, cut or altered cursor answers `400` `realtime.inspector_cursor_invalid`, the same answer for all, and never says which part failed. A cursor whose session started more than `InspectorLifetime` ago answers `410` `realtime.inspector_expired`; every cursor a read returns keeps its session's `opened_at`, so a session cannot be stretched by reading. The cursor text never shows the log position.
- **AC-7**: Gaps and catch up. A cursor whose next event the log no longer holds (with tail `T` and head `H` read at the start of the read: `T > 0` and `P < T - 1`, or `T = 0` and `P < H`, the log trimmed empty), whose position is above `H` (a restored database), or that was issued more than `Realtime:InspectorCatchUp` ago (default 10 minutes, for a tab that was paused or hidden) answers `events: []`, `gap: true`, `caught_up: true` and a cursor at the head: the client is told it missed events instead of reading back a long stretch. Otherwise one read scans at most `Realtime:InspectorMaxScan` log positions (default 10,000) after the cursor and answers `caught_up: false` when it stopped short of `H`, with the cursor where it stopped. `caught_up` is relative to the `H` read before the window query (events landing after it come on the next read). An event trimmed between the tail read and the window read is lost without a gap flag; the next read sees the trim.
- **AC-8**: Limits. One read returns at most `limit` events and stops early when its events would pass `Realtime:InspectorMaxReadBytes` (default 1 MiB; at least one event is always returned so the cursor moves), answering `caught_up: false`. At most `Realtime:MaxConcurrentInspectorReads` reads (default 4) run at once per process, and at most one per account (a second read of the same account while one runs answers `503` at once, so one person's tabs cannot hold every slot); a read that cannot start within 1 second answers `503` `realtime.inspector_busy` with `Retry-After: 1`. A read's log query has `Realtime:InspectorReadTimeout` (default 5 seconds; from 2026-12-31 a value above Npgsql's 30 second default holds too); past it the read answers `503` `realtime.inspector_busy`. Both endpoints count on the `/v1` rate limit like any session call (the signed in tier, `Api:RateLimits:User`, default 600 a minute: a one second poll, the 5 second stats read and the rest of the page fit well inside it). The inspector holds no state between reads (no session table, no bookmark), so an abandoned inspector costs nothing.
- **AC-9**: Access (Beta). A viewer gets `403` `auth.role_required` from `open` and `read`, even with a developer's live cursor; an account with no membership gets `403` `auth.forbidden`; a developer of the organization asking about a project that is not in it gets `404` `project.not_found`; an end user token and an API key get `403` `auth.forbidden` (`management` surface); no credential gets `401` `auth.required`; an agent token gets `403` (no agent mark). A CLI login of the same account is the same caller: its cursor and the console's work for each other. The role is read on every read, so a developer demoted to viewer, or removed, is refused on the next read with the cursor still in hand.
- **AC-10**: Isolation and data minimization (Beta). Over real writes: events of project Y never appear in an inspector of project X, including a table and a bucket of the same name; no event carries an actor, `old_owner_id`, a deleted row's values or a session ID; `db.row.left` and `storage.file.left` never appear (a bypass view sees every owner); presence, broadcast and every other event type (control events, `migration.applied`, room rule events) never appear.
- **AC-11**: Silence. A read writes nothing (no row, event, audit row or touch), the stats read writes nothing, and a dry run open writes nothing; only a real `open` writes, and only its audit row. No log line or metric Orvano writes holds a cursor, a filter value, a row value or an event payload (a proxy's access log may record the query string; the cursor is bound to one account and dies within the hour, which the docs say). The meter `Orvano.Realtime` gains `orvano.realtime.inspector.reads` (counter, tag `outcome`: `ok`, `gap`, `busy`, `expired`, `invalid`) and `orvano.realtime.inspector.events` (counter of events returned).
- **AC-12**: Console, Connections. `/console/project/realtime/` shows a Connections section to every role: the connection count, then users, guests, API keys and agents, subscriptions and presence members, with "Counted on the server that answered" and the time of the count; it reads `realtime_stats.get` every 5 seconds while the page is visible and stops while it is hidden. Loading, error (with Retry) and zero states are distinct.
- **AC-13**: Console, Live events. Developers and admins see a Live events section with **Start**; viewers see a note that live events need the developer role, and no control. Start calls `open`, then reads every `poll_interval_ms` (at once while `caught_up` is false, at most 5 reads in a row, then it waits one interval) and shows events newest first in a table (time, event type, channel, a short summary: the row or file ID, or the user ID) of at most 500 rows, dropping the oldest with a visible note. **Pause** stops reading and freezes the list; **Resume** reads on from the cursor (a gap shows a divider row: "Events were skipped while the inspector was paused or behind"). **Clear** empties the list and keeps reading. **Stop** ends reading and forgets the cursor. A Channel field (checked against the channel grammar before it is sent, with an inline error) and an Events select (All, Created, Updated, Deleted, Account) apply on submit and clear the list, reading on from the cursor. Choosing a row opens a sheet with the event's fields and its `data` as formatted JSON. Reading stops while the tab is hidden and resumes when it is visible. `410` shows "The inspector stopped after an hour" with Start again; `503` and `429` wait `Retry-After` and retry, saying so; other failures stop with the error and Start again. Leaving the page stops reading.
- **AC-14**: Accessibility. Both sections meet WCAG AA in both themes: every control is labelled and keyboard reachable with a visible focus ring; the inspector's state (Live, Paused, Stopped, Catching up, Busy, Expired) shows as text, not color alone, in one `role="status"` region that changes only when the state changes (events themselves are never announced); new rows do not animate under reduced motion; the table has a caption and column headers. Playwright axe scans pass with reduced motion for the viewer view, the developer view with events, paused and the event sheet.
- **AC-15**: Contract and docs. `contract/openapi.json` gains the three operations, `x-mcp` on `realtime_stats.get`, and `contract/errors.yaml` the three `realtime.inspector_*` codes; `contract export --check` and `generate --check` pass after regenerating the SDKs. The docs site gains `/docs/realtime/console/` (the Connections count and what "process" means, the inspector's operator view and who may use it, the audit row, filters, cursor, gaps, limits, and what it never shows) with a compiled TypeScript sample `realtime-inspector.ts` that opens an inspector and polls it from the console's own address, and the sidebar test lists the page.

## Decision

**Chosen option**: Option 2: an audited operator view read from the event log by short polls behind a signed cursor, and a connection count from process memory.

The console reads `realtime_stats.get` for the count, and for the inspector opens a session (`realtime_inspector.open`, developer, one audit row) and polls `realtime_inspector.read` with the cursor it returns; the server reads the project's window of `core.events` through `IEventLog.ReadProjectWindowAsync` and builds each event with `EventDelivery`'s bypass body, so the inspector shows exactly what a server key's socket would get.

**Implementation skills**: `dotnet-webapi` (`dotnet/skills`, `.claude/skills/dotnet-webapi/`) · `testcontainers-dotnet` (`testcontainers/claude-skills`, `.claude/skills/testcontainers-dotnet/`) · `tanstack-query` (`tanstack-skills/tanstack-skills`, `.claude/skills/tanstack-query/`) · `shadcn` (`shadcn-ui/ui`, `.claude/skills/shadcn/`) · `playwright-best-practices` (`currents-dev/playwright-best-practices-skill`, `.claude/skills/playwright-best-practices/`)

Calls made here, each with its runner up:

- **The inspector is an operator view that bypasses rules, gated at `developer` and audited per start.** A console account is not an end user and has no place in a table's rules, so "as the operator" can only mean the bypass view; members already bypass on every `management` read (spec 0030). It is gated at `developer`, like the SQL console (spec 0039), because it is a continuous feed across every table, bucket and user at once, not a page of one table; and since `Authorize` refuses every `POST` from a viewer, an open for viewers would need a `GET` that writes. One audit row per start, not per read, records who watched and when without filling the log with a row a second. Runner up: open to viewers (they read every row through the twins already), which would need the start to be a `GET` with a side effect.
- **Short polls of the shared log, not a socket or a stream.** The console can only call `management` endpoints through its transport, a browser `EventSource` cannot send `Orvano-Project`, and the realtime socket reads no cookie by design (spec 0042, no ambient credential). Reading `core.events` by project and position (the read spec 0046 already added) works on any process, survives a restart, needs no per session server state, and is bounded per call. Runner up: a short lived inspector ticket that signs a console session in on the realtime socket as a new caller kind, which is truly live but adds a fourth credential check, a parity test and a bypass caller on the socket.
- **Show what a server key would receive, built by the same body code.** One path for event shapes means the inspector can never show a field the socket hides (actor, `old_owner_id`, deleted values, session IDs) or drift from it. Runner up: show the raw log envelope, which is the audit log's job and leaks the actor.
- **Presence and broadcast are not shown.** They live in one process's memory and are never stored (spec 0044); tapping them would make the console a listener on every room with no rule, and would show only one process's rooms. The count of presence members is shown instead. Runner up: a per process tap of room frames.
- **The connection count is the answering process's.** Realtime keeps no shared state between processes (spec 0042), and spec 0044 already asks a multi process setup to keep a project's sockets on one process; the answer says `scope: "process"` so nobody mistakes it for a cluster total. Runner up: each process writes its counts to a table every few seconds, which adds writes to a feature whose rule is that realtime writes nothing.
- **A stateless signed cursor, like resume's.** `ins_` reuses spec 0046's construction (masked body, `IKeyedHash` tag over the binding) with its own purposes, so the server keeps nothing per inspector and a cursor cannot be moved to another project or account or forged to skip the audited start (without it, any developer could read back the retained log, whose positions are guessable, with no audited start at all). Runner up: a session row per open, which needs a trim and a table.
- **A stale cursor jumps to now with `gap: true`.** A live view that returns from a long pause wants now, and a bounded catch up window keeps one read from walking a day of log. Runner up: always catch up from the cursor, which turns a forgotten tab into a long scan.
- **No row filter in v1.** The socket's equality filters need column types and a schema read; the channel and type filters cover finding an event, and a row channel finds one row. Runner up: reuse `RowFilter`, left as a follow up.

## Rationale

See [rationale.md](rationale.md).

## Feature design

### Where this spec changes earlier documents

- `AGENTS.md`: the named exceptions to the outbox rule gain spec 0050's `realtime_inspector.opened` audit row, written with no event because opening an inspector changes nothing.
- Spec 0042 *Security model* says console sessions cannot connect to the socket: still true. The inspector reads the log over `management` endpoints, never the socket.
- `console/AGENTS.md` (by `/sync`): `src/realtime/` gains the Connections and Live events sections.
- Spec 0014 (audit log) gains an amendment note: `realtime_inspector.opened` is an audit only action with no event (like `sql_query.ran`), so `AuditCoverage` needs no probe entry for it. The audit log page and docs show actions as free text, so nothing else lists it; the audit log docs page names it beside `sql_query.ran` if it lists audit only actions.
- `server/AGENTS.md` (by `/sync`): the Realtime module row gains `Inspector/` and `Stats/`, and the settings line the inspector settings.

### Projects and files this feature creates or changes

| Area | Files |
|---|---|
| Realtime module | `Inspector/` (`InspectorEndpoints`: `realtime_inspector.open` and `.read`; `InspectorCursor`; `InspectorReader`: the window read, filters, bodies, gap and limits; `InspectorGate`: the per process read slots; `InspectorAudit`: the fail closed audit row; `InspectorErrors`), `Stats/` (`StatsEndpoints`: `realtime_stats.get`, `RealtimeStatsReader`), `Dispatch/EventDelivery.cs` (a public `InspectBody` beside `PlanRow` and `PlanFile`, sharing their private builders), `RealtimeOptions` (the inspector settings), `RealtimeMetrics` (two counters), `RealtimeModule.cs` (map and register) |
| Wire | `Orvano.Wire/Realtime/` only if the response records must be shared with the CLI; otherwise they live in the module like `RoomRule` |
| Tests | `RealtimeStatsTests`, `RealtimeInspectorTests` (thread, filters, gaps, limits), `RealtimeInspectorAccessTests` (AC-9, AC-10), `ContractCases` entries, `Orvano.UnitTests` `InspectorCursorTests`; pinned lists (`ApiStartupTests` codes, `ContractCatalogTests` error count, `RoleCoverageTests`, SdkGen `ReaderTests` op counts, MCP tool lists) |
| Console | `src/realtime/connections-section.tsx`, `stats.ts`, `inspector-section.tsx`, `inspector.ts` (the read loop as a hook), `inspector-table.tsx`, `event-sheet.tsx`, `channel.ts` (the channel grammar check), `realtime-page.tsx` (Connections, then Live events, then Room rules); `tests/realtime-console.spec.ts` |
| Docs | `website/src/content/docs/docs/realtime/console.mdx`, `website/samples/typescript/realtime-inspector.ts`, the sidebar entry and its pinned list in `website/tests/docs.spec.ts` |
| Contract and SDKs | `contract/openapi.json`, `contract/errors.yaml`, regenerated SDK management services |

### Data model

No table and no migration. What the feature holds:

| Thing | Holds | Where |
|---|---|---|
| Inspector cursor | version, nonce, masked body (log position, issued at, opened at), 16 byte tag over the body and the binding (project ID, actor type, actor ID) | the client only |
| Read slots | `MaxConcurrentInspectorReads` permits | `InspectorGate`, process memory |
| Audit row | `realtime_inspector.opened`, project, actor, `diff` with `expires_at` | `core.audit_events` (existing) |

### Cursor

`ins_` plus the unpadded base64url of: version byte `1`, an 8 byte random nonce, a 24 byte body (position, issued at in Unix milliseconds, opened at in Unix milliseconds, each a big endian `Int64`) masked with the first 24 bytes of `IKeyedHash.Compute("realtime.inspector.mask", version and nonce)` (an HMAC SHA 256, 32 bytes), then the first 16 bytes of `IKeyedHash.Compute("realtime.inspector", header, body, binding)`. Binding: the project's 16 bytes, then UTF 8 `<actor type name>:<actor id in N format>` from `ITenantContext.Actor` (a console session and a CLI login of one account both give `account:<id>`, `CliTokenIdentifyStage` sets that actor; a test caller gives its own). The whole cursor is 49 bytes, about 70 characters with `ins_`. At most 128 characters are read; anything else is refused before decoding; a check never throws. The tag compare is `FixedTimeEquals`. Version, nonce and layout mirror `ResumeCursor`, which stays untouched (the purposes differ, so a resume cursor can never pass as an inspector cursor or the reverse; `InspectorCursorTests` checks both directions).

### Read

1. Parse and check `limit`, `channel` (with `ChannelName`), `types` and `cursor` presence (`400` with fields). Verify the cursor against the binding (`400` `realtime.inspector_cursor_invalid`), then `opened_at + InspectorLifetime > now` (`410` `realtime.inspector_expired`).
2. Take the account's single slot (refused at once when it is held) and then a process slot within 1 second from `InspectorGate`, else `503` `realtime.inspector_busy` with `Retry-After: 1`; release both when the read ends, however it ends.
3. Read the head `H` (`IEventLog.GetHeadAsync`), then the tail `T` (`GetTailAsync`), both before the window query. Gap (AC-7) when `issued_at + InspectorCatchUp < now`, `P > H`, `T > 0 && P < T - 1`, or `T == 0 && P < H`: answer `events: []`, `gap: true`, `caught_up: true` and a cursor at `H`.
4. `upTo = min(H, P + InspectorMaxScan)`; `ReadProjectWindowAsync(project, P, upTo, types, limit + 1)` under `InspectorReadTimeout` (a timeout answers `503` `realtime.inspector_busy`). The types are the filter's, or all 13.
5. The query returns at most `limit + 1` rows; the extra row only says more exists in the window. Walk the rows in order, consuming each: skip a malformed one, drop one the channel filter refuses (table and row ID from the payload, bucket from `resource`, account types for `account`), otherwise build it with `EventDelivery.InspectBody` and keep it. Stop before consuming a row when `limit` rows are already kept, or when keeping it would pass `InspectorMaxReadBytes` and at least one row is kept. The next cursor's position is the position of the last row consumed when the walk stopped early or the query returned `limit + 1` rows (never a row not consumed), else `upTo` (every row of the window was consumed); `caught_up` is true exactly when that position equals `H`. Issued at is now; opened at is copied. `EventDelivery.InspectBody(RecordedEvent)` answers the event body and its channels, or null for a malformed event; deleted, cut and oversized forms come from the same `ShortRow` and `ShortFile` the socket uses, and account bodies are the payload without `session_id`.
6. Answer with `Cache-Control: no-store`.

A narrow channel on a busy project can consume a whole page and keep nothing (`events: []`, `caught_up: false`): the console's limit of 5 reads in a row bounds that, and `InspectorMaxScan` bounds every read's cost.

### API surface

| Name | Method and path | Marks | Inputs | Answers |
|---|---|---|---|---|
| `realtime_stats.get` | `GET /v1/realtime/stats` | `management`, `.RequiresRole(Viewer)`, `.RequiresProject()`, `.AllowsAgents(ApiScopes.RealtimeRead)`, `.McpTool("get_realtime_stats", "Get realtime stats", ...)` | header `Orvano-Project` | `200` `RealtimeStats`; `400`/`404` project errors |
| `realtime_inspector.open` | `POST /v1/realtime/inspector` | `management`, `.RequiresRole(Developer)`, `.RequiresProject()`, `.IgnoresIdempotencyKey()` | header `Orvano-Project`, `Orvano-Csrf`, optional `Orvano-Dry-Run` | `200` `RealtimeInspectorSession`; `403` `auth.role_required`, `auth.csrf_failed`; `400`/`404` project errors |
| `realtime_inspector.read` | `GET /v1/realtime/inspector/events` | `management`, `.RequiresRole(Developer)`, `.RequiresProject()` | query `cursor` (required), `limit`, `channel`, `types` | `200` `RealtimeInspectorPage`; `400` `request.validation_failed`, `realtime.inspector_cursor_invalid`; `410` `realtime.inspector_expired`; `503` `realtime.inspector_busy` |

Response types (`snake_case` on the wire):

- `RealtimeStats`: `connections` int, `callers` (`users`, `guests`, `api_keys`, `agents` ints), `subscriptions` int, `presence_members` int, `scope` string (`process`), `measured_at` date time.
- `RealtimeInspectorSession`: `cursor` string or null, `opened_at`, `expires_at`, `poll_interval_ms` int, `max_events` int.
- `RealtimeInspectorPage`: `events` (array of `RealtimeInspectorEvent`), `cursor` string, `caught_up` bool, `gap` bool.
- `RealtimeInspectorEvent`: `id` (`evt_`), `type`, `topic`, `occurred_at`, `channels` (array of string), `data` (`[FreeFormObject]`), `truncated` (bool, left out unless true, as the socket's `RealtimeEvent` writes it).

New error codes (`InspectorErrors`, registered with `AddErrors`, each with a description and a hint): `realtime.inspector_cursor_invalid` (400), `realtime.inspector_expired` (410), `realtime.inspector_busy` (503).

### Value sourcing

| Action | Value | Source |
|---|---|---|
| Stats | Project | `ITenantContext.ProjectId` (from `Orvano-Project`, `.RequiresProject()`) |
| Stats | Connections and caller kinds | `ConnectionRegistry.Find(project)` (null: zeros); each connection's new `Snapshot()`: state `Ready` with no close pending, and `Caller.KindName` |
| Stats | Subscriptions | the same `Snapshot()`'s subscription count |
| Stats | Presence members | `ProjectEntry.Rooms.MemberCount` |
| Stats | `measured_at` | `TimeProvider.GetUtcNow()` |
| Open | Head position | `IEventLog.GetHeadAsync` |
| Open | Binding | `ITenantContext.ProjectId` and `ITenantContext.Actor` (type name and ID) |
| Read | Account slot key | `ITenantContext.Actor` (type name and ID) |
| Open | `opened_at`, `expires_at` | the clock read once, plus `InspectorLifetime` |
| Open | `poll_interval_ms`, `max_events` | `RealtimeOptions` |
| Open | Audit row's actor, organization, time | `IAuditWriter` from `ITenantContext`, the clock read once |
| Open | Dry run | `IDryRunContext.Active` |
| Read | Position, issued at, opened at | the verified cursor |
| Read | Head, tail | `IEventLog.GetHeadAsync`, `GetTailAsync` |
| Read | Events | `IEventLog.ReadProjectWindowAsync` with the project, the window and the types |
| Read | `type`, `topic`, `data`, `truncated` | `EventDelivery.InspectBody` (the socket's bypass body; `EventTopic.Of`; `MaxEventBytes`) |
| Read | `channels` | the payload's `table` and `row.id`, the envelope's `resource` (bucket), or the type (account) |
| Read | Role | `Authorize`, read from the membership on each request |
| Console | Role | `useRole()` and `hasRole(role, "developer")` |
| Console | Poll interval, list cap | the session's `poll_interval_ms`; the console constant 500 |
| Console | Summary column | `data.row.id`, `data.file.id` or `data.file_id`, `data.user_id` |

### Key invariants

- The inspector never shows an event outside the project in `Orvano-Project`, never a type outside the 13, and never a field the socket would not send a server key.
- No read runs without a cursor from an audited open of the same account and project, within its lifetime.
- No inspector read or stats read writes anything; the open writes only its audit row.
- One read touches at most `InspectorMaxScan` log positions and returns at most `limit` events and about `InspectorMaxReadBytes`; at most `MaxConcurrentInspectorReads` run at once per process, and one per account.
- Event shapes come from `EventDelivery`'s builders only.

### Security model

- **Who**: stats for viewers and up (and agents with `realtime.read`); the inspector for developers and admins only, checked on every request; nothing on the `client` or `server` surfaces.
- **What they see**: the bypass view of row, file and account events of one project, the same data a developer reads through the Rows, Files and Users pages, minus what the socket never sends (actor, old owner, deleted values, session IDs).
- **Audit**: one `realtime_inspector.opened` row per start, fail closed; reads are not audited (the start, the account and the hour long lifetime bound them).
- **Cursor**: binds project and account, masked, tagged with a key derived from the master key; a leaked cursor works only for the same signed in account (which already holds the role), for at most the session's remaining hour.
- **No socket path**: the realtime socket still reads no cookie; console sessions still cannot connect to it.
- **Load**: bounded per read, per account, per process and in time (*Key invariants*); the console stops polling while hidden and stops after an hour.
- **Why a signed cursor at all**: without it any developer could read back the retained log (positions are guessable) without an audited start; the tag ties every read to an audited open of the same account and project.

### Configuration required

`Realtime:` (`RealtimeOptions`, `ValidateOnStart`, ranges in brackets): `InspectorLifetime` (1 hour, [5 minutes, 24 hours]), `InspectorPollInterval` (1 second, [250 ms, 10 seconds]), `InspectorMaxEvents` (100, [1, 500]), `InspectorMaxScan` (10,000, [100, 1,000,000]), `InspectorCatchUp` (10 minutes, [30 seconds, 1 hour]), `InspectorMaxReadBytes` (1 MiB, [64 KiB, 16 MiB]), `MaxConcurrentInspectorReads` (4, [1, 64]), `InspectorReadTimeout` (5 seconds, [1 second, 60 seconds]). No secret, no Compose variable.

### Observability

`orvano.realtime.inspector.reads` (counter, `outcome`), `orvano.realtime.inspector.events` (counter). A rejected cursor logs at `Debug` with no cursor text; no log line holds a filter value or an event.

### Console design

The Realtime page keeps `PageHeader`, then **Connections** (a row of stat tiles on the existing card and token styles: Connections first and larger, then Users, Guests, API keys, Agents, Subscriptions, Presence members; a muted line "Counted on the server that answered · updated 12:04:31"), then **Live events**, then the existing **Room rules**. Live events: a toolbar (Start or Pause/Resume, Clear, Stop; the status text with an icon; the Channel input and Events select with an Apply button), then the table (Time `HH:mm:ss.SSS`, Event type as text with a verb icon, Channel in mono, Summary in mono, newest first), an empty state ("Waiting for events. Write a row or upload a file to see one here."), and the event sheet (title the event type, description the topic; fields; `data` in a scrollable `pre`). No new hues; badges use the existing semantic tokens with text.

### Critical test scenarios

- Thread: a developer opens, a key creates, updates and deletes a row and uploads a file, a user signs in; one read returns the five kinds in order with the socket's shapes and channels, and the audit log has one `realtime_inspector.opened`, verifies **AC-3**, **AC-4**
- Stats: a guest, a user, a key and an agent sign in, subscribe and track presence; counts, sums, zeros for another project, pending and closing sockets not counted, an agent with and without `realtime.read`, verifies **AC-1**, **AC-2**
- Filters: each channel kind, a row channel, each type subset, bad channel, room channel, unknown and repeated types, limit bounds, filters changed between reads keep order, verifies **AC-5**
- Cursor: tampered byte, cut, wrong prefix, another project, another account, a resume cursor, past lifetime, lifetime kept across reads, verifies **AC-6**
- Gaps and limits: trimmed past, log trimmed empty, older than catch up, head below position, scan bound with `caught_up: false`, byte bound with one oversized event, `limit + 1` never skips the extra row, a channel filter that drops a full page, slots full answers `503`, a second read of one account answers `503`, read timeout, verifies **AC-5**, **AC-7**, **AC-8**
- Access (adversarial): viewer open and read (with a developer's cursor), no membership, other organization's project, user token, key, no credential (`401`), agent token, demotion between reads, removal between reads, a CLI login using the console's cursor, dry run writes nothing and gives no cursor, CSRF missing, verifies **AC-3**, **AC-9**
- Isolation: two projects with a same named table and bucket; actor, `old_owner_id`, deleted values, session IDs absent; no `.left`, no control or room events, verifies **AC-10**
- Silence: reads and stats leave every table and the audit log unchanged; captured logs hold no cursor or value; metrics recorded, verifies **AC-11**
- Console: viewer note, stats tiles and refresh, start, events arrive newest first, pause freezes, resume with a gap divider, clear, stop, filters, channel error, 500 cap note, event sheet, expired and busy states, hidden tab stops reading, axe scans with reduced motion, verifies **AC-12**, **AC-13**, **AC-14**
- Contract and docs: three operations and codes, `x-mcp` on stats, SDKs regenerate, docs page and sample compile, sidebar test, verifies **AC-15**

## Build plan

Manual checks: [verify.md](verify.md).


1. The thread: `realtime_inspector.open` (cursor, audit row) and `realtime_inspector.read` (window read, `InspectBody`, channels) with no filters, the options and errors, one integration test with a row event end to end, satisfies **AC-3**, **AC-4**, **AC-6**
2. Stats: `realtime_stats.get` from the registry with its MCP tool and tests over real sockets, satisfies **AC-1**, **AC-2**
3. Filters, gaps and limits: channel and type filters, the gap answer, scan, byte and limit bounds, `InspectorGate`, the read timeout, satisfies **AC-5**, **AC-7**, **AC-8**
4. The Beta suite: access, isolation, data minimization and silence tests, metrics, satisfies **AC-9**, **AC-10**, **AC-11**
5. Contract and SDKs: export, `ContractCases`, pinned lists, SDK regeneration, satisfies **AC-15**
6. Console: Connections section, Live events with the read loop, controls, filters, sheet, states; Playwright tests with axe, satisfies **AC-12**, **AC-13**, **AC-14**
7. Docs: the console page, the sample, the sidebar test, satisfies **AC-15**

## Consequences

**Positive**:
- A developer sees realtime working without writing a client, in the shapes a server key gets.
- No new table, no new credential kind, no change to the socket; everything reuses the log read, the body builder and the cursor construction realtime already has.
- Every start is audited, and the feature cannot load the server past fixed bounds.

**Negative / tradeoffs**:
- Up to a poll interval (1 second) of delay; a busy project needs several reads per second to keep up, each a small indexed range read.
- Viewers see counts but not events, although they can read rows through the table editor.
- The count is per process; a multi process setup that ignores spec 0044's routing advice shows only one process's sockets.
- The inspector shows what a server key would get, not what a particular user gets; "view as a user" is a follow up.
- Account events show user emails and labels to developers, as the Users page already does.

**Neutral**:
- A new named exception to the outbox rule (`realtime_inspector.opened`), recorded in `AGENTS.md`.
- Three new operations and three error codes move the pinned counts.

## Follow-up

- [ ] "View as" a guest or a given user, running the same matcher with that caller's rules and labels (scope Deferred).
- [ ] A row filter on the inspector reusing `RowFilter` (scope Deferred).
- [ ] A CLI `orvano realtime stats` once the CLI grows realtime commands.
