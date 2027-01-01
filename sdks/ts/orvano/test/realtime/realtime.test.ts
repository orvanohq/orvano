// The realtime client against a fake socket and a fake clock (spec 0048): every protocol state, AC-1 to AC-16.

import assert from "node:assert/strict";
import { test } from "node:test";

import type {
  PresenceChange,
  RealtimeEvent,
  RealtimeMessage,
} from "../../src/core/realtime/channels.ts";
import { OrvanoRealtimeError } from "../../src/core/realtime/errors.ts";
import {
  realtimeTimings,
  realtimeUrl,
  type RealtimeStatus,
} from "../../src/core/realtime/realtime.ts";
import {
  FakeSocket,
  connect,
  event,
  flush,
  project,
  ready,
  rig,
} from "./support.ts";

function record<T>(): { values: T[]; push: (value: T) => void } {
  const values: T[] = [];
  return { values, push: (value) => values.push(value) };
}

test("nothing is sent until the first channel, then auth goes first with no credential in the URL (AC-1)", async () => {
  const { realtime } = rig();
  assert.equal(realtime.status, "idle");
  assert.equal(FakeSocket.all.length, 0);

  const channel = realtime.channel("db.default.notes");
  assert.equal(channel.id, "s1");
  assert.equal(channel.status, "pending");
  const socket = FakeSocket.last;
  assert.equal(
    socket.url,
    `wss://orvano.example.com/v1/realtime?project=${project}`,
  );
  assert.equal(socket.protocols, "orvano.v1");
  assert.equal(realtime.status, "connecting");

  socket.open();
  await flush();
  assert.deepEqual(socket.take(), [{ type: "auth", token: "tok_1" }]);
  assert.ok(!socket.url.includes("tok_1"));

  socket.receive(ready());
  await flush();
  assert.equal(realtime.status, "connected");
  assert.deepEqual(socket.take(), [
    { type: "subscribe", id: "s1", channel: "db.default.notes" },
  ]);
  socket.receive({ type: "subscribed", id: "s1" });
  assert.equal(channel.status, "subscribed");
});

test("the socket URL maps http to ws and keeps a path", () => {
  assert.equal(
    realtimeUrl("http://127.0.0.1:5000/base", project),
    `ws://127.0.0.1:5000/base/v1/realtime?project=${project}`,
  );
  assert.throws(() => realtimeUrl("", project), /browser page/);
});

test("a guest sends auth with no token", async () => {
  const { realtime, auth } = rig();
  auth.current = null;
  realtime.channel("db.default.notes");
  FakeSocket.last.open();
  await flush();
  assert.deepEqual(FakeSocket.last.take(), [{ type: "auth" }]);
});

test("names, rooms and filters are checked before anything is sent (AC-2)", () => {
  const { realtime } = rig();
  for (const name of [
    "db.Notes",
    "db.",
    "presence.x",
    "storage.",
    "accounts",
    "db.default.notes.123",
  ]) {
    assert.throws(() => realtime.channel(name), TypeError, name);
  }
  assert.throws(
    () => realtime.channel("account", { filter: { a: 1 } }),
    /Only a db/,
  );
  assert.throws(
    () => realtime.channel("db.default.notes", { filter: {} }),
    /1 to 8/,
  );
  assert.throws(
    () =>
      realtime.channel("db.default.notes", {
        filter: { a: [1] } as unknown as Record<string, string>,
      }),
    /string, a number/,
  );
  assert.throws(() => realtime.presence("a..b"), TypeError);
  assert.throws(() => realtime.broadcast("x".repeat(129)), TypeError);
  assert.equal(FakeSocket.all.length, 0);

  realtime.channel("db.default.notes.0190c0de-0000-7000-8000-000000000001");
  realtime.channel("storage.avatars");
  realtime.channel("db.default.notes", {
    filter: { owner: "usr_1", done: false },
  });
});

test("a filter goes with the subscribe; ids count up per client", async () => {
  const { realtime } = rig();
  realtime.channel("db.default.notes", { filter: { owner: "usr_1" } });
  realtime.channel("account");
  await connect(FakeSocket.last);
  assert.deepEqual(FakeSocket.last.take().slice(1), [
    {
      type: "subscribe",
      id: "s1",
      channel: "db.default.notes",
      filter: { owner: "usr_1" },
    },
    { type: "subscribe", id: "s2", channel: "account" },
  ]);
});

test("an event reaches every channel it lists once, and a repeat of its ID is dropped (AC-3, AC-11)", async () => {
  const { realtime } = rig();
  const a = realtime.channel("db.default.notes");
  const b = realtime.channel("db.default.notes", {
    filter: { owner: "usr_1" },
  });
  await connect(FakeSocket.last);
  const gotA = record<RealtimeEvent>();
  const gotB = record<RealtimeEvent>();
  a.on("event", gotA.push);
  b.on("event", gotB.push);

  const frame = event(["s1", "s2", "s1"], { id: "evt_x" });
  FakeSocket.last.receive(frame);
  FakeSocket.last.receive(frame);
  assert.equal(gotA.values.length, 1);
  assert.equal(gotB.values.length, 1);
  assert.deepEqual(gotA.values[0], {
    id: "evt_x",
    type: "db.row.created",
    topic: "db.default.notes.created",
    occurredAt: "2026-12-10T10:00:00Z",
    data: (frame.event as { data: unknown }).data,
    truncated: false,
  });
});

test("a listener removed stops hearing, and one that throws does not stop the others", async () => {
  const { realtime } = rig();
  const channel = realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  const got = record<RealtimeEvent>();
  const off = channel.on("event", got.push);
  // The thrown error surfaces in a microtask, as EventTarget does; catch it here.
  const thrown: unknown[] = [];
  const original = globalThis.queueMicrotask;
  globalThis.queueMicrotask = (fn) => {
    try {
      fn();
    } catch (error) {
      thrown.push(error);
    }
  };
  const offThrowing = channel.on("event", () => {
    throw new Error("listener");
  });
  const after = record<RealtimeEvent>();
  channel.on("event", after.push);
  FakeSocket.last.receive(event(["s1"]));
  globalThis.queueMicrotask = original;
  offThrowing();
  assert.equal(got.values.length, 1);
  assert.equal(after.values.length, 1);
  assert.equal(thrown.length, 1);
  off();
  FakeSocket.last.receive(event(["s1"]));
  assert.equal(got.values.length, 1);
});

