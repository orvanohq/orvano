import assert from "node:assert/strict";
import { test } from "node:test";

import {
  createClient,
  isOrvanoError,
  type SessionEvent,
} from "../../src/index.ts";
import { createClientServices } from "../../src/generated/client/index.ts";
import { createServerServices } from "../../src/generated/server/index.ts";
import { sessionOperations } from "../../src/core/session.ts";
import {
  FakeFetch,
  TestStore,
  json,
  problem,
  project,
  tokens,
  url,
} from "./fake-fetch.ts";
import { FakeTransport } from "../fake-transport.ts";

const key = `orvano.session.${project}`;

function setup(...answers: ConstructorParameters<typeof FakeFetch>) {
  const fake = new FakeFetch(...answers);
  const store = new TestStore();
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: store,
  });
  const events: SessionEvent[] = [];
  client.session.onChange((event) => events.push(event));
  return { fake, store, client, events };
}

const signIn = { email: "a@example.com", password: "correct horse battery" };

function stored(store: TestStore): Record<string, unknown> | null {
  const text = store.items.get(key);
  return text === undefined
    ? null
    : (JSON.parse(text) as Record<string, unknown>);
}

/** Puts a session in the store whose access token runs out in `ms`. */
function seed(
  store: TestStore,
  ms: number,
  body = tokens(),
): Record<string, unknown> {
  store.items.set(
    key,
    JSON.stringify({
      v: 1,
      access_token: body.access_token,
      access_expires_at: Date.now() + ms,
      refresh_token: body.refresh_token,
      session: body.session,
      user: body.user,
    }),
  );
  return body;
}

// ---- AC-1 and AC-19: names the core relies on

test("no generated group is named session, handleEmailLink or dispose", () => {
  const groups = [
    ...Object.keys(createClientServices(new FakeTransport())),
    ...Object.keys(createServerServices(new FakeTransport())),
  ];
  for (const reserved of ["session", "handleEmailLink", "dispose"]) {
    assert.ok(!groups.includes(reserved), reserved);
  }
});

test("every operation the session reads exists in the generated client", async () => {
  const transport = new FakeTransport(
    ...Array.from({ length: 10 }, () => undefined),
  );
  const { auth } = createClientServices(transport);
  await auth.refreshSession({ refresh_token: "orr_x" });
  await auth.endSession();
  await auth.endSessions();
  await auth.getSession();
  await auth.verifyEmail({ token: "t" });
  const seen = new Set(transport.calls.map((c) => c.call.operation));
  for (const operation of Object.values(sessionOperations)) {
    assert.ok(seen.has(operation), operation);
  }
});

// ---- AC-8: sign in stores a session

test("a token answer is stored before the call resolves, and emits signed_in", async () => {
  const body = tokens();
  const { client, store, events } = setup(json(200, body));
  const answer = await client.auth.signInWithPassword(signIn);
  assert.equal(answer.access_token, body.access_token);

  const value = stored(store)!;
  assert.equal(value.v, 1);
  assert.equal(value.access_token, body.access_token);
  assert.equal(value.refresh_token, body.refresh_token);
  assert.ok(
    Math.abs((value.access_expires_at as number) - (Date.now() + 900_000)) <
      2000,
  );
  assert.deepEqual(
    events.map((e) => e.type),
    ["signed_in"],
  );

  const state = await client.session.get();
  assert.equal(state?.user.id, "usr_1");
  assert.ok(state.accessTokenExpiresAt instanceof Date);
  assert.ok(!JSON.stringify(state).includes("orr_"));
});

test("a dry run stores nothing", async () => {
  const { client, store, events } = setup(json(200, { would: tokens() }));
  await client.auth.dryRun.signInWithPassword(signIn);
  assert.equal(stored(store), null);
  assert.equal(events.length, 0);
});

test("a store that fails to write keeps the session in memory and the call resolves", async () => {
  const { client, store } = setup(
    json(200, tokens()),
    json(200, { session: {}, user: {} }),
  );
  store.failWrites = true;
  await client.auth.signInWithPassword(signIn);
  assert.equal(stored(store), null);
  assert.notEqual(await client.session.get(), null);
});

