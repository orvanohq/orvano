import assert from "node:assert/strict";
import { beforeEach, test } from "node:test";

import { NextRequest } from "next/server.js";

import { createRouteHandlers } from "../../src/next/route-handlers.ts";
import {
  FakeFetch,
  accessName,
  json,
  jwt,
  problem,
  project,
  refreshName,
  resetRefreshRegistry,
  tokenBody,
  url,
  user,
  userSession,
} from "./support.ts";

beforeEach(resetRefreshRegistry);

function request(
  action: string,
  cookies: Record<string, string>,
  init: {
    method?: string;
    body?: string;
    headers?: Record<string, string>;
  } = {},
): NextRequest {
  const cookie = Object.entries(cookies)
    .map(([name, value]) => `${name}=${value}`)
    .join("; ");
  return new NextRequest(`https://app.test/api/orvano/${action}`, {
    method: init.method ?? "POST",
    ...(init.body === undefined ? {} : { body: init.body }),
    headers: {
      ...(cookie === "" ? {} : { cookie }),
      "sec-fetch-site": "same-origin",
      "user-agent": "Mozilla/5.0 Test",
      ...init.headers,
    },
  });
}

function handlers(fake: FakeFetch) {
  return createRouteHandlers({ url, project, fetch: fake.fetch });
}

async function body(response: Response): Promise<Record<string, unknown>> {
  return (await response.json()) as Record<string, unknown>;
}

test("token answers the access token, user and session from fresh cookies, with no store (AC-9)", async () => {
  const access = jwt(600);
  const fake = new FakeFetch(json(200, { user, session: userSession() }));

  const response = await handlers(fake).POST(
    request("token", { [accessName]: access, [refreshName]: "orr_1" }),
  );

  assert.equal(response.status, 200);
  assert.equal(response.headers.get("cache-control"), "no-store");
  const answer = await body(response);
  assert.equal(answer.access_token, access);
  assert.ok((answer.expires_in as number) > 590);
  assert.deepEqual(answer.user, user);
  assert.equal("refresh_token" in answer, false);
  assert.equal(fake.only.headers["authorization"], `Bearer ${access}`);
  assert.equal(response.headers.getSetCookie().length, 0);
});

test("token refreshes a stale pair, writes both cookies and never answers the refresh token (AC-9)", async () => {
  const fresh = tokenBody();
  // No other answer is queued: the refresh already holds the user and the session.
  const fake = new FakeFetch(json(200, fresh));

  const response = await handlers(fake).POST(
    request("token", { [accessName]: jwt(5), [refreshName]: "orr_old" }),
  );

  assert.equal(response.status, 200);
  const text = await response.text();
  assert.ok(!text.includes(fresh.refresh_token));
  const answer = JSON.parse(text) as Record<string, unknown>;
  assert.equal(answer.access_token, fresh.access_token);
  assert.ok((answer.expires_in as number) > 890);
  assert.deepEqual(answer.user, fresh.user);
  assert.deepEqual(answer.session, fresh.session);
  const set = response.headers.getSetCookie();
  assert.equal(set.length, 2);
  assert.ok(set[1]!.startsWith(`${refreshName}=${fresh.refresh_token}`));
  assert.equal(fake.requests.length, 1);
});

test("token without cookies answers nulls and writes nothing (AC-9)", async () => {
  const fake = new FakeFetch();

  const response = await handlers(fake).POST(request("token", {}));

  assert.deepEqual(await body(response), {
    access_token: null,
    expires_in: null,
    user: null,
    session: null,
  });
  assert.equal(response.headers.getSetCookie().length, 0);
  assert.equal(fake.requests.length, 0);
});

test("token deletes the cookies on a refresh sign out code (AC-9)", async () => {
  const fake = new FakeFetch(problem(401, "auth.refresh_token_reused"));

  const response = await handlers(fake).POST(
    request("token", { [refreshName]: "orr_old" }),
  );

  assert.equal((await body(response)).access_token, null);
  const set = response.headers.getSetCookie();
  assert.equal(set.length, 2);
  assert.ok(set.every((c) => c.includes("Max-Age=0")));
});

test("token answers 503 and keeps the cookies when the refresh fails otherwise (AC-9)", async () => {
  const fake = new FakeFetch(problem(400, "request.validation_failed"));

  const response = await handlers(fake).POST(
    request("token", { [refreshName]: "orr_old" }),
  );

  assert.equal(response.status, 503);
  assert.equal((await body(response)).code, "sdk.session_unavailable");
  assert.equal(response.headers.getSetCookie().length, 0);
});

test("token refreshes once after a 401 token_invalid on the read, and answers from that (AC-9)", async () => {
  const fresh = tokenBody();
  const fake = new FakeFetch(
    problem(401, "auth.token_invalid"),
    json(200, fresh),
  );

  const response = await handlers(fake).POST(
    request("token", { [accessName]: jwt(600), [refreshName]: "orr_old" }),
  );

  assert.equal((await body(response)).access_token, fresh.access_token);
  assert.equal(fake.requests.length, 2);
  assert.equal(response.headers.getSetCookie().length, 2);
});

test("token deletes the cookies on session_ended, and answers 503 on another 401 without deleting (AC-9)", async () => {
  const ended = new FakeFetch(problem(401, "auth.session_ended"));
  const response = await handlers(ended).POST(
    request("token", { [accessName]: jwt(600), [refreshName]: "orr_1" }),
  );
  assert.equal((await body(response)).access_token, null);
  assert.equal(response.headers.getSetCookie().length, 2);

  const revoked = new FakeFetch(problem(401, "auth.api_key_revoked"));
  const other = await handlers(revoked).POST(
    request("token", { [accessName]: jwt(600), [refreshName]: "orr_1" }),
  );
  assert.equal(other.status, 503);
  assert.equal(other.headers.getSetCookie().length, 0);
});

