// The TypeScript SDK against a real Orvano (spec 0019, AC-19). The shared SDK test server (spec 0020,
// tools/Orvano.SdkTestServer) starts one and writes its address, project, server key and Mailpit address to a JSON
// file: ORVANO_TEST_SERVER, else .sdk-test-server.json at the repo root. Without the file the suite skips, except
// in CI, where it fails.

import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

import {
  OrvanoApiError,
  createClient,
  isOrvanoError,
  type SessionEvent,
  type SessionStore,
} from "../../src/index.ts";
import { createAdminClient } from "../../src/server.ts";
import { createServerClientWith } from "../../src/next/server-client.ts";
import { Jar } from "../next/support.ts";
import type { Database } from "../../../../../examples/next/orvano-types.ts";

type TestServer = {
  url: string;
  project: string;
  server_key: string;
  /** A key holding only auth.forward_client_ip (spec 0026). */
  forwarding_key?: string;
  mailpit_url: string;
  redirect_url: string;
  /** Set when the server started the stub provider (spec 0022). */
  oauth_providers?: string;
  /** An agent token holding database.read (spec 0033). */
  agent_token?: string;
  /** A bucket the server key uploads to (spec 0041). Shared by every suite: use unique names, never count the list. */
  bucket?: string;
};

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

/** A store a test can read and rewrite. */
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

function userClient(storage: SessionStore | null = null) {
  const { url, project } = config();
  return createClient({ url, project, storage });
}

function admin() {
  const { url, project, server_key } = config();
  return createAdminClient({ url, project, apiKey: server_key });
}

function newEmail(): string {
  return `sdk-ts+${crypto.randomUUID()}@example.com`;
}

const password = `correct horse ${crypto.randomUUID()}`;

/** Moves the stored access expiry into the past, so the next authenticated call refreshes first. */
function expire(store: MapStore): string {
  const key = `orvano.session.${config().project}`;
  const value = JSON.parse(store.items.get(key) ?? "null") as {
    refresh_token: string;
    access_expires_at: number;
  };
  value.access_expires_at = Date.now() - 1000;
  store.items.set(key, JSON.stringify(value));
  return value.refresh_token;
}

function storedRefreshToken(store: MapStore): string | undefined {
  const text = store.items.get(`orvano.session.${config().project}`);
  return text === undefined
    ? undefined
    : (JSON.parse(text) as { refresh_token: string }).refresh_token;
}

test("sign up, sign in and read the session", { skip }, async () => {
  const email = newEmail();
  const phone = userClient();
  const signedUp = await phone.auth.signUpWithPassword({ email, password });
  assert.equal(signedUp.user.email, email);
  assert.equal((await phone.session.get())?.user.id, signedUp.user.id);

  const laptop = userClient();
  await laptop.auth.signInWithPassword({ email, password });
  const current = await laptop.auth.getSession();
  assert.equal(current.user.id, signedUp.user.id);
  assert.notEqual(current.session.id, signedUp.session.id);
});

test("a proactive refresh rotates the refresh token", { skip }, async () => {
  const store = new MapStore();
  await userClient(store).auth.signUpWithPassword({
    email: newEmail(),
    password,
  });
  const before = expire(store);

  const later = userClient(store);
  const events: string[] = [];
  later.session.onChange((e) => events.push(e.type));
  await later.auth.getSession();
  assert.notEqual(storedRefreshToken(store), before);
  assert.deepEqual(events.slice(0, 1), ["refreshed"]);
});

test(
  "two clients on one store refresh at once and both stay signed in",
  { skip },
  async () => {
    const store = new MapStore();
    await userClient(store).auth.signUpWithPassword({
      email: newEmail(),
      password,
    });
    expire(store);

    const a = userClient(store);
    const b = userClient(store);
    const [one, two] = await Promise.all([
      a.auth.getSession(),
      b.auth.getSession(),
    ]);
    assert.equal(one.session.id, two.session.id);
    assert.notEqual(await a.session.get(), null);
    assert.notEqual(await b.session.get(), null);
  },
);

