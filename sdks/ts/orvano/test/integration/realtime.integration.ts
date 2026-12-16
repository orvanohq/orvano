// The realtime client against a real Orvano (spec 0048, *Critical test scenarios*): a TCP proxy in the test cuts the
// stream mid connection, and the client must resume with every missed event once, fetch again when it cannot, renew
// its credential on the open socket and follow a forced close. Needs the shared SDK test server, like the SDK suite.

import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { createServer, connect, type Server, type Socket } from "node:net";
import { dirname, resolve } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

import {
  createClient,
  type ChannelStatus,
  type OrvanoClient,
  type OrvanoRealtime,
  type PresenceChange,
  type RealtimeMessage,
  type SessionStore,
  type WebSocketConstructor,
} from "../../src/index.ts";
import { createAdminClient } from "../../src/server.ts";

type TestServer = { url: string; project: string; server_key: string };

const repoRoot = resolve(
  dirname(fileURLToPath(import.meta.url)),
  "../../../../..",
);
const file =
  process.env.ORVANO_TEST_SERVER ?? resolve(repoRoot, ".sdk-test-server.json");
const server = existsSync(file)
  ? (JSON.parse(readFileSync(file, "utf8")) as TestServer)
  : undefined;
if (server === undefined && process.env.CI !== undefined) {
  throw new Error(
    `No SDK test server file at ${file}. Start tools/Orvano.SdkTestServer first.`,
  );
}
const skip =
  server === undefined
    ? `no SDK test server file at ${file}; start tools/Orvano.SdkTestServer`
    : false;

function config(): TestServer {
  if (server === undefined) {
    throw new Error("unreachable: the test is skipped without a server");
  }
  return server;
}

const password = `correct horse ${crypto.randomUUID()}`;

/** A TCP proxy to the test server whose connections the test can cut, as a dropped network does. */
class CuttingProxy {
  readonly #server: Server;
  readonly #sockets = new Set<Socket>();
  #down = false;
  port = 0;

  constructor(target: URL) {
    this.#server = createServer((client) => {
      if (this.#down) {
        client.destroy();
        return;
      }
      const upstream = connect(Number(target.port), target.hostname);
      for (const [a, b] of [
        [client, upstream],
        [upstream, client],
      ] as const) {
        a.pipe(b);
        a.on("error", () => b.destroy());
        a.on("close", () => b.destroy());
        this.#sockets.add(a);
        a.on("close", () => this.#sockets.delete(a));
      }
    });
  }

  start(): Promise<string> {
    return new Promise((done) => {
      this.#server.listen(0, "127.0.0.1", () => {
        const address = this.#server.address();
        this.port =
          typeof address === "object" && address !== null ? address.port : 0;
        done(`http://127.0.0.1:${String(this.port)}`);
      });
    });
  }

  /** Cuts every open connection with no close frame, and refuses new ones until `heal()`. */
  cut(): void {
    this.#down = true;
    for (const socket of this.#sockets) {
      socket.resetAndDestroy();
    }
  }

  heal(): void {
    this.#down = false;
  }

  stop(): Promise<void> {
    this.cut();
    return new Promise((done) => this.#server.close(() => done()));
  }
}

/** The runtime's WebSocket, recording every frame the client sends. */
function recordingWebSocket(sent: string[]): WebSocketConstructor {
  return class extends WebSocket {
    override send(data: string): void {
      sent.push(data);
      super.send(data);
    }
  };
}

class MapStore implements SessionStore {
  readonly items = new Map<string, string>();
  getItem(key: string): string | null {
    return this.items.get(key) ?? null;
  }
  setItem(key: string, value: string): void {
    this.items.set(key, value);
  }
  removeItem(key: string): void {
    this.items.delete(key);
  }
}

async function until(
  what: string,
  check: () => boolean,
  ms = 15_000,
): Promise<void> {
  const end = Date.now() + ms;
  while (!check()) {
    if (Date.now() > end) {
      throw new Error(`Timed out waiting for ${what}.`);
    }
    await new Promise((r) => setTimeout(r, 20));
  }
}

function statusOf(channel: { status: ChannelStatus }): () => boolean {
  return () => channel.status === "subscribed";
}