test("a store that fails to read counts as no session", async () => {
  const fake = new FakeFetch();
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: {
      getItem: () => Promise.reject(new Error("locked")),
      setItem: () => undefined,
      removeItem: () => undefined,
    },
  });
  assert.equal(await client.session.get(), null);
});

test("a new session replaces the stored one", async () => {
  const { client, store } = setup(
    json(200, tokens({ session: "uss_a" })),
    json(200, tokens({ session: "uss_b" })),
  );
  await client.auth.signInWithPassword(signIn);
  await client.auth.signInWithPassword(signIn);
  assert.equal((stored(store)!.session as { id: string }).id, "uss_b");
});

// ---- AC-9: the session API

test("an authenticated call carries the access token; an anonymous one does not", async () => {
  const body = tokens();
  const { client, fake } = setup(
    json(200, body),
    json(200, { session: body.session, user: body.user }),
    json(200, { keys: [] }),
  );
  await client.auth.signInWithPassword(signIn);
  assert.equal(fake.requests[0]!.headers["authorization"], undefined);
  await client.auth.getSession();
  assert.equal(
    fake.requests[1]!.headers["authorization"],
    `Bearer ${body.access_token as string}`,
  );
  await client.auth.getJwks(project);
  assert.equal(fake.requests[2]!.headers["authorization"], undefined);
  assert.equal(await client.session.getAccessToken(), body.access_token);
});

test("getAccessToken answers null with no session; onChange answers a remover", async () => {
  const { client, events } = setup(json(200, tokens()));
  assert.equal(await client.session.getAccessToken(), null);
  const more: SessionEvent[] = [];
  const remove = client.session.onChange((e) => more.push(e));
  remove();
  await client.auth.signInWithPassword(signIn);
  assert.equal(more.length, 0);
  assert.equal(events.length, 1);
});

test("get_session for the stored session and verify_email for the stored user update it", async () => {
  const body = tokens();
  const user = body.user as Record<string, unknown>;
  const { client, store, events } = setup(
    json(200, body),
    json(200, { session: body.session, user: { ...user, labels: ["vip"] } }),
    json(200, { ...user, email_verified: true }),
    json(200, { ...user, id: "usr_other", email_verified: true }),
  );
  await client.auth.signInWithPassword(signIn);
  await client.auth.getSession();
  assert.deepEqual((stored(store)!.user as { labels: string[] }).labels, [
    "vip",
  ]);
  await client.auth.verifyEmail({ token: "t" });
  assert.equal(
    (stored(store)!.user as { email_verified: boolean }).email_verified,
    true,
  );
  await client.auth.verifyEmail({ token: "t2" });
  assert.equal((stored(store)!.user as { id: string }).id, "usr_1");
  assert.deepEqual(
    events.map((e) => e.type),
    ["signed_in", "updated", "updated"],
  );
});

test("a listener that throws does not stop the others", async () => {
  const { client, events } = setup(json(200, tokens()));
  // Microtasks still run (fetch needs them); an error one throws is caught here instead of crashing the run.
  const thrown: unknown[] = [];
  const realQueue = globalThis.queueMicrotask;
  globalThis.queueMicrotask = (callback) =>
    realQueue(() => {
      try {
        callback();
      } catch (error) {
        thrown.push(error);
      }
    });
  client.session.onChange(() => {
    throw new Error("listener failed");
  });
  const later: string[] = [];
  client.session.onChange((e) => later.push(e.type));
  try {
    await client.auth.signInWithPassword(signIn);
    await new Promise((resolve) => setTimeout(resolve, 5));
  } finally {
    globalThis.queueMicrotask = realQueue;
  }
  assert.deepEqual(later, ["signed_in"]);
  assert.equal(events.length, 1);
  // The error still surfaces, after every listener ran.
  assert.equal(thrown.length, 1);
  assert.match(String(thrown[0]), /listener failed/);
});

// ---- AC-10: refresh