test("close sends unsubscribe once, the socket lingers a second, then closes with 1000 (AC-2, AC-16)", async () => {
  const { realtime, clock } = rig();
  const channel = realtime.channel("db.default.notes");
  const socket = FakeSocket.last;
  await connect(socket);
  socket.take();
  channel.close();
  channel.close();
  assert.equal(channel.status, "closed");
  assert.deepEqual(socket.take(), [{ type: "unsubscribe", id: "s1" }]);
  clock.advance(999);
  assert.equal(socket.closedWith, null);
  // A channel opened in the linger keeps the socket.
  const again = realtime.channel("account");
  clock.advance(5_000);
  assert.equal(socket.closedWith, null);
  again.close();
  clock.advance(1_000);
  assert.deepEqual(socket.closedWith, { code: 1000, reason: "sdk.idle" });
  assert.equal(realtime.status, "idle");
  assert.equal(socket.listenerCount(), 0);
});

test("a channel closed before its subscribe went out sends nothing", async () => {
  const { realtime } = rig();
  const keep = realtime.channel("account");
  const gone = realtime.channel("db.default.notes");
  gone.close();
  await connect(FakeSocket.last);
  assert.deepEqual(FakeSocket.last.take().slice(1), [
    { type: "subscribe", id: "s1", channel: "account" },
  ]);
  keep.close();
});

test("a refused subscribe fails the channel with the server's code (AC-15)", async () => {
  const { realtime } = rig();
  const channel = realtime.channel("db.default.secret");
  await connect(FakeSocket.last);
  const errors = record<OrvanoRealtimeError>();
  channel.on("error", errors.push);
  FakeSocket.last.receive({
    type: "error",
    id: "s1",
    code: "realtime.channel_forbidden",
    message: "No.",
    hint: "Ask.",
    field: null,
  });
  assert.equal(channel.status, "failed");
  assert.equal(channel.error?.code, "realtime.channel_forbidden");
  assert.equal(channel.error.hint, "Ask.");
  assert.equal(errors.values.length, 1);
});

test("an unsubscribed that was not requested fails the channel with its reason", async () => {
  const { realtime } = rig();
  const channel = realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  FakeSocket.last.receive({
    type: "unsubscribed",
    id: "s1",
    reason: "realtime.channel_gone",
  });
  assert.equal(channel.status, "failed");
  assert.equal(channel.error?.code, "realtime.channel_gone");
});

test("unknown frames, bad JSON and binary data are ignored", async () => {
  const { realtime } = rig();
  const channel = realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.receive({ type: "something_new", id: "s1" });
  FakeSocket.last.receive("not json");
  FakeSocket.last.receive({ type: "event" });
  assert.equal(channel.status, "pending");
  assert.equal(realtime.status, "connected");
});

test("pings go 20 to 25 seconds apart; no frame within 25 seconds of a ping drops the socket (AC-5)", async () => {
  const { realtime, clock } = rig();
  realtime.channel("db.default.notes");
  const socket = FakeSocket.last;
  await connect(socket);
  socket.take();
  clock.rnd = 1;
  clock.advance(19_999);
  assert.deepEqual(socket.take(), []);
  clock.advance(1);
  assert.deepEqual(socket.take(), [{ type: "ping" }]);
  socket.receive({ type: "pong", cursor: "rsm_p" });
  clock.advance(25_000);
  assert.deepEqual(socket.take(), [{ type: "ping" }]);
  assert.equal(socket.closedWith, null);
  // No answer to this one.
  clock.advance(24_999);
  assert.equal(socket.closedWith, null);
  clock.advance(1);
  assert.deepEqual(socket.closedWith, {
    code: 4000,
    reason: "sdk.ping_timeout",
  });
  assert.equal(realtime.status, "reconnecting");
  assert.equal(realtime.error?.code, "sdk.ping_timeout");
  assert.equal(socket.listenerCount(), 0);
});

test("a socket that does not open in 10 seconds is a drop", () => {
  const { realtime, clock } = rig();
  realtime.channel("db.default.notes");
  clock.advance(10_000);
  assert.equal(realtime.status, "reconnecting");
  assert.equal(realtime.error?.code, "sdk.open_timeout");
});

test("a socket that opens but is not ready in 25 seconds is a drop (AC-5)", async () => {
  const { realtime, clock } = rig();
  realtime.channel("db.default.notes");
  const socket = FakeSocket.last;
  socket.open();
  await flush();
  clock.advance(24_999);
  assert.equal(realtime.status, "connecting");
  clock.advance(1);
  assert.equal(realtime.status, "reconnecting");
  assert.equal(realtime.error?.code, "sdk.open_timeout");
  assert.equal(socket.closedWith?.code, 1000);

  // A socket that got its ready is left alone.
  clock.advance(1_000);
  await connect(FakeSocket.last);
  FakeSocket.autoPong = true;
  clock.advance(60_000);
  assert.equal(realtime.status, "connected");
  assert.equal(FakeSocket.all.length, 2);
});

test("the backoff doubles from 1 second to 30 with 50 to 100% jitter and resets after 10 stable seconds (AC-7)", async () => {
  const { realtime, clock } = rig();
  realtime.channel("db.default.notes");
  const waits: (number | undefined)[] = [];
  for (let i = 0; i < 7; i++) {
    clock.rnd = i % 2;
    FakeSocket.last.serverClose(1006);
    waits.push(clock.next());
    clock.advance(clock.next() ?? 0);
  }
  assert.deepEqual(waits, [500, 2_000, 2_000, 8_000, 8_000, 30_000, 15_000]);
  assert.equal(realtime.error?.code, "sdk.connection_lost");

  await connect(FakeSocket.last);
  clock.advance(realtimeTimings.stableMs);
  clock.rnd = 0;
  FakeSocket.last.serverClose(1006);
  assert.equal(clock.next(), 500);
});

