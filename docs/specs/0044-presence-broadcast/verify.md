# Verify: Presence and broadcast · spec 0044 · updated 2026-12-10

_Steps derived from spec 0044's acceptance criteria. `/check verify` ran them against a real Orvano over real sockets on 2026-12-10; `/test` locks the durable ones (`RealtimeRoomsTests`, `RealtimeRoomLimitsTests`, `RoomRuleEndpointTests`, `RealtimeRoomUnitTests`, the CLI's `RoomRuleTests`, the console's `realtime.spec.ts`)._

Set up once (recommended): run `dotnet run --project tools/Orvano.SdkTestServer` and read its file for `url`, `project`, `server_key` and `cli_token`. Through the server key create three end users A, B and C (`POST /v1/users`, then `POST /v1/users/{id}/sessions`). With the CLI token create a key with only `realtime.read` and one with `realtime.read` and `realtime.write`, and a second project with its own user Y. Open sockets with `new WebSocket("ws://…/v1/realtime?project=<prj>", "orvano.v1")` in Node 22 or newer, or `websocat --protocol orvano.v1`. Each JSON line below is one text frame. When the server runs with its log on, keep it for the silence check at the end.

## Default rules and joining

- [x] `{"type":"auth"}` → `ready` whose `limits` holds `max_presence_state_bytes` 1024, `max_broadcast_bytes` 8192 and `max_room_sends_per_window` 50 → AC-3
- [x] As the guest, subscribe `presence.doc.1` and `broadcast.doc.1` → both `realtime.channel_forbidden`; the `hint` names no rule, prefix or principal → AC-2, AC-11
- [x] As A and B, subscribe both channels → `subscribed`, then one `presence` `sync` right after the presence one → AC-2, AC-3
- [x] A sends `{"type":"presence","id":"p","state":{"name":"A"}}` → A gets `join` with `self: true` and A's `user_id`; B gets the same member without `self` → AC-3
- [x] B tracks, then A tracks again with a new state → both get `update` with the one member and its new state → AC-3
- [x] A subscribes `presence.doc.1` again under another `id` → `realtime.subscription_exists`, `hint` naming `p` → AC-1

## Broadcast, sizes and limits

- [x] A sends `{"type":"broadcast","id":"b","event":"cursor","payload":{"x":1}}` → B gets `broadcast` with `event` `cursor`, the payload and `from.user_id` A; A gets nothing (a ping answers `pong` next) → AC-5
- [x] A broadcast with a payload over 8 KiB → `realtime.payload_too_large` with `id` `b`, and the error never repeats the payload; a state over 1 KiB → the same code → AC-5, AC-6
- [x] A sends 47 more broadcasts (50 room messages in the window with the join, update and first broadcast) → B gets all 47; the 51st → `realtime.room_rate_limited` with `id` `b`, A's socket stays open and B gets nothing more → AC-6
- [x] The key with only `realtime.read` subscribes presence → `subscribed` and `sync`; its track → `realtime.send_forbidden` → AC-11
- [x] Covered by tests, not by hand: `room_full` for subscribers and members, the per project frame budget refusing a send whole and refilling a second later, size checked before the send right, and a stalled recipient closed `4008` while the room keeps receiving (`RealtimeRoomLimitsTests`) → AC-2, AC-3, AC-6

## Isolation and one process

- [x] Y in the second project subscribes `presence.doc.1` → its `sync` is empty; Y subscribes `broadcast.doc.1` and B broadcasts in the first project → Y gets nothing → AC-7
- [x] Covered by tests: a second host on the same database shares no room (`Rooms_live_in_one_process_and_a_second_host_on_the_same_database_shares_none`) → AC-12

## Leaving

- [x] C joins; B closes its socket → A gets `leave` with B's last state → AC-4
- [x] `DELETE /v1/users/{C}/sessions/{session}` with the server key → A gets `leave` with C's state, C's socket closes → AC-4
- [x] The write key tracks, then `DELETE /v1/api_keys/{id}` → A gets `leave` with its state → AC-4
- [x] Covered by tests: sign out, block, user delete, agent token revoke, signing key revoke, token expiry, project delete, unsubscribe and untrack each remove the member; 20 sockets closed with a track in flight leave no member behind (`RealtimeRoomsTests`, `RealtimeRoomLimitsTests`) → AC-4

## Room rules, live

- [x] `GET /v1/realtime/room_rules` with the CLI token → `200`, `data` a list → AC-8
- [x] `POST /v1/realtime/room_rules` with `Orvano-Dry-Run: true` and `{"prefix":"doc","join":["label:staff"]}` → `200` `{dry_run: true, status: 201, …}`, and A's sockets hear nothing → AC-8
- [x] The same create without the header → `201` with `Location` ending `/v1/realtime/room_rules/doc`; again → `409` `realtime.room_rule_exists` → AC-8
- [x] Within the next dispatch A gets `unsubscribed` with `reason` `realtime.channel_forbidden` on presence and on broadcast; A subscribing again → `realtime.channel_forbidden` → AC-10
- [x] `PATCH /v1/realtime/room_rules/doc` `{"join":["users"]}` → `200`; after the dispatcher reaches it, A may subscribe again → AC-8, AC-10
- [x] Create `*` with `{"join":["any"],"send":[]}` → `201`; `GET /v1/realtime/room_rules/*` and `/%2A` → both `200` with prefix `*`; a guest joins `presence.lobby` and its track → `realtime.send_forbidden` → AC-8, AC-11
- [x] Prefix `a..b` → `400` `request.validation_failed`; `join ["users","nobody"]` → the error names `join[1]` → AC-8
- [x] The server key on `GET /v1/realtime/room_rules` → `403` (a management route) → AC-8
- [x] `DELETE` `doc` and `%2A` → `204`; `doc` again → `404` `realtime.room_rule_not_found` → AC-8
- [x] Covered by tests: idempotency replay, the 100 rule cap, a no change update writing no event, `project.deleted` removing the rules, the four MCP tools through the API's checks, and agents (`realtime.read` lists, a change without `admin` → `agent.approval_required`) (`RoomRuleEndpointTests`) → AC-8, AC-9

## Silence

- [x] After all of the above, the server log holds none of `presence.doc`, `broadcast.doc`, `presence.lobby`, the event names `cursor` and `only-x`, or the state `"A2"` → AC-13
- [x] Covered by tests: no table, outbox event or audit row from presence or broadcast (`RealtimeRoomsTests`), and the room metrics by kind and result with no room name, state, event name or payload in a metric or a log line (`RealtimeRoomLimitsTests`) → AC-13

## Contract, CLI, console and docs

- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` and `dotnet run --project tools/Orvano.SdkGen -- generate --check` → both exit `0` → AC-14
- [x] Against the same server with `ORVANO_URL`, `ORVANO_TOKEN` and `ORVANO_PROJECT`: `orvano realtime rules create lobby --join any --send users` → `lobby: join any; send users`; again with `--json` → `realtime.room_rule_exists`, exit `7`; `update lobby --send '' --json` → `send` `[]`; `list` → the table with `(nobody)` and the default line; `delete lobby --dry-run --json` → `dry_run` true; `delete lobby` → `deleted: true`; again → `realtime.room_rule_not_found`, exit `5` → AC-15
- [x] Console: `pnpm --filter @orvano/console test:e2e` runs `realtime.spec.ts` (list, add, edit, delete with focus return, viewer read only, axe) → AC-16
- [x] Docs: `/docs/realtime/presence-broadcast/` and `/docs/realtime/room-rules/` build, the sidebar lists both, and `realtime-presence.ts` compiles in the docs typecheck → AC-17