test("a token with under 60 seconds left is refreshed before the call", async () => {
  const fresh = tokens();
  const { client, store, fake, events } = setup(
    json(200, fresh),
    json(200, { session: fresh.session, user: fresh.user }),
  );
  const old = seed(store, 30_000);
  await client.auth.getSession();
  assert.equal(fake.requests[0]!.url, `${url}/v1/auth/sessions/refresh`);
  assert.deepEqual(fake.requests[0]!.body, {
    refresh_token: old.refresh_token,
  });
  assert.equal(fake.requests[0]!.headers["authorization"], undefined);
  assert.equal(
    fake.requests[1]!.headers["authorization"],
    `Bearer ${fresh.access_token as string}`,
  );
  assert.equal(stored(store)!.refresh_token, fresh.refresh_token);
  assert.deepEqual(
    events.map((e) => e.type),
    ["refreshed", "updated"],
  );
});

test("when an early refresh cannot reach the server, the unexpired token is still sent", async () => {
  const { client, store, fake } = setup(
    problem(503, "server.unavailable", {}, { "Retry-After": "9" }),
    json(200, {}),
  );
  const old = seed(store, 30_000);
  await client.auth.getSession();
  assert.equal(
    fake.requests[1]!.headers["authorization"],
    `Bearer ${old.access_token as string}`,
  );
});

test("a 401 token_expired refreshes and resends once with the same key; a second 401 is thrown", async () => {
  const fresh = tokens();
  const { client, store, fake } = setup(
    problem(401, "auth.token_expired"),
    json(200, fresh),
    new Response(null, { status: 204 }),
  );
  seed(store, 600_000);
  await client.auth.sendEmailVerification({
    redirect_url: "https://app.test/verified",
  });
  assert.equal(fake.requests.length, 3);
  assert.equal(
    fake.requests[0]!.headers["idempotency-key"],
    fake.requests[2]!.headers["idempotency-key"],
  );
  assert.equal(
    fake.requests[2]!.headers["authorization"],
    `Bearer ${fresh.access_token as string}`,
  );

  fake.push(
    problem(401, "auth.token_invalid"),
    json(200, tokens()),
    problem(401, "auth.token_invalid"),
  );
  await assert.rejects(
    client.auth.sendEmailVerification({
      redirect_url: "https://app.test/verified",
    }),
    (e: unknown) => isOrvanoError(e, "auth.token_invalid"),
  );
  assert.equal(fake.requests.length, 6);
});

test("concurrent calls share one refresh", async () => {
  const fresh = tokens();
  const { client, store, fake } = setup(
    async () => {
      await new Promise((resolve) => setTimeout(resolve, 20));
      return json(200, fresh);
    },
    json(200, {}),
    json(200, {}),
    json(200, {}),
  );
  seed(store, 1000);
  await Promise.all([
    client.auth.getSession(),
    client.auth.getSession(),
    client.session.getAccessToken(),
    client.auth.getSession(),
  ]);
  assert.equal(
    fake.requests.filter((r) => r.url.endsWith("/refresh")).length,
    1,
  );
});

test("a refresh adopts a fresher session another client stored, and sends nothing", async () => {
  const { client, store, fake, events } = setup(json(200, {}));
  seed(store, 30_000);
  await client.session.get();
  const other = seed(store, 600_000);
  await client.auth.getSession();
  assert.equal(fake.requests.length, 1);
  assert.equal(
    fake.requests[0]!.headers["authorization"],
    `Bearer ${other.access_token as string}`,
  );
  assert.equal(events[0]?.type, "refreshed");
});

test("two clients on one store refresh once between them when the second sees the first's tokens", async () => {
  const fresh = tokens();
  const shared = new TestStore();
  const fake = new FakeFetch(json(200, fresh), json(200, {}), json(200, {}));
  const a = createClient({ url, project, fetch: fake.fetch, storage: shared });
  const b = createClient({ url, project, fetch: fake.fetch, storage: shared });
  seed(shared, 1000);
  await a.session.get();
  await b.session.get();
  await a.auth.getSession();
  await b.auth.getSession();
  assert.equal(
    fake.requests.filter((r) => r.url.endsWith("/refresh")).length,
    1,
  );
});