test("sign out ends the session on the server and here", { skip }, async () => {
  const client = userClient();
  await client.auth.signUpWithPassword({ email: newEmail(), password });
  const events: SessionEvent[] = [];
  client.session.onChange((e) => events.push(e));
  await client.auth.endSession();
  assert.equal(await client.session.get(), null);
  assert.deepEqual(
    events.map((e) => (e.type === "signed_out" ? e.reason : e.type)),
    ["signed_out"],
  );
});

test(
  "a server key ending the user's sessions signs the user client out with session_ended",
  { skip },
  async () => {
    const client = userClient();
    const { user } = await client.auth.signUpWithPassword({
      email: newEmail(),
      password,
    });
    const events: SessionEvent[] = [];
    client.session.onChange((e) => events.push(e));

    await admin().user.endSessions(user.id);
    await assert.rejects(client.auth.getSession(), (e: unknown) =>
      isOrvanoError(e, "auth.session_ended"),
    );
    assert.equal(await client.session.get(), null);
    assert.deepEqual(
      events.map((e) => (e.type === "signed_out" ? e.reason : e.type)),
      ["session_ended"],
    );
  },
);

test("a problem is a typed OrvanoApiError", { skip }, async () => {
  const email = newEmail();
  const client = userClient();
  await client.auth.signUpWithPassword({ email, password });
  const error = await userClient()
    .auth.signInWithPassword({ email, password: "not the password at all" })
    .catch((e: unknown) => e);
  assert.ok(error instanceof OrvanoApiError);
  assert.equal(error.status, 401);
  assert.equal(error.code, "auth.invalid_credentials");
  assert.notEqual(error.hint, "");
  assert.notEqual(error.requestId, null);
});

test("one idempotency key replays the first answer", { skip }, async () => {
  const idempotencyKey = crypto.randomUUID();
  const email = newEmail();
  const first = await admin().user.create({ email }, { idempotencyKey });
  const second = await admin().user.create({ email }, { idempotencyKey });
  assert.equal(second.id, first.id);
});

test("a dry run stores nothing", { skip }, async () => {
  const client = userClient();
  const email = newEmail();
  await client.auth.dryRun.signUpWithPassword({ email, password });
  assert.equal(await client.session.get(), null);
  // The email is still free: nothing was created.
  await client.auth.signUpWithPassword({ email, password });
});

test(
  "a verification link from Mailpit verifies the email through handleEmailLink",
  { skip },
  async () => {
    const { mailpit_url, redirect_url } = config();
    const email = newEmail();
    const client = userClient();
    await client.auth.signUpWithPassword({ email, password, redirect_url });

    const link = await waitForLink(mailpit_url, email);
    const events: string[] = [];
    client.session.onChange((e) => events.push(e.type));
    const answer = await client.handleEmailLink(link);
    assert.equal(answer?.action, "verify_email");
    assert.ok("user" in answer && answer.user.email_verified);
    assert.equal((await client.session.get())?.user.email_verified, true);
    assert.deepEqual(events, ["updated"]);
  },
);

test(
  "a server transaction creates a note and changes it through a ref (spec 0038)",
  { skip },
  async () => {
    const server = admin();
    const title = `tx ${crypto.randomUUID()}`;
    const { results } = await server.transaction.run("default", {
      steps: [
        { op: "create", table: "notes", ref: "note", data: { title } },
        {
          op: "update",
          table: "notes",
          row_ref: "note",
          data: { done: true },
          select: "id,title,done",
        },
      ],
    });

    assert.deepEqual(
      results.map((r) => r.op),
      ["create", "update"],
    );
    const [create, update] = results;
    assert.ok(create?.row && update?.row);
    assert.equal(update.row.id, create.row.id);
    assert.equal(update.row.title, title);
    assert.equal(update.row.done, true);
    assert.equal(update.rows, null);
    await server.row.delete("default", "notes", String(create.row.id));
  },
);

