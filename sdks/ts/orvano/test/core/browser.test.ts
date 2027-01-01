// Runs as a browser page: `window`, `document`, `localStorage`, `location`, `history` and `storage` events are faked
// on `globalThis` for this file only (node --test runs each file in its own process).

import assert from "node:assert/strict";
import { test } from "node:test";

import {
  OrvanoError,
  OrvanoNetworkError,
  createClient,
  type SessionEvent,
} from "../../src/index.ts";
import { createAdminClient } from "../../src/server.ts";
import {
  FakeFetch,
  TestStore,
  json,
  problem,
  project,
  tokens,
  url,
} from "./fake-fetch.ts";

const key = `orvano.session.${project}`;
const page = new EventTarget();
const local = new TestStore();
const replaced: { state: unknown; url: string }[] = [];
const historyState = { router: "state" };

Object.assign(globalThis, {
  window: globalThis,
  document: {},
  localStorage: local,
  location: { href: "https://app.test/welcome?tab=1" },
  history: {
    state: historyState,
    replaceState(state: unknown, _unused: string, next: string) {
      replaced.push({ state, url: next });
      (globalThis as unknown as { location: { href: string } }).location.href =
        next;
    },
  },
  addEventListener: page.addEventListener.bind(page),
  removeEventListener: page.removeEventListener.bind(page),
});

function setPage(href: string): void {
  (globalThis as unknown as { location: { href: string } }).location.href =
    href;
}

function storageEvent(eventKey: string | null, newValue: string | null): void {
  page.dispatchEvent(
    Object.assign(new Event("storage"), { key: eventKey, newValue }),
  );
}

function value(body: Record<string, unknown>, ms = 600_000): string {
  return JSON.stringify({
    v: 1,
    access_token: body.access_token,
    access_expires_at: Date.now() + ms,
    refresh_token: body.refresh_token,
    session: body.session,
    user: body.user,
  });
}

// ---- AC-2: credentials

test("in a browser page every request leaves cookies out", async () => {
  const fake = new FakeFetch(json(200, {}));
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: null,
  });
  await client.contract.getErrors();
  assert.equal(fake.only.credentials, "omit");
});

test('the url "/" resolves against the page', async () => {
  const fake = new FakeFetch(json(200, {}));
  const client = createClient({
    url: "/",
    project,
    fetch: fake.fetch,
    storage: null,
  });
  await client.contract.getErrors();
  assert.equal(fake.only.url, "/v1/contract/errors");
});

// ---- AC-12: the default store and other tabs

test("with no storage option a browser page uses localStorage", async () => {
  local.items.clear();
  const fake = new FakeFetch(json(200, tokens()));
  const client = createClient({ url, project, fetch: fake.fetch });
  await client.auth.signInWithPassword({
    email: "a@example.com",
    password: "correct horse battery",
  });
  assert.ok(local.items.has(key));
  assert.ok(!local.items.has("orvano.probe"));
  client.dispose();
});

test("a browser that blocks site data gets a client that keeps its session in memory", async () => {
  // Such a browser throws when a page only reads `localStorage`.
  Object.defineProperty(globalThis, "localStorage", {
    configurable: true,
    get() {
      throw new DOMException("Access is denied.", "SecurityError");
    },
  });
  try {
    const fake = new FakeFetch(json(200, tokens()));
    const client = createClient({ url, project, fetch: fake.fetch });
    await client.auth.signInWithPassword({
      email: "a@example.com",
      password: "correct horse battery",
    });
    assert.equal((await client.session.get())?.user.id, "usr_1");
    client.dispose();
  } finally {
    Object.defineProperty(globalThis, "localStorage", {
      configurable: true,
      writable: true,
      value: local,
    });
  }
});

test("storage events from other tabs update the session and emit", async () => {
  local.items.clear();
  const client = createClient({ url, project, fetch: new FakeFetch().fetch });
  const first = tokens({ session: "uss_a" });
  local.items.set(key, value(first));
  assert.equal((await client.session.get())?.session.id, "uss_a");
  const events: string[] = [];
  client.session.onChange((e: SessionEvent) =>
    events.push(e.type === "signed_out" ? `signed_out:${e.reason}` : e.type),
  );

  const refreshed = { ...tokens({ session: "uss_a" }) };
  storageEvent(key, value(refreshed));
  storageEvent(
    key,
    value({
      ...refreshed,
      user: { ...(refreshed.user as object), email_verified: true },
    }),
  );
  storageEvent(key, value(tokens({ session: "uss_b" })));
  storageEvent("other.key", null);
  storageEvent(key, null);
  storageEvent(key, value(first));
  storageEvent(null, null);

  assert.deepEqual(events, [
    "refreshed",
    "updated",
    "signed_in",
    "signed_out:other_tab",
    "signed_in",
    "signed_out:other_tab",
  ]);
  assert.equal(await client.session.get(), null);

  client.dispose();
  storageEvent(key, value(first));
  assert.equal(events.length, 6);
});