test("a caller's abort while waiting on a refresh rejects that caller only", async () => {
  const fresh = tokens();
  const { client, store, fake } = setup(
    async () => {
      await new Promise((resolve) => setTimeout(resolve, 50));
      return json(200, fresh);
    },
    json(200, {}),
  );
  seed(store, 1000);
  const controller = new AbortController();
  const reason = new Error("left the page");
  const aborted = client.auth.getSession({ signal: controller.signal });
  const other = client.auth.getSession();
  setTimeout(() => controller.abort(reason), 5);
  await assert.rejects(aborted, (e: unknown) => e === reason);
  await other;
  assert.equal(stored(store)!.access_token, fresh.access_token);
  assert.equal(fake.requests.length, 2);
});

test("a refresh retries what it may within its budget, then throws and keeps the session", async () => {
  const fresh = tokens();
  const { client, store, fake } = setup(
    new TypeError("fetch failed"),
    problem(502, "proxy.bad_gateway", {}, { "Retry-After": "0" }),
    json(200, fresh),
    json(200, {}),
  );
  seed(store, 1000);
  await client.auth.getSession();
  assert.equal(fake.requests.length, 4);

  // A wait that would end past the 8 second budget is not taken: the refresh gives up at once, and the call is
  // still sent with the token, which runs out in 1 s.
  const second = setup(
    problem(503, "server.unavailable", {}, { "Retry-After": "8" }),
    json(200, {}),
  );
  seed(second.store, 1000);
  const started = Date.now();
  await second.client.auth.getSession();
  assert.ok(Date.now() - started < 3000);
  assert.notEqual(stored(second.store), null);
});

test("a refresh whose session was cleared while it ran stores nothing", async () => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => (release = resolve));
  const { client, store } = setup(async () => {
    await gate;
    return json(200, tokens());
  });
  seed(store, 1000);
  const pending = client.session.getAccessToken();
  await new Promise((resolve) => setTimeout(resolve, 5));
  await client.session.clear();
  release();
  assert.equal(await pending, null);
  assert.equal(stored(store), null);
});

// ---- AC-11: ending

for (const code of [
  "auth.refresh_token_invalid",
  "auth.refresh_token_reused",
  "auth.session_ended",
]) {
  test(`a refresh answering ${code} clears the session and throws`, async () => {
    const { client, store, events } = setup(problem(401, code));
    seed(store, 1000);
    await assert.rejects(client.auth.getSession(), (e: unknown) =>
      isOrvanoError(e, code),
    );
    assert.equal(stored(store), null);
    assert.equal(await client.session.get(), null);
    assert.deepEqual(events.at(-1), {
      type: "signed_out",
      session: null,
      reason: code.slice("auth.".length),
    });
  });
}

test("a call answering session_ended clears the session", async () => {
  const { client, store, events } = setup(problem(401, "auth.session_ended"));
  seed(store, 600_000);
  await assert.rejects(client.auth.getSession(), (e: unknown) =>
    isOrvanoError(e, "auth.session_ended"),
  );
  assert.equal(stored(store), null);
  assert.deepEqual(
    events.map((e) => (e.type === "signed_out" ? e.reason : e.type)),
    ["session_ended"],
  );
});

test("before clearing, a session another client stored is adopted and the call sent again", async () => {
  const { client, store, fake, events } = setup(
    async () => {
      seed(store, 600_000, tokens({ session: "uss_new" }));
      return problem(401, "auth.session_ended");
    },
    json(200, {}),
  );
  seed(store, 600_000);
  await client.auth.getSession();
  assert.equal(fake.requests.length, 2);
  assert.equal(events[0]?.type, "signed_in");
});

