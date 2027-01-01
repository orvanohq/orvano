import assert from "node:assert/strict";
import { afterEach, beforeEach, test } from "node:test";

import { OrvanoApiError, OrvanoError } from "../../src/core/errors.ts";
import {
  createBrowserClient,
  type BrowserSessionEvent,
} from "../../src/next/client/browser-client.ts";
import {
  FakeFetch,
  json,
  jwt,
  problem,
  project,
  url,
  user,
  userSession,
} from "./support.ts";

const g = globalThis as { window?: unknown; document?: unknown };

beforeEach(() => {
  g.window = {};
  g.document = {};
});
afterEach(() => {
  delete g.window;
  delete g.document;
});

function tokenAnswer(seconds = 900, session = "uss_1") {
  return {
    access_token: jwt(seconds),
    expires_in: seconds,
    user,
    session: userSession(session),
  };
}

const signedOutAnswer = {
  access_token: null,
  expires_in: null,
  user: null,
  session: null,
};

function setup(...answers: ConstructorParameters<typeof FakeFetch>) {
  const fake = new FakeFetch(...answers);
  const handle = createBrowserClient({
    url,
    project,
    apiPath: "/api/orvano",
    fetch: fake.fetch,
  });
  const events: BrowserSessionEvent[] = [];
  handle.client.session.onChange((event) => events.push(event));
  return { fake, handle, client: handle.client, events };
}

test("an authenticated call fetches a token from the route, same origin, then calls Orvano with it (AC-13)", async () => {
  const answer = tokenAnswer();
  const { fake, client, handle, events } = setup(
    json(200, answer),
    json(200, { user, session: userSession() }),
  );

  await client.auth.getSession();

  const [route, call] = fake.requests;
  assert.equal(route!.url, "/api/orvano/token");
  assert.equal(route!.method, "POST");
  assert.equal(route!.credentials, "same-origin");
  assert.equal(call!.url, `${url}/v1/auth/session`);
  assert.equal(call!.credentials, "omit");
  assert.equal(call!.headers["authorization"], `Bearer ${answer.access_token}`);
  assert.equal(handle.getSnapshot().status, "signed_in");
  assert.deepEqual(
    events.map((e) => e.type),
    ["signed_in"],
  );
});

test("one token fetch runs at a time and waiting calls share it (AC-13)", async () => {
  const answer = tokenAnswer();
  const { fake, client } = setup(
    async () => {
      await new Promise((resolve) => setTimeout(resolve, 10));
      return json(200, answer);
    },
    json(200, { user, session: userSession() }),
    json(200, { user, session: userSession() }),
    json(200, { user, session: userSession() }),
  );

  await Promise.all([
    client.auth.getSession(),
    client.auth.getSession(),
    client.auth.getSession(),
  ]);

  assert.equal(
    fake.requests.filter((r) => r.url === "/api/orvano/token").length,
    1,
  );
});

test("a token with under 60 seconds left is fetched again; a fresh one is reused (AC-13)", async () => {
  const { fake, client, events } = setup(
    json(200, tokenAnswer(30)),
    json(200, tokenAnswer(900)),
    json(200, tokenAnswer(900)),
  );

  await client.session.getAccessToken();
  await client.session.getAccessToken();
  await client.session.getAccessToken();

  assert.equal(fake.requests.length, 2);
  assert.deepEqual(
    events.map((e) => e.type),
    ["signed_in", "refreshed"],
  );
});

test("a 401 token_expired drops the token, fetches again and resends once with the same key (AC-13)", async () => {
  const second = tokenAnswer();
  const { fake, client } = setup(
    json(200, tokenAnswer()),
    problem(401, "auth.token_expired"),
    json(200, second),
    json(200, {}),
  );

  await client.auth.changePassword({
    current_password: "a",
    new_password: "b".repeat(12),
  });

  const [, first, , resent] = fake.requests;
  assert.equal(
    resent!.headers["authorization"],
    `Bearer ${second.access_token}`,
  );
  assert.equal(
    resent!.headers["idempotency-key"],
    first!.headers["idempotency-key"],
  );
});

test("a token answer of null signs out and the call goes without a credential (AC-13)", async () => {
  const { fake, client, handle, events } = setup(
    json(200, tokenAnswer()),
    json(200, signedOutAnswer),
    problem(401, "auth.unauthorized"),
  );
  await client.session.refresh();
  await client.session.refresh();
  await assert.rejects(client.auth.getSession(), OrvanoApiError);

  assert.equal(handle.getSnapshot().status, "signed_out");
  assert.deepEqual(
    events.map((e) => e.type),
    ["signed_in", "signed_out"],
  );
  assert.equal(fake.requests[2]!.headers["authorization"], undefined);
});