test(
  "the admin client creates and reads a user and starts a session for them",
  { skip },
  async () => {
    const server = admin();
    const email = newEmail();
    const user = await server.user.create({ email });
    assert.equal((await server.user.get(user.id)).email, email);
    const tokens = await server.user.createSession(user.id, {});
    assert.equal(tokens.user.id, user.id);
    assert.equal(typeof tokens.access_token, "string");
  },
);

test(
  "a Google sign in through the stub provider ends in handleEmailLink with a session (spec 0022)",
  { skip },
  async () => {
    const { redirect_url, oauth_providers } = config();
    assert.ok(
      oauth_providers?.split(" ").includes("google"),
      "This SDK test server started no stub provider; restart tools/Orvano.SdkTestServer.",
    );
    const store = new MapStore();
    const client = userClient(store);

    const started = await client.startOAuth({
      provider: "google",
      redirectUrl: redirect_url,
      navigate: false,
    });
    // The browser's part: the stub approves at once, then Orvano's callback sends it to the app page.
    const landing = await followRedirects(started.authorizationUrl, 2);
    assert.match(landing, /orvano_action=oauth/);
    const answer = await client.handleEmailLink(landing);

    assert.equal(answer?.action, "oauth");
    assert.ok("user" in answer);
    assert.ok(answer.user.identities.some((i) => i.provider === "google"));
    assert.equal((await client.session.get())?.user.id, answer.user.id);
    assert.equal(store.items.has(`orvano.oauth.${config().project}`), false);
  },
);

/** Follows `hops` redirects by hand, as a browser would, and answers where the last one points. */
async function followRedirects(start: string, hops: number): Promise<string> {
  let next = start;
  for (let hop = 0; hop < hops; hop++) {
    const response = await fetch(next, { redirect: "manual" });
    const location = response.headers.get("location");
    assert.equal(response.status, 303, `${next} answered ${response.status}`);
    assert.ok(location !== null);
    next = new URL(location, next).href;
  }
  return next;
}

test(
  "a Next.js server client with a forwarding key records the end user's address on the session (spec 0026, AC-16)",
  { skip },
  async () => {
    const { url, project, forwarding_key } = config();
    assert.ok(forwarding_key, "the SDK test server prints a forwarding_key");
    const jar = new Jar();
    const client = createServerClientWith(
      {
        cookies: () => Promise.resolve(jar),
        userAgent: () => Promise.resolve("Mozilla/5.0 Integration"),
        headers: () =>
          Promise.resolve(
            new Headers({ "x-forwarded-for": "198.51.100.9, 203.0.113.42" }),
          ),
      },
      { url, project, forwardingKey: forwarding_key },
    );

    await client.auth.signUpWithPassword({ email: newEmail(), password });
    const current = await client.session.get();

    assert.equal(current?.session.ip, "203.0.113.42");
  },
);

test(
  "a signed in user writes, filters, pages and deletes their own rows",
  { skip },
  async () => {
    const client = userClient();
    const me = await client.auth.signUpWithPassword({
      email: newEmail(),
      password,
    });
    const one = await client.row.create("default", "notes", { title: "one" });
    assert.equal(one.owner_id, me.user.id);
    assert.equal(one.done, false);
    const bulk = await client.row.createMany("default", "notes", {
      rows: [{ title: "two", done: true }, { title: "three" }],
    });
    assert.deepEqual(
      bulk.data.map((r) => r.title),
      ["two", "three"],
    );

    const done = await client.row.list("default", "notes", {
      filter: "done.eq.true",
      select: "title",
    });
    assert.deepEqual(done.data, [{ title: "two" }]);
    const titles: unknown[] = [];
    for await (const row of client.row.listAll("default", "notes", {
      sort: "title",
      limit: 1,
    })) {
      titles.push(row.title);
    }
    assert.deepEqual(titles, ["one", "three", "two"]);
    assert.equal((await client.row.count("default", "notes")).count, 3);

    const id = String(one.id);
    assert.equal(
      (await client.row.update("default", "notes", id, { done: true })).done,
      true,
    );
    await client.row.delete("default", "notes", id);
    const missing = await client.row
      .get("default", "notes", id)
      .catch((e: unknown) => e);
    assert.ok(missing instanceof OrvanoApiError);
    assert.equal(missing.code, "db.row_not_found");

    // Another user sees none of them: notes are read by their owner only.
    const other = userClient();
    await other.auth.signUpWithPassword({ email: newEmail(), password });
    assert.equal((await other.row.count("default", "notes")).count, 0);
  },
);