test("end_session and end_sessions clear with reason signed_out; a failed sign out keeps the session", async () => {
  const { client, store, events } = setup(
    new TypeError("fetch failed"),
    new TypeError("fetch failed"),
    new TypeError("fetch failed"),
    new Response(null, { status: 204 }),
  );
  seed(store, 600_000);
  await assert.rejects(client.auth.endSession());
  assert.notEqual(stored(store), null);
  await client.auth.endSession();
  assert.equal(stored(store), null);
  assert.deepEqual(
    events.map((e) => (e.type === "signed_out" ? e.reason : e.type)),
    ["signed_out"],
  );

  const all = setup(new Response(null, { status: 204 }));
  seed(all.store, 600_000);
  await all.client.auth.endSessions();
  assert.equal(stored(all.store), null);
});

test("clear() forgets the session with reason cleared and sends nothing", async () => {
  const { client, store, fake, events } = setup();
  seed(store, 600_000);
  await client.session.clear();
  assert.equal(stored(store), null);
  assert.equal(fake.requests.length, 0);
  assert.deepEqual(
    events.map((e) => (e.type === "signed_out" ? e.reason : e.type)),
    ["cleared"],
  );
});

test("an authenticated call with no session is sent with no credential", async () => {
  const { client, fake } = setup(problem(401, "auth.token_invalid"));
  await assert.rejects(client.auth.getSession(), (e: unknown) =>
    isOrvanoError(e, "auth.token_invalid"),
  );
  assert.equal(fake.only.headers["authorization"], undefined);
});

test("a store that fails while clearing still clears memory", async () => {
  const items = new Map<string, string>();
  const fake = new FakeFetch();
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: {
      getItem: (k) => items.get(k) ?? null,
      setItem: (k, v) => void items.set(k, v),
      removeItem: () => {
        throw new Error("locked");
      },
    },
  });
  const body = tokens();
  items.set(
    key,
    JSON.stringify({
      v: 1,
      access_token: body.access_token,
      access_expires_at: Date.now() + 600_000,
      refresh_token: body.refresh_token,
      session: body.session,
      user: body.user,
    }),
  );
  await client.session.clear();
  assert.equal(await client.session.get(), null);
});

// ---- AC-12: the store value

test("a stored value that does not parse or has another version is removed", async () => {
  for (const value of [
    "{not json",
    JSON.stringify({ v: 2, access_token: "a" }),
  ]) {
    const store = new TestStore();
    store.items.set(key, value);
    const client = createClient({
      url,
      project,
      fetch: new FakeFetch().fetch,
      storage: store,
    });
    assert.equal(await client.session.get(), null);
    assert.equal(store.items.has(key), false);
  }
});

test("storage null keeps the session in memory only, and an async store works", async () => {
  const memory = createClient({
    url,
    project,
    fetch: new FakeFetch(json(200, tokens())).fetch,
    storage: null,
  });
  await memory.auth.signInWithPassword(signIn);
  assert.notEqual(await memory.session.get(), null);

  const items = new Map<string, string>();
  const asyncClient = createClient({
    url,
    project,
    fetch: new FakeFetch(json(200, tokens())).fetch,
    storage: {
      getItem: (k) => Promise.resolve(items.get(k) ?? null),
      setItem: (k, v) => Promise.resolve(void items.set(k, v)),
      removeItem: (k) => Promise.resolve(void items.delete(k)),
    },
  });
  await asyncClient.auth.signInWithPassword(signIn);
  assert.ok(items.has(key));
});

test("dispose removes every onChange listener", async () => {
  const { client, events } = setup(json(200, tokens()));
  client.dispose();
  await client.auth.signInWithPassword(signIn);
  assert.equal(events.length, 0);
});

// ---- One call, one user

const signInAs = (name: string) =>
  tokens({ user: `usr_${name}`, session: `uss_${name}` });

/** A promise and the function that settles it. */
function gate<T>() {
  let open!: (value: T) => void;
  const wait = new Promise<T>((resolve) => (open = resolve));
  return { wait, open };
}

const pause = (ms = 5) => new Promise((resolve) => setTimeout(resolve, ms));