test("connect() skips a running backoff wait", () => {
  const { realtime } = rig();
  realtime.channel("db.default.notes");
  FakeSocket.last.serverClose(1006);
  assert.equal(FakeSocket.all.length, 1);
  realtime.connect();
  assert.equal(FakeSocket.all.length, 2);
  assert.equal(realtime.status, "connecting");
});

test("4029 waits at least 5 seconds; 1003 and 1009 are reported and reconnect", async () => {
  const { realtime, clock } = rig();
  realtime.channel("db.default.notes");
  const errors = record<OrvanoRealtimeError>();
  realtime.on("error", errors.push);
  FakeSocket.last.serverClose(4029, "realtime.rate_limited");
  assert.equal(clock.next(), 5_000);
  assert.equal(realtime.error?.code, "realtime.rate_limited");
  clock.advance(5_000);
  FakeSocket.last.serverClose(1009);
  assert.equal(errors.values[0]?.code, "sdk.frame_too_large");
  assert.equal(errors.values[0].closeCode, 1009);
  assert.equal(realtime.status, "reconnecting");
});

test("a close after an error frame with no id carries that frame's code", async () => {
  const { realtime } = rig();
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.receive({
    type: "error",
    code: "realtime.too_slow",
    message: "Too slow.",
    hint: null,
    id: null,
    field: null,
  });
  FakeSocket.last.serverClose(4008);
  assert.equal(realtime.error?.code, "realtime.too_slow");
  assert.equal(realtime.error.closeCode, 4008);
});

test("an error frame with no id and no close reaches on('error')", async () => {
  const { realtime, clock } = rig();
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  const errors = record<OrvanoRealtimeError>();
  realtime.on("error", errors.push);
  FakeSocket.last.receive({
    type: "error",
    code: "realtime.message_invalid",
    message: "Bad.",
    hint: null,
    id: null,
    field: "type",
  });
  clock.advance(0);
  assert.equal(errors.values[0]?.code, "realtime.message_invalid");
  assert.equal(errors.values[0].field, "type");
});

test("4004 stops for good: every channel fails with realtime.project_gone (AC-8)", async () => {
  const { realtime, clock } = rig();
  const channel = realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.serverClose(4004, "realtime.project_gone");
  assert.equal(realtime.status, "failed");
  assert.equal(channel.status, "failed");
  assert.equal(channel.error?.code, "realtime.project_gone");
  clock.advance(120_000);
  assert.equal(FakeSocket.all.length, 1);
});

test("4001 renews with the refused credential and reconnects at once; the same credential stops (AC-8)", async () => {
  const { realtime, auth } = rig();
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.receive({
    type: "error",
    code: "realtime.session_ended",
    message: "Ended.",
    hint: null,
    id: null,
    field: null,
  });
  auth.renewWith = () => {
    auth.current = "tok_2";
    return Promise.resolve("tok_2");
  };
  FakeSocket.last.serverClose(4001);
  await flush();
  assert.deepEqual(auth.renewCalls, [["tok_1", "realtime.session_ended"]]);
  assert.equal(FakeSocket.all.length, 2);
  FakeSocket.last.open();
  await flush();
  assert.deepEqual(FakeSocket.last.take(), [{ type: "auth", token: "tok_2" }]);

  // A second refusal before 10 stable seconds stops.
  FakeSocket.last.serverClose(4001);
  await flush();
  assert.equal(realtime.status, "failed");
  assert.equal(realtime.error?.code, "realtime.token_invalid");
  assert.equal(FakeSocket.all.length, 2);

  // connect() starts again.
  realtime.connect();
  assert.equal(FakeSocket.all.length, 3);
});

test("4001 with no other credential stops; a renew that throws is a drop", async () => {
  const one = rig();
  one.realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.serverClose(4001);
  await flush();
  assert.equal(one.realtime.status, "failed");

  const two = rig();
  two.realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  two.auth.renewWith = () => Promise.reject(new Error("offline"));
  FakeSocket.last.serverClose(4001);
  await flush();
  assert.equal(two.realtime.status, "reconnecting");
});

test("4003 retries once at once with the current credential, then stops", async () => {
  const { realtime } = rig();
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.serverClose(4003);
  assert.equal(FakeSocket.all.length, 2);
  FakeSocket.last.serverClose(4003);
  assert.equal(realtime.status, "failed");
});

test("after a drop the client resumes with the held cursor and the channels that owe a resync (AC-4, AC-9, AC-10)", async () => {
  const { realtime, clock } = rig();
  const notes = realtime.channel("db.default.notes");
  const account = realtime.channel("account");
  const later = realtime.channel("storage.avatars");
  const room = realtime.presence("doc.1");
  await connect(FakeSocket.last, ready({ cursor: "rsm_0" }));
  for (const id of ["s1", "s2", "s4"]) {
    FakeSocket.last.receive({ type: "subscribed", id });
  }
  // s3 never got its subscribed: it owes nothing.
  FakeSocket.last.receive(event(["s1"], { cursor: "rsm_5" }));
  FakeSocket.last.serverClose(1006);
  assert.equal(notes.status, "pending");
  clock.advance(clock.next() ?? 0);

  const socket = FakeSocket.last;
  socket.open();
  await flush();
  socket.take();
  // The new socket's ready never replaces the held cursor.
  socket.receive(ready({ cursor: "rsm_new" }));
  await flush();
  assert.deepEqual(socket.take(), [
    {
      type: "resume",
      cursor: "rsm_5",
      subscriptions: [
        { id: "s1", channel: "db.default.notes" },
        { id: "s2", channel: "account" },
      ],
    },
  ]);
  assert.equal(realtime.status, "connecting");

  // Nothing else goes out before resumed, not even a new channel's subscribe.
  const late = realtime.channel("db.default.todos");
  account.close();
  assert.deepEqual(socket.take(), []);

  const messages = record<RealtimeMessage>();
  notes.on("resync", (reason) => {
    messages.push({ type: "resync", reason });
  });
  notes.on("event", (e) => {
    messages.push({ type: "event", event: e });
  });
  socket.receive({ type: "subscribed", id: "s1" });
  socket.receive({ type: "subscribed", id: "s2" });
  socket.receive(event(["s1"], { cursor: "rsm_6" }));
  socket.receive({
    type: "resumed",
    complete: true,
    reason: null,
    replayed: 1,
    cursor: "rsm_7",
  });
  assert.equal(realtime.status, "connected");
  assert.deepEqual(
    messages.values.map((m) => m.type),
    ["event"],
  );
  assert.deepEqual(socket.take(), [
    { type: "unsubscribe", id: "s2" },
    { type: "subscribe", id: "s3", channel: "storage.avatars" },
    { type: "subscribe", id: "s5", channel: "db.default.todos" },
    { type: "subscribe", id: "s4", channel: "presence.doc.1" },
  ]);
  assert.equal(later.status, "pending");
  assert.equal(late.status, "pending");
  assert.equal(room.status, "pending");
});

