---
name: orvano-realtime
description: Use when an app must show changes live on Orvano, such as rows, files, the user's own account, who is online, or short signals like cursor moves. Opens realtime channels with the TypeScript, React, Next.js, Dart or Flutter SDK, fetches and refetches at the right moments, sets room rules, and closes channels when the screen goes away.
license: MIT
compatibility: Needs an Orvano server, CLI and SDKs from the same release. An installed copy names that release in metadata.orvano-version.
---

# Show changes live

Every Orvano client has `realtime`. It opens one WebSocket when the first channel opens, signs in with the client's own credential (the user's session, none for a guest, or the key on an admin client), renews the token, pings, and after a drop reconnects and resumes. You never write socket code. Each row or file event passes the same read rules the REST API answers with, for that user at that moment, so a user only hears about rows and files they may read.

## When to use

- A list or detail screen must update when rows change, on this device or another.
- The app shows who is online in a document or room, or sends short signals (cursor moves, typing, reactions).
- The app reacts to the signed in user's own account or session changes.

Use `orvano-permissions` for the table and bucket read rules that decide which events a user gets, and for room rules. Use `orvano-schema-design` for the tables and `orvano-storage-uploads` for the buckets you listen to.

## Channels

| Channel | Carries | Who may subscribe |
| --- | --- | --- |
| `db.<database>.<table>` | Row events of one table of one database (`db.default.notes`), with an optional filter | Anyone the table's read rules can let read; a key or agent token also needs database.read |
| `db.<database>.<table>.<row id>` | Events of one row (a lowercase UUID) | The same |
| `storage.<bucket>` | File events of one bucket | A user or guest the bucket's read rule can let read some file; a key or agent token with storage.read |
| `account` | The signed in user's own account and session events | End users only |
| `presence.<room>` | Who is in a room, with a small state each | Whoever the room rules let join; signed in users by default |
| `broadcast.<room>` | Short messages to everyone else in a room, never stored | The same as presence |

A `db.<database>.<table>` filter is an object of 1 to 8 columns, each compared for equality, all of which must hold. It only narrows what the rules already let the user see. A filter on any other channel, or a bad channel name, throws at once and sends nothing. A table that does not exist and a table closed to the user answer the same: `realtime.channel_not_found`.

The row of a row event is inside its `data`, under `row`. It is `event.data.row`, never `event.data` itself:

```json
{
  "id": "evt_01jf8k2m4q0000000000000000",
  "type": "db.row.created",
  "topic": "db.default.notes.created",
  "data": {
    "table": "notes",
    "row": { "id": "0190a9b2-7c3d-7e4f-8a1b-2c3d4e5f6a7b", "title": "Buy milk" }
  }
}
```

`row` holds every column on db.row.created and db.row.updated, which adds `changed` (the columns that changed) beside it. It holds only the `id` on db.row.deleted, on db.row.left (the row moved to an owner this subscriber cannot read) and on an event over 64 KiB, which has `truncated` true: read that row with the Rows API. A file event has the file under `file` the same way, but a deleted file only `file_id`, `bucket` and `bucket_id`. A row deleted or cleared by a relation's `on_delete` writes no event.

A room name is 1 to 8 segments joined by dots, each 1 to 64 letters, digits, `_` or `-`, at most 128 characters, such as `doc.42` or `lobby`. Rooms belong to one project and live only in the server's memory.

## SDK calls

TypeScript, with callbacks, a loop, presence and broadcast:

<!-- sample: typescript/realtime-sdk.ts -->
```ts
// Live notes with the TypeScript SDK: a signed in user listens to their open notes, writes one, and sees it arrive;
// the client reconnects and resumes on its own. Then two tabs meet in a presence room. Run it with Node 26, which
// has a WebSocket built in (older runtimes pass one with the webSocket option):
// ORVANO_URL=https://orvano.example.com ORVANO_PROJECT=prj_... node realtime-sdk.ts
import { createClient, type RealtimeMessage } from "orvano";

const url = process.env.ORVANO_URL;
const project = process.env.ORVANO_PROJECT;
if (!url || !project) {
  console.error(
    "Set ORVANO_URL to your server's address and ORVANO_PROJECT to your project's ID.",
  );
  process.exit(1);
}

const client = createClient({ url, project, storage: null });
await client.auth.signUpWithPassword({
  email: `ada+${crypto.randomUUID()}@example.com`,
  password: "a long sample password",
});

client.realtime.on("status", (status) => {
  console.log(`realtime: ${status}`);
});

// One socket for every channel. A filter keeps only rows whose columns all equal these values.
const notes = client.realtime.channel("db.default.notes", {
  filter: { done: false },
});

// Callbacks: each `on` answers a function that removes the listener. A row event's data is { table, row }: the row
// is event.data.row, not event.data. A deleted row holds only its id.
notes.on("event", (event) => {
  const { row } = event.data as { row: { id: string; title?: string } };
  console.log(`${event.type} ${row.id} ${row.title ?? ""}`);
});
// After a drop the client resumes; when the server could not replay what was missed, fetch the list again.
notes.on("resync", (reason) => {
  console.log(`fetch the notes again (${reason})`);
});
notes.on("error", (error) => {
  console.error(`${error.code}: ${error.message}`);
});

// Fetch once the channel is subscribed, so nothing written in between is missed.
notes.on("status", (status) => {
  if (status === "subscribed") {
    void client.db
      .from("notes")
      .select("id,title")
      .then(({ data }) => {
        console.log(`${String(data.length)} notes on screen`);
      });
    void client.db.from("notes").insert({ title: "Buy milk" });
  }
});

// Or a loop: breaking out of it closes the channel.
async function firstTwo(): Promise<RealtimeMessage[]> {
  const seen: RealtimeMessage[] = [];
  for await (const message of client.realtime.channel("db.default.notes")) {
    seen.push(message);
    if (seen.length === 2) {
      break;
    }
  }
  return seen;
}
void firstTwo();

// Presence: who is here, each with a small state, sent again after every reconnect.
const room = client.realtime.presence("doc.42");
room.track({ name: "Ada" });
room.on("change", ({ event, members }) => {
  console.log(`${event}: ${members.map((m) => String(m.state)).join(", ")}`);
});

// Broadcast: send answers false, sending nothing, until the room is subscribed.
const cursors = client.realtime.broadcast("doc.42");
cursors.on("message", ({ event, payload, from }) => {
  console.log(`${String(from.userId)} sent ${event}`, payload);
});
cursors.on("status", (status) => {
  if (status === "subscribed") {
    cursors.send("cursor", { x: 10, y: 20 });
  }
});

setTimeout(() => {
  // Closes every channel and the socket.
  client.dispose();
}, 10_000);
```

What to take from it:

- `client.realtime.channel` opens a data channel; `notes.on` answers a function that removes the listener. A channel is `pending`, then `subscribed`; `failed` when the server refused or ended it (its `error` says why), and `closed` after you close it.
- Fetch what the screen shows only once the channel is `subscribed`, then apply events. Fetch again on every `resync`: the connection was gone longer than about two minutes, the rules, labels or session changed meanwhile, or a loop fell more than 1,000 messages behind.
- A `for await` loop closes the channel when you break out of it.
- `client.realtime.presence` answers a room handle: `room.track` sends your state now and again after every reconnect, and `members` is empty while the connection is down. `byUser` groups one user's tabs.
- `client.realtime.broadcast` answers a handle whose `cursors.send` answers false and sends nothing until the room is subscribed: a broadcast is never queued, and your own never comes back to you.
- `client.dispose` closes every channel and the socket.

React and Next.js: the hooks from `orvano/react`, or `orvano/next/client`, open a channel in an effect and close it when the component unmounts or the channel changes:

<!-- sample: next/realtime-hook.tsx -->
```tsx
// A client component that keeps a Server Component's list live, and shows who else is on the page.
"use client";

import { useRouter } from "next/navigation";
import { useOrvano, usePresence, useRealtime } from "orvano/next/client";

export function LiveNotes({ userName }: { userName: string }) {
  const orvano = useOrvano();
  const router = useRouter();

  // Opens db.default.notes in an effect and closes it on unmount. The callbacks may change on every render.
  const { status, error } = useRealtime(orvano.realtime, "db.default.notes", {
    filter: { done: false },
    // A note changed here or on another device: render the server list again.
    onEvent: () => router.refresh(),
    // The connection may have missed changes: render it again too.
    onResync: () => router.refresh(),
  });

  // Joins presence.notes with this state; leaves on unmount.
  const { members } = usePresence(orvano.realtime, "notes", {
    state: { name: userName },
  });

  if (error !== null) {
    return <p role="alert">{error.message}</p>;
  }
  return (
    <p role="status">
      {status === "subscribed" ? "Live" : "Connecting"} · {members.length} here
    </p>
  );
}
```

- `useRealtime` takes `filter`, `onEvent`, `onResync` and `enabled`, and answers `status` and `error`. `usePresence` tracks `state` while mounted and answers `members`. `useBroadcast` takes `onMessage` and answers `send`.
- The callbacks may change on every render without reopening the channel; a new name or filter reopens it. Strict mode keeps one subscription.
- With Server Components, refresh the server list on each event and resync, as `router.refresh` does here. The Next.js browser client's `realtime` works only in a browser page.

Dart and Flutter: a channel's `stream` is a broadcast stream of `RealtimeEvent` and `RealtimeResync`. Listen before the first read, and close the channel in `dispose`:

<!-- sample: flutter/realtime_stream.dart -->
```dart
// A screen that keeps the user's notes live: a StreamBuilder shows the
// channel's latest change, and every change (or a sign that one may have been
// missed) reads the list again. OrvanoFlutter disconnects while the app is
// paused and resumes when it comes back.
import 'dart:async';

import 'package:flutter/material.dart';
import 'package:orvano_flutter/orvano_flutter.dart';

class LiveNotes extends StatefulWidget {
  const LiveNotes({super.key});

  @override
  State<LiveNotes> createState() => _LiveNotesState();
}

class _LiveNotesState extends State<LiveNotes> {
  RealtimeChannel? _notes;
  Future<List<Map<String, Object?>>>? _rows;

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    if (_notes == null) {
      // Open the channel and listen before the first read, so nothing
      // written in between is missed.
      final notes = OrvanoProvider.of(
        context,
      ).client.realtime.channel('db.default.notes');
      notes.stream.listen((_) => _reload(), onError: (Object _) {});
      _notes = notes;
      _reload();
    }
  }

  void _reload() {
    final orvano = OrvanoProvider.of(context).client;
    setState(() => _rows = orvano.db.from('notes').get());
  }

  @override
  void dispose() {
    // Unsubscribes; the socket closes a second after the last channel.
    unawaited(_notes?.close());
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => Column(
    children: [
      StreamBuilder<RealtimeMessage>(
        stream: _notes!.stream,
        builder: (context, snapshot) => Text(switch (snapshot) {
          // The channel failed for good, such as realtime.channel_forbidden.
          AsyncSnapshot(:final error?) => '$error',
          AsyncSnapshot(data: RealtimeEvent(:final type)) => 'Last: $type',
          AsyncSnapshot(data: RealtimeResync()) => 'Caught up again',
          _ => 'Live',
        }),
      ),
      Expanded(
        child: FutureBuilder<List<Map<String, Object?>>>(
          future: _rows,
          builder: (context, rows) => ListView(
            children: [
              for (final row in rows.data ?? const <Map<String, Object?>>[])
                ListTile(title: Text('${row['title']}')),
            ],
          ),
        ),
      ),
    ],
  );
}
```