// ---- AC-10: the Web Lock

test("a refresh runs inside the project's Web Lock", async () => {
  local.items.clear();
  const names: string[] = [];
  Object.defineProperty(globalThis, "navigator", {
    configurable: true,
    value: {
      locks: {
        request: (
          name: string,
          _options: unknown,
          callback: () => Promise<unknown>,
        ) => {
          names.push(name);
          return callback();
        },
      },
    },
  });
  try {
    const store = new TestStore();
    store.items.set(key, value(tokens(), 1000));
    const fake = new FakeFetch(json(200, tokens()), json(200, {}));
    const client = createClient({
      url,
      project,
      fetch: fake.fetch,
      storage: store,
    });
    await client.auth.getSession();
    assert.deepEqual(names, [`orvano.refresh.${project}`]);
  } finally {
    Reflect.deleteProperty(globalThis, "navigator");
  }
});

// ---- AC-13: email links

test("handleEmailLink answers null with no link", async () => {
  setPage("https://app.test/welcome?tab=1");
  const client = createClient({
    url,
    project,
    fetch: new FakeFetch().fetch,
    storage: null,
  });
  assert.equal(await client.handleEmailLink(), null);
  assert.equal(
    await client.handleEmailLink(
      "https://app.test/?orvano_action=verify_email",
    ),
    null,
  );
});

test("a verification link on the page is cleaned first, posted once, and a second call shares the answer", async () => {
  replaced.length = 0;
  setPage(
    "https://app.test/welcome?tab=1&orvano_token=tok_1&orvano_action=verify_email",
  );
  let cleanedBeforeSend = false;
  const fake = new FakeFetch(() => {
    cleanedBeforeSend = replaced.length === 1;
    return json(200, { id: "usr_1", email_verified: true });
  });
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: null,
  });
  const first = client.handleEmailLink();
  const second = client.handleEmailLink(
    "https://app.test/welcome?tab=1&orvano_token=tok_1&orvano_action=verify_email",
  );
  assert.equal(first, second);
  const answer = await first;
  assert.deepEqual(answer, {
    action: "verify_email",
    user: { id: "usr_1", email_verified: true },
  });
  assert.ok(cleanedBeforeSend);
  assert.deepEqual(replaced, [
    { state: historyState, url: "https://app.test/welcome?tab=1" },
  ]);
  assert.equal(fake.only.url, `${url}/v1/auth/email/verify`);
  assert.deepEqual(fake.only.body, { token: "tok_1" });
});

test("a second call with no address shares the answer, until the first one is done", async () => {
  const link = "https://app.test/in?orvano_token=t5&orvano_action=magic_link";
  const fake = new FakeFetch(
    json(201, tokens({ user: "usr_first" })),
    json(201, tokens({ user: "usr_second" })),
  );
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: null,
  });

  // React runs an effect twice in development; the first call already cleaned the address.
  setPage(link);
  const first = client.handleEmailLink();
  assert.equal(client.handleEmailLink(), first);
  assert.equal((await first)?.action, "magic_link");
  assert.equal(fake.requests.length, 1);

  // A later visit to the same page holds no link, and a new link is a new answer.
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.equal(await client.handleEmailLink(), null);
  setPage(link.replace("t5", "t6"));
  const second = client.handleEmailLink();
  assert.equal(client.handleEmailLink(), second);
  await second;
  assert.deepEqual(fake.requests[1]!.body, { token: "t6" });
});