test("an incomplete resume sends one resync before any event of the new connection (AC-10)", async () => {
  const { realtime, clock } = rig();
  const notes = realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  FakeSocket.last.serverClose(4011);
  clock.advance(clock.next() ?? 0);
  const messages: string[] = [];
  notes.on("event", () => messages.push("event"));
  notes.on("resync", (reason) => messages.push(`resync:${reason}`));
  await connect(FakeSocket.last);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  FakeSocket.last.receive({
    type: "resumed",
    complete: false,
    reason: "realtime.resume_expired",
    replayed: 0,
    cursor: "rsm_9",
  });
  FakeSocket.last.receive(event(["s1"]));
  assert.deepEqual(messages, ["resync:realtime.resume_expired", "event"]);

  // The debt is paid: the next drop and complete resume send none.
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  await connect(FakeSocket.last);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  FakeSocket.last.receive({
    type: "resumed",
    complete: true,
    reason: null,
    replayed: 0,
    cursor: "rsm_10",
  });
  assert.deepEqual(messages, ["resync:realtime.resume_expired", "event"]);
});

test("a debt carries across a drop before resumed", async () => {
  const { realtime, clock } = rig();
  const notes = realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  await connect(FakeSocket.last);
  assert.equal(FakeSocket.last.take()[1]?.type, "resume");
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  await connect(FakeSocket.last);
  assert.equal(FakeSocket.last.take()[1]?.type, "resume");
  const reasons: string[] = [];
  notes.on("resync", (reason) => reasons.push(reason));
  FakeSocket.last.receive({
    type: "resumed",
    complete: false,
    reason: "realtime.resume_unavailable",
    replayed: 0,
    cursor: "rsm_x",
  });
  assert.deepEqual(reasons, ["realtime.resume_unavailable"]);
});

test("a resume too large for one frame subscribes every channel with sdk.not_resumed (AC-9)", async () => {
  const { realtime, clock } = rig();
  const notes = realtime.channel("db.default.notes", {
    filter: { title: "x".repeat(215) },
  });
  await connect(FakeSocket.last);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  const reasons: string[] = [];
  notes.on("resync", (reason) => reasons.push(reason));
  await connect(FakeSocket.last, ready({ limits: { max_message_bytes: 300 } }));
  const sent = FakeSocket.last.take();
  assert.deepEqual(
    sent.map((f) => f.type),
    ["auth", "subscribe"],
  );
  assert.deepEqual(reasons, []);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  assert.deepEqual(reasons, ["sdk.not_resumed"]);
});

test("a subscribe too large fails its channel and sends nothing (AC-2)", async () => {
  const { realtime } = rig();
  const notes = realtime.channel("db.default.notes", {
    filter: { title: "x".repeat(20_000) },
  });
  await connect(FakeSocket.last);
  assert.equal(notes.status, "failed");
  assert.equal(notes.error?.code, "realtime.payload_too_large");
  assert.deepEqual(FakeSocket.last.types(), ["auth"]);
});

test("the resume is capped at max_subscriptions; the rest subscribe after resumed", async () => {
  const { realtime, clock } = rig();
  realtime.channel("db.default.a");
  realtime.channel("db.default.b");
  realtime.channel("db.default.c");
  await connect(FakeSocket.last);
  for (const id of ["s1", "s2", "s3"]) {
    FakeSocket.last.receive({ type: "subscribed", id });
  }
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  await connect(FakeSocket.last, ready({ limits: { max_subscriptions: 2 } }));
  const resume = FakeSocket.last.take()[1];
  assert.equal((resume?.subscriptions as unknown[]).length, 2);
  FakeSocket.last.receive({
    type: "resumed",
    complete: true,
    reason: null,
    replayed: 0,
    cursor: "rsm_r",
  });
  assert.deepEqual(FakeSocket.last.take(), [
    { type: "subscribe", id: "s3", channel: "db.default.c" },
  ]);
});

test("with no channel owing, a reconnect subscribes at once and sends no resume", async () => {
  const { realtime, clock } = rig();
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  await connect(FakeSocket.last);
  assert.deepEqual(FakeSocket.last.types(), ["auth", "subscribe"]);
});

test("a per entry resume error fails that channel only, with no resync", async () => {
  const { realtime, clock } = rig();
  const a = realtime.channel("db.default.a");
  const b = realtime.channel("db.default.b");
  await connect(FakeSocket.last);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  FakeSocket.last.receive({ type: "subscribed", id: "s2" });
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  await connect(FakeSocket.last);
  const reasons: string[] = [];
  a.on("resync", (reason) => reasons.push(reason));
  FakeSocket.last.receive({
    type: "error",
    id: "s1",
    code: "realtime.channel_not_found",
    message: "Gone.",
    hint: null,
    field: null,
  });
  FakeSocket.last.receive({ type: "subscribed", id: "s2" });
  FakeSocket.last.receive({
    type: "resumed",
    complete: false,
    reason: "realtime.resume_invalid",
    replayed: 0,
    cursor: "rsm_r",
  });
  assert.equal(a.status, "failed");
  assert.deepEqual(reasons, []);
  assert.equal(b.status, "subscribed");
});

