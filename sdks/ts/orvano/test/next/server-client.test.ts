import assert from "node:assert/strict";
import { test } from "node:test";

import { OrvanoApiError, OrvanoError } from "../../src/core/errors.ts";
import { createServerClientWith } from "../../src/next/server-client.ts";
import {
  FakeFetch,
  Jar,
  accessName,
  json,
  problem,
  project,
  refreshName,
  scope,
  tokenBody,
  url,
  user,
  userSession,
} from "./support.ts";

function setup(jar: Jar, ...answers: ConstructorParameters<typeof FakeFetch>) {
  const fake = new FakeFetch(...answers);
  const client = createServerClientWith(scope(jar), {
    url,
    project,
    fetch: fake.fetch,
    retries: 0,
  });
  return { fake, client };
}

const credentials = { email: "a@example.com", password: "correct horse" };

test("a sign in writes both cookies with the contract attributes and answers the tokens as null (AC-2, AC-4)", async () => {
  const jar = new Jar();
  const body = tokenBody();
  const { fake, client } = setup(jar, json(200, body));

  const answer = await client.auth.signInWithPassword(credentials);

  assert.equal(answer.access_token, null);
  assert.equal(answer.refresh_token, null);
  assert.equal(answer.user.id, user.id);
  assert.equal(jar.values.get(accessName), body.access_token);
  assert.equal(jar.values.get(refreshName), body.refresh_token);
  const access = jar.writes.find((w) => w.name === accessName)!;
  const refresh = jar.writes.find((w) => w.name === refreshName)!;
  for (const write of [access, refresh]) {
    assert.equal(write.options.httpOnly, true);
    assert.equal(write.options.secure, true);
    assert.equal(write.options.sameSite, "lax");
    assert.equal(write.options.path, "/");
    assert.equal("domain" in write.options, false);
  }
  assert.equal(access.options.maxAge, 900);
  const thirtyDays = 30 * 86_400;
  assert.ok(
    refresh.options.maxAge > thirtyDays - 5 &&
      refresh.options.maxAge <= thirtyDays,
  );
  // The core leaves `credentials` out on a server (some server runtimes refuse it); it sends no cookie there anyway.
  assert.equal(fake.only.credentials, undefined);
  assert.equal(fake.only.headers["authorization"], undefined);
  assert.equal(fake.only.headers["user-agent"], "Mozilla/5.0 Test");
});

test("the server client sends the access cookie on authenticated calls, read per call (AC-3)", async () => {
  const jar = new Jar();
  const body = tokenBody();
  const { fake, client } = setup(
    jar,
    json(200, body),
    json(200, { user, session: userSession() }),
  );

  await client.auth.signInWithPassword(credentials);
  const current = await client.session.get();

  assert.equal(current?.user.id, user.id);
  assert.equal(
    fake.requests[1]!.headers["authorization"],
    `Bearer ${body.access_token}`,
  );
});

test("the User-Agent is cut to 512 characters and omitted when the request has none (AC-3)", async () => {
  const fake = new FakeFetch(json(200, tokenBody()), json(200, tokenBody()));
  const long = createServerClientWith(scope(new Jar(), "x".repeat(600)), {
    url,
    project,
    fetch: fake.fetch,
  });
  await long.auth.signInWithPassword(credentials);
  const none = createServerClientWith(scope(new Jar(), null), {
    url,
    project,
    fetch: fake.fetch,
  });
  await none.auth.signInWithPassword(credentials);

  assert.equal(fake.requests[0]!.headers["user-agent"]!.length, 512);
  assert.equal(fake.requests[1]!.headers["user-agent"], undefined);
});

test("a write refused like a Server Component throws sdk.cookies_read_only (AC-4)", async () => {
  const jar = new Jar();
  jar.readOnly = true;
  const { client } = setup(jar, json(200, tokenBody()));

  await assert.rejects(
    client.auth.signInWithPassword(credentials),
    (error: unknown) =>
      error instanceof OrvanoError &&
      error.code === "sdk.cookies_read_only" &&
      error.message.includes("Server Action"),
  );
});