for (const [status, code] of [
  [503, "server.unavailable"],
  [401, "auth.token_expired"],
  [401, "auth.session_ended"],
] as const) {
  test(`a call answered ${code} after another user signed in is not sent again`, async () => {
    const answer = gate<Response>();
    const { client, fake, events } = setup(
      json(200, signInAs("a")),
      () => answer.wait,
      json(200, signInAs("b")),
      json(201, { id: "row_1" }),
    );
    await client.auth.signInWithPassword(signIn);
    const insert = client.db.from("notes").insert({ title: "from a" });
    const failed = assert.rejects(Promise.resolve(insert), (e: unknown) =>
      isOrvanoError(e, code),
    );
    await pause();
    await client.auth.signInWithPassword(signIn);
    answer.open(problem(status, code, {}, { "Retry-After": "0" }));
    await failed;
    assert.equal(fake.requests.length, 3);
    // The late answer was about the first user's session: the second user stays signed in.
    assert.equal((await client.session.get())?.user.id, "usr_b");
    assert.deepEqual(
      events.map((e) => e.type),
      ["signed_in", "signed_in"],
    );
  });
}

test("a call is not sent again after a sign out, nor as the user who signs in after a guest's", async () => {
  for (const first of ["a", null]) {
    const answer = gate<Response>();
    const { client, fake } = setup(
      ...(first === null ? [] : [json(200, signInAs(first))]),
      () => answer.wait,
      json(200, signInAs("b")),
      json(201, { id: "row_1" }),
    );
    if (first !== null) {
      await client.auth.signInWithPassword(signIn);
    }
    const insert = client.db.from("notes").insert({ title: "one" });
    const failed = assert.rejects(Promise.resolve(insert), (e: unknown) =>
      isOrvanoError(e, "server.unavailable"),
    );
    await pause();
    if (first === null) {
      await client.auth.signInWithPassword(signIn);
    } else {
      await client.session.clear();
    }
    const sent = fake.requests.length;
    answer.open(problem(503, "server.unavailable", {}, { "Retry-After": "0" }));
    await failed;
    assert.equal(fake.requests.length, sent);
  }
});

test("a call waiting on a refresh is not sent as a user who signs in meanwhile", async () => {
  const refreshed = gate<Response>();
  const { client, store, fake } = setup(
    () => refreshed.wait,
    json(200, signInAs("b")),
    json(201, { id: "row_1" }),
  );
  seed(store, 1000, signInAs("a"));
  const insert = client.db.from("notes").insert({ title: "from a" });
  const failed = assert.rejects(Promise.resolve(insert), {
    name: "OrvanoError",
    code: "sdk.user_changed",
  });
  await pause();
  await client.auth.signInWithPassword(signIn);
  refreshed.open(json(200, signInAs("a")));
  await failed;
  assert.equal(fake.requests.length, 2);
  assert.equal((await client.session.get())?.user.id, "usr_b");
});

test("a call is sent again with a new session of the same user", async () => {
  const answer = gate<Response>();
  const again = tokens({ user: "usr_a", session: "uss_a2" });
  const { client, fake } = setup(
    json(200, signInAs("a")),
    () => answer.wait,
    json(200, again),
    json(201, { id: "row_1", title: "from a" }),
  );
  await client.auth.signInWithPassword(signIn);
  const insert = client.db.from("notes").insert({ title: "from a" });
  const done = Promise.resolve(insert);
  await pause();
  await client.auth.signInWithPassword(signIn);
  answer.open(problem(401, "auth.session_ended"));
  await done;
  assert.equal(
    fake.requests[3]!.headers["authorization"],
    `Bearer ${again.access_token as string}`,
  );
});

test("a late end_session answer leaves the user who signed in after it", async () => {
  for (const end of ["endSession", "endSessions"] as const) {
    const answer = gate<Response>();
    const { client, store } = setup(
      json(200, signInAs("a")),
      () => answer.wait,
      json(200, signInAs("b")),
    );
    await client.auth.signInWithPassword(signIn);
    const ended = client.auth[end]();
    await pause();
    await client.auth.signInWithPassword(signIn);
    answer.open(new Response(null, { status: 204 }));
    await ended;
    assert.equal((await client.session.get())?.user.id, "usr_b");
    assert.equal((stored(store)?.user as { id: string }).id, "usr_b");
  }
});