test("a renew timer fires at expires_at minus 90 seconds and sends one auth on the same socket (AC-6)", async () => {
  const { realtime, clock, auth } = rig();
  FakeSocket.autoPong = true;
  realtime.channel("db.default.notes");
  const expires = new Date(clock.now + 15 * 60_000).toISOString();
  await connect(FakeSocket.last, ready({ expiresAt: expires }));
  FakeSocket.last.take();
  auth.renewWith = () => {
    auth.current = "tok_2";
    // The session's own refresh event arrives too; it must not send a second auth.
    auth.emit({ kind: "refreshed", userId: "usr_1" });
    return Promise.resolve("tok_2");
  };
  clock.advance(15 * 60_000 - 90_000 - 1);
  assert.deepEqual(auth.renewCalls, []);
  clock.advance(1);
  await flush();
  assert.deepEqual(auth.renewCalls, [["tok_1", "sdk.renew"]]);
  assert.deepEqual(FakeSocket.last.take(), [{ type: "auth", token: "tok_2" }]);
  FakeSocket.last.receive(
    ready({
      cursor: "rsm_renew",
      expiresAt: new Date(clock.now + 15 * 60_000).toISOString(),
    }),
  );
  await flush();
  assert.deepEqual(FakeSocket.last.take(), []);
  assert.equal(FakeSocket.all.length, 1);
  // The rearmed timer fires again later.
  clock.advance(15 * 60_000 - 90_000);
  await flush();
  assert.equal(auth.renewCalls.length, 2);
});

test("a renew ready never replaces the cursor", async () => {
  const { realtime, clock, auth } = rig();
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last, ready({ cursor: "rsm_first" }));
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  auth.current = "tok_2";
  auth.emit({ kind: "refreshed", userId: "usr_1" });
  await flush();
  FakeSocket.last.receive(ready({ cursor: "rsm_renew" }));
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  await connect(FakeSocket.last);
  assert.equal(FakeSocket.last.take()[1]?.cursor, "rsm_first");
});

test("a refresh sends a new auth; refreshes while one waits coalesce into one more (AC-6)", async () => {
  const { realtime, auth } = rig();
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.take();
  auth.current = "tok_2";
  auth.emit({ kind: "refreshed", userId: "usr_1" });
  await flush();
  assert.deepEqual(FakeSocket.last.take(), [{ type: "auth", token: "tok_2" }]);
  auth.current = "tok_3";
  auth.emit({ kind: "refreshed", userId: "usr_1" });
  auth.current = "tok_4";
  auth.emit({ kind: "refreshed", userId: "usr_1" });
  await flush();
  assert.deepEqual(FakeSocket.last.take(), []);
  FakeSocket.last.receive(ready());
  await flush();
  assert.deepEqual(FakeSocket.last.take(), [{ type: "auth", token: "tok_4" }]);
});

test("a renew that comes up during a resume is sent after resumed", async () => {
  const { realtime, clock, auth } = rig();
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  await connect(FakeSocket.last);
  FakeSocket.last.take();
  auth.current = "tok_2";
  auth.emit({ kind: "refreshed", userId: "usr_1" });
  await flush();
  assert.deepEqual(FakeSocket.last.take(), []);
  FakeSocket.last.receive({
    type: "resumed",
    complete: true,
    reason: null,
    replayed: 0,
    cursor: "rsm_r",
  });
  await flush();
  assert.deepEqual(FakeSocket.last.take(), [{ type: "auth", token: "tok_2" }]);
});

test("a sign out reconnects at once as a guest; owed channels resync and refused ones try again (AC-6)", async () => {
  const { realtime, auth } = rig();
  const notes = realtime.channel("db.default.notes");
  const account = realtime.channel("account");
  await connect(FakeSocket.last, ready({ cursor: "rsm_user" }));
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  FakeSocket.last.receive({
    type: "error",
    id: "s2",
    code: "realtime.channel_forbidden",
    message: "No.",
    hint: null,
    field: null,
  });
  assert.equal(account.status, "failed");
  const first = FakeSocket.last;

  auth.current = null;
  auth.emit({ kind: "signed_out", userId: null });
  assert.deepEqual(first.closedWith, {
    code: 1000,
    reason: "sdk.identity_changed",
  });
  assert.equal(FakeSocket.all.length, 2);
  assert.equal(account.status, "pending");
  const reasons: string[] = [];
  notes.on("resync", (reason) => reasons.push(reason));
  await connect(FakeSocket.last, ready({ userId: null, cursor: "rsm_guest" }));
  // No resume: the cursor was cleared.
  assert.deepEqual(FakeSocket.last.take(), [
    { type: "auth" },
    { type: "subscribe", id: "s1", channel: "db.default.notes" },
    { type: "subscribe", id: "s2", channel: "account" },
  ]);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  assert.deepEqual(reasons, ["sdk.not_resumed"]);
});

test("a sign in while the socket signs in is caught at ready", async () => {
  const { realtime, auth } = rig();
  realtime.channel("db.default.notes");
  auth.emit({ kind: "signed_out", userId: null });
  await connect(FakeSocket.last, ready({ userId: "usr_1" }));
  assert.equal(FakeSocket.all.length, 2);
});

test("disconnect keeps channels and the cursor; connect resumes (AC-16)", async () => {
  const { realtime, clock } = rig();
  const notes = realtime.channel("db.default.notes");
  await connect(FakeSocket.last, ready({ cursor: "rsm_a" }));
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  realtime.disconnect();
  assert.equal(realtime.status, "disconnected");
  assert.deepEqual(FakeSocket.last.closedWith, {
    code: 1000,
    reason: "sdk.disconnect",
  });
  assert.equal(notes.status, "pending");
  realtime.channel("account");
  clock.advance(60_000);
  assert.equal(FakeSocket.all.length, 1);
  realtime.connect();
  assert.equal(FakeSocket.all.length, 2);
  await connect(FakeSocket.last);
  assert.equal(FakeSocket.last.take()[1]?.cursor, "rsm_a");
});

test("connect with no open channel stays idle", () => {
  const { realtime } = rig();
  realtime.disconnect();
  realtime.connect();
  assert.equal(realtime.status, "idle");
  assert.equal(FakeSocket.all.length, 0);
});