/** Signs a new user up on a client that talks through `url`, and a second client for the same user straight to the server. */
async function signedIn(
  url: string,
  extra: { store?: MapStore; sent?: string[] } = {},
) {
  const { project } = config();
  const email = `rt-ts+${crypto.randomUUID()}@example.com`;
  const client = createClient({
    url,
    project,
    storage: extra.store ?? null,
    webSocket:
      extra.sent === undefined ? undefined : recordingWebSocket(extra.sent),
  });
  const { user } = await client.auth.signUpWithPassword({ email, password });
  const writer = createClient({ url: config().url, project, storage: null });
  await writer.auth.signInWithPassword({ email, password });
  return { client, writer, user };
}

function collect(realtime: OrvanoRealtime, name: string) {
  const channel = realtime.channel(name);
  const messages: RealtimeMessage[] = [];
  channel.on("event", (event) => messages.push({ type: "event", event }));
  channel.on("resync", (reason) => messages.push({ type: "resync", reason }));
  return { channel, messages };
}

function rowIds(messages: RealtimeMessage[]): string[] {
  return messages.map((m) =>
    m.type === "resync"
      ? `resync:${m.reason}`
      : `${m.event.type}:${String((m.event.data as { row: { id: unknown } }).row.id)}`,
  );
}

function dispose(...clients: OrvanoClient[]): void {
  for (const client of clients) {
    client.dispose();
  }
}

test(
  "a dropped connection resumes with every missed event once, in order, then live ones (AC-1 to AC-4, AC-7, AC-9, AC-11)",
  { skip },
  async () => {
    const proxy = new CuttingProxy(new URL(config().url));
    const url = await proxy.start();
    const { client, writer } = await signedIn(url);
    try {
      const notes = collect(client.realtime, "db.default.notes");
      const account = client.realtime.channel("account");
      await until(
        "subscribed",
        () => statusOf(notes.channel)() && statusOf(account)(),
      );
      assert.equal(client.realtime.status, "connected");

      const first = await writer.row.create("default", "notes", {
        title: "first",
      });
      await until("the first event", () => notes.messages.length === 1);

      proxy.cut();
      await until("the drop", () => client.realtime.status === "reconnecting");
      const second = await writer.row.create("default", "notes", {
        title: "second",
      });
      await writer.row.update("default", "notes", String(first.id), {
        done: true,
      });
      await writer.row.delete("default", "notes", String(second.id));
      proxy.heal();
      await until("the resume", () => client.realtime.status === "connected");
      await until("the missed events", () => notes.messages.length === 4);

      const third = await writer.row.create("default", "notes", {
        title: "third",
      });
      await until("a live event", () => notes.messages.length === 5);
      assert.deepEqual(rowIds(notes.messages), [
        `db.row.created:${String(first.id)}`,
        `db.row.created:${String(second.id)}`,
        `db.row.updated:${String(first.id)}`,
        `db.row.deleted:${String(second.id)}`,
        `db.row.created:${String(third.id)}`,
      ]);
    } finally {
      dispose(client, writer);
      await proxy.stop();
    }
  },
);

test(
  "a change of the user's labels while dropped sends one resync before new events (AC-10)",
  { skip },
  async () => {
    const proxy = new CuttingProxy(new URL(config().url));
    const url = await proxy.start();
    const { client, writer, user } = await signedIn(url);
    const admin = createAdminClient({
      url: config().url,
      project: config().project,
      apiKey: config().server_key,
    });
    try {
      const notes = collect(client.realtime, "db.default.notes");
      await until("subscribed", statusOf(notes.channel));
      proxy.cut();
      await until("the drop", () => client.realtime.status === "reconnecting");
      await admin.user.update(user.id, { labels: ["realtime-test"] });
      proxy.heal();
      await until("the resume", () => client.realtime.status === "connected");
      await until("the resync", () => notes.messages.length === 1);
      const row = await writer.row.create("default", "notes", {
        title: "after",
      });
      await until("a live event", () => notes.messages.length === 2);
      assert.deepEqual(rowIds(notes.messages), [
        "resync:realtime.resume_changed",
        `db.row.created:${String(row.id)}`,
      ]);
    } finally {
      dispose(client, writer);
      await proxy.stop();
    }
  },
);