test("a different session ID emits signed_in again (AC-13)", async () => {
  const { client, events } = setup(
    json(200, tokenAnswer(900, "uss_1")),
    json(200, tokenAnswer(900, "uss_2")),
  );

  await client.session.refresh();
  await client.session.refresh();

  assert.deepEqual(
    events.map((e) => e.type),
    ["signed_in", "signed_in"],
  );
});

test("a failed token fetch keeps a token that has not run out, and throws without one (AC-13)", async () => {
  const kept = tokenAnswer(45);
  const { client } = setup(
    json(200, kept),
    problem(503, "sdk.session_unavailable"),
    new TypeError("offline"),
  );

  await client.session.refresh();
  assert.equal(await client.session.getAccessToken(), kept.access_token);

  const fresh = setup(new TypeError("offline"));
  await assert.rejects(fresh.client.session.getAccessToken(), OrvanoError);
});

test("sign in, refresh and sign out calls are refused with sdk.server_only before sending (AC-14)", async () => {
  const { fake, client } = setup();
  const refused = [
    () =>
      client.auth.signInWithPassword({
        email: "a@b.c",
        password: "x".repeat(12),
      }),
    () =>
      client.auth.signUpWithPassword({
        email: "a@b.c",
        password: "x".repeat(12),
      }),
    () => client.auth.signInWithMagicLink({ token: "t" }),
    () => client.auth.refreshSession({ refresh_token: "orr_1" }),
    () => client.auth.endSession(),
    () => client.auth.endSessions(),
  ];
  for (const call of refused) {
    await assert.rejects(
      call(),
      (error: unknown) =>
        error instanceof OrvanoError &&
        error.code === "sdk.server_only" &&
        error.message.includes("Server Action"),
    );
  }
  assert.equal(fake.requests.length, 0);
});

test("sends that hold no secret are allowed (AC-14)", async () => {
  const { fake, client } = setup(new Response(null, { status: 202 }));

  await client.auth.sendMagicLink({
    email: "a@example.com",
    redirect_url: "https://app.test/auth/confirm",
  });

  assert.equal(fake.only.url, `${url}/v1/auth/magic_link`);
});

test("any call while rendering on the server throws sdk.browser_only and sends nothing (AC-12)", async () => {
  delete g.window;
  delete g.document;
  const { fake, client, handle } = setup();

  await assert.rejects(
    client.auth.getSession(),
    (error: unknown) =>
      error instanceof OrvanoError && error.code === "sdk.browser_only",
  );
  await assert.rejects(
    client.session.refresh(),
    (error: unknown) =>
      error instanceof OrvanoError && error.code === "sdk.browser_only",
  );
  assert.equal(handle.getSnapshot().status, "loading");
  assert.equal(fake.requests.length, 0);
});

test("signOut posts the route, clears memory and emits signed_out (AC-15)", async () => {
  const { fake, client, handle, events } = setup(
    json(200, tokenAnswer()),
    new Response(null, { status: 204 }),
  );
  await client.session.refresh();

  await client.session.signOut({ everywhere: true });

  assert.equal(fake.requests[1]!.url, "/api/orvano/sign-out");
  assert.deepEqual(fake.requests[1]!.body, { everywhere: true });
  assert.equal(handle.getSnapshot().status, "signed_out");
  assert.equal(client.session.get(), null);
  assert.deepEqual(
    events.map((e) => e.type),
    ["signed_in", "signed_out"],
  );
});

test("signOut throws on a 503 but clears memory anyway (AC-15)", async () => {
  const { client, handle } = setup(
    json(200, tokenAnswer()),
    problem(503, "sdk.session_unavailable"),
  );
  await client.session.refresh();

  await assert.rejects(
    client.session.signOut({ everywhere: true }),
    (error: unknown) =>
      error instanceof OrvanoApiError &&
      error.code === "sdk.session_unavailable",
  );
  assert.equal(handle.getSnapshot().status, "signed_out");
});

test("a 401 session_ended asks the route again (AC-15)", async () => {
  const { fake, client, handle } = setup(
    json(200, tokenAnswer()),
    problem(401, "auth.session_ended"),
    json(200, signedOutAnswer),
  );

  await assert.rejects(client.auth.getSession(), OrvanoApiError);
  await new Promise((resolve) => setTimeout(resolve, 5));

  assert.equal(fake.requests.length, 3);
  assert.equal(handle.getSnapshot().status, "signed_out");
});

test("a token body reaching the browser client has its tokens nulled and stores nothing (AC-14)", async () => {
  // No endpoint answers one to the browser today; an authenticated call stands in for a future one.
  const { client } = setup(
    json(200, tokenAnswer()),
    json(200, {
      access_token: "a",
      refresh_token: "r",
      expires_in: 900,
      token_type: "Bearer",
      session: userSession(),
      user,
    }),
  );

  const answer = (await client.auth.changePassword({
    current_password: "a",
    new_password: "b".repeat(12),
  })) as unknown as { access_token: unknown; refresh_token: unknown };

  assert.equal(answer.access_token, null);
  assert.equal(answer.refresh_token, null);
  assert.notEqual(await client.session.getAccessToken(), "a");
});