test("close ends every channel and the socket; a channel afterwards throws (AC-16)", async () => {
  const { realtime } = rig();
  const notes = realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  realtime.close();
  assert.equal(notes.status, "closed");
  assert.deepEqual(FakeSocket.last.closedWith, {
    code: 1000,
    reason: "sdk.closed",
  });
  assert.throws(() => realtime.channel("db.default.notes"), {
    code: "sdk.realtime_closed",
  });
});

test("the status listener hears each change once", async () => {
  const { realtime, clock } = rig();
  const statuses = record<RealtimeStatus>();
  realtime.on("status", statuses.push);
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  assert.deepEqual(statuses.values, [
    "connecting",
    "connected",
    "reconnecting",
    "connecting",
  ]);
});

test("the client paces what it sends: max_messages_per_window minus 10 per window (AC-14)", async () => {
  const { realtime, clock } = rig();
  for (let i = 0; i < 12; i++) {
    realtime.channel(`db.default.t${String(i)}`);
  }
  await connect(
    FakeSocket.last,
    ready({ limits: { max_messages_per_window: 15, window_seconds: 10 } }),
  );
  // auth plus 4 subscribes fit in the first window.
  assert.equal(FakeSocket.last.sent.length, 5);
  clock.advance(10_000);
  assert.equal(FakeSocket.last.sent.length, 10);
  clock.advance(10_000);
  assert.equal(
    FakeSocket.last.types().filter((type) => type === "subscribe").length,
    12,
  );
});

test("presence: shared handles, one subscribe, the state tracked after subscribed and again after a reconnect (AC-12)", async () => {
  const { realtime, clock } = rig();
  const a = realtime.presence("doc.1");
  const b = realtime.presence("doc.1");
  assert.equal(a.id, b.id);
  a.track({ name: "Ada" });
  await connect(FakeSocket.last);
  assert.deepEqual(FakeSocket.last.take().slice(1), [
    { type: "subscribe", id: "s1", channel: "presence.doc.1" },
  ]);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  assert.deepEqual(FakeSocket.last.take(), [
    { type: "presence", id: "s1", state: { name: "Ada" } },
  ]);

  const changes = record<PresenceChange>();
  b.on("change", changes.push);
  const member = (key: string, user: string, self = false) => ({
    key,
    caller: { type: "user", user_id: user },
    state: { name: key },
    self,
  });
  FakeSocket.last.receive({
    type: "presence",
    id: "s1",
    event: "sync",
    members: [member("k1", "usr_1", true), member("k2", "usr_2")],
  });
  FakeSocket.last.receive({
    type: "presence",
    id: "s1",
    event: "join",
    members: [member("k3", "usr_2")],
  });
  FakeSocket.last.receive({
    type: "presence",
    id: "s1",
    event: "leave",
    members: [member("k2", "usr_2")],
  });
  assert.deepEqual(
    changes.values.map((c) => [
      c.event,
      c.member?.key ?? null,
      c.members.length,
    ]),
    [
      ["sync", null, 2],
      ["join", "k3", 3],
      ["leave", "k2", 2],
    ],
  );
  assert.equal(a.members[0]?.self, true);
  assert.deepEqual([...a.byUser().keys()], ["usr_1", "usr_2"]);

  // A drop empties the room with one synthetic sync, and the state goes again after the next subscribed.
  FakeSocket.last.serverClose(1006);
  assert.deepEqual(changes.values.at(-1), {
    event: "sync",
    member: null,
    members: [],
  });
  clock.advance(clock.next() ?? 0);
  await connect(FakeSocket.last);
  FakeSocket.last.take();
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  assert.deepEqual(FakeSocket.last.take(), [
    { type: "presence", id: "s1", state: { name: "Ada" } },
  ]);

  // The last track wins; untrack sends null.
  b.track({ name: "Grace" });
  b.untrack();
  assert.deepEqual(FakeSocket.last.take(), [
    { type: "presence", id: "s1", state: { name: "Grace" } },
    { type: "presence", id: "s1", state: null },
  ]);

  // Closing one handle keeps the room; the last one unsubscribes.
  a.close();
  assert.equal(a.status, "closed");
  assert.equal(b.status, "subscribed");
  assert.deepEqual(FakeSocket.last.take(), []);
  b.close();
  assert.deepEqual(FakeSocket.last.take(), [{ type: "unsubscribe", id: "s1" }]);
});

test("presence checks the state's size and shape; room errors do not fail the room (AC-12, AC-14)", async () => {
  const { realtime } = rig();
  const room = realtime.presence("doc.2");
  assert.throws(() => room.track({ big: "x".repeat(2_000) }), {
    code: "realtime.payload_too_large",
  });
  assert.throws(
    () => room.track([1] as unknown as Record<string, unknown>),
    TypeError,
  );
  await connect(FakeSocket.last);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  const errors = record<OrvanoRealtimeError>();
  room.on("error", errors.push);
  FakeSocket.last.receive({
    type: "error",
    id: "s1",
    code: "realtime.room_full",
    message: "Full.",
    hint: null,
    field: null,
  });
  assert.equal(room.status, "subscribed");
  assert.equal(errors.values[0]?.code, "realtime.room_full");
  room.close();
  room.track({ a: 1 });
});

test("broadcast: send only while subscribed, never queued; messages reach every handle (AC-13)", async () => {
  const { realtime } = rig();
  const a = realtime.broadcast("game.1");
  const b = realtime.broadcast("game.1");
  assert.equal(a.send("move", { x: 1 }), false);
  assert.throws(() => a.send("bad event!"), TypeError);
  assert.throws(() => a.send("big", "x".repeat(9_000)), {
    code: "realtime.payload_too_large",
  });
  await connect(FakeSocket.last);
  FakeSocket.last.take();
  assert.equal(a.send("move", { x: 1 }), false);
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  assert.equal(a.send("move", { x: 1 }), true);
  assert.deepEqual(FakeSocket.last.take(), [
    { type: "broadcast", id: "s1", event: "move", payload: { x: 1 } },
  ]);
  const got = record<unknown>();
  b.on("message", got.push);
  FakeSocket.last.receive({
    type: "broadcast",
    id: "s1",
    event: "move",
    payload: { x: 2 },
    from: { type: "user", user_id: "usr_2" },
  });
  assert.deepEqual(got.values, [
    {
      event: "move",
      payload: { x: 2 },
      from: { type: "user", userId: "usr_2" },
    },
  ]);
  b.close();
  assert.equal(b.send("move"), false);
});