test("a dry run writes nothing and answers the body as is (AC-4)", async () => {
  const jar = new Jar();
  const { client } = setup(jar, json(200, { dry_run: true }));

  await client.auth.dryRun.signInWithPassword(credentials);

  assert.equal(jar.writes.length, 0);
});

test("the server client never refreshes: a 401 token_expired is thrown and the cookies stay (AC-3)", async () => {
  const jar = new Jar({ [accessName]: "old", [refreshName]: "orr_x" });
  const { fake, client } = setup(jar, problem(401, "auth.token_expired"));

  await assert.rejects(
    client.auth.changePassword({
      current_password: "a",
      new_password: "b".repeat(12),
    }),
    (error: unknown) =>
      error instanceof OrvanoApiError && error.code === "auth.token_expired",
  );
  assert.equal(fake.requests.length, 1);
  assert.equal(jar.writes.length, 0);
});

test("a 401 session_ended deletes both cookies and throws (AC-5)", async () => {
  const jar = new Jar({ [accessName]: "old", [refreshName]: "orr_x" });
  const { client } = setup(jar, problem(401, "auth.session_ended"));

  await assert.rejects(
    client.auth.changePassword({
      current_password: "a",
      new_password: "b".repeat(12),
    }),
  );
  assert.equal(jar.values.size, 0);
  assert.deepEqual(
    jar.writes.map((w) => [w.name, w.value, w.options.maxAge]),
    [
      [accessName, "", 0],
      [refreshName, "", 0],
    ],
  );
});

test("a 401 session_ended in a Server Component only throws (AC-5)", async () => {
  const jar = new Jar({ [accessName]: "old" });
  jar.readOnly = true;
  const { client } = setup(jar, problem(401, "auth.session_ended"));

  await assert.rejects(
    client.auth.changePassword({
      current_password: "a",
      new_password: "b".repeat(12),
    }),
    (error: unknown) =>
      error instanceof OrvanoApiError && error.code === "auth.session_ended",
  );
});

test("auth.endSession deletes both cookies (AC-5)", async () => {
  const jar = new Jar({ [accessName]: "a", [refreshName]: "r" });
  const { client } = setup(jar, new Response(null, { status: 204 }));

  await client.auth.endSession();

  assert.equal(jar.values.size, 0);
});

test("session.get answers null without a cookie and without a request (AC-5)", async () => {
  const { fake, client } = setup(new Jar());

  assert.equal(await client.session.get(), null);
  assert.equal(await client.session.getAccessToken(), null);
  assert.equal(fake.requests.length, 0);
});

test("session.get answers null on any 401 and throws other failures (AC-5)", async () => {
  const jar = new Jar({ [accessName]: "a1" });
  const { client } = setup(
    jar,
    problem(401, "auth.token_invalid"),
    problem(400, "request.validation_failed"),
  );

  assert.equal(await client.session.get(), null);
  assert.equal(jar.values.get(accessName), "a1");
  jar.values.set(accessName, "a2");
  await assert.rejects(client.session.get(), OrvanoApiError);
});

test("session.signOut ends the session and deletes the cookies whatever Orvano answered (AC-5)", async () => {
  const jar = new Jar({ [accessName]: "a", [refreshName]: "r" });
  const { fake, client } = setup(jar, problem(503, "server.unavailable"));

  await client.session.signOut();

  assert.equal(fake.only.url, `${url}/v1/auth/session`);
  assert.equal(fake.only.method, "DELETE");
  assert.equal(jar.values.size, 0);
});

test("session.signOut everywhere throws after deleting when Orvano did not confirm (AC-5)", async () => {
  const jar = new Jar({ [accessName]: "a", [refreshName]: "r" });
  const { fake, client } = setup(jar, problem(503, "server.unavailable"));

  await assert.rejects(
    client.session.signOut({ everywhere: true }),
    (error: unknown) => error instanceof OrvanoApiError && error.status === 503,
  );
  assert.equal(fake.only.url, `${url}/v1/auth/sessions`);
  assert.equal(jar.values.size, 0);
});