test(
  "an admin client with an agent token reads itself and its own audit events (spec 0033, AC-24)",
  { skip },
  async () => {
    const { url, project, agent_token } = config();
    assert.ok(agent_token, "the SDK test server prints an agent_token");
    const agent = createAdminClient({ url, project, agentToken: agent_token });

    const current = await agent.agentToken.getCurrent();
    assert.equal(current.name, "SDK tests");
    assert.equal(current.project.id, project);
    const events = await agent.agentToken.listAuditEvents();
    for (const event of events.data) {
      assert.equal(event.actor.id, current.id);
    }
  },
);

/** `schema.types` as the SDK test server's database.read agent token gets it (spec 0036). */
async function liveTypes(lang: "ts" | "dart"): Promise<string> {
  const { url, project, agent_token } = config();
  assert.ok(agent_token, "the SDK test server prints an agent_token");
  const answer = await fetch(`${url}/v1/db/default/types?lang=${lang}`, {
    headers: {
      Authorization: `Bearer ${agent_token}`,
      "Orvano-Project": project,
    },
  });
  assert.equal(answer.status, 200);
  return ((await answer.json()) as { content: string }).content;
}

/** A file without its first line, the header naming the schema version. */
function afterHeader(text: string): string {
  return text.slice(text.indexOf("\n") + 1);
}

test(
  "the committed Next.js sample types equal what schema.types answers (spec 0036, AC-16)",
  { skip },
  async () => {
    const committed = readFileSync(
      resolve(repoRoot, "examples/next/orvano-types.ts"),
      "utf8",
    );
    assert.equal(afterHeader(await liveTypes("ts")), afterHeader(committed));
  },
);

test(
  "a typed client queries its own notes through db.from (spec 0036)",
  { skip },
  async () => {
    const { url, project } = config();
    const client = createClient<Database>({ url, project, storage: null });
    await client.auth.signUpWithPassword({ email: newEmail(), password });
    const notes = client.db.from("notes");

    const first = await notes.insert({ title: "first" });
    assert.equal(first.done, false);
    const [second, third] = await notes
      .select("id,title,done")
      .insertMany([{ title: "second", done: true }, { title: "third" }]);
    assert.deepEqual(Object.keys(second ?? {}).sort(), ["done", "id", "title"]);

    const done = await notes.eq("done", true).select("id,title");
    assert.deepEqual(done.data, [{ id: second?.id, title: "second" }]);

    const ordered = await notes.order("title", { desc: true }).limit(2);
    assert.deepEqual(
      ordered.data.map((note) => note.title),
      ["third", "second"],
    );
    const titles: string[] = [];
    for await (const note of notes.order("title").limit(1).all()) {
      titles.push(note.title);
    }
    assert.deepEqual(titles, ["first", "second", "third"]);
    assert.equal(await notes.contains("title", "ir").count(), 2);
    assert.equal(
      await notes
        .in("title", ["first", "third"])
        .isNull("owner_id", false)
        .count(),
      2,
    );
    assert.equal(
      await notes.gt("created_at", new Date(Date.now() - 3_600_000)).count(),
      3,
    );

    const changed = await notes.update(first.id, { done: true });
    assert.equal(changed.done, true);
    assert.equal((await notes.find(third?.id ?? ""))?.title, "third");
    await notes.delete(first.id);
    assert.equal(await notes.find(first.id), null);

    // Another user's typed client sees none of them.
    const other = createClient<Database>({ url, project, storage: null });
    await other.auth.signUpWithPassword({ email: newEmail(), password });
    assert.equal(await other.db.from("notes").count(), 0);
  },
);