- `OrvanoFlutter` disconnects realtime while the app is paused and resumes when it comes back; a long absence gives a `RealtimeResync`. Pass `keepRealtimeInBackground: true` to `OrvanoFlutter.initialize` only when the app needs live presence in the background.
- A refusal a sign in can lift (`realtime.channel_forbidden`, `realtime.channel_not_found`) keeps the stream open and subscribes again when another user signs in; other failures arrive as a stream error and close it.

Server code with a key uses the admin client's `realtime`, which signs in with the key, passes every rule and is never renewed. The key needs realtime.read and the area's read scope, and it never goes in app code.

## Rooms and room rules

Who may `join` a room and who may `send` in it comes from room rules by prefix; with no rule, signed in users may do both and guests may not. Open a room to guests, or close it to most users, before the app relies on it:

```bash
orvano realtime rules list
orvano realtime rules create lobby --join any --send users
orvano realtime rules update lobby --join label:staff --send label:staff
```

With MCP, `list_room_rules`, `create_room_rule`, `update_room_rule` and `delete_room_rule` do the same; a change needs the `admin` scope, else `agent.approval_required` and a person makes it. Everyone who may join a room sees its members' user IDs. A rule or label change applies to live connections at once: a member that loses the room gets `realtime.channel_forbidden`, one that loses send gets `realtime.send_forbidden`.

Room limits: a presence state up to 1 KiB, a broadcast payload up to 8 KiB, any message up to 16 KiB (`realtime.payload_too_large`, thrown before sending), 100 tracked members per room and 500 subscriptions per room channel (`realtime.room_full`), and 50 presence and broadcast messages per 10 seconds per connection (`realtime.room_rate_limited`, which drops only that message). Send cursor moves at most a few times a second.

## Check it

- `get_realtime_stats` (MCP) or `orvano realtime stats` counts the live connections on the answering server process, with their subscriptions and presence members.
- Test as a real user and as a guest: an event for a row the user may not read must never arrive. See "Test rules as a user" in `orvano-permissions`.

For the wire protocol, read `get_doc realtime/index`; for resume details, `get_doc realtime/resume`.

## Common mistakes

- Reading the row from `event.data`. The row is `event.data.row`. In TypeScript `data` is `unknown`, so a cast to the row's type builds without an error, and the screen then shows an empty item or nothing.
- Fetching before the channel is `subscribed`, or never fetching again on `resync`. Rows written in between, or while the connection was gone, are then missing from the screen.
- Not closing channels. Close each channel when its screen goes away (`close` in TypeScript, `dispose` in Flutter), use the React hooks, or dispose the client; otherwise subscriptions pile up toward the 100 per connection.
- Expecting events for a table whose read rules exclude the user, or opening the rules wider just to get events. Events follow the read rules; fix the rules for the screen's real audience.
- Opening the socket yourself in app code with a server key (`ork_`) or agent token (`ora_`). The SDK signs in with the user's own session; a key passes every rule and leaks every row.
- Putting a filter on a presence, broadcast, storage or account channel, or filtering on anything but equality: it throws at once.
- Treating presence or broadcast as storage. Nothing is stored, a broadcast is dropped when the room is not subscribed, and members vanish when a connection closes. Write lasting data to a table.
- Sending large or frequent room messages: over 1 KiB of state or 8 KiB of payload throws, and over 50 room messages per 10 seconds are dropped.
- Applying a replayed event twice. After a resume a few events can repeat; the SDK drops repeats, but your own merge should apply each event once by its `id`.
- Relying on events for rows a relation's cascade deleted: there are none. Refetch after deleting a parent.

## Before you finish

- [ ] Every channel the app opens is closed when its screen unmounts or is disposed.
- [ ] Each screen fetches once its channel is subscribed and fetches again on every resync.
- [ ] The tables and buckets the app listens to have read rules for the right users, and rooms guests use have room rules.
- [ ] Live updates were checked as a signed in test user and as a guest, including a row the user must not see.
- [ ] No server key, agent token or secret is in app code or committed files.
- [ ] Types were regenerated after the last schema change, and the app builds and its own tests pass.