test(
  "a session refresh renews the credential on the open socket (AC-6)",
  { skip },
  async () => {
    const store = new MapStore();
    const { client: signUp, writer } = await signedIn(config().url, { store });
    signUp.dispose();
    // The stored token now has 61 seconds left: good at first, under the 60 second refresh margin a moment later.
    const key = `orvano.session.${config().project}`;
    const stored = JSON.parse(store.items.get(key) ?? "null") as {
      access_expires_at: number;
    };
    stored.access_expires_at = Date.now() + 61_500;
    store.items.set(key, JSON.stringify(stored));

    const sent: string[] = [];
    const client = createClient({
      url: config().url,
      project: config().project,
      storage: store,
      webSocket: recordingWebSocket(sent),
    });
    try {
      const notes = collect(client.realtime, "db.default.notes");
      await until("subscribed", statusOf(notes.channel));
      const auths = () =>
        sent.filter((text) => text.startsWith('{"type":"auth"')).length;
      assert.equal(auths(), 1);

      await new Promise((r) => setTimeout(r, 2_000));
      await client.session.getAccessToken();
      await until("the renew auth", () => auths() === 2);

      const row = await writer.row.create("default", "notes", {
        title: "after renew",
      });
      await until(
        "an event on the same socket",
        () => notes.messages.length === 1,
      );
      assert.deepEqual(rowIds(notes.messages), [
        `db.row.created:${String(row.id)}`,
      ]);
      assert.equal(client.realtime.status, "connected");
    } finally {
      dispose(client, writer);
    }
  },
);

test(
  "an ended session closes 4001; the client signs out and comes back as a guest (AC-8, AC-15)",
  { skip },
  async () => {
    const { client, writer, user } = await signedIn(config().url);
    const admin = createAdminClient({
      url: config().url,
      project: config().project,
      apiKey: config().server_key,
    });
    try {
      const account = client.realtime.channel("account");
      await until("subscribed", statusOf(account));
      const signedOut = new Promise<void>((done) => {
        client.session.onChange((event) => {
          if (event.type === "signed_out") {
            done();
          }
        });
      });
      await admin.user.endSessions(user.id);
      await signedOut;
      await until(
        "account refused for the guest",
        () => account.status === "failed",
      );
      assert.equal(account.error?.code, "realtime.channel_forbidden");
      assert.equal(client.realtime.status, "connected");
    } finally {
      dispose(client, writer);
    }
  },
);

test(
  "two users meet in a presence room and broadcast to each other (AC-12, AC-13)",
  { skip },
  async () => {
    const one = await signedIn(config().url);
    const two = await signedIn(config().url);
    const room = `doc.${crypto.randomUUID()}`;
    try {
      const aPresence = one.client.realtime.presence(room);
      const bPresence = two.client.realtime.presence(room);
      aPresence.track({ name: "a" });
      bPresence.track({ name: "b" });
      const changes: PresenceChange[] = [];
      aPresence.on("change", (change) => changes.push(change));
      await until(
        "both members",
        () => aPresence.members.length === 2 && bPresence.members.length === 2,
      );
      assert.equal(aPresence.members.filter((m) => m.self).length, 1);
      assert.deepEqual(
        [...aPresence.byUser().keys()].sort(),
        [one.user.id, two.user.id].sort(),
      );

      const aCast = one.client.realtime.broadcast(room);
      const bCast = two.client.realtime.broadcast(room);
      const gotA: unknown[] = [];
      const gotB: unknown[] = [];
      aCast.on("message", (m) => gotA.push(m));
      bCast.on("message", (m) => gotB.push(m));
      await until(
        "both subscribed",
        () => statusOf(aCast)() && statusOf(bCast)(),
      );
      assert.equal(aCast.send("wave", { hi: 1 }), true);
      await until("the broadcast", () => gotB.length === 1);
      assert.deepEqual(gotB[0], {
        event: "wave",
        payload: { hi: 1 },
        from: { type: "user", userId: one.user.id },
      });
      assert.equal(gotA.length, 0);

      bPresence.close();
      await until("the leave", () => aPresence.members.length === 1);
      assert.ok(changes.some((c) => c.event === "leave"));
    } finally {
      dispose(one.client, one.writer, two.client, two.writer);
    }
  },
);

test("a server key subscribes with createAdminClient", { skip }, async () => {
  const admin = createAdminClient({
    url: config().url,
    project: config().project,
    apiKey: config().server_key,
  });
  const { client, writer } = await signedIn(config().url);
  try {
    const notes = admin.realtime.channel("db.default.notes");
    const got: string[] = [];
    notes.on("event", (event) => got.push(event.id));
    await until("subscribed", statusOf(notes));
    await writer.row.create("default", "notes", { title: "seen by the key" });
    await until("the event", () => got.length === 1);
  } finally {
    admin.realtime.close();
    dispose(client, writer);
  }
});