test("a reset link answers its token; an unknown action or none answers the token, with no action as null", async () => {
  const fake = new FakeFetch();
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: null,
  });
  assert.deepEqual(
    await client.handleEmailLink(
      "https://app.test/r?orvano_token=t1&orvano_action=reset_password",
    ),
    {
      action: "reset_password",
      token: "t1",
    },
  );
  assert.deepEqual(
    await client.handleEmailLink(
      "https://app.test/r?orvano_token=t2&orvano_action=future_action",
    ),
    {
      action: "future_action",
      token: "t2",
    },
  );
  assert.deepEqual(
    await client.handleEmailLink("https://app.test/r?orvano_token=t3"),
    { action: null, token: "t3" },
  );
  assert.equal(fake.requests.length, 0);
});

test("a magic link signs the user in and answers the user (spec 0021)", async () => {
  const signedIn = tokens({ user: "usr_magic" });
  const fake = new FakeFetch(json(201, signedIn));
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: null,
  });

  const result = await client.handleEmailLink(
    "https://app.test/r?orvano_token=t4&orvano_action=magic_link",
  );

  assert.deepEqual(result, { action: "magic_link", user: signedIn["user"] });
  assert.equal(fake.only.method, "POST");
  assert.equal(fake.only.url, `${url}/v1/auth/magic_link/sign_in`);
  assert.deepEqual(fake.only.body, { token: "t4" });
  assert.equal((await client.session.get())?.user.id, "usr_magic");
});

// ---- spec 0022: Google and Apple sign in

test("startOAuth keeps a verifier, sends its S256 challenge, and opens the provider page", async () => {
  const store = new TestStore();
  const opened: string[] = [];
  const pageLocation = (
    globalThis as unknown as { location: Record<string, unknown> }
  ).location;
  pageLocation["assign"] = (next: string) => opened.push(next);
  try {
    const fake = new FakeFetch(
      json(200, {
        authorization_url: "https://accounts.google.test/authorize?state=s",
        expires_at: "2026-12-06T10:10:00Z",
      }),
    );
    const client = createClient({
      url,
      project,
      fetch: fake.fetch,
      storage: store,
    });

    const started = await client.startOAuth({
      provider: "google",
      redirectUrl: new URL("https://app.test/auth"),
      createUser: false,
    });

    assert.deepEqual(started, {
      authorizationUrl: "https://accounts.google.test/authorize?state=s",
      expiresAt: "2026-12-06T10:10:00Z",
    });
    assert.deepEqual(opened, [started.authorizationUrl]);
    assert.equal(fake.only.method, "POST");
    assert.equal(fake.only.url, `${url}/v1/auth/oauth/google`);
    const kept = JSON.parse(store.items.get(`orvano.oauth.${project}`)!) as {
      provider: string;
      verifier: string;
    };
    assert.equal(kept.provider, "google");
    assert.match(kept.verifier, /^[A-Za-z0-9_-]{43}$/);
    const digest = new Uint8Array(
      await crypto.subtle.digest(
        "SHA-256",
        new TextEncoder().encode(kept.verifier),
      ),
    );
    assert.deepEqual(fake.only.body, {
      redirect_url: "https://app.test/auth",
      code_challenge: Buffer.from(digest).toString("base64url"),
      code_challenge_method: "S256",
      create_user: false,
    });
  } finally {
    Reflect.deleteProperty(pageLocation, "assign");
  }
});

test("startOAuth with navigate false only answers the address, and refuses a missing provider", async () => {
  const fake = new FakeFetch(
    json(200, {
      authorization_url: "https://appleid.test/auth",
      expires_at: "2026-12-06T10:10:00Z",
    }),
  );
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: null,
  });

  const started = await client.startOAuth({
    provider: "apple",
    redirectUrl: "https://app.test/auth",
    navigate: false,
  });

  assert.equal(started.authorizationUrl, "https://appleid.test/auth");
  assert.equal(
    (fake.only.body as Record<string, unknown>)["create_user"],
    undefined,
  );
  await assert.rejects(
    client.startOAuth({ provider: "", redirectUrl: "https://app.test/auth" }),
    TypeError,
  );
});

test("an oauth landing trades its code and the kept verifier for a session, once", async () => {
  const store = new TestStore();
  store.items.set(
    `orvano.oauth.${project}`,
    JSON.stringify({ provider: "google", verifier: "v".repeat(43) }),
  );
  const signedIn = tokens({ user: "usr_oauth" });
  const fake = new FakeFetch(json(201, signedIn));
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: store,
  });

  const result = await client.handleEmailLink(
    "https://app.test/auth?orvano_token=ore_c&orvano_action=oauth",
  );

  assert.deepEqual(result, { action: "oauth", user: signedIn["user"] });
  assert.equal(fake.only.url, `${url}/v1/auth/oauth/sign_in`);
  assert.deepEqual(fake.only.body, {
    code: "ore_c",
    code_verifier: "v".repeat(43),
  });
  assert.equal(store.items.has(`orvano.oauth.${project}`), false);
  assert.equal((await client.session.get())?.user.id, "usr_oauth");
});

