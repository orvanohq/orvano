import assert from "node:assert/strict";
import { beforeEach, test } from "node:test";

import { NextRequest, NextResponse } from "next/server.js";

import { orvanoProxy, type ProxyOptions } from "../../src/next/proxy.ts";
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
} from "./support.ts";

beforeEach(resetRefreshRegistry);

function request(
  path: string,
  cookies: Record<string, string>,
  headers: Record<string, string> = {},
): NextRequest {
  const cookie = Object.entries(cookies)
    .map(([name, value]) => `${name}=${value}`)
    .join("; ");
  return new NextRequest(`https://app.test${path}`, {
    headers: {
      ...(cookie === "" ? {} : { cookie }),
      "user-agent": "Mozilla/5.0 Test",
      ...headers,
    },
  });
}

function options(
  fake: FakeFetch,
  extra: Partial<ProxyOptions> = {},
): ProxyOptions {
  return { url, project, fetch: fake.fetch, ...extra };
}

function setCookies(response: NextResponse): string[] {
  return response.headers.getSetCookie();
}

function forwardedCookie(response: NextResponse): string | null {
  return response.headers.get("x-middleware-request-cookie");
}

test("the proxy passes untouched under apiPath, on a prefetch, without a refresh cookie and when fresh (AC-7)", async () => {
  const fake = new FakeFetch();
  const stale = { [accessName]: jwt(10), [refreshName]: "orr_1" };
  const cases = [
    request("/api/orvano/token", stale),
    request("/account", stale, { "next-router-prefetch": "1" }),
    request("/account", stale, { "sec-purpose": "prefetch;prerender" }),
    request("/account", stale, { purpose: "prefetch" }),
    request("/account", { [accessName]: jwt(10) }),
    request("/account", { [accessName]: jwt(600), [refreshName]: "orr_1" }),
  ];
  for (const incoming of cases) {
    const response = await orvanoProxy(incoming, options(fake));
    assert.equal(setCookies(response).length, 0);
    assert.equal(response.headers.get("cache-control"), null);
  }
  assert.equal(fake.requests.length, 0);
});