test("session.signOut everywhere without an access cookie throws sdk.session_unavailable (AC-5)", async () => {
  const jar = new Jar({ [refreshName]: "r" });
  const { fake, client } = setup(jar);

  await assert.rejects(
    client.session.signOut({ everywhere: true }),
    (error: unknown) =>
      error instanceof OrvanoError && error.code === "sdk.session_unavailable",
  );
  assert.equal(fake.requests.length, 0);
  assert.equal(jar.values.size, 0);
});

test("handleEmailLink reads every input shape and answers null without a token (AC-6)", async () => {
  const body = tokenBody();
  const jar = new Jar();
  const { fake, client } = setup(
    jar,
    json(200, body),
    json(200, user),
    json(200, tokenBody()),
    json(200, tokenBody()),
  );

  const form = new FormData();
  form.set("orvano_token", "mlt_1");
  form.set("orvano_action", "magic_link");
  assert.deepEqual(await client.handleEmailLink(form), {
    action: "magic_link",
    user,
  });
  assert.equal(jar.values.get(accessName), body.access_token);
  assert.deepEqual(fake.requests[0]!.body, { token: "mlt_1" });

  assert.deepEqual(
    await client.handleEmailLink({
      orvano_token: ["evt_1", "evt_2"],
      orvano_action: "verify_email",
    }),
    { action: "verify_email", user },
  );
  assert.deepEqual(fake.requests[1]!.body, { token: "evt_1" });

  await client.handleEmailLink(
    "/auth/confirm?orvano_token=mlt_2&orvano_action=magic_link",
  );
  await client.handleEmailLink(
    new URL("https://app.test/c?orvano_token=mlt_3&orvano_action=magic_link"),
  );
  assert.deepEqual(fake.requests[3]!.body, { token: "mlt_3" });

  assert.deepEqual(
    await client.handleEmailLink(
      new URLSearchParams("orvano_token=prt_1&orvano_action=reset_password"),
    ),
    { action: "reset_password", token: "prt_1" },
  );
  assert.deepEqual(await client.handleEmailLink({ orvano_token: "x" }), {
    action: null,
    token: "x",
  });
  assert.equal(await client.handleEmailLink({}), null);
  assert.equal(await client.handleEmailLink("https://app.test/"), null);
  assert.equal(fake.requests.length, 4);
});

test("bad options throw TypeError naming the option and variable (AC-1)", () => {
  const make = (options: Parameters<typeof createServerClientWith>[1]) => () =>
    createServerClientWith(scope(new Jar()), options);

  assert.throws(make({ project }), /ORVANO_URL or NEXT_PUBLIC_ORVANO_URL/);
  assert.throws(make({ url: "/", project }), /absolute/);
  assert.throws(make({ url }), /NEXT_PUBLIC_ORVANO_PROJECT/);
  assert.throws(make({ url, project, apiPath: "api" }), TypeError);
  assert.throws(make({ url, project, apiPath: "/api/" }), TypeError);
  assert.throws(make({ url, project, apiPath: "/a//b" }), TypeError);
  assert.throws(make({ url, project, apiPath: "/a?b" }), TypeError);
});

test("the URL and project come from the environment, ORVANO_URL first (AC-1)", async () => {
  const saved = { ...process.env };
  try {
    process.env.ORVANO_URL = "http://orvano.internal:8080";
    process.env.NEXT_PUBLIC_ORVANO_URL = "https://public.test";
    process.env.NEXT_PUBLIC_ORVANO_PROJECT = project;
    const fake = new FakeFetch(json(200, tokenBody()));
    const client = createServerClientWith(scope(new Jar()), {
      fetch: fake.fetch,
    });
    await client.auth.signInWithPassword(credentials);
    assert.ok(fake.only.url.startsWith("http://orvano.internal:8080/"));
    assert.equal(fake.only.headers["orvano-project"], project);
  } finally {
    process.env = saved;
  }
});