test(
  "db.database picks another database, whose rows stay apart (spec 0094)",
  { skip },
  async () => {
    const { url, project } = config();
    const client = createClient<Database>({ url, project, storage: null });
    await client.auth.signUpWithPassword({ email: newEmail(), password });
    const analytics = client.db.database<Database>("analytics").from("notes");

    const row = await analytics.insert({ title: "in analytics" });
    assert.equal(await analytics.count(), 1);
    assert.equal(await client.db.from("notes").count(), 0);
    assert.equal((await analytics.find(row.id))?.title, "in analytics");

    // A database the project lacks answers db.database_not_found.
    const missing = await client.db
      .database("nowhere")
      .from("notes")
      .count()
      .catch((e: unknown) => e);
    assert.ok(missing instanceof OrvanoApiError);
    assert.equal(missing.code, "db.database_not_found");
  },
);

test(
  "upload, list, download and delete a file with the server key (spec 0041)",
  { skip },
  async () => {
    const bucket = config().bucket ?? "sdk-files";
    const files = admin().file;
    const prefix = `sdk-ts-${crypto.randomUUID()}/`;
    const bytes = new Uint8Array([0, 1, 2, 250, 255]);

    const stored = await files.upload(bucket, {
      file: new Blob([bytes], { type: "application/octet-stream" }),
      name: `${prefix}data.bin`,
      metadata: { suite: "ts" },
    });
    assert.equal(stored.name, `${prefix}data.bin`);
    assert.equal(stored.size, bytes.length);
    assert.deepEqual(stored.metadata, { suite: "ts" });

    const listed = await files.list(bucket, { prefix });
    assert.deepEqual(
      listed.data.map((f) => f.id),
      [stored.id],
    );

    const downloaded = await files.download(bucket, stored.id);
    assert.deepEqual(new Uint8Array(await downloaded.arrayBuffer()), bytes);

    // Spec 0043: a signed link fetches the file with no credential, and deleting the file voids it.
    const signed = await files.signUrl(bucket, stored.id, { expires_in: 60 });
    assert.ok(Date.parse(signed.expires_at) > Date.now());
    const fetched = await fetch(signed.url);
    assert.equal(fetched.status, 200);
    assert.deepEqual(new Uint8Array(await fetched.arrayBuffer()), bytes);

    await files.delete(bucket, stored.id);
    assert.equal((await fetch(signed.url)).status, 404);
    await assert.rejects(
      files.download(bucket, stored.id),
      (error: unknown) =>
        error instanceof OrvanoApiError &&
        error.code === "storage.file_not_found",
    );
  },
);

test(
  "a file above 10 MiB goes over tus, resumes after a dropped chunk and keeps its SHA-256 (spec 0045)",
  { skip },
  async () => {
    const { url, project, server_key } = config();
    const bucket = config().bucket ?? "sdk-files";
    const size = 12 * 1024 * 1024 + 123;
    const bytes = new Uint8Array(size);
    for (let i = 0; i < size; i += 65_536) {
      crypto.getRandomValues(bytes.subarray(i, Math.min(size, i + 65_536)));
    }

    // The second chunk reaches the server only half way, then the connection "drops".
    let patches = 0;
    let dropped = false;
    const dropping: typeof fetch = async (input, init) => {
      if (init?.method === "PATCH" && ++patches === 2) {
        const body = init.body as Blob;
        await fetch(input, {
          ...init,
          body: body.slice(0, Math.floor(body.size / 2)),
        });
        dropped = true;
        throw new TypeError("the connection dropped");
      }
      return fetch(input, init);
    };
    const files = createAdminClient({
      url,
      project,
      apiKey: server_key,
      fetch: dropping,
    }).file;

    const progress: number[] = [];
    const name = `sdk-ts-${crypto.randomUUID()}/large.bin`;
    const stored = await files.upload(
      bucket,
      { file: new Blob([bytes], { type: "application/octet-stream" }), name },
      {
        chunkSize: 4 * 1024 * 1024,
        onProgress: (p) => progress.push(p.sent),
      },
    );
    assert.ok(dropped);
    assert.equal(stored.name, name);
    assert.equal(stored.size, size);
    const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes));
    assert.equal(
      stored.sha256,
      Array.from(digest, (b) => b.toString(16).padStart(2, "0")).join(""),
    );
    assert.equal(progress.at(-1), size);
    // The resume went on from the half chunk the server kept.
    assert.ok(
      progress.some((sent) => sent % (4 * 1024 * 1024) !== 0 && sent !== size),
    );

    const downloaded = await files.download(bucket, stored.id);
    assert.deepEqual(new Uint8Array(await downloaded.arrayBuffer()), bytes);
    await files.delete(bucket, stored.id);
  },
);