test("a stale, missing or unreadable access token refreshes, forwards the new pair and sets both cookies (AC-7)", async () => {
  for (const access of [jwt(30), undefined, "not-a-jwt"]) {
    resetRefreshRegistry();
    const body = tokenBody();
    const fake = new FakeFetch(json(200, body));
    const cookies: Record<string, string> = {
      other: "keep",
      [refreshName]: "orr_old",
    };
    if (access !== undefined) {
      cookies[accessName] = access;
    }

    const response = await orvanoProxy(
      request("/account", cookies),
      options(fake),
    );

    assert.equal(fake.only.url, `${url}/v1/auth/sessions/refresh`);
    assert.deepEqual(fake.only.body, { refresh_token: "orr_old" });
    assert.equal(fake.only.headers["user-agent"], "Mozilla/5.0 Test");
    const forwarded = forwardedCookie(response) ?? "";
    assert.match(forwarded, /other=keep/);
    assert.ok(forwarded.includes(`${accessName}=${body.access_token}`));
    assert.ok(forwarded.includes(`${refreshName}=${body.refresh_token}`));
    assert.ok(!forwarded.includes("orr_old"));
    const set = setCookies(response);
    assert.equal(set.length, 2);
    assert.ok(set[0]!.startsWith(`${accessName}=${body.access_token};`));
    assert.match(set[0]!, /Max-Age=900/);
    assert.match(set[0]!, /HttpOnly/);
    assert.match(set[0]!, /Secure/);
    assert.match(set[0]!, /SameSite=lax/i);
    assert.match(set[0]!, /Path=\//);
    assert.doesNotMatch(set[0]!, /Domain/i);
    assert.ok(set[1]!.startsWith(`${refreshName}=${body.refresh_token};`));
    assert.equal(response.headers.get("cache-control"), "private, no-store");
  }
});

test("respond builds the response from the forwarded headers, and the proxy decorates it (AC-7)", async () => {
  const body = tokenBody();
  const fake = new FakeFetch(json(200, body));
  const seen: { cookie: string | null } = { cookie: null };

  const response = await orvanoProxy(
    request("/old", { [refreshName]: "orr_old" }),
    options(fake, {
      respond: (headers) => {
        seen.cookie = headers.get("cookie");
        return NextResponse.redirect("https://app.test/new");
      },
    }),
  );

  assert.ok(seen.cookie?.includes(body.access_token));
  assert.equal(response.status, 307);
  assert.equal(setCookies(response).length, 2);
  assert.equal(response.headers.get("cache-control"), "private, no-store");
});

test("a sign out code deletes both cookies and forwards the request without them (AC-8)", async () => {
  for (const code of [
    "auth.refresh_token_invalid",
    "auth.refresh_token_reused",
    "auth.session_ended",
  ]) {
    resetRefreshRegistry();
    const fake = new FakeFetch(problem(401, code));
    const response = await orvanoProxy(
      request("/account", { other: "keep", [refreshName]: "orr_old" }),
      options(fake),
    );
    const set = setCookies(response);
    assert.equal(set.length, 2);
    assert.ok(set.every((c) => c.includes("Max-Age=0")));
    assert.equal(forwardedCookie(response), "other=keep");
    assert.equal(response.headers.get("cache-control"), "private, no-store");
  }
});

test("another failure keeps the cookies, passes unchanged and is memoized for 5 seconds (AC-8)", async () => {
  const fake = new FakeFetch(problem(400, "request.validation_failed"));
  const incoming = () => request("/account", { [refreshName]: "orr_old" });

  const first = await orvanoProxy(incoming(), options(fake));
  const second = await orvanoProxy(incoming(), options(fake));

  for (const response of [first, second]) {
    assert.equal(setCookies(response).length, 0);
    assert.equal(response.headers.get("cache-control"), null);
  }
  assert.equal(fake.requests.length, 1);
});

test("a 503 is retried within the 3 second budget, then gives up (AC-8)", async () => {
  const fake = new FakeFetch(
    problem(503, "server.unavailable", {}, { "Retry-After": "1" }),
    problem(503, "server.unavailable", {}, { "Retry-After": "1" }),
    problem(503, "server.unavailable", {}, { "Retry-After": "1" }),
    problem(503, "server.unavailable", {}, { "Retry-After": "1" }),
  );
  const started = Date.now();

  const response = await orvanoProxy(
    request("/account", { [refreshName]: "orr_old" }),
    options(fake),
  );

  const took = Date.now() - started;
  assert.ok(took < 3_100, `took ${took} ms`);
  assert.equal(fake.requests.length, 3);
  assert.equal(setCookies(response).length, 0);
});

test("a retry after a timeout succeeds within the budget (AC-8)", async () => {
  const body = tokenBody();
  const fake = new FakeFetch(new TypeError("fetch failed"), json(200, body));

  const response = await orvanoProxy(
    request("/account", { [refreshName]: "orr_old" }),
    options(fake),
  );

  assert.equal(fake.requests.length, 2);
  assert.equal(setCookies(response).length, 2);
});

test("ten parallel requests with the same refresh token share one refresh (AC-8)", async () => {
  const body = tokenBody();
  const fake = new FakeFetch(async () => {
    await new Promise((resolve) => setTimeout(resolve, 20));
    return json(200, body);
  });

  const responses = await Promise.all(
    Array.from({ length: 10 }, () =>
      orvanoProxy(
        request("/account", { [refreshName]: "orr_old" }),
        options(fake),
      ),
    ),
  );

  assert.equal(fake.requests.length, 1);
  for (const response of responses) {
    assert.ok(setCookies(response)[0]!.includes(body.access_token));
  }
});

test("a basePath counts when matching apiPath (AC-7)", async () => {
  const fake = new FakeFetch();
  const incoming = new NextRequest("https://app.test/docs/api/orvano/token", {
    headers: { cookie: `${refreshName}=orr_1` },
    nextConfig: { basePath: "/docs" },
  });

  const response = await orvanoProxy(
    incoming,
    options(fake, { apiPath: "/docs/api/orvano" }),
  );

  assert.equal(setCookies(response).length, 0);
  assert.equal(fake.requests.length, 0);
});