test("an oauth landing with no kept verifier, or with an error, answers the error and sends nothing", async () => {
  const store = new TestStore();
  const fake = new FakeFetch();
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: store,
  });

  assert.deepEqual(
    await client.handleEmailLink(
      "https://app.test/auth?orvano_token=ore_x&orvano_action=oauth",
    ),
    { action: "oauth", error: "sdk.oauth_verifier_missing" },
  );

  store.items.set(
    `orvano.oauth.${project}`,
    JSON.stringify({ provider: "apple", verifier: "w".repeat(43) }),
  );
  replaced.length = 0;
  setPage(
    "https://app.test/auth?tab=2&orvano_error=auth.oauth_cancelled&orvano_action=oauth",
  );
  assert.deepEqual(await client.handleEmailLink(), {
    action: "oauth",
    error: "auth.oauth_cancelled",
  });
  assert.deepEqual(replaced, [
    { state: historyState, url: "https://app.test/auth?tab=2" },
  ]);
  assert.equal(store.items.has(`orvano.oauth.${project}`), false);
  assert.equal(fake.requests.length, 0);
});

test("a failed verification throws the problem", async () => {
  const fake = new FakeFetch(problem(400, "auth.email_token_invalid"));
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: null,
  });
  await assert.rejects(
    client.handleEmailLink(
      "https://elsewhere.test/?orvano_token=bad&orvano_action=verify_email",
    ),
    (e: unknown) => e instanceof OrvanoError,
  );
});

// ---- AC-14: no server keys in apps

test("createAdminClient throws in a browser page, and the browser build of orvano/server throws on import", async () => {
  assert.throws(
    () => createAdminClient({ url, project, apiKey: "orv_sk_x" }),
    (e: unknown) => e instanceof OrvanoError && /never belong/.test(e.message),
  );
  await assert.rejects(
    import("../../src/server-browser.ts"),
    (e: unknown) => e instanceof OrvanoError,
  );
});

test("a sign in link that got no answer works again with the same address", async () => {
  const offline = new TypeError("fetch failed");
  const store = new TestStore();
  const kept = `orvano.oauth.${project}`;
  store.items.set(
    kept,
    JSON.stringify({ provider: "google", verifier: "v".repeat(43) }),
  );
  for (const action of ["magic_link", "oauth"]) {
    const fake = new FakeFetch(offline, json(201, tokens()));
    const client = createClient({
      url,
      project,
      fetch: fake.fetch,
      storage: store,
      retries: 0,
    });
    const link = `https://app.test/in?orvano_token=again&orvano_action=${action}`;
    setPage(link);
    await assert.rejects(client.handleEmailLink(), OrvanoNetworkError);
    assert.equal((await client.handleEmailLink(link))?.action, action);
    assert.equal(fake.requests.length, 2);
    assert.deepEqual(fake.requests[1]!.body, fake.requests[0]!.body);
  }
  assert.ok(!store.items.has(kept));
});

test("an oauth landing Orvano refused removes its verifier, and never a newer one", async () => {
  const store = new TestStore();
  const kept = `orvano.oauth.${project}`;
  const keep = (letter: string) =>
    store.items.set(
      kept,
      JSON.stringify({ provider: "google", verifier: letter.repeat(43) }),
    );
  const fake = new FakeFetch(problem(400, "auth.token_invalid"), () => {
    keep("n");
    return problem(400, "auth.token_invalid");
  });
  const client = createClient({
    url,
    project,
    fetch: fake.fetch,
    storage: store,
  });
  const landing = "https://app.test/in?orvano_action=oauth&orvano_token=";
  keep("v");
  await assert.rejects(client.handleEmailLink(`${landing}1`), {
    code: "auth.token_invalid",
  });
  assert.ok(!store.items.has(kept));

  // Another sign in started while this one was answered.
  keep("v");
  await assert.rejects(client.handleEmailLink(`${landing}2`));
  assert.match(store.items.get(kept) ?? "", /nnnn/);
});