test("the iterator buffers from its creation and closes the channel when the loop ends (AC-3)", async () => {
  const { realtime } = rig();
  const channel = realtime.channel("db.default.notes");
  const iterator = channel[Symbol.asyncIterator]();
  await connect(FakeSocket.last);
  FakeSocket.last.take();
  FakeSocket.last.receive(event(["s1"], { id: "evt_a" }));
  FakeSocket.last.receive(event(["s1"], { id: "evt_b" }));
  const first = await iterator.next();
  assert.equal(
    (first.value as Extract<RealtimeMessage, { type: "event" }>).event.id,
    "evt_a",
  );

  const ids: string[] = [];
  for await (const message of { [Symbol.asyncIterator]: () => iterator }) {
    if (message.type === "event") {
      ids.push(message.event.id);
    }
    break;
  }
  assert.deepEqual(ids, ["evt_b"]);
  assert.equal(channel.status, "closed");
  assert.deepEqual(FakeSocket.last.take(), [{ type: "unsubscribe", id: "s1" }]);
  // An iterator made after close ends at once.
  assert.deepEqual(await channel[Symbol.asyncIterator]().next(), {
    value: undefined,
    done: true,
  });
});

test("an iterator yields what it buffered, then throws the channel's error", async () => {
  const { realtime } = rig();
  const channel = realtime.channel("db.default.notes");
  const iterator = channel[Symbol.asyncIterator]();
  await connect(FakeSocket.last);
  FakeSocket.last.receive(event(["s1"], { id: "evt_a" }));
  FakeSocket.last.receive({
    type: "unsubscribed",
    id: "s1",
    reason: "realtime.channel_gone",
  });
  assert.equal((await iterator.next()).done, false);
  await assert.rejects(iterator.next(), { code: "realtime.channel_gone" });
  await assert.rejects(channel[Symbol.asyncIterator]().next(), {
    code: "realtime.channel_gone",
  });
});

test("an iterator over 1,000 unread messages keeps one resync", async () => {
  const { realtime } = rig();
  const channel = realtime.channel("db.default.notes");
  const iterator = channel[Symbol.asyncIterator]();
  await connect(FakeSocket.last);
  for (let i = 0; i < 1_001; i++) {
    FakeSocket.last.receive(event(["s1"]));
  }
  FakeSocket.last.receive(event(["s1"], { id: "evt_after" }));
  assert.deepEqual((await iterator.next()).value, {
    type: "resync",
    reason: "sdk.buffer_overflow",
  });
  const next = (await iterator.next()).value as Extract<
    RealtimeMessage,
    { type: "event" }
  >;
  assert.equal(next.event.id, "evt_after");
});

test("a server client with a fixed credential never renews and stops on 4001", async () => {
  const { realtime, auth } = rig();
  auth.current = "ork_key";
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last, ready({ userId: null }));
  FakeSocket.last.serverClose(4001);
  await flush();
  assert.equal(realtime.status, "failed");
});

test("an error thrown is an OrvanoRealtimeError with the realtime fields", () => {
  const error = new OrvanoRealtimeError({
    code: "realtime.room_full",
    message: "Full.",
    closeCode: 4029,
  });
  assert.equal(error.name, "OrvanoRealtimeError");
  assert.equal(error.hint, null);
  assert.equal(error.closeCode, 4029);
});

test("a renew that cannot reach the server is no refusal: the next 4001 asks again (AC-8)", async () => {
  const { realtime, auth, clock } = rig();
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last);
  auth.renewWith = () => Promise.reject(new Error("offline"));
  FakeSocket.last.serverClose(4001);
  await flush();
  assert.equal(realtime.status, "reconnecting");

  clock.advance(clock.next() ?? 0);
  FakeSocket.last.open();
  await flush();
  auth.renewWith = () => {
    auth.current = "tok_2";
    return Promise.resolve("tok_2");
  };
  FakeSocket.last.serverClose(4001);
  await flush();
  assert.equal(auth.renewCalls.length, 2);
  FakeSocket.last.open();
  await flush();
  assert.deepEqual(FakeSocket.last.take(), [{ type: "auth", token: "tok_2" }]);
});

test("a stopped client connects again when its session gets a new token (AC-8)", async () => {
  // Once after it was connected, once when no connection was ever ready.
  for (const connected of [true, false]) {
    const { realtime, auth } = rig();
    realtime.channel("db.default.notes");
    if (connected) {
      await connect(FakeSocket.last);
    } else {
      FakeSocket.last.open();
      await flush();
    }
    FakeSocket.last.serverClose(4001);
    await flush();
    assert.equal(realtime.status, "failed");
    const before = FakeSocket.all.length;

    auth.emit({ kind: "updated", userId: "usr_1" });
    assert.equal(realtime.status, "failed");
    auth.current = "tok_2";
    auth.emit({ kind: "refreshed", userId: "usr_1" });
    assert.equal(FakeSocket.all.length, before + 1);
    await connect(FakeSocket.last);
    assert.equal(FakeSocket.last.take()[0]?.token, "tok_2");
    assert.equal(realtime.status, "connected");
  }
});

test("a status listener that closes or disconnects is obeyed (AC-16)", async () => {
  for (const end of ["close", "disconnect"] as const) {
    const first = rig();
    first.realtime.on("status", (status) => {
      if (status === "connecting") {
        first.realtime[end]();
      }
    });
    first.realtime.channel("db.default.notes");
    assert.equal(FakeSocket.all.length, 0);
    assert.equal(
      first.realtime.status,
      end === "close" ? "idle" : "disconnected",
    );

    const second = rig();
    second.realtime.on("status", (status) => {
      if (status === "reconnecting") {
        second.realtime[end]();
      }
    });
    second.realtime.channel("db.default.notes");
    await connect(FakeSocket.last);
    FakeSocket.last.serverClose(1006);
    second.clock.advance(120_000);
    assert.equal(FakeSocket.all.length, 1);
  }
});