// ---- A store that takes its time

/** A store each of whose methods takes `ms`. */
function slowStore(ms = 5) {
  const items = new Map<string, string>();
  const later = async <T>(work: () => T): Promise<T> => {
    await pause(ms);
    return work();
  };
  return {
    items,
    getItem: (k: string) => later(() => items.get(k) ?? null),
    setItem: (k: string, v: string) => later(() => void items.set(k, v)),
    removeItem: (k: string) => later(() => void items.delete(k)),
  };
}

test("clear() while a refresh or a sign in is being stored leaves no session", async () => {
  for (const seconds of [null, 30]) {
    const storage = slowStore();
    const answer = gate<Response>();
    const fake = new FakeFetch(
      ...(seconds === null
        ? []
        : [json(200, tokens({ user: "usr_a", expiresIn: seconds }))]),
      () => answer.wait,
    );
    const client = createClient({ url, project, fetch: fake.fetch, storage });
    const events: string[] = [];
    client.session.onChange((e) => events.push(e.type));
    await client.session.get();
    if (seconds !== null) {
      await client.auth.signInWithPassword(signIn);
    }
    const pending =
      seconds === null
        ? client.auth.signInWithPassword(signIn)
        : client.session.getAccessToken();
    await pause(20);
    answer.open(json(200, signInAs("a")));
    await pause(2);
    await client.session.clear();
    await pending;
    await pause(20);
    assert.equal(await client.session.getAccessToken(), null);
    assert.equal(await client.session.get(), null);
    assert.equal(storage.items.size, 0);
    assert.deepEqual(
      events,
      seconds === null ? [] : ["signed_in", "signed_out"],
    );
  }
});

/** A store whose reads, once `hold` is set, answer what they found only when it opens. */
function heldReads() {
  const items = new Map<string, string>();
  return {
    items,
    hold: null as Promise<unknown> | null,
    async getItem(k: string) {
      const found = items.get(k) ?? null;
      await this.hold;
      return found;
    },
    setItem: (k: string, v: string) => void items.set(k, v),
    removeItem: (k: string) => void items.delete(k),
  };
}

test("clear() while a refresh reads the store adopts nothing", async () => {
  const storage = heldReads();
  const fake = new FakeFetch(
    json(200, tokens({ user: "usr_a", session: "uss_a", expiresIn: 30 })),
  );
  const client = createClient({ url, project, fetch: fake.fetch, storage });
  await client.auth.signInWithPassword(signIn);
  const other = new TestStore();
  seed(other, 600_000, signInAs("b"));
  storage.items.set(key, other.items.get(key)!);
  const reading = gate<undefined>();
  storage.hold = reading.wait;
  const pending = client.session.getAccessToken();
  await pause();
  await client.session.clear();
  reading.open(undefined);
  assert.equal(await pending, null);
  assert.equal(await client.session.get(), null);
});

test("clear() while a refresh waits for the cross tab lock adopts nothing", async () => {
  const other = new TestStore();
  seed(other, 600_000, signInAs("b"));
  const store = new TestStore();
  seed(store, 1000, signInAs("a"));
  const client = createClient({
    url,
    project,
    fetch: new FakeFetch().fetch,
    storage: {
      getItem: (k) => store.getItem(k),
      setItem: () => undefined,
      removeItem: () => undefined,
    },
  });
  await client.session.get();
  const held = gate<undefined>();
  const lock = navigator.locks.request(
    `orvano.refresh.${project}`,
    () => held.wait,
  );
  await pause();
  const pending = client.session.getAccessToken();
  await client.session.clear();
  store.items.set(key, other.items.get(key)!);
  held.open(undefined);
  await lock;
  assert.equal(await pending, null);
  assert.equal(await client.session.get(), null);
});