test("sign-out ends the session at Orvano and deletes both cookies (AC-10)", async () => {
  const access = jwt(600);
  const fake = new FakeFetch(new Response(null, { status: 204 }));

  const response = await handlers(fake).POST(
    request("sign-out", { [accessName]: access, [refreshName]: "orr_1" }),
  );

  assert.equal(response.status, 204);
  assert.equal(fake.only.method, "DELETE");
  assert.equal(fake.only.url, `${url}/v1/auth/session`);
  assert.equal(fake.only.headers["authorization"], `Bearer ${access}`);
  assert.equal(response.headers.getSetCookie().length, 2);
});

test("sign-out refreshes first when the access cookie is gone, and deletes even when Orvano fails (AC-10)", async () => {
  const fresh = tokenBody();
  const fake = new FakeFetch(
    json(200, fresh),
    problem(503, "server.unavailable"),
    problem(503, "server.unavailable"),
  );

  const response = await handlers(fake).POST(
    request("sign-out", { [refreshName]: "orr_old" }),
  );

  assert.equal(response.status, 204);
  assert.equal(
    fake.requests[1]!.headers["authorization"],
    `Bearer ${fresh.access_token}`,
  );
  assert.equal(response.headers.getSetCookie().length, 2);
});

test("sign-out everywhere answers 503 when Orvano did not confirm, still deleting (AC-10)", async () => {
  const fake = new FakeFetch(
    problem(503, "server.unavailable"),
    problem(503, "server.unavailable"),
  );

  const response = await handlers(fake).POST(
    request(
      "sign-out",
      { [accessName]: jwt(600), [refreshName]: "orr_1" },
      { body: JSON.stringify({ everywhere: true }) },
    ),
  );

  assert.equal(response.status, 503);
  const answer = await body(response);
  assert.equal(answer.code, "sdk.session_unavailable");
  // The cookies are gone, so asking again would end nothing.
  assert.match(String(answer.hint), /^Sign in again/);
  assert.equal(fake.requests[0]!.url, `${url}/v1/auth/sessions`);
  assert.equal(response.headers.getSetCookie().length, 2);
});

test("sign-out refuses a body that is not {everywhere} or over 1024 bytes (AC-10)", async () => {
  const fake = new FakeFetch();
  for (const bad of [
    "[]",
    '{"everywhere":"yes"}',
    '{"other":true}',
    "nope",
    `{"everywhere":true${" ".repeat(1100)}}`,
  ]) {
    const response = await handlers(fake).POST(
      request("sign-out", { [accessName]: jwt(600) }, { body: bad }),
    );
    assert.equal(response.status, 400);
    assert.equal((await body(response)).code, "request.validation_failed");
  }
  assert.equal(fake.requests.length, 0);
});

test("a cross site request gets 403 sdk.cross_site_request (AC-11)", async () => {
  const fake = new FakeFetch();
  const cases = [
    request("token", {}, { headers: { "sec-fetch-site": "cross-site" } }),
    request("token", {}, { headers: { "sec-fetch-site": "same-site" } }),
  ];
  const noFetchSite = (origin: string | null, host: Record<string, string>) => {
    const headers: Record<string, string> = { ...host };
    if (origin !== null) {
      headers.origin = origin;
    }
    return new NextRequest("https://app.test/api/orvano/sign-out", {
      method: "POST",
      headers,
    });
  };
  cases.push(noFetchSite(null, { host: "app.test" }));
  cases.push(noFetchSite("https://evil.test", { host: "app.test" }));
  cases.push(
    noFetchSite("https://app.test", {
      host: "internal:3000",
      "x-forwarded-host": "proxy.test",
    }),
  );
  for (const incoming of cases) {
    const response = await handlers(fake).POST(incoming);
    assert.equal(response.status, 403);
    const answer = await body(response);
    assert.equal(answer.code, "sdk.cross_site_request");
    assert.equal(typeof answer.hint, "string");
    assert.equal(response.headers.get("cache-control"), "no-store");
  }

  const allowed = await handlers(new FakeFetch()).POST(
    noFetchSite("https://proxy.test", {
      host: "internal:3000",
      "x-forwarded-host": "proxy.test",
    }),
  );
  assert.equal(allowed.status, 204);
});

test("unknown actions get 404, GET on the two actions 405 with Allow (AC-11)", async () => {
  const fake = new FakeFetch();
  const route = handlers(fake);

  const unknown = await route.POST(request("other", {}));
  assert.equal(unknown.status, 404);
  assert.equal(unknown.headers.get("content-type"), "application/problem+json");

  for (const action of ["token", "sign-out"]) {
    const get = await route.GET(request(action, {}, { method: "GET" }));
    assert.equal(get.status, 405);
    assert.equal(get.headers.get("allow"), "POST");
  }
  assert.equal(
    (await route.GET(request("other", {}, { method: "GET" }))).status,
    404,
  );
});

test("createRouteHandlers needs no environment until the first request (AC-1)", async () => {
  const route = createRouteHandlers();
  const saved = { ...process.env };
  try {
    delete process.env.ORVANO_URL;
    delete process.env.NEXT_PUBLIC_ORVANO_URL;
    await assert.rejects(route.POST(request("token", {})), TypeError);
  } finally {
    process.env = saved;
  }
});