/** Waits up to 15 seconds for the email to `to` and answers the first link in it that carries `orvano_token`. */
async function waitForLink(mailpit: string, to: string): Promise<string> {
  const deadline = Date.now() + 15_000;
  while (Date.now() < deadline) {
    const search = (await (
      await fetch(
        `${mailpit}/api/v1/search?query=${encodeURIComponent(`to:"${to}"`)}`,
      )
    ).json()) as { messages?: { ID: string }[] };
    const id = search.messages?.[0]?.ID;
    if (id !== undefined) {
      const message = (await (
        await fetch(`${mailpit}/api/v1/message/${id}`)
      ).json()) as { Text?: string; HTML?: string };
      const found = `${message.Text ?? ""} ${message.HTML ?? ""}`.match(
        /https?:\/\/[^\s"'<>]+orvano_token=[^\s"'<>]+/,
      );
      if (found !== null) {
        return found[0].replaceAll("&amp;", "&");
      }
    }
    await new Promise((resolve) => setTimeout(resolve, 250));
  }
  throw new Error(
    `No email with a link reached ${to} in Mailpit within 15 seconds.`,
  );
}

test(
  "a user subscribes to and leaves email topics, and the opt out holds (spec 0054)",
  { skip },
  async () => {
    const suffix = crypto.randomUUID().slice(0, 8);
    const open = `sdk-ts-open-${suffix}`;
    const closed = `sdk-ts-closed-${suffix}`;
    const server = admin();
    await server.topic.create({ key: open, name: "Open news" });
    await server.topic.create({
      key: closed,
      name: "Closed news",
      self_service: false,
    });

    const phone = userClient();
    const signedUp = await phone.auth.signUpWithPassword({
      email: newEmail(),
      password,
    });
    const mine = [];
    for await (const s of phone.emailSubscription.listAll()) {
      if (s.topic.endsWith(suffix)) {
        mine.push(s);
      }
    }
    assert.deepEqual(
      mine.map((s) => [s.topic, s.subscribed]),
      [[open, false]],
    );

    const joined = await phone.emailSubscription.subscribe({ topic: open });
    assert.equal(joined.subscribed, true);
    const refused = await phone.emailSubscription
      .subscribe({ topic: closed })
      .catch((e: unknown) => e);
    assert.ok(refused instanceof OrvanoApiError);
    assert.equal(refused.code, "email.topic_not_found");

    await phone.emailSubscription.unsubscribe(open);
    const optedOut = await server.topic
      .addSubscriber(open, { user_id: signedUp.user.id })
      .catch((e: unknown) => e);
    assert.ok(optedOut instanceof OrvanoApiError);
    assert.equal(optedOut.status, 409);
    assert.equal(optedOut.code, "email.subscriber_opted_out");

    const again = await phone.emailSubscription.subscribe({ topic: open });
    assert.equal(again.subscribed, true);
    await server.topic.delete(open);
    await server.topic.delete(closed);
  },
);