test("a status listener that opens a channel while connecting makes no second socket", () => {
  const { realtime } = rig();
  const off = realtime.on("status", () => {
    off();
    realtime.channel("account");
  });
  realtime.channel("db.default.notes");
  assert.equal(FakeSocket.all.length, 1);
});

test("a filter value must be a finite number (AC-2)", () => {
  const { realtime } = rig();
  for (const score of [NaN, Infinity, -Infinity]) {
    assert.throws(
      () => realtime.channel("db.default.notes", { filter: { score } }),
      TypeError,
    );
  }
  assert.equal(FakeSocket.all.length, 0);
});

test("every waiting next() of an iterator settles, in order (AC-3)", async () => {
  const { realtime } = rig();
  const channel = realtime.channel("db.default.notes");
  const closing = channel[Symbol.asyncIterator]();
  const waiting = [closing.next(), closing.next(), closing.next()];
  await connect(FakeSocket.last);
  FakeSocket.last.receive(event(["s1"], { id: "evt_a" }));
  channel.close();
  const settled = await Promise.race([Promise.all(waiting), flush()]);
  assert.deepEqual(
    settled?.map((result) => result.done),
    [false, true, true],
  );

  // On a failure the first one throws, and the others find the iterator done.
  const other = realtime.channel("db.default.notes");
  const failing = other[Symbol.asyncIterator]();
  const both = Promise.allSettled([failing.next(), failing.next()]);
  FakeSocket.last.receive({
    type: "unsubscribed",
    id: other.id,
    reason: "realtime.channel_gone",
  });
  const results = await Promise.race([both, flush()]);
  assert.deepEqual(
    results?.map((result) => result.status),
    ["rejected", "fulfilled"],
  );
});

/** A live room on a fresh client, with what it sent so far read. */
async function room() {
  const made = rig();
  const cursors = made.realtime.broadcast("cursors");
  await connect(FakeSocket.last);
  const socket = FakeSocket.last;
  socket.receive({ type: "subscribed", id: cursors.id });
  socket.take();
  return { ...made, cursors, socket };
}

test("send answers false once a whole window of room messages waits (AC-14)", async () => {
  const { realtime, clock, cursors, socket } = await room();
  const answers = Array.from({ length: 200 }, (_, i) =>
    cursors.send("move", i),
  );
  // 90 a window: auth and subscribe took two, then 88 went out and 90 wait.
  assert.equal(socket.take().length, 88);
  assert.equal(answers.filter((answer) => answer).length, 178);
  assert.equal(answers.indexOf(false), 178);

  // The client's own frames go before the waiting room messages, within one window.
  const notes = realtime.channel("db.default.notes");
  realtime.channel("account").close();
  clock.advance(10_000);
  const frames = socket.take();
  assert.deepEqual(
    frames.slice(0, 4).map((frame) => [frame.type, frame.payload]),
    [
      ["subscribe", undefined],
      ["subscribe", undefined],
      ["unsubscribe", undefined],
      ["broadcast", 88],
    ],
  );
  assert.equal(frames[0]?.id, notes.id);
  assert.equal(cursors.send("move", "later"), true);
});

test("a closed room's accepted broadcasts go before its unsubscribe (AC-14)", async () => {
  const { realtime, clock, cursors, socket } = await room();
  realtime.channel("db.default.notes");
  socket.take();
  for (let i = 0; i < 90; i++) {
    cursors.send("move", i);
  }
  cursors.close();
  assert.equal(socket.take().length, 87);
  clock.advance(10_000);
  assert.deepEqual(
    socket.take().map((frame) => [frame.type, frame.payload]),
    [
      ["broadcast", 87],
      ["broadcast", 88],
      ["broadcast", 89],
      ["unsubscribe", undefined],
    ],
  );
});

test("a presence room keeps only its newest waiting state (AC-14)", async () => {
  const { realtime, clock, cursors, socket } = await room();
  const doc = realtime.presence("doc");
  socket.receive({ type: "subscribed", id: doc.id });
  for (let i = 0; i < 87; i++) {
    cursors.send("move", i);
  }
  socket.take();
  for (let i = 0; i < 50; i++) {
    doc.track({ i });
  }
  clock.advance(10_000);
  assert.deepEqual(socket.take(), [
    { type: "presence", id: doc.id, state: { i: 49 } },
  ]);
});

test("a ping goes out while room messages wait, and its answer limit starts then (AC-5, AC-14)", async () => {
  const { realtime, clock, cursors, socket } = await room();
  FakeSocket.autoPong = true;
  let pings = 0;
  const send = socket.send.bind(socket);
  socket.send = (data) => {
    pings += data === '{"type":"ping"}' ? 1 : 0;
    send(data);
  };
  for (let second = 0; second < 120; second++) {
    for (let i = 0; i < 20; i++) {
      cursors.send("move", i);
    }
    clock.advance(1_000);
  }
  assert.equal(realtime.status, "connected");
  assert.equal(FakeSocket.all.length, 1);
  assert.equal(pings, 6);
});

test("a renewal that comes due during a resume still refreshes, after resumed (AC-6)", async () => {
  const { realtime, auth, clock } = rig();
  realtime.channel("db.default.notes");
  await connect(FakeSocket.last, ready({ cursor: "rsm_a" }));
  FakeSocket.last.receive({ type: "subscribed", id: "s1" });
  FakeSocket.last.serverClose(1006);
  clock.advance(clock.next() ?? 0);
  // 100 seconds left: the renew timer fires after 10.
  await connect(
    FakeSocket.last,
    ready({ expiresAt: new Date(clock.now + 100_000).toISOString() }),
  );
  clock.advance(10_000);
  await flush();
  assert.deepEqual(auth.renewCalls, []);

  auth.renewWith = () => {
    auth.current = "tok_2";
    return Promise.resolve("tok_2");
  };
  FakeSocket.last.take();
  FakeSocket.last.receive({
    type: "resumed",
    complete: true,
    replayed: 0,
    cursor: "rsm_b",
  });
  await flush();
  assert.deepEqual(auth.renewCalls, [["tok_1", "sdk.renew"]]);
  assert.deepEqual(FakeSocket.last.take(), [{ type: "auth", token: "tok_2" }]);
});