test("a sign in while an ended session is looked up in the store stays", async () => {
  const storage = heldReads();
  const reading = gate<undefined>();
  const fake = new FakeFetch(
    json(200, signInAs("a")),
    () => {
      storage.hold = reading.wait;
      return problem(401, "auth.session_ended");
    },
    json(200, signInAs("b")),
  );
  const client = createClient({ url, project, fetch: fake.fetch, storage });
  await client.auth.signInWithPassword(signIn);
  const failed = assert.rejects(client.auth.getSession(), (e: unknown) =>
    isOrvanoError(e, "auth.session_ended"),
  );
  await pause();
  await client.auth.signInWithPassword(signIn);
  reading.open(undefined);
  await failed;
  assert.equal((await client.session.get())?.user.id, "usr_b");
  assert.match(storage.items.get(key) ?? "", /usr_b/);
});

test("two sign ins at once leave the same session in memory and in the store", async () => {
  const storage = slowStore();
  const fake = new FakeFetch(
    json(200, signInAs("a")),
    json(200, signInAs("b")),
  );
  const client = createClient({ url, project, fetch: fake.fetch, storage });
  await client.session.get();
  await Promise.all([
    client.auth.signInWithPassword(signIn),
    client.auth.signInWithPassword(signIn),
  ]);
  const held = (await client.session.get())?.user.id;
  assert.ok(held !== undefined);
  assert.match(storage.items.get(key) ?? "", new RegExp(held));
});

test("a session read answered while a refresh runs does not drop the new tokens", async () => {
  const read = gate<Response>();
  const refreshed = gate<Response>();
  const fresh = tokens();
  const { client, store } = setup(
    () => read.wait,
    problem(401, "auth.token_expired"),
    () => refreshed.wait,
    new Response(null, { status: 204 }),
  );
  const old = seed(store, 600_000);
  const reading = client.auth.getSession();
  await pause();
  const sending = client.auth.sendEmailVerification({
    redirect_url: "https://app.test/verified",
  });
  await pause();
  read.open(json(200, { session: old.session, user: old.user }));
  await reading;
  refreshed.open(json(200, fresh));
  await sending;
  assert.equal(stored(store)!.refresh_token, fresh.refresh_token);
});

// ---- A store that fails to write

test("after a failed write a refresh sends the newer token, not the stored one", async () => {
  const first = tokens({ expiresIn: 30 });
  const second = tokens({ expiresIn: 30 });
  const { client, store, fake } = setup(
    json(200, first),
    json(200, second),
    json(200, tokens()),
  );
  await client.auth.signInWithPassword(signIn);
  store.failWrites = true;
  await client.session.getAccessToken();
  store.failWrites = false;
  await client.session.getAccessToken();
  assert.deepEqual(fake.requests[2]!.body, {
    refresh_token: second.refresh_token,
  });
});

test("a user whose sign in could not be stored is not replaced by the stored one", async () => {
  const { client, store, events } = setup(
    json(200, signInAs("a")),
    json(200, tokens({ user: "usr_b", session: "uss_b", expiresIn: 30 })),
    json(200, signInAs("b")),
  );
  await client.auth.signInWithPassword(signIn);
  store.failWrites = true;
  await client.auth.signInWithPassword(signIn);
  await client.session.getAccessToken();
  assert.equal((await client.session.get())?.user.id, "usr_b");
  assert.deepEqual(
    events.map((e) => e.type),
    ["signed_in", "signed_in", "refreshed"],
  );
});

test("a URL object changed after createClient changes no address", async () => {
  const fake = new FakeFetch(
    json(200, tokens({ expiresIn: 30 })),
    json(200, tokens()),
  );
  const address = new URL(url);
  const client = createClient({
    url: address,
    project,
    fetch: fake.fetch,
    storage: null,
  });
  await client.auth.signInWithPassword({
    email: "a@example.com",
    password: "correct horse battery",
  });
  address.pathname = "/status";
  await client.session.getAccessToken();
  assert.equal(fake.requests[1]!.url, `${url}/v1/auth/sessions/refresh`);
});