test("revalidate after an ask in flight asks again once it ends (AC-15)", async () => {
  let release: () => void = () => undefined;
  const { fake, handle } = setup(
    async () => {
      await new Promise<void>((resolve) => {
        release = resolve;
      });
      return json(200, signedOutAnswer);
    },
    json(200, tokenAnswer()),
  );

  handle.revalidate();
  handle.revalidate(true);
  release();
  await new Promise((resolve) => setTimeout(resolve, 10));

  assert.equal(fake.requests.length, 2);
  assert.equal(handle.getSnapshot().status, "signed_in");
});

test("realtime opens nothing outside a browser page and throws sdk.browser_only (spec 0048, AC-17)", () => {
  delete g.window;
  delete g.document;
  const { client } = createBrowserClient({
    url,
    project,
    apiPath: "/api/orvano",
  });
  assert.equal(client.realtime.status, "idle");
  for (const open of [
    () => client.realtime.channel("db.default.notes"),
    () => client.realtime.presence("doc.1"),
    () => client.realtime.broadcast("doc.1"),
    () => {
      client.realtime.connect();
    },
  ]) {
    assert.throws(open, (error: unknown) => {
      return error instanceof OrvanoError && error.code === "sdk.browser_only";
    });
  }
  client.realtime.disconnect();
  client.realtime.close();
});

test("a call is not sent again as another user (AC-13)", async () => {
  const other = { ...user, id: "usr_other" };
  for (const [status, code] of [
    [401, "auth.token_expired"],
    [503, "server.unavailable"],
  ] as const) {
    const { fake, client } = setup(json(200, tokenAnswer()), async () => {
      // The app signs another user in while the call is on its way.
      fake.push(
        json(200, { ...tokenAnswer(900, "uss_other"), user: other }),
        json(201, { id: "row_1" }),
      );
      if (status === 503) {
        await client.session.refresh();
      }
      return problem(status, code, {}, { "Retry-After": "0" });
    });
    await assert.rejects(
      Promise.resolve(client.db.from("notes").insert({ title: "mine" })),
      { name: "OrvanoApiError", code },
    );
    assert.equal(
      fake.requests.filter((r) => r.url.startsWith(`${url}/v1/db`)).length,
      1,
    );
    assert.equal(client.session.get()?.user.id, "usr_other");
  }
});

test("a token answer that comes during or after a sign out changes nothing (AC-15)", async () => {
  const late: ((answer: Response) => void)[] = [];
  const waits = () => new Promise<Response>((resolve) => late.push(resolve));
  const { fake, client, handle, events } = setup(
    json(200, tokenAnswer()),
    waits, // the sign out
    waits, // a token request while it runs
    waits, // one after it
  );
  await client.session.refresh();
  const tick = () => new Promise((resolve) => setTimeout(resolve, 2));

  const ending = client.session.signOut();
  handle.revalidate();
  late[0]!(new Response(null, { status: 204 }));
  await ending;
  assert.equal(handle.getSnapshot().status, "signed_out");

  // A new request starts at once, and the dropped one's end does not take its place away.
  handle.revalidate();
  assert.equal(fake.requests.length, 4);
  late[1]!(json(200, tokenAnswer()));
  await tick();
  assert.equal(handle.getSnapshot().status, "signed_out");
  handle.revalidate();
  await tick();
  assert.equal(fake.requests.length, 4);

  late[2]!(json(200, tokenAnswer(900, "uss_2")));
  await tick();
  assert.equal(handle.getSnapshot().status, "signed_in");
  assert.deepEqual(
    events.map((event) => event.type),
    ["signed_in", "signed_out", "signed_in"],
  );
});

test("an onChange listener that throws stops neither the others nor the call (AC-15)", async () => {
  const { client } = setup(json(200, tokenAnswer()));
  const thrown: unknown[] = [];
  const outer = process.listeners("uncaughtException");
  process.removeAllListeners("uncaughtException");
  process.on("uncaughtException", (error) => thrown.push(error));
  try {
    const bad = new Error("listener");
    const heard: string[] = [];
    client.session.onChange(() => {
      throw bad;
    });
    client.session.onChange((event) => heard.push(event.type));
    assert.equal((await client.session.refresh()).status, "signed_in");
    await new Promise((resolve) => setTimeout(resolve, 2));
    assert.deepEqual(heard, ["signed_in"]);
    assert.deepEqual(thrown, [bad]);
  } finally {
    process.removeAllListeners("uncaughtException");
    for (const listener of outer) {
      process.on("uncaughtException", listener);
    }
  }
});
